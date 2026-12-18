using BotSharp.Abstraction.Agents.Models;
using BotSharp.Abstraction.Functions.Models;
using BotSharp.Abstraction.Hooks;
using BotSharp.Abstraction.Models;
using BotSharp.Abstraction.Options;
using BotSharp.Abstraction.Realtime.Options;
using BotSharp.Abstraction.Realtime.Settings;
using BotSharp.Abstraction.Routing.Enums;
using BotSharp.Abstraction.Settings;
using BotSharp.Core.Infrastructures;

namespace BotSharp.Core.Realtime.Services;

public class RealtimeHub : IRealtimeHub
{
    private readonly IServiceProvider _services;
    private readonly ILogger<RealtimeHub> _logger;
    private readonly RealtimeModelSettings _settings;

    private RealtimeHubConnection _conn;
    public RealtimeHubConnection HubConn => _conn;

    private IRealTimeCompletion _completer;
    public IRealTimeCompletion Completer => _completer;

    public RealtimeHub(
        IServiceProvider services,
        ILogger<RealtimeHub> logger,
        RealtimeModelSettings settings)
    {
        _services = services;
        _logger = logger;
        _settings = settings;
    }

    public async Task ConnectToModel(
        Func<string, Task>? responseToUser = null,
        Func<string, Task>? init = null,
        List<MessageState>? initStates = null,
        RealtimeOptions? options = null)
    {
        var convService = _services.GetRequiredService<IConversationService>();
        await convService.SetConversationId(_conn.ConversationId, initStates ?? []);
        var conversation = await convService.GetConversation(_conn.ConversationId);

        var routing = _services.GetRequiredService<IRoutingService>();
        var agentService = _services.GetRequiredService<IAgentService>();
        var agent = await agentService.GetAgent(_conn.CurrentAgentId);

        var storage = _services.GetRequiredService<IConversationStorage>();
        var dialogs = await convService.GetDialogHistory();
        routing.Context.SetDialogs(dialogs);
        routing.Context.SetMessageId(_conn.ConversationId, Guid.Empty.ToString());

        var (provider, model, isLive) = GetLlmProviderModel(agent);

        _completer = ResolveCompleter(provider, isLive);
        _completer.SetModelName(model);
        _completer.SetOptions(options);

        // Lets a provider stream display-only events, such as partial transcripts.
        _conn.SendEventToUser = responseToUser;

        await _completer.Connect(
            conn: _conn, 
            onModelReady: async () => 
            {
                // Not TriggerModelInference, waiting for user utter.
                var instruction = await _completer.UpdateSession(_conn, isInit: true);
                var data = _conn.OnModelReady();
                await HookEmitter.Emit<IRealtimeHook>(_services, async hook => await hook.OnModelReady(agent, _completer), 
                    agent.Id);
                await (init?.Invoke(data) ?? Task.CompletedTask);
            },
            onModelAudioDeltaReceived: async (audioDeltaData, itemId) =>
            {
                var data = _conn.OnModelMessageReceived(audioDeltaData);
                await (responseToUser?.Invoke(data) ?? Task.CompletedTask);

                // If this is the first delta of a new response, set the start timestamp
                if (!_conn.ResponseStartTimestamp.HasValue)
                {
                    _conn.ResponseStartTimestamp = _conn.LatestMediaTimestamp;
                    _logger.LogDebug($"Setting start timestamp for new response: {_conn.ResponseStartTimestamp}ms");
                }
                // Record last assistant item ID for interruption handling
                if (!string.IsNullOrEmpty(itemId))
                {
                    _conn.LastAssistantItemId = itemId;
                }

                // Send mark messages to Media Streams so we know if and when AI response playback is finished
                // await SendMark(userWebSocket, _conn);
            }, 
            onModelAudioResponseDone: async () =>
            {
                var data = _conn.OnModelAudioResponseDone();
                await (responseToUser?.Invoke(data) ?? Task.CompletedTask);
            },
            onModelAudioTranscriptDone: async transcript =>
            {

            },
            onModelResponseDone: async messages =>
            {
                // The speech of this response so far, for a function that must not repeat what was just said
                var speech = new List<string>();
                foreach (var message in messages)
                {
                    // Invoke function
                    if (message.MessageType == MessageTypeName.FunctionCall &&
                        !string.IsNullOrEmpty(message.FunctionName))
                    {
                        _conn.SpeechBeforeFunctionCall = string.Join(" ", speech);
                        if (message.FunctionName == "route_to_agent")
                        {
                            var instruction = JsonSerializer.Deserialize<FunctionCallFromLlm>(message.FunctionArgs, BotSharpOptions.defaultJsonOptions);
                            await HookEmitter.Emit<IRoutingHook>(_services, async hook => await hook.OnRoutingInstructionReceived(instruction, message),
                                agent.Id);
                        }

                        await routing.InvokeFunction(message.FunctionName, message, options: new() { From = InvokeSource.Llm });

                        var hooks = _services.GetHooks<IRealtimeHook>(_conn.CurrentAgentId);
                        foreach (var hook in hooks)
                        {
                            if (await hook.ShouldReconnect(_conn, message))
                            {
                                await _completer.Reconnect(_conn);
                                _logger.LogWarning("Reconnecting to model due to function call: {FunctionName}", message.FunctionName);
                                break;
                            }
                        }
                    }
                    else
                    {
                        // append output audio transcript to conversation
                        speech.Add(message.Content);
                        dialogs.Add(message);
                        await storage.Append(_conn.ConversationId, message);

                        var convHooks = _services.GetHooksOrderByPriority<IConversationHook>(_conn.CurrentAgentId);
                        foreach (var hook in convHooks)
                        {
                            hook.SetAgent(agent)
                                .SetConversation(conversation);

                            await hook.OnResponseGenerated(message);
                        }
                    }
                }
            },
            onConversationItemCreated: async response =>
            {
                
            },
            onInputAudioTranscriptionDone: async message =>
            {
                // append input audio transcript to conversation
                dialogs.Add(message);
                await storage.Append(_conn.ConversationId, message);
                routing.Context.SetMessageId(_conn.ConversationId, message.MessageId);

                var hooks = _services.GetHooksOrderByPriority<IConversationHook>(_conn.CurrentAgentId);
                foreach (var hook in hooks)
                {
                    hook.SetAgent(agent)
                        .SetConversation(conversation);

                    await hook.OnMessageReceived(message);
                }
            },
            onInterruptionDetected: async () =>
            {
                if (_settings.InterruptResponse)
                {
                    // Reset states
                    _conn.ResetResponseState();

                    var data = _conn.OnModelUserInterrupted();
                    await (responseToUser?.Invoke(data) ?? Task.CompletedTask);
                }

                var res = _conn.OnUserSpeechDetected();
                await (responseToUser?.Invoke(res) ?? Task.CompletedTask);
            });
    }

