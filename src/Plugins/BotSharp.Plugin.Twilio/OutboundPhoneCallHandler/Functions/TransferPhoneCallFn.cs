using BotSharp.Abstraction.Files;
using BotSharp.Abstraction.Options;
using BotSharp.Abstraction.Routing;
using BotSharp.Core.Infrastructures;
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

        // Generate initial assistant audio
        if (!string.IsNullOrEmpty(args.TransitionMessage))
        {
            var initAudioFile = await twilio.SaveSpeechAsync(conversationId, "transfer", args.TransitionMessage,
                preferAudio: twilio.IsRealtimeCall());

            if (!string.IsNullOrEmpty(initAudioFile))
            {
                processUrl += $"&init-audio-file={initAudioFile}";

                // The caller hears this as audio, so keep it in the dialogs too. Save it before the redirect,
                // which closes the stream and disposes this scope.
                var storage = _services.GetRequiredService<IConversationStorage>();
                await storage.Append(conversationId, new RoleDialogModel(AgentRole.Assistant, args.TransitionMessage)
                {
                    CurrentAgentId = message.CurrentAgentId
                });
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
