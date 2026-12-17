using BotSharp.Abstraction.Messaging;
using BotSharp.Abstraction.Messaging.Models.RichContent;
using BotSharp.Abstraction.Options;

namespace BotSharp.Core.Conversations.Services;

public class ConversationStorage : IConversationStorage
{
    private readonly BotSharpOptions _options;
    private readonly IServiceProvider _services;
    private readonly SemaphoreSlim _semaphore = new SemaphoreSlim(1, 1);

    // User dialogs this scope (one request) has already stored. A hook may store a copy of the
    // user's message and still let the round go on into routing, which stores the same message
    // again; the second, identical copy is dropped. A dialog that shares the message id but says
    // something else (a function speaking for the user) is still stored.
    private readonly HashSet<(string ConversationId, string MessageId, string? Content, string? Payload)> _storedUserDialogs = [];

    public ConversationStorage(
        BotSharpOptions options,
        IServiceProvider services)
    {
        _services = services;
        _options = options;
    }

    public async Task Append(string conversationId, RoleDialogModel dialog)
    {
        await _semaphore.WaitAsync();
        try
        {
            await Append(conversationId, [dialog]);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task Append(string conversationId, IEnumerable<RoleDialogModel> dialogs)
    {
        if (dialogs.IsNullOrEmpty()) return;

        var db = _services.GetRequiredService<IBotSharpRepository>();
        var dialogElements = new List<DialogElement>();
        var recorded = new List<(string, string, string?, string?)>();
        var skipped = false;

        foreach ( var dialog in dialogs)
        {
            if (dialog.Role == AgentRole.User && !string.IsNullOrEmpty(dialog.MessageId))
            {
                var key = (conversationId, dialog.MessageId, dialog.Content, dialog.Payload);
                lock (_storedUserDialogs)
                {
                    if (!_storedUserDialogs.Add(key))
                    {
                        skipped = true;
                        continue;
                    }
                }
                recorded.Add(key);
            }

            var element = BuildDialogElement(dialog);
            if (element != null)
            {
                dialogElements.Add(element);
            }
        }

        // Nothing left once the copies are dropped: writing an empty batch would only bump the conversation's UpdatedTime.
        if (skipped && dialogElements.Count == 0) return;

        try
        {
            await db.AppendConversationDialogs(conversationId, dialogElements);
        }
        catch
        {
            // Not stored after all, so a retry in this scope must not be taken for a copy.
            lock (_storedUserDialogs)
            {
                recorded.ForEach(key => _storedUserDialogs.Remove(key));
            }
            throw;
        }
    }

    public async Task<List<RoleDialogModel>> GetDialogs(string conversationId, ConversationDialogFilter? filter = null)
    {
        var db = _services.GetRequiredService<IBotSharpRepository>();
        var dialogs = await db.GetConversationDialogs(conversationId, filter);
        var hooks = _services.GetServices<IConversationHook>();

        var results = new List<RoleDialogModel>();
        foreach (var dialog in dialogs)
        {
            var meta = dialog.MetaData;
            var content = dialog.Content;
            var secondaryContent = dialog.SecondaryContent;
            var payload = string.IsNullOrEmpty(dialog.Payload) ? null : dialog.Payload;
            var role = meta.Role;
            var senderId = role == AgentRole.Function ? meta?.AgentId : meta?.SenderId;
            var richContent = !string.IsNullOrEmpty(dialog.RichContent) ? 
                                JsonSerializer.Deserialize<RichContent<IRichMessage>>(dialog.RichContent, _options.JsonSerializerOptions) : null;
            var secondaryRichContent = !string.IsNullOrEmpty(dialog.SecondaryRichContent) ?
                                JsonSerializer.Deserialize<RichContent<IRichMessage>>(dialog.SecondaryRichContent, _options.JsonSerializerOptions) : null;

            var record = new RoleDialogModel(role, content)
            {
                CurrentAgentId = meta?.AgentId ?? string.Empty,
                MessageId = meta?.MessageId ?? string.Empty,
                MessageType = meta?.MessageType ?? string.Empty,
                ExcludeFromContext = meta?.ExcludeFromContext ?? false,
                MessageLabel = meta?.MessageLabel,
                CreatedAt = meta?.CreatedTime ?? default,
                SenderId = senderId,
                ToolCallId = meta?.ToolCallId,
                FunctionName = meta?.FunctionName,
                FunctionArgs = meta?.FunctionArgs,
                Thought = meta?.Thought,
                MetaData = meta?.MetaData,
                RichContent = richContent,
                SecondaryContent = secondaryContent,
                SecondaryRichContent = secondaryRichContent,
                Payload = payload
            };
            results.Add(record);

            foreach(var hook in hooks)
            {
                await hook.OnDialogRecordLoaded(record);
            }
        }

        foreach (var hook in hooks)
        {
            await hook.OnDialogsLoaded(results);
        }

        return results;
    }

    private DialogElement? BuildDialogElement(RoleDialogModel dialog)
    {
        DialogElement? element = null;

        if (dialog.Role == AgentRole.Function)
        {
            var meta = new DialogMetaData
            {
                Role = dialog.Role,
                AgentId = dialog.CurrentAgentId,
                MessageId = dialog.MessageId,
                MessageType = dialog.MessageType,
                ExcludeFromContext = dialog.ExcludeFromContext,
                MessageLabel = dialog.MessageLabel,
                ToolCallId = dialog.ToolCallId,
                FunctionName = dialog.FunctionName,
                FunctionArgs = dialog.FunctionArgs,
                Thought = dialog.Thought,
                MetaData = dialog.MetaData,
                CreatedTime = dialog.CreatedAt
            };

            var content = dialog.Content.RemoveNewLine();
            if (!string.IsNullOrEmpty(content))
            {
                element = new DialogElement
                {
                    MetaData = meta,
                    Content = dialog.Content,
                    SecondaryContent = dialog.SecondaryContent,
                    Payload = dialog.Payload
                };
            }
        }
        else
        {
            var meta = new DialogMetaData
            {
                Role = dialog.Role,
                AgentId = dialog.CurrentAgentId,
                MessageId = dialog.MessageId,
                MessageType = dialog.MessageType,
                ExcludeFromContext = dialog.ExcludeFromContext,
                MessageLabel = dialog.MessageLabel,
                SenderId = dialog.SenderId,
                FunctionName = dialog.FunctionName,
                Thought = dialog.Thought,
                MetaData = dialog.MetaData,
                CreatedTime = dialog.CreatedAt
            };

            var content = dialog.Content.RemoveNewLine();
            if (!string.IsNullOrEmpty(content))
            {
                var richContent = dialog.RichContent != null ? JsonSerializer.Serialize(dialog.RichContent, _options.JsonSerializerOptions) : null;
                var secondaryRichContent = dialog.SecondaryRichContent != null ? JsonSerializer.Serialize(dialog.SecondaryRichContent, _options.JsonSerializerOptions) : null;
                element = new DialogElement
                {
                    MetaData = meta,
                    Content = dialog.Content,
                    SecondaryContent = dialog.SecondaryContent,
                    RichContent = richContent,
                    SecondaryRichContent = secondaryRichContent,
                    Payload = dialog.Payload
                };
            }
        }

        return element;
    }
}
