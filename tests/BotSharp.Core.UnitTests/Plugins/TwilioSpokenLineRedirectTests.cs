using BotSharp.Abstraction.Agents.Enums;
using BotSharp.Abstraction.Conversations;
using BotSharp.Abstraction.Conversations.Models;
using BotSharp.Abstraction.Realtime;
using BotSharp.Abstraction.Realtime.Models;
using BotSharp.Plugin.Twilio.Models;
using BotSharp.Plugin.Twilio.Services;
using BotSharp.Plugin.Twilio.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace BotSharp.Core.UnitTests.Plugins;

/// <summary>
/// A hang-up or transfer on a realtime call whose line the model already said before calling the function: the call
/// goes ahead once that speech has played, instead of the model saying the line a second time
/// </summary>
public class TwilioSpokenLineRedirectTests
{
    private const string ConversationId = "conv-1";
    private const string TransferLine = "Please hold on a moment while I connect you with one of our Affiliate Support Representatives.";
    private const string EndingLine = "Your work order B9912683 is all set. Have a great day!";

    private readonly List<string> _sent = [];

    private TwilioService ServiceWith(params RoleDialogModel[] dialogs)
    {
        var conn = new RealtimeHubConnection
        {
            StreamId = "stream-1",
            SendEventToUser = data =>
            {
                _sent.Add(data);
                return Task.CompletedTask;
            }
        };
        var hub = new Mock<IRealtimeHub>();
        hub.SetupGet(x => x.HubConn).Returns(conn);
        var storage = new Mock<IConversationStorage>();
        storage.Setup(x => x.GetDialogs(ConversationId, null)).ReturnsAsync(dialogs.ToList());

        var services = new ServiceCollection()
            .AddSingleton(hub.Object)
            .AddSingleton(storage.Object)
            .BuildServiceProvider();
        var twilio = new TwilioService(new TwilioSetting(), services, NullLogger<TwilioService>.Instance)
        {
            PendingRedirect = new PendingRedirect
            {
                CallSid = "CA1",
                Url = "https://host/twilio/voice/transfer-call",
                SpeakBy = DateTime.UtcNow + PendingRedirect.SpeakTimeout
            }
        };
        return twilio;
    }

    private static RoleDialogModel Said(string role, string text, double secondsAgo = 0.1) =>
        new(role, text) { CreatedAt = DateTime.UtcNow.AddSeconds(-secondsAgo) };

    [Fact]
    public async Task A_transfer_announced_in_other_words_is_not_said_again_and_waits_only_for_it_to_play()
    {
        var twilio = ServiceWith(
            Said(AgentRole.User, "Yes.", secondsAgo: 4),
            Said(AgentRole.Assistant, "I'll connect you with an Affiliate Support Representative now."));

        Assert.True(await twilio.TryRedirectAfterSpokenLineAsync(ConversationId, line: null));
        Assert.Null(twilio.PendingRedirect!.SpeakBy);
        var mark = Assert.Single(_sent);
        Assert.Contains("\"event\":\"mark\"", mark);
        Assert.Contains($"\"name\":\"{PendingRedirect.Mark}\"", mark);
        Assert.Contains("\"streamSid\":\"stream-1\"", mark);
    }

    [Fact]
    public async Task A_caller_transcript_saved_after_the_speech_does_not_hide_it()
    {
        var twilio = ServiceWith(
            Said(AgentRole.Assistant, TransferLine, secondsAgo: 0.5),
            Said(AgentRole.User, "Yes."));

        Assert.True(await twilio.TryRedirectAfterSpokenLineAsync(ConversationId, line: null));
    }

    [Fact]
    public async Task A_reply_from_an_earlier_turn_does_not_count_as_saying_the_line()
    {
        var twilio = ServiceWith(
            Said(AgentRole.Assistant, "Would you like to connect with one of our Affiliate Support Representatives?", secondsAgo: 6),
            Said(AgentRole.User, "Yes.", secondsAgo: 4));

        Assert.False(await twilio.TryRedirectAfterSpokenLineAsync(ConversationId, line: null));
        Assert.NotNull(twilio.PendingRedirect!.SpeakBy);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task An_ending_line_said_with_other_casing_and_punctuation_counts_as_said()
    {
        var twilio = ServiceWith(Said(AgentRole.Assistant, "Okay — your work order B9912683 is all set, have a great day"));

        Assert.True(await twilio.TryRedirectAfterSpokenLineAsync(ConversationId, EndingLine));
    }

    [Fact]
    public async Task An_ending_line_the_model_did_not_say_is_left_for_it_to_say()
    {
        var twilio = ServiceWith(Said(AgentRole.Assistant, "Thank you! Have a great day!"));

        Assert.False(await twilio.TryRedirectAfterSpokenLineAsync(ConversationId, EndingLine));
        Assert.NotNull(twilio.PendingRedirect!.SpeakBy);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task Nothing_is_sent_without_a_pending_redirect()
    {
        var twilio = ServiceWith(Said(AgentRole.Assistant, TransferLine));
        twilio.PendingRedirect = null;

        Assert.False(await twilio.TryRedirectAfterSpokenLineAsync(ConversationId, line: null));
        Assert.Empty(_sent);
    }
}
