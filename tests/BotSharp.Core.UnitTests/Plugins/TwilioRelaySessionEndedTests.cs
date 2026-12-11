using System.Reflection;
using System.Text.Json;
using BotSharp.Plugin.Twilio.Controllers;
using BotSharp.Plugin.Twilio.Interfaces;
using BotSharp.Plugin.Twilio.Models;
using BotSharp.Plugin.Twilio.Models.Relay;
using BotSharp.Plugin.Twilio.Services;
using BotSharp.Plugin.Twilio.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Twilio.AspNet.Core;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace BotSharp.Core.UnitTests.Plugins;

/// <summary>
/// Twilio's callback once a ConversationRelay session ends (TwilioConversationRelayController.SessionEnded): it carries out
/// the session's hang-up or transfer, and tells the session hooks what happened to the call
/// </summary>
public class TwilioRelaySessionEndedTests
{
    private const string Handoff = "{\"action\":\"transfer\",\"transferTo\":\"+15550142\"}";

    [Fact]
    public async Task A_transfer_goes_on_to_the_transfer_endpoint_and_is_told_as_one()
    {
        var (controller, hook, _) = Controller();

        var twiml = await Run(controller, Request(Handoff));

        Assert.Contains("<Redirect method=\"POST\">https://callbacks.example.test/twilio/voice/transfer-call?agent-id=relay-agent"
            + "&amp;conversation-id=conv-1&amp;transfer-to=%2B15550142</Redirect>", twiml);
        Assert.Equal(["transferring"], hook.Told);
    }

    [Fact]
    public async Task A_caller_who_hangs_up_while_the_transfer_line_plays_is_told_as_a_caller_hang_up()
    {
        var (controller, hook, _) = Controller();

        var twiml = await Run(controller, Request(Handoff, callStatus: "completed"));

        // No transfer happened: none is told, and the call is not sent on
        Assert.DoesNotContain("<Redirect", twiml);
        Assert.Equal(["caller hung up"], hook.Told);
    }

    [Fact]
    public async Task A_transfer_with_no_number_and_no_csr_line_is_hung_up_and_told_as_a_hang_up()
    {
        var (controller, hook, _) = Controller();

        var twiml = await Run(controller, Request("{\"action\":\"transfer\"}"));

        Assert.Contains("<Hangup", twiml);
        Assert.Equal(["agent hung up"], hook.Told);
    }

    [Theory]
    [InlineData(ConversationRelayHandoff.Transfer, "+15550142", "transferring", "<Redirect")]
    [InlineData(ConversationRelayHandoff.HangUp, null, "agent hung up", "<Hangup")]
    public async Task A_handoff_whose_line_stalled_is_carried_out_from_what_the_session_kept(string action, string? transferTo,
        string told, string twimlHas)
    {
        var (controller, hook, resumes) = Controller();
        await resumes.KeepAsync("conv-1", JsonSerializer.Serialize(new ConversationRelayResume
        {
            Handoff = new ConversationRelayResumeHandoff { Action = action, TransferTo = transferTo }
        }));

        // The session dropped its socket: Twilio reports a failed session with no handoff data
        var twiml = await Run(controller, Request(handoffData: null, sessionStatus: "failed"));

        Assert.Contains(twimlHas, twiml);
        Assert.DoesNotContain("<Connect", twiml);
        Assert.Equal([told], hook.Told);
    }

    private static ConversationRelayActionRequest Request(string? handoffData, string callStatus = "in-progress",
        string sessionStatus = "ended")
    {
        return new ConversationRelayActionRequest
        {
            AgentId = "relay-agent",
            ConversationId = "conv-1",
            CallSid = "CA1",
            CallStatus = callStatus,
            SessionStatus = sessionStatus,
            HandoffData = handoffData
        };
    }

    private static async Task<string> Run(TwilioConversationRelayController controller, ConversationRelayActionRequest request)
    {
        var result = await controller.SessionEnded(request);
        return TwiMLText(result);
    }

    /// <summary>
    /// The TwiML a result holds, as text
    /// </summary>
    private static string TwiMLText(TwiMLResult result)
    {
        foreach (var field in typeof(TwiMLResult).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (field.GetValue(result) is global::Twilio.TwiML.TwiML value)
            {
                return value.ToString()!;
            }
        }
        foreach (var property in typeof(TwiMLResult).GetProperties(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (property.GetValue(result) is global::Twilio.TwiML.TwiML value)
            {
                return value.ToString()!;
            }
        }
        throw new InvalidOperationException("No TwiML in the result.");
    }

    private static (TwilioConversationRelayController Controller, RecordingHook Hook, ConversationRelayResumes Resumes) Controller()
    {
        var settings = new TwilioSetting
        {
            CallbackHost = "https://callbacks.example.test",
            ConversationRelay = new ConversationRelaySetting { Enabled = true, CallerHangUpWaitSeconds = 0 }
        };
        var hook = new RecordingHook();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(settings)
            .AddSingleton<ITwilioSessionHook>(hook)
            .AddSingleton<ConversationRelaySessions>()
            .AddSingleton<ConversationRelayResumes>()
            .AddScoped<TwilioService>()
            .BuildServiceProvider()
            .CreateScope()
            .ServiceProvider;
        var resumes = services.GetRequiredService<ConversationRelayResumes>();
        var controller = new TwilioConversationRelayController(settings, services,
            services.GetRequiredService<ConversationRelaySessions>(), resumes,
            NullLogger<TwilioConversationRelayController>.Instance);
        return (controller, hook, resumes);
    }

    private sealed class RecordingHook : ITwilioSessionHook
    {
        public List<string> Told { get; } = [];

        public string SelfId => string.Empty;

        public void OnAuthenticate(ConversationalVoiceRequest request)
        {
        }

        public Task OnAgentHangUp(ConversationalVoiceRequest request)
        {
            Told.Add("agent hung up");
            return Task.CompletedTask;
        }

        public Task OnCallerHangUp(ConversationalVoiceRequest request)
        {
            Told.Add("caller hung up");
            return Task.CompletedTask;
        }

        public Task OnAgentTransferring(ConversationalVoiceRequest request, TwilioSetting settings)
        {
            Told.Add("transferring");
            return Task.CompletedTask;
        }
    }
}
