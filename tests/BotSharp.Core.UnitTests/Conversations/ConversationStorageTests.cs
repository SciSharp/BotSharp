using BotSharp.Abstraction.Agents.Enums;
using BotSharp.Abstraction.Conversations.Models;
using BotSharp.Abstraction.Options;
using BotSharp.Abstraction.Repositories;
using BotSharp.Core.Conversations.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace BotSharp.Core.UnitTests.Conversations;

/// <summary>
/// A hook can store a copy of the user's message and still let the round go on into routing,
/// which stores the same message again. Within one scope the storage keeps the first copy only,
/// and still stores a dialog that shares the message id but says something else.
/// </summary>
public class ConversationStorageTests
{
    private const string ConversationId = "conv-1";
    private const string MessageId = "msg-1";

    private readonly List<DialogElement> _stored = [];
    private int _writes;

    private ConversationStorage CreateStorage(bool failFirstWrite = false)
    {
        var db = new Mock<IBotSharpRepository>();
        db.Setup(x => x.AppendConversationDialogs(It.IsAny<string>(), It.IsAny<List<DialogElement>>()))
            .Returns<string, List<DialogElement>>((_, dialogs) =>
            {
                if (_writes++ == 0 && failFirstWrite)
                {
                    throw new InvalidOperationException("database unavailable");
                }
                _stored.AddRange(dialogs);
                return Task.CompletedTask;
            });

        var services = new ServiceCollection()
            .AddSingleton(db.Object)
            .BuildServiceProvider();

        return new ConversationStorage(new BotSharpOptions(), services);
    }

    private static RoleDialogModel User(string content, string? payload = null)
        => new(AgentRole.User, content) { MessageId = MessageId, Payload = payload };

    [Fact]
    public async Task IdenticalUserDialog_IsStoredOnce()
    {
        var storage = CreateStorage();
        var message = User("Air Conditioning/Heating - Other - Other", "The issue is regarding to \"Air Conditioning/Heating -> Other -> Other\" (problem code)");

        await storage.Append(ConversationId, RoleDialogModel.From(message));
        await storage.Append(ConversationId, message);

        Assert.Single(_stored);
    }

    [Fact]
    public async Task DroppedCopy_DoesNotWriteToTheRepository()
    {
        var storage = CreateStorage();
        var message = User("No", "No");

        await storage.Append(ConversationId, message);
        await storage.Append(ConversationId, message);

        Assert.Equal(1, _writes);
    }

    [Fact]
    public async Task UserDialogWhoseWriteFailed_IsStoredOnRetry()
    {
        var storage = CreateStorage(failFirstWrite: true);
        var message = User("Yes", "Yes");

        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.Append(ConversationId, message));
        await storage.Append(ConversationId, message);

        Assert.Single(_stored);
    }

    [Fact]
    public async Task UserDialogWithSameMessageIdButOtherContent_IsStored()
    {
        var storage = CreateStorage();

        await storage.Append(ConversationId, User("Landscaping need a fall clean up"));
        await storage.Append(ConversationId, User("I would like to create call requests."));

        Assert.Equal(["Landscaping need a fall clean up", "I would like to create call requests."],
            _stored.Select(x => x.Content));
    }

    [Fact]
    public async Task UserDialogWithOtherPayload_IsStored()
    {
        var storage = CreateStorage();

        await storage.Append(ConversationId, User("Yes", "Yes, continue"));
        await storage.Append(ConversationId, User("Yes", "Yes, skip"));

        Assert.Equal(2, _stored.Count);
    }

    [Fact]
    public async Task IdenticalAssistantDialogs_AreNotAffected()
    {
        var storage = CreateStorage();
        var reply = new RoleDialogModel(AgentRole.Assistant, "Got it.") { MessageId = MessageId };

        await storage.Append(ConversationId, reply);
        await storage.Append(ConversationId, reply);

        Assert.Equal(2, _stored.Count);
    }

    [Fact]
    public async Task IdenticalUserDialogInAnotherScope_IsStored()
    {
        await CreateStorage().Append(ConversationId, User("No"));
        await CreateStorage().Append(ConversationId, User("No"));

        Assert.Equal(2, _stored.Count);
    }
}
