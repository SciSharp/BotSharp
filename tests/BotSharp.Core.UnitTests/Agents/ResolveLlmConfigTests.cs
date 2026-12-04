using BotSharp.Abstraction.Agents.Models;
using BotSharp.Abstraction.Agents.Settings;
using BotSharp.Abstraction.Coding.Settings;
using BotSharp.Abstraction.Options;
using BotSharp.Abstraction.Repositories;
using BotSharp.Core.Agents.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace BotSharp.Core.UnitTests.Agents;

/// <summary>
/// The provider, model and model-specific settings an inner completion runs with.
/// </summary>
public class ResolveLlmConfigTests
{
    private const string TemplateName = "my-template";

    private static AgentService CreateService()
    {
        var agentSettings = new AgentSettings
        {
            LlmConfig = new AgentLlmConfig { Provider = "openai", Model = "global-model" }
        };
        var services = new ServiceCollection()
            .AddSingleton(agentSettings)
            .BuildServiceProvider();
        return new AgentService(services, new Mock<IBotSharpRepository>().Object,
            NullLogger<AgentService>.Instance, agentSettings, new BotSharpOptions());
    }

    private static Agent CreateAgent(AgentTemplateLlmConfig? templateLlmConfig = null, bool inherit = false) => new()
    {
        Id = "agent-id",
        LlmConfig = new AgentLlmConfig
        {
            Provider = "openai",
            Model = "agent-model",
            ReasoningEffortLevel = "agent-effort",
            MaxOutputTokens = 100,
            ResponseFormat = "json",
            IsInherit = inherit
        },
        Templates = [new AgentTemplate(TemplateName, "content") { LlmConfig = templateLlmConfig }]
    };

    [Fact]
    public void Uses_the_valid_template_config_over_the_agent_config()
    {
        var agent = CreateAgent(new AgentTemplateLlmConfig { Provider = "google-ai", Model = "gemini-model", ReasoningEffortLevel = "low", MaxOutputTokens = 50 });

        var config = CreateService().ResolveLlmConfigFromAgent(agent, TemplateName);

        Assert.Equal("google-ai", config.Provider);
        Assert.Equal("gemini-model", config.Model);
        Assert.Equal("low", config.ReasoningEffortLevel);
        Assert.Equal(50, config.MaxOutputTokens);
    }

    [Fact]
    public void Ignores_a_template_config_without_a_provider()
    {
        var agent = CreateAgent(new AgentTemplateLlmConfig { Model = "gemini-model", ReasoningEffortLevel = "low" });

        var config = CreateService().ResolveLlmConfigFromAgent(agent, TemplateName);

        Assert.Equal("agent-model", config.Model);
        Assert.Equal("agent-effort", config.ReasoningEffortLevel);
    }

    [Fact]
    public void Drops_the_model_specific_settings_when_the_caller_overrides_the_model()
    {
        var config = CreateService().ResolveLlmConfigFromAgent(CreateAgent(), provider: "openai", model: "global-model");

        Assert.Equal("global-model", config.Model);
        Assert.Null(config.ReasoningEffortLevel);
        Assert.Null(config.MaxOutputTokens);
        // The response format follows the prompt, not the model
        Assert.Equal("json", config.ResponseFormat);
    }

    [Fact]
    public void Drops_the_model_specific_settings_when_the_caller_overrides_only_the_provider()
    {
        var config = CreateService().ResolveLlmConfigFromAgent(CreateAgent(), provider: "azure-openai");

        Assert.Equal("azure-openai", config.Provider);
        Assert.Equal("agent-model", config.Model);
        Assert.Null(config.ReasoningEffortLevel);
    }

    [Fact]
    public void Uses_the_default_config_when_the_agent_config_is_inherited()
    {
        var defaultConfig = new CodeScriptGenerationSettings { Provider = "google-ai", Model = "gemini-model", ReasoningEffortLevel = "high", MaxOutputTokens = 8192 };

        var config = CreateService().ResolveLlmConfigFromAgent(CreateAgent(inherit: true), defaultConfig: defaultConfig);

        Assert.Equal("google-ai", config.Provider);
        Assert.Equal("gemini-model", config.Model);
        Assert.Equal("high", config.ReasoningEffortLevel);
        Assert.Equal(8192, config.MaxOutputTokens);
    }

    [Fact]
    public void Falls_back_to_the_global_settings_without_an_agent_or_a_valid_default_config()
    {
        var config = CreateService().ResolveLlmConfigFromAgent(null, defaultConfig: new CodeScriptGenerationSettings { Model = "gemini-model" });

        Assert.Equal("openai", config.Provider);
        Assert.Equal("global-model", config.Model);
    }
}
