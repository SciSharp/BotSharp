using BotSharp.Abstraction.Files;
using BotSharp.Abstraction.Options;
using BotSharp.Abstraction.Routing;
using BotSharp.Core.Infrastructures;
using BotSharp.Plugin.Twilio.Models;
using BotSharp.Plugin.Twilio.Models.Relay;
using BotSharp.Plugin.Twilio.OutboundPhoneCallHandler.LlmContexts;
using BotSharp.Plugin.Twilio.Services;

namespace BotSharp.Plugin.Twilio.OutboundPhoneCallHandler.Functions;

public class TransferPhoneCallFn : IFunctionCallback
{
    private readonly IServiceProvider _services;
    private readonly ILogger _logger;
    private readonly BotSharpOptions _options;
    private readonly TwilioSetting _twilioSetting;

    public string Name => "util-twilio-transfer_phone_call";
    public string Indication => "Transferring the active line";

    public TransferPhoneCallFn(
        IServiceProvider services,
        ILogger<TransferPhoneCallFn> logger,
        BotSharpOptions options,
        TwilioSetting twilioSetting)
    {
        _services = services;
        _logger = logger;
        _options = options;
        _twilioSetting = twilioSetting;
    }

    /// <summary>
    /// Nothing is announced when the ConversationRelay session carries out the transfer: the caller hears its line instead
    /// </summary>
    /// <remarks>
    /// Said just before the line, "Transferring the active line" would announce the same transfer twice, the first time in
    /// words no person on the call would use.
    /// </remarks>
    public System.Threading.Tasks.Task<string> GetIndication(RoleDialogModel message)
    {
        var indication = _services.GetRequiredService<TwilioService>().RelayCarriesOutHandoffs
            ? string.Empty
            : message.Indication ?? Indication;
        return System.Threading.Tasks.Task.FromResult(indication);
    }

    public async Task<bool> Execute(RoleDialogModel message)
    {
        var args = JsonSerializer.Deserialize<ForwardPhoneCallArgs>(message.FunctionArgs, _options.JsonSerializerOptions);

        var states = _services.GetRequiredService<IConversationStateService>();
        var sid = states.GetState("twilio_call_sid");
        if (string.IsNullOrEmpty(sid))
        {
            _logger.LogError("Twilio call sid is empty.");
            message.Content = "There is an error when transferring the phone call.";
            return false;
        }

        var routing = _services.GetRequiredService<IRoutingService>();
        var conversationId = routing.Context.ConversationId;
        var processUrl = $"{_twilioSetting.CallbackHost}/twilio/voice/transfer-call?agent-id={routing.Context.EntryAgentId}&conversation-id={conversationId}&transfer-to={args.PhoneNumber}";

        var twilio = _services.GetRequiredService<TwilioService>();

        // A hang-up or transfer is already under way: keep it rather than replace it
        if (twilio.HandoffPending)
        {
            return true;
        }

        // On a ConversationRelay call, as on a realtime one, the model says the line as its reply, and the session puts the
        // call through once it has played. The call is not redirected and no audio file is made. Asked from a flow's own
        // code (InvokeSource.Routing), no completion follows: the flow puts the line in its own reply.
        if (twilio.RelayCarriesOutHandoffs)
        {
            twilio.PendingRelayHandoff = new RelayHandoff(ConversationRelayHandoff.Transfer, args.PhoneNumber);
            if (string.IsNullOrEmpty(args.TransitionMessage))
            {
                // No line: the model's own reply is the line, as on any turn (ending at once said nothing before the call
                // ended, PR review). Asked from code, the flow's reply is.
                message.Content = "Tell the caller now, in one short sentence, that you are putting them through; the call is transferred after it.";
                return true;
            }
            // Told plainly to say it now, as on a realtime call. No StopCompletion: the model's next reply is the line.
            message.Content = $"Say this to the caller now: \"{args.TransitionMessage}\"";
            return true;
        }

        // On a realtime call the model says the line in its own voice; the stream transfers once it has played
        if (!string.IsNullOrEmpty(args.TransitionMessage) && twilio.IsRealtimeCall())
        {
            twilio.PendingRedirect = new PendingRedirect
            {
                CallSid = sid,
                Url = processUrl,
                SpeakBy = DateTime.UtcNow + PendingRedirect.SpeakTimeout
            };
            // Told plainly to say it now: an output holding only the line reads to the model as a call already ended.
            // No StopCompletion, so the realtime hook answers this output with a normal response.
            message.Content = $"Say this to the caller now: \"{args.TransitionMessage}\"";
            return true;
        }

        // Generate initial assistant audio
        if (!string.IsNullOrEmpty(args.TransitionMessage))
        {
            var initAudioFile = await twilio.SaveSpeechAsync(conversationId, "transfer", args.TransitionMessage,
                preferAudio: twilio.IsRealtimeCall());

            if (!string.IsNullOrEmpty(initAudioFile))
            {
                processUrl += $"&init-audio-file={initAudioFile}";
            }
        }

        // Transfer call
        if (!await twilio.TryRedirectCallAsync(sid, processUrl))
        {
            message.Content = "The phone call has already ended, so it was not transferred.";
            return false;
        }

        message.Content = args.TransitionMessage;
        return true;
    }
}
