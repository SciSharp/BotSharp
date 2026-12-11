using BotSharp.Abstraction.Infrastructures;
using BotSharp.Core.Infrastructures;
using BotSharp.Plugin.Twilio.Interfaces;
using BotSharp.Plugin.Twilio.Models.Relay;
using BotSharp.Plugin.Twilio.Services;
using Microsoft.AspNetCore.Mvc;

namespace BotSharp.Plugin.Twilio.Controllers;

public class TwilioConversationRelayController : TwilioController
{
    private readonly TwilioSetting _settings;
    private readonly IServiceProvider _services;
    private readonly ConversationRelaySessions _sessions;
    private readonly ConversationRelayResumes _resumes;
    private readonly ILogger _logger;

    public TwilioConversationRelayController(
        TwilioSetting settings,
        IServiceProvider services,
        ConversationRelaySessions sessions,
        ConversationRelayResumes resumes,
        ILogger<TwilioConversationRelayController> logger)
    {
        _settings = settings;
        _services = services;
        _sessions = sessions;
        _resumes = resumes;
        _logger = logger;
    }

    /// <summary>
    /// Twilio calls this when a ConversationRelay session ends: we sent "end" (handoff), the caller hung up,
    /// or the session failed.
    /// </summary>
    [ValidateRequest]
    [HttpPost("twilio/relay/action")]
    public async Task<TwiMLResult> SessionEnded(ConversationRelayActionRequest request)
    {
        _logger.LogInformation($"ConversationRelay session for conversation {request.ConversationId} ended: " +
            $"{request.SessionStatus} {request.ErrorCode} {request.ErrorMessage}");

        // Authenticate (synchronous, so identity writes survive into the async session hooks)
        HookEmitter.Emit<ITwilioSessionHook>(_services, hook => hook.OnAuthenticate(request), request.AgentId);

        var twilio = _services.GetRequiredService<TwilioService>();
        var (action, transferTo) = GetHandoff(request.HandoffData);
        var callStillUp = !string.Equals(request.CallStatus, "completed", StringComparison.OrdinalIgnoreCase);
        var canReconnect = request.Reconnects < _settings.ConversationRelay.MaxReconnects;

        // A session that dropped its socket kept what comes next: a hang-up or transfer whose line stalled
        // (HandoffEndGraceSeconds), or the lines a stuck playback never finished (StuckPlaybackSeconds). Whatever status
        // Twilio gives the dropped session.
        var resume = action == null && callStillUp ? await _resumes.TakeAsync(request.ConversationId) : null;
        if (ReadHandoff(resume) is { } kept)
        {
            _logger.LogWarning($"ConversationRelay for conversation {request.ConversationId} stalled on its last line: " +
                $"carrying out its {kept.Action} here.");
            (action, transferTo) = (kept.Action, kept.TransferTo);
            resume = null;
        }

        // A transfer, while the caller is still on the line: to the number it named (the session said its line already),
        // else to the CSR line. With neither there is nowhere to put the call: it is hung up, and told as a hang-up.
        if (action == ConversationRelayHandoff.Transfer && callStillUp)
        {
            if (!string.IsNullOrEmpty(transferTo))
            {
                await HookEmitter.Emit<ITwilioSessionHook>(_services,
                    async hook => await hook.OnAgentTransferring(request, _settings), request.AgentId);
                return TwiML(twilio.TransferRedirect(request.AgentId, request.ConversationId, transferTo));
            }
            if (!string.IsNullOrEmpty(_settings.CsrAgentNumber))
            {
                await HookEmitter.Emit<ITwilioSessionHook>(_services,
                    async hook => await hook.OnAgentTransferring(request, _settings), request.AgentId);
                return TwiML(twilio.DialCsrAgent(string.Empty));
            }
            _logger.LogError($"ConversationRelay for conversation {request.ConversationId} ended with a transfer that names " +
                "no number, and no CsrAgentNumber is set: the call is hung up.");
            action = ConversationRelayHandoff.HangUp;
        }

        // A session whose playback was stuck: a new session says what never finished playing. Nothing is told to the hooks,
        // as the call goes on.
        if (resume != null && canReconnect)
        {
            _logger.LogWarning($"Reconnecting ConversationRelay for conversation {request.ConversationId}: its playback was " +
                $"stuck (attempt {request.Reconnects + 1}).");
            return TwiML(twilio.ReturnConversationRelay(request.AgentId, request.ConversationId, welcomeGreeting: null,
                request.Reconnects + 1, resume));
        }

        if (action == null && request.SessionStatus == "failed" && callStillUp && canReconnect)
        {
            _logger.LogWarning($"Reconnecting ConversationRelay for conversation {request.ConversationId} " +
                $"(attempt {request.Reconnects + 1}).");
            var relay = twilio.ReturnConversationRelay(request.AgentId, request.ConversationId,
                welcomeGreeting: null, request.Reconnects + 1);
            return TwiML(relay);
        }

        if (action == ConversationRelayHandoff.HangUp)
        {
            await HookEmitter.Emit<ITwilioSessionHook>(_services,
                async hook => await hook.OnAgentHangUp(request), request.AgentId);
        }
        // The caller hung up: on their own, or while a transfer's line played (no transfer happened, so none is told)
        else if (!callStillUp)
        {
            // The WebSocket may still be finishing the turn the caller hung up on; it saves the conversation when it does
            var wait = TimeSpan.FromSeconds(_settings.ConversationRelay.CallerHangUpWaitSeconds);
            if (!string.IsNullOrEmpty(request.ConversationId)
                && !await _sessions.WaitForAsync(request.ConversationId, wait))
            {
                _logger.LogWarning($"ConversationRelay session for conversation {request.ConversationId} was still " +
                    $"running {wait.TotalSeconds}s after the caller hung up; its last turn may not be saved yet.");
            }

            await HookEmitter.Emit<ITwilioSessionHook>(_services,
                async hook => await hook.OnCallerHangUp(request), request.AgentId);
        }

        var response = new VoiceResponse();
        response.Hangup();
        return TwiML(response);
    }

    /// <summary>
    /// The hang-up or transfer a stalled session kept (ConversationRelayResume.Handoff); null for anything else
    /// </summary>
    private static ConversationRelayResumeHandoff? ReadHandoff(string? resume)
    {
        if (string.IsNullOrEmpty(resume))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<ConversationRelayResume>(resume)?.Handoff;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// What the session ended with, and for a transfer the number it named (null for the CSR line)
    /// </summary>
    private static (string? Action, string? TransferTo) GetHandoff(string? handoffData)
    {
        if (string.IsNullOrWhiteSpace(handoffData))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(handoffData);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (handoffData, null);
            }
            var action = root.TryGetProperty("action", out var a) ? a.GetString() : null;
            var transferTo = root.TryGetProperty("transferTo", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()
                : null;
            return (action, transferTo);
        }
        catch (JsonException)
        {
            return (handoffData, null);
        }
    }
}
