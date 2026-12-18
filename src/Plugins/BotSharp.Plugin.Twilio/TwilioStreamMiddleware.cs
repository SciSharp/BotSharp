using BotSharp.Abstraction.Hooks;
using BotSharp.Abstraction.MLTasks;
using BotSharp.Abstraction.Options;
using BotSharp.Abstraction.Realtime;
using BotSharp.Abstraction.Realtime.Models;
using BotSharp.Abstraction.Realtime.Options;
using BotSharp.Abstraction.Realtime.Sessions;
using BotSharp.Abstraction.Routing;
using BotSharp.Abstraction.Utilities;
using BotSharp.Core.Infrastructures;
using BotSharp.Core.Session;
using BotSharp.Plugin.Twilio.Interfaces;
using BotSharp.Plugin.Twilio.Models;
using BotSharp.Plugin.Twilio.Models.Stream;
using BotSharp.Plugin.Twilio.Services;
using Microsoft.AspNetCore.Http;
using System.Net.WebSockets;
using System.Threading;
using Task = System.Threading.Tasks.Task;

namespace BotSharp.Plugin.Twilio;

/// <summary>
/// Reference to https://github.com/twilio-samples/speech-assistant-openai-realtime-api-node/blob/main/index.js
/// </summary>
public class TwilioStreamMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<TwilioStreamMiddleware> _logger;

    public TwilioStreamMiddleware(
        RequestDelegate next,
        ILogger<TwilioStreamMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task Invoke(HttpContext httpContext)
    {
        var request = httpContext.Request;

        if (request.Path.StartsWithSegments("/twilio/stream"))
        {
            if (httpContext.WebSockets.IsWebSocketRequest)
            {
                var services = httpContext.RequestServices;
                var parts = request.Path.Value.Split("/");
                var agentId = parts[3];
                var conversationId = parts[4];
                using WebSocket webSocket = await httpContext.WebSockets.AcceptWebSocketAsync();
                try
                {
                    await HandleWebSocket(services, agentId, conversationId, webSocket);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Error in WebSocket communication: {ex.Message} for conversation {conversationId}");
                }
                return;
            }
        }

        await _next(httpContext);
    }

    private async Task HandleWebSocket(IServiceProvider services, string agentId, string conversationId, WebSocket webSocket)
    {
        using var session = new BotSharpRealtimeSession(services, webSocket, new ChatSessionOptions
        {
            Provider = "BotSharp Twilio Stream",
            BufferSize = 1024 * 32,
            JsonOptions = BotSharpOptions.defaultJsonOptions,
            Logger = _logger
        });

        var hub = services.GetRequiredService<IRealtimeHub>();
        var conn = hub.SetHubConnection(conversationId);
        conn.CurrentAgentId = agentId;

        // The media stream is a separate HTTP request, so the identity set on the inbound webhook does not carry over.
        // Authenticate synchronously (so AsyncLocal identity writes survive) and before loading states:
        var request = new ConversationalVoiceRequest
        {
            AgentId = agentId,
            ConversationId = conversationId
        };
        HookEmitter.Emit<ITwilioSessionHook>(services, hook => hook.OnAuthenticate(request), agentId);

        // load conversation and state
        var convService = services.GetRequiredService<IConversationService>();
        await convService.SetConversationId(conversationId, []);

        var hooks = services.GetHooks<ITwilioSessionHook>(agentId);
        foreach (var hook in hooks)
        {
            await hook.OnStreamingStarted(conn);
        }

        await convService.States.Save();

        var routing = services.GetRequiredService<IRoutingService>();
        await routing.Context.Push(agentId);

        try
        {
            await ReceiveUpdates(services, session, hub, conn, conversationId, webSocket);
        }
        finally
        {
            // A dropped WebSocket ends the loop with no "stop" event, so this is the one place every stream end passes
            await HookEmitter.Emit<ITwilioSessionHook>(services, async hook => await hook.OnStreamingStopped(conn), agentId);
        }

        await convService.SaveStates();
        await session.DisconnectAsync();
    }

    private async Task ReceiveUpdates(IServiceProvider services, BotSharpRealtimeSession session, IRealtimeHub hub,
        RealtimeHubConnection conn, string conversationId, WebSocket webSocket)
    {
        // Same scope as the hang-up and transfer functions, which leave their redirect here
        var twilio = services.GetRequiredService<TwilioService>();

        await foreach (ChatSessionUpdate update in session.ReceiveUpdatesAsync(CancellationToken.None))
        {
            var receivedText = update?.RawResponse;
            if (string.IsNullOrEmpty(receivedText))
            {
                continue;
            }

            var (eventType, data) = MapEvents(conn, twilio, receivedText, conversationId);

            // Hang up or transfer once the model's last line has played, or without it if its audio stops coming
            if ((eventType == "mark" && data == PendingRedirect.Mark) || twilio.PendingRedirect?.SpeakBy < DateTime.UtcNow)
            {
                var pending = Interlocked.Exchange(ref twilio.PendingRedirect, null);
                if (pending != null)
                {
                    // A failed redirect must not end the stream: the call stays up and the model can try again
                    try
                    {
                        await twilio.TryRedirectCallAsync(pending.CallSid, pending.Url);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"Failed to redirect call {pending.CallSid} for conversation ({conversationId})");
                    }
                }
            }

            if (eventType == "user_connected")
            {
#if DEBUG
                _logger.LogCritical($"Start twilio stream connection for conversation ({conversationId})");
#else
                _logger.LogInformation($"Start twilio stream connection for conversation ({conversationId})");
#endif
                // Connect to model
                await ConnectToModel(hub, webSocket);
            }
            else if (eventType == "user_data_received")
            {
                await hub.Completer.AppenAudioBuffer(data);
            }
            // No clear while a redirect is pending: Twilio would return the redirect mark at once and cut the line off
            else if (eventType == "user_dtmf_receiving" && twilio.PendingRedirect == null)
            {
                // Send a Stop command to Twilio
                string clearEvent = JsonSerializer.Serialize(new
                {
                    @event = "clear",
                    streamSid = conn.StreamId
                });
                await SendEventToUser(webSocket, clearEvent);
            }
            else if (eventType == "user_dtmf_received")
            {
                await HandleUserDtmfReceived(services, conn, hub.Completer, data);
            }
            else if (eventType == "user_disconnected")
            {
#if DEBUG
                _logger.LogCritical($"Disconnecting twilio stream connection for conversation ({conversationId})");
#else
                _logger.LogInformation($"Disconnecting twilio stream connection for conversation ({conversationId})");
#endif
                await hub.Completer.Disconnect();
                break;
            }
        }
    }

    private async Task ConnectToModel(IRealtimeHub hub, WebSocket webSocket)
    {
        await hub.ConnectToModel(async data =>
        {
            if (!string.IsNullOrEmpty(data))
            {
                await SendEventToUser(webSocket, data);
            }
        });
    }

    private (string, string) MapEvents(RealtimeHubConnection conn, TwilioService twilio, string receivedText, string conversationId)
    {
        StreamEventResponse? response = new();

        try
        {
            response = JsonSerializer.Deserialize<StreamEventResponse>(receivedText);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error when deserializing twilio stream event response for conversation ({conversationId}) (response: {receivedText?.SubstringMax(30)})");
        }

        conn.StreamId = response.StreamSid;
        string eventType = response.Event;
        string data = string.Empty;

        switch (response.Event)
        {
            case "start":
                eventType = "user_connected";
                var startResponse = JsonSerializer.Deserialize<StreamEventStartResponse>(receivedText);
                conn.UserSessionId = startResponse.Body.CallSid;
                data = JsonSerializer.Serialize(startResponse.Body.CustomParameters);
                conn.ResetStreamState();
                break;
            case "media":
                eventType = "user_data_received";
                var mediaResponse = JsonSerializer.Deserialize<StreamEventMediaResponse>(receivedText);
                conn.LatestMediaTimestamp = long.Parse(mediaResponse.Body.Timestamp);
                data = mediaResponse.Body.Payload;
                break;
            case "stop":
                eventType = "user_disconnected";
                break;
            case "dtmf":
                var dtmfResponse = JsonSerializer.Deserialize<StreamEventDtmfResponse>(receivedText);
                if (dtmfResponse.Body.Digit == "#")
                {
                    eventType = "user_dtmf_received";
                    data = conn.KeypadInputBuffer;
                    conn.KeypadInputBuffer = string.Empty;
                }
                else
                {
                    eventType = "user_dtmf_receiving";
                    conn.KeypadInputBuffer += dtmfResponse.Body.Digit;
                }
                break;
            case "mark":
                data = JsonSerializer.Deserialize<StreamEventMarkResponse>(receivedText)?.Body?.Name ?? string.Empty;
                break;
            default:
                eventType = response.Event;
                break;
        }

        conn.OnModelMessageReceived = message =>
        {
            // The line before a hang-up or transfer is still coming in: keep waiting however long it takes to generate
            var pending = twilio.PendingRedirect;
            if (pending?.SpeakBy != null)
            {
                pending.SpeakBy = DateTime.UtcNow + PendingRedirect.SpeakTimeout;
            }

            return JsonSerializer.Serialize(new
            {
                @event = "media",
                streamSid = response.StreamSid,
                media = new { payload = message }
            });
        };

        conn.OnModelAudioResponseDone = () =>
        {
            // The line before a hang-up or transfer is all out: from now on the call only waits for it to play
            var pending = twilio.PendingRedirect;
            if (pending != null)
            {
                pending.SpeakBy = null;
            }

            return JsonSerializer.Serialize(new
            {
                @event = "mark",
                streamSid = response.StreamSid,
                mark = new { name = pending != null ? PendingRedirect.Mark : "responsePart" }
            });
        };

        // The line before a hang-up or transfer is not cut off: nothing follows it, so the caller would miss it
        conn.OnModelUserInterrupted = () => twilio.PendingRedirect != null
            ? string.Empty
            : JsonSerializer.Serialize(new
            {
                @event = "clear",
                streamSid = response.StreamSid
            });

        return (eventType, data);
    }

    private async Task SendMark(WebSocket userWebSocket, RealtimeHubConnection conn)
    {
        if (!string.IsNullOrEmpty(conn.StreamId))
        {
            var markEvent = new
            {
                @event = "mark",
                streamSid = conn.StreamId,
                mark = new { name = "responsePart" }
            };
            var message = JsonSerializer.Serialize(markEvent);
            await SendEventToUser(userWebSocket, message);
        }
    }

    private async Task SendEventToUser(WebSocket webSocket, string message)
    {
        var buffer = Encoding.UTF8.GetBytes(message);
        await webSocket.SendAsync(new ArraySegment<byte>(buffer), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private async Task HandleUserDtmfReceived(IServiceProvider _services, RealtimeHubConnection conn, IRealTimeCompletion completer, string data)
    {
        var routing = _services.GetRequiredService<IRoutingService>();
        var agentService = _services.GetRequiredService<IAgentService>();
        var agent = await agentService.GetAgent(conn.CurrentAgentId);
        var dialogs = routing.Context.GetDialogs();
        var convService = _services.GetRequiredService<IConversationService>();
        var conversation = await convService.GetConversation(conn.ConversationId);

        var message = new RoleDialogModel(AgentRole.User, data)
        {
            CurrentAgentId = routing.Context.GetCurrentAgentId()
        };
        dialogs.Add(message);

        var storage = _services.GetRequiredService<IConversationStorage>();
        await storage.Append(conn.ConversationId, message);

        var hooks = _services.GetHooksOrderByPriority<IConversationHook>(conn.CurrentAgentId);
        foreach (var hook in hooks)
        {
            hook.SetAgent(agent)
                .SetConversation(conversation);

            await hook.OnMessageReceived(message);
        }

        await completer.InsertConversationItem(message);
        // No response instructions: they replace the session instructions for this response, so the model would
        // answer the keypad input without the agent's prompt. The digits are already in the conversation above.
        await completer.TriggerModelInference();
    }
}
