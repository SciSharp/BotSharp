using System.Text.Json;
using BotSharp.Abstraction.Agents.Enums;
using BotSharp.Abstraction.Conversations;
using BotSharp.Abstraction.Conversations.Models;
using BotSharp.Abstraction.Functions;
using BotSharp.Abstraction.Options;
using BotSharp.Abstraction.Routing;
using BotSharp.Plugin.Twilio.Controllers;
using BotSharp.Plugin.Twilio.Models.Relay;
using BotSharp.Plugin.Twilio.OutboundPhoneCallHandler.Functions;
using BotSharp.Plugin.Twilio.Services;
using BotSharp.Plugin.Twilio.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace BotSharp.Core.UnitTests.Plugins;

/// <summary>
/// On a ConversationRelay call the hang-up and transfer tools leave the call to the session, whoever asked for them (the
/// model, or a flow's code as RSP's): they note the line for it to say, end the turn, and redirect nothing. The line is
/// then the reply, so the history shows what the caller heard.
/// </summary>
public class TwilioRelayHandoffFunctionTests
{
    [Theory]
    // The model's call carries its tool call id; a flow's own code (RSP's hang-up) has none, and is treated the same
    [InlineData("call_1")]
    [InlineData(null)]
    public async Task A_hang_up_leaves_its_line_to_the_session_and_keeps_the_reason_as_the_tool_s_result(string? toolCallId)
    {
        var (services, twilio) = Services(relayTurn: true);
        var hangUp = new HangupPhoneCallFn(services, NullLogger<HangupPhoneCallFn>.Instance,
            services.GetRequiredService<TwilioSetting>());
        var message = Call(new { reason = "The caller has no more questions.", response_content = "Thanks, goodbye!" });
        message.ToolCallId = toolCallId;

        Assert.True(await hangUp.Execute(message));

        Assert.Equal(new RelayHandoff(ConversationRelayHandoff.HangUp, "Thanks, goodbye!"), twilio.PendingRelayHandoff);
        Assert.Null(twilio.PendingRedirect);
        Assert.Equal("The caller has no more questions.", message.Content);
        Assert.True(message.StopCompletion);
    }

    [Fact]
    public async Task A_hang_up_without_a_line_is_still_left_to_the_session()
    {
        var (services, twilio) = Services(relayTurn: true);
        var hangUp = new HangupPhoneCallFn(services, NullLogger<HangupPhoneCallFn>.Instance,
            services.GetRequiredService<TwilioSetting>());

        Assert.True(await hangUp.Execute(Call(new { reason = "Silence." })));

        Assert.Equal(new RelayHandoff(ConversationRelayHandoff.HangUp, string.Empty), twilio.PendingRelayHandoff);
        Assert.Null(twilio.PendingRedirect);
    }

    [Fact]
    public async Task A_transfer_leaves_its_line_and_number_to_the_session()
    {
        var (services, twilio) = Services(relayTurn: true);
        var transfer = Transfer(services);
        var message = Call(new { phone_number = "+15550142", transition_message = "Let me connect you with our office." });

        Assert.True(await transfer.Execute(message));

        Assert.Equal(new RelayHandoff(ConversationRelayHandoff.Transfer, "Let me connect you with our office.", "+15550142"),
            twilio.PendingRelayHandoff);
        Assert.Null(twilio.PendingRedirect);
        Assert.Equal("Let me connect you with our office.", message.Content);
        Assert.True(message.StopCompletion);
    }

    [Fact]
    public async Task A_second_handoff_in_a_turn_keeps_the_first()
    {
        var (services, twilio) = Services(relayTurn: true);
        var first = new RelayHandoff(ConversationRelayHandoff.Transfer, "Let me connect you.", "+15550142");
        twilio.PendingRelayHandoff = first;
        var hangUp = new HangupPhoneCallFn(services, NullLogger<HangupPhoneCallFn>.Instance,
            services.GetRequiredService<TwilioSetting>());

        Assert.True(await hangUp.Execute(Call(new { reason = "Done.", response_content = "Goodbye!" })));

        Assert.Same(first, twilio.PendingRelayHandoff);
    }

    [Theory]
    // The caller hears the session say the transfer line instead
    [InlineData(true, "")]
    [InlineData(false, "Transferring the active line")]
    public async Task A_transfer_is_announced_only_when_the_session_does_not_say_its_line(bool relayTurn, string indication)
    {
        var (services, _) = Services(relayTurn);

        Assert.Equal(indication, await ((IFunctionCallback)Transfer(services)).GetIndication(Call(new { })));
    }

    [Fact]
    public void A_transfer_the_session_ended_with_goes_on_to_the_transfer_endpoint()
    {
        var twiml = TwilioConversationRelayController.TransferRedirect("https://callbacks.example.test", "relay-agent", "conv-1",
            "+15550142").ToString();

        // The endpoint every transfer uses, where an application can still answer it (RSP's test phones); the number escaped
        Assert.Contains("<Redirect method=\"POST\">https://callbacks.example.test/twilio/voice/transfer-call?agent-id=relay-agent"
            + "&amp;conversation-id=conv-1&amp;transfer-to=%2B15550142</Redirect>", twiml);
        Assert.DoesNotContain("<Dial", twiml);
    }

    private static RoleDialogModel Call(object args)
    {
        return new RoleDialogModel(AgentRole.Function, string.Empty)
        {
            CurrentAgentId = "relay-agent",
            FunctionArgs = JsonSerializer.Serialize(args)
        };
    }

    private static TransferPhoneCallFn Transfer(IServiceProvider services)
    {
        return new TransferPhoneCallFn(services, NullLogger<TransferPhoneCallFn>.Instance, new BotSharpOptions(),
            services.GetRequiredService<TwilioSetting>());
    }

    /// <summary>
    /// A turn's scope on a live call, as TwilioConversationProcessor sets it up: a ConversationRelay turn, or another
    /// </summary>
    private static (IServiceProvider Services, TwilioService Twilio) Services(bool relayTurn)
    {
        var conversation = new Mock<IConversationService>();
        conversation.Setup(c => c.ConversationId).Returns("conv-1");
        var states = new Mock<IConversationStateService>();
        states.Setup(s => s.GetState("twilio_call_sid", It.IsAny<string>())).Returns("CA1");
        var routingContext = new Mock<IRoutingContext>();
        routingContext.Setup(c => c.ConversationId).Returns("conv-1");
        routingContext.Setup(c => c.EntryAgentId).Returns("relay-agent");
        var routing = new Mock<IRoutingService>();
        routing.Setup(r => r.Context).Returns(routingContext.Object);

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(new TwilioSetting { CallbackHost = "https://callbacks.example.test" })
            .AddSingleton(conversation.Object)
            .AddSingleton(states.Object)
            .AddSingleton(routing.Object)
            .AddScoped<TwilioService>()
            .BuildServiceProvider()
            .CreateScope()
            .ServiceProvider;
        var twilio = services.GetRequiredService<TwilioService>();
        twilio.RelayCarriesOutHandoffs = relayTurn;
        return (services, twilio);
    }
}
