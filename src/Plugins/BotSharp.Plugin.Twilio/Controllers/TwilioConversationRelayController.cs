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

        // To the number the transfer named (the session said its line already), else to the CSR line
        if (action == ConversationRelayHandoff.Transfer && !string.IsNullOrEmpty(transferTo))
        {
            await HookEmitter.Emit<ITwilioSessionHook>(_services,
                async hook => await hook.OnAgentTransferring(request, _settings), request.AgentId);
            return TwiML(TransferRedirect(_settings.CallbackHost, request.AgentId, request.ConversationId, transferTo));
        }
        if (action == ConversationRelayHandoff.Transfer && !string.IsNullOrEmpty(_settings.CsrAgentNumber))
        {
            await HookEmitter.Emit<ITwilioSessionHook>(_services,
                async hook => await hook.OnAgentTransferring(request, _settings), request.AgentId);
            return TwiML(twilio.DialCsrAgent(string.Empty));
        }

        var callStillUp = !string.Equals(request.CallStatus, "completed", StringComparison.OrdinalIgnoreCase);
        var canReconnect = request.Reconnects < _settings.ConversationRelay.MaxReconnects;

        // A session whose playback was stuck dropped its socket and kept what never finished playing: a new session says it.
        // Nothing is told to the hooks, as the call goes on. Whatever status Twilio gives the dropped session.
        var resume = action == null && callStillUp && canReconnect ? await _resumes.TakeAsync(request.ConversationId) : null;
        if (resume != null)
        {
            _logger.LogWarning($"Reconnecting ConversationRelay for conversation {request.ConversationId}: its playback was " +
                $"stuck (attempt {request.Reconnects + 1}).");
            return TwiML(twilio.ReturnConversationRelay(request.AgentId, request.ConversationId, welcomeGreeting: null,
                request.Reconnects + 1, resume));
        }

        if (request.SessionStatus == "failed" && callStillUp && canReconnect)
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
        else if (action == null && !callStillUp)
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
    /// Sends the call on to the endpoint every transfer of a call uses, /twilio/voice/transfer-call, to put it through to
    /// <paramref name="number"/>
    /// </summary>
    /// <remarks>
    /// Why not dial here: what an application adds to that endpoint applies to these transfers too (RSP answers a test
    /// phone's transfer there without dialing the representatives' line). The line is not passed on: the session said it.
    /// The number is escaped, as a bare "+" in a query string reads back as a space.
    /// </remarks>
    public static VoiceResponse TransferRedirect(string callbackHost, string? agentId, string? conversationId, string number)
    {
        var url = $"{callbackHost}/twilio/voice/transfer-call?agent-id={Uri.EscapeDataString(agentId ?? string.Empty)}"
            + $"&conversation-id={Uri.EscapeDataString(conversationId ?? string.Empty)}&transfer-to={Uri.EscapeDataString(number)}";
        var response = new VoiceResponse();
        response.Redirect(new Uri(url), global::Twilio.Http.HttpMethod.Post);
        return response;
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
