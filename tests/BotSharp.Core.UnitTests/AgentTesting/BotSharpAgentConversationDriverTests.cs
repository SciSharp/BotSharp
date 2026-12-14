using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BotSharp.Abstraction.Agents;
using BotSharp.Abstraction.Conversations;
using BotSharp.Abstraction.Conversations.Enums;
using BotSharp.Abstraction.Conversations.Models;
using BotSharp.Abstraction.Files.Models;
using BotSharp.Abstraction.Instructs;
using BotSharp.Abstraction.Instructs.Models;
using BotSharp.Abstraction.Instructs.Options;
using BotSharp.Abstraction.Infrastructures.Enums;
using BotSharp.Abstraction.Instructs.Enums;
using BotSharp.Abstraction.Repositories;
using BotSharp.Abstraction.Routing;
using BotSharp.Plugin.AgentTesting.Models;
using BotSharp.Plugin.AgentTesting.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace BotSharp.Core.UnitTests.AgentTesting;

/// <summary>
/// Instruct hooks tell a template call apart by the states InstructModeController sets before
/// Execute. A Template case must set the same states first, or those hooks skip and the case runs a
/// different prompt than production.
/// </summary>
public class BotSharpAgentConversationDriverTests
{
    [Fact]
    public async Task InstructAsync_SetsInstructStatesBeforeExecute()
    {
        var states = new Dictionary<string, (string? Value, string Source)>();
        var stateService = new Mock<IConversationStateService>();
        stateService
            .Setup(s => s.SetState(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<int>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Callback((string name, string? value, bool _, int _, string _, string source, bool _) =>
                states[name] = (value, source))
            .Returns(() => stateService.Object);

        var conversations = new Mock<IConversationService>();
        conversations.SetupGet(c => c.States).Returns(stateService.Object);

        Dictionary<string, (string? Value, string Source)>? statesAtExecute = null;
        var instructs = new Mock<IInstructService>();
        instructs
            .Setup(i => i.Execute(It.IsAny<string>(), It.IsAny<RoleDialogModel>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<IEnumerable<InstructFileModel>?>(), It.IsAny<CodeInstructOptions?>(),
                It.IsAny<FileInstructOptions?>(), It.IsAny<ResponseFormatType?>(), It.IsAny<IDictionary<string, object>?>()))
            .Callback(() => statesAtExecute = new(states))
            .ReturnsAsync(new InstructResult { Text = "reply" });

        var driver = new BotSharpAgentConversationDriver(
            conversations.Object,
            new Mock<IRoutingService>().Object,
            new Mock<IBotSharpRepository>().Object,
            new Mock<IAgentService>().Object,
            instructs.Object,
            NullLogger<BotSharpAgentConversationDriver>.Instance);

        var reply = await driver.InstructAsync("agent-1", "redirect_evaluator", "the user message", [], CancellationToken.None);

        Assert.Equal("reply", reply.Text);
        Assert.NotNull(statesAtExecute);
        Assert.Equal(("#TEMPLATE#", StateSource.External), statesAtExecute![InstructStateConst.INSTRUCTION]);
        Assert.Equal(("the user message", StateSource.External), statesAtExecute[InstructStateConst.INPUT_TEXT]);
        Assert.Equal(("redirect_evaluator", StateSource.External), statesAtExecute[InstructStateConst.TEMPLATE_NAME]);
    }
}
