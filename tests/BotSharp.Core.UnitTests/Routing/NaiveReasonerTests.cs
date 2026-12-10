using System.Text.Json;
using BotSharp.Abstraction.Agents;
using BotSharp.Abstraction.Agents.Enums;
using BotSharp.Abstraction.Agents.Models;
using BotSharp.Abstraction.Agents.Settings;
using BotSharp.Abstraction.Conversations;
using BotSharp.Abstraction.Conversations.Models;
using BotSharp.Abstraction.MLTasks;
using BotSharp.Abstraction.Repositories.Filters;
using BotSharp.Abstraction.Templating;
using BotSharp.Abstraction.Utilities;
using BotSharp.Core.Routing.Reasoning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace BotSharp.Core.UnitTests.Routing;

/// <summary>
/// An instruction from the router that cannot be read as JSON used to fail the whole turn
/// ("Streaming conversation ... failed"). The reasoner now asks the router once more before giving up.
/// </summary>
public class NaiveReasonerTests
{
    private const string Provider = "naive-reasoner-test";

    private sealed class ScriptedCompletion : IChatCompletion
    {
        private readonly Queue<string> _replies;

        public ScriptedCompletion(params string[] replies) => _replies = new Queue<string>(replies);

        public int Calls { get; private set; }

        public string Provider => NaiveReasonerTests.Provider;

        public string Model { get; private set; } = string.Empty;

        public void SetModelName(string model) => Model = model;

        public Task<RoleDialogModel> GetChatCompletions(Agent agent, List<RoleDialogModel> conversations)
        {
            Calls++;
            return Task.FromResult(new RoleDialogModel(AgentRole.Function, string.Empty)
            {
                FunctionName = "route_to_agent",
                FunctionArgs = _replies.Dequeue()
            });
        }
    }

    private static NaiveReasoner Reasoner(ScriptedCompletion completion)
    {
        var states = new Mock<IConversationStateService>();
        states.Setup(x => x.GetState(It.IsAny<string>(), It.IsAny<string>()))
              .Returns((string _, string defaultValue) => defaultValue ?? string.Empty);
        var render = new Mock<ITemplateRender>();
        render.Setup(x => x.Render(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>())).Returns("next step?");
        var agents = new Mock<IAgentService>();
        agents.Setup(x => x.GetAgents(It.IsAny<AgentFilter>()))
              .ReturnsAsync(new PagedItems<Agent> { Items = [new Agent { Id = "wo-creator", Name = "WO Creator" }] });

        var services = new ServiceCollection()
            .AddSingleton<IChatCompletion>(completion)
            .AddSingleton(new AgentSettings())
            .AddSingleton(states.Object)
            .AddSingleton(render.Object)
            .AddSingleton(agents.Object)
            .BuildServiceProvider();
        return new NaiveReasoner(services, NullLogger<NaiveReasoner>.Instance);
    }

    private static Agent Router() => new()
    {
        Id = "router",
        Name = "Router",
        LlmConfig = new AgentLlmConfig { Provider = Provider, Model = "test-model" },
        Templates = [new AgentTemplate("reasoner.naive", "next step?")]
    };

    private const string Unreadable = """{"next_action_agent": "WO Creator", oops}""";
    private const string RouteToWoCreator = """{"function":"route_to_agent","next_action_agent":"WO Creator","next_action_reason":"new work order"}""";

    [Fact]
    public async Task An_unreadable_instruction_is_asked_for_again_once()
    {
        var completion = new ScriptedCompletion(Unreadable, RouteToWoCreator);

        var inst = await Reasoner(completion).GetNextInstruction(Router(), "msg-1", []);

        Assert.Equal(2, completion.Calls);
        Assert.Equal("route_to_agent", inst.Function);
        Assert.Equal("WO Creator", inst.AgentName);
    }

    [Fact]
    public async Task Two_unreadable_instructions_still_fail_the_turn()
    {
        var completion = new ScriptedCompletion(Unreadable, Unreadable, RouteToWoCreator);

        await Assert.ThrowsAnyAsync<JsonException>(() => Reasoner(completion).GetNextInstruction(Router(), "msg-1", []));

        Assert.Equal(NaiveReasoner.MaxInstructionAttempts, completion.Calls);
    }

    [Fact]
    public async Task A_readable_instruction_is_asked_for_only_once()
    {
        var completion = new ScriptedCompletion(RouteToWoCreator);

        await Reasoner(completion).GetNextInstruction(Router(), "msg-1", []);

        Assert.Equal(1, completion.Calls);
    }
}