    public RealtimeHubConnection SetHubConnection(string conversationId)
    {
        _conn = new RealtimeHubConnection
        {
            ConversationId = conversationId
        };

        return _conn;
    }

    /// <summary>
    /// Picks the voice model for this conversation, and which family it belongs to.
    ///
    /// The agent's live config wins when it is set, because a live session is a deliberate
    /// choice rather than a variation of a realtime one. Everything else resolves to realtime:
    /// RealtimeModelSettings describes a realtime provider, so a live provider is never reached
    /// by fallback, only by an agent asking for it.
    /// </summary>
    private (string provider, string model, bool isLive) GetLlmProviderModel(Agent agent)
    {
        var live = agent?.LlmConfig?.Live;
        if (live?.IsValid == true)
        {
            return (live.Provider!, live.Model!, true);
        }

        var realtime = agent?.LlmConfig?.Realtime;
        if (realtime?.IsValid == true)
        {
            return (realtime.Provider!, realtime.Model!, false);
        }

        if (!string.IsNullOrEmpty(_settings.Provider) && !string.IsNullOrEmpty(_settings.Model))
        {
            return (_settings.Provider, _settings.Model, false);
        }

        throw new InvalidOperationException("No realtime model is configured. Set RealtimeModel or the agent's Realtime config.");
    }

    /// <summary>
    /// Live providers register as <see cref="ILiveCompletion"/> only, so the two families are
    /// resolved from separate DI lists and a provider name is looked up in one of them, never
    /// both. A live completer still drives the hub as a realtime one - the interface derives
    /// from <see cref="IRealTimeCompletion"/> - so nothing downstream has to know the difference.
    /// </summary>
    private IRealTimeCompletion ResolveCompleter(string provider, bool isLive)
    {
        var completer = isLive
            ? _services.GetServices<ILiveCompletion>().FirstOrDefault(x => x.Provider == provider)
            : _services.GetServices<IRealTimeCompletion>().FirstOrDefault(x => x.Provider == provider);

        if (completer == null)
        {
            var family = isLive ? "live" : "realtime";
            throw new InvalidOperationException($"Can't resolve the {family} completion provider by \"{provider}\".");
        }

        return completer;
    }
}
