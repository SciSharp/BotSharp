using BotSharp.Abstraction.Files;
using BotSharp.Abstraction.Routing;
using BotSharp.Core.Infrastructures;
using BotSharp.Plugin.Twilio.Models;
using BotSharp.Plugin.Twilio.Models.Relay;
using BotSharp.Plugin.Twilio.OutboundPhoneCallHandler.LlmContexts;
using BotSharp.Plugin.Twilio.Services;

namespace BotSharp.Plugin.Twilio.OutboundPhoneCallHandler.Functions;

public class HangupPhoneCallFn : IFunctionCallback
{
    private readonly IServiceProvider _services;
    private readonly ILogger<HangupPhoneCallFn> _logger;
    private readonly TwilioSetting _twilioSetting;

    public string Name => "util-twilio-hangup_phone_call";

    public HangupPhoneCallFn(
        IServiceProvider services,
        ILogger<HangupPhoneCallFn> logger,
        TwilioSetting twilioSetting)
    {
        _services = services;
        _logger = logger;
        _twilioSetting = twilioSetting;
    }

    public async Task<bool> Execute(RoleDialogModel message)
    {
        var args = JsonSerializer.Deserialize<HangupPhoneCallArgs>(message.FunctionArgs);

        var convService = _services.GetRequiredService<IConversationService>();
        var conversationId = convService.ConversationId;
        var states = _services.GetRequiredService<IConversationStateService>();
        var callSid = states.GetState("twilio_call_sid");

        if (string.IsNullOrEmpty(callSid))
        {
            message.Content = "Please hang up the phone directly.";
            _logger.LogError(message.Content);
            return false;
        }

        var processUrl = $"{_twilioSetting.CallbackHost}/twilio/voice/hang-up?agent-id={message.CurrentAgentId}&conversation-id={conversationId}";
        var twilio = _services.GetRequiredService<TwilioService>();

        // A hang-up or transfer is already under way: keep it rather than replace it
        if (twilio.HandoffPending)
        {
            return true;
        }

        // On a ConversationRelay call the session says the line in the call's voice, keeps it as the reply, and hangs up once
        // it has played, whether the model or a flow's code asked. The call is not redirected: no audio file is made, and the
        // reason stays the tool's result, a record only. Without a line the session just hangs up.
        if (twilio.RelayCarriesOutHandoffs)
        {
            twilio.PendingRelayHandoff = new RelayHandoff(ConversationRelayHandoff.HangUp, args.ResponseContent ?? string.Empty);
            message.Content = args.Reason;
            message.StopCompletion = true;
            return true;
        }

        // On a realtime call the model says the line in its own voice; the stream hangs up once it has played
        if (!string.IsNullOrEmpty(args.ResponseContent) && _twilioSetting.GenerateEndingAudio && twilio.IsRealtimeCall())
        {
            twilio.PendingRedirect = new PendingRedirect
            {
                CallSid = callSid,
                Url = processUrl,
                SpeakBy = DateTime.UtcNow + PendingRedirect.SpeakTimeout
            };
            // Told plainly to say it now: an output holding only the line reads to the model as a call already ended.
            // No StopCompletion, so the realtime hook answers this output with a normal response.
            message.Content = $"Say this to the caller now: \"{args.ResponseContent}\"";
            return true;
        }

        // Generate initial assistant audio
        if (!string.IsNullOrEmpty(args.ResponseContent) && _twilioSetting.GenerateEndingAudio)
        {
            var initAudioFile = await twilio.SaveSpeechAsync(conversationId, "ending", args.ResponseContent,
                preferAudio: twilio.IsRealtimeCall());

            if (!string.IsNullOrEmpty(initAudioFile))
            {
                processUrl += $"&init-audio-file={initAudioFile}";
            }
        }

        // A call that already ended is what hanging up wants, so it still counts as hung up
        await twilio.TryRedirectCallAsync(callSid, processUrl);

        message.Content = args.Reason;
        message.StopCompletion = true;

        return true;
    }
}
