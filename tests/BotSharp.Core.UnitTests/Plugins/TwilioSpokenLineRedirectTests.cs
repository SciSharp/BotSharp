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
    private const string EndingLine = "Your work order B9912683 is all set. Have a great day!";

    private readonly List<string> _sent = [];

    /// <param name="speech">What the hub took from the response that called the function, before the call</param>
    private TwilioService ServiceWith(string speech)
    {
        var conn = new RealtimeHubConnection
        {
            StreamId = "stream-1",
            SpeechBeforeFunctionCall = speech,
            SendEventToUser = data =>
            {
                _sent.Add(data);
                return Task.CompletedTask;
            }
        };
        var hub = new Mock<IRealtimeHub>();
        hub.SetupGet(x => x.HubConn).Returns(conn);

        var services = new ServiceCollection().AddSingleton(hub.Object).BuildServiceProvider();
        return new TwilioService(new TwilioSetting(), services, NullLogger<TwilioService>.Instance)
        {
            PendingRedirect = new PendingRedirect
            {
                CallSid = "CA1",
                Url = "https://host/twilio/voice/transfer-call",
                SpeakBy = DateTime.UtcNow + PendingRedirect.SpeakTimeout
            }
        };
    }

    [Fact]
    public async Task A_transfer_announced_in_other_words_is_not_said_again_and_waits_only_for_it_to_play()
    {
        var twilio = ServiceWith("I'll connect you with an Affiliate Support Representative now.");

        Assert.True(await twilio.TryRedirectAfterSpokenLineAsync(line: null));
        Assert.Null(twilio.PendingRedirect!.SpeakBy);
        var mark = Assert.Single(_sent);
        Assert.Contains("\"event\":\"mark\"", mark);
        Assert.Contains($"\"name\":\"{PendingRedirect.Mark}\"", mark);
        Assert.Contains("\"streamSid\":\"stream-1\"", mark);
    }

    [Fact]
    public async Task A_call_handed_over_without_the_response_speech_leaves_the_line_for_the_model_to_say()
    {
        // e.g. a provider that runs the tool call before it has the response's transcript
        var twilio = ServiceWith(string.Empty);

        Assert.False(await twilio.TryRedirectAfterSpokenLineAsync(line: null));
        Assert.NotNull(twilio.PendingRedirect!.SpeakBy);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task An_ending_line_said_with_other_casing_and_punctuation_counts_as_said()
    {
        var twilio = ServiceWith("Okay — your work order B9912683 is all set, have a great day");

        Assert.True(await twilio.TryRedirectAfterSpokenLineAsync(EndingLine));
    }

    [Fact]
    public async Task An_ending_line_the_model_did_not_say_is_left_for_it_to_say()
    {
        var twilio = ServiceWith("Alright, I'll close things out now.");

        Assert.False(await twilio.TryRedirectAfterSpokenLineAsync(EndingLine));
        Assert.NotNull(twilio.PendingRedirect!.SpeakBy);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task Nothing_is_sent_without_a_pending_redirect()
    {
        var twilio = ServiceWith("Please hold on a moment while I transfer the call.");
        twilio.PendingRedirect = null;

        Assert.False(await twilio.TryRedirectAfterSpokenLineAsync(line: null));
        Assert.Empty(_sent);
    }
}
