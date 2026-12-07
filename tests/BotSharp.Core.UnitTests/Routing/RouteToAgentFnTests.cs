using System.Text.Json;
using BotSharp.Abstraction.Agents.Enums;
using BotSharp.Abstraction.Agents.Models;
using BotSharp.Abstraction.Conversations;
using BotSharp.Abstraction.Conversations.Models;
using BotSharp.Abstraction.Infrastructures.Enums;
using BotSharp.Abstraction.Repositories;
using BotSharp.Abstraction.Repositories.Filters;
using BotSharp.Abstraction.Routing;
using BotSharp.Core.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace BotSharp.Core.UnitTests.Routing;

/// <summary>
/// route_to_agent takes agent names from the router and skips names at or over a length limit.
/// The limit was 32, which dropped every agent whose name is 32 characters or longer, e.g.
/// "Quote Submission Reminder Operator" (34): the router named it and nothing was pushed.
/// The limit is now RouteToAgentFn.MaxAgentNameLength (100).
/// </summary>
public class RouteToAgentFnTests
{
    private const string LongAgentName = "Quote Submission Reminder Operator";
    private const string LongAgentId = "00e5dff2-0998-4339-9a58-b21dc7e89262";
    private const string RouterId = "01fcc3e5-9af7-49e6-ad7a-a760bd12dc4a";

    private sealed class Harness
    {
        public Mock<IRoutingContext> Context { get; } = new();
        public Mock<IConversationStateService> States { get; } = new();
        public Mock<IBotSharpRepository> Db { get; } = new();
        public Mock<IRoutingService> Routing { get; } = new();
        public RouteToAgentFn Fn { get; }

        public Harness(params Agent[] agents)
        {
            States.Setup(x => x.GetState(It.IsAny<string>(), It.IsAny<string>())).Returns(string.Empty);
            Db.Setup(x => x.GetAgents(It.IsAny<AgentFilter>()))
              .ReturnsAsync((AgentFilter f) => agents.Where(a => f.AgentNames?.Contains(a.Name) == true).ToList());
            Routing.Setup(x => x.HasMissingRequiredField(It.IsAny<RoleDialogModel>()))
                   .ReturnsAsync((false, string.Empty, string.Empty));
            Context.Setup(x => x.GetCurrentAgentId()).Returns(RouterId);

            var services = new ServiceCollection()
                .AddSingleton(States.Object)
                .AddSingleton(Db.Object)
                .AddSingleton(Routing.Object)
                .BuildServiceProvider();
            Fn = new RouteToAgentFn(services, Context.Object);
        }

        public Task<bool> Route(string nextAgent, string originalAgent = "")
        {
            var args = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["function"] = "route_to_agent",
                ["next_action_agent"] = nextAgent,
                ["user_goal_agent"] = originalAgent,
                ["next_action_reason"] = "test"
            });
            return Fn.Execute(new RoleDialogModel(AgentRole.Function, string.Empty)
            {
                FunctionName = "route_to_agent",
                FunctionArgs = args,
                CurrentAgentId = RouterId
            });
        }
    }

    private static Agent LongNamedAgent() => new() { Id = LongAgentId, Name = LongAgentName };

    [Fact]
    public async Task Next_agent_with_a_name_of_32_or_more_characters_is_pushed()
    {
        var h = new Harness(LongNamedAgent());

        await h.Route(LongAgentName);

        h.Context.Verify(x => x.Push(LongAgentName, "test", It.IsAny<bool>()), Times.Once);
        h.States.Verify(x => x.SetState(StateConst.NEXT_ACTION_AGENT, LongAgentName, true,
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task Original_agent_with_a_name_of_32_or_more_characters_is_pushed_as_user_goal()
    {
        var h = new Harness(LongNamedAgent());

        await h.Route(LongAgentName, originalAgent: LongAgentName);

        h.Context.Verify(x => x.Push(LongAgentId, "user goal agent", It.IsAny<bool>()), Times.Once);
        h.States.Verify(x => x.SetState(StateConst.USER_GOAL_AGENT, LongAgentName, true,
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task Name_just_under_the_limit_is_pushed()
    {
        var name = new string('a', RouteToAgentFn.MaxAgentNameLength - 1);
        var agent = new Agent { Id = LongAgentId, Name = name };
        var h = new Harness(agent);

        await h.Route(name, originalAgent: name);

        h.Context.Verify(x => x.Push(name, "test", It.IsAny<bool>()), Times.Once);
        h.Context.Verify(x => x.Push(LongAgentId, "user goal agent", It.IsAny<bool>()), Times.Once);
    }

    [Theory]
    [InlineData(0)]   // exactly the limit
    [InlineData(50)]  // well over it
    public async Task Name_at_or_over_the_limit_is_not_pushed(int extra)
    {
        var name = new string('a', RouteToAgentFn.MaxAgentNameLength + extra);
        var h = new Harness(new Agent { Id = LongAgentId, Name = name });

        await h.Route(name, originalAgent: name);

        h.Context.Verify(x => x.Push(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
        h.States.Verify(x => x.SetState(StateConst.NEXT_ACTION_AGENT, It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        h.States.Verify(x => x.SetState(StateConst.USER_GOAL_AGENT, It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task Short_agent_name_is_still_pushed()
    {
        var shortAgent = new Agent { Id = "00e4dff2-0998-4339-9a58-b21dc7e89261", Name = "Unread Message Operator" };
        var h = new Harness(shortAgent);

        await h.Route(shortAgent.Name);

        h.Context.Verify(x => x.Push(shortAgent.Name, "test", It.IsAny<bool>()), Times.Once);
    }
}
