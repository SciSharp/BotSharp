using System.Text.Json;
using BotSharp.Abstraction.Agents.Models;
using BotSharp.Abstraction.Agents.Settings;
using BotSharp.Abstraction.Conversations.Settings;
using BotSharp.Abstraction.Repositories.Settings;
using BotSharp.Core.Repository;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BotSharp.Core.UnitTests.Agents;

/// <summary>
/// PATCH /agent/{agentId}/templates on the file repository: the template text is always rewritten,
/// and the template's llm config in template-configs.json changes only when the patch sends one.
/// </summary>
public sealed class FileRepositoryPatchTemplateTests : IDisposable
{
    private const string AgentId = "agent-1";
    private readonly string _repository = $"file-patch-template-{Guid.NewGuid():N}";
    private readonly string _agentDir;

    public FileRepositoryPatchTemplateTests()
    {
        _agentDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, _repository, "agents", AgentId);
        Directory.CreateDirectory(Path.Combine(_agentDir, "templates"));
        File.WriteAllText(Path.Combine(_agentDir, "templates", "t1.liquid"), "old content");
    }

    public void Dispose() => Directory.Delete(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, _repository), recursive: true);

    private string ConfigFile => Path.Combine(_agentDir, "template-configs.json");

    private void WriteConfig(string reasoningEffort)
    {
        File.WriteAllText(ConfigFile, $$"""
            [{ "name": "t1", "llm_config": { "provider": "openai", "model": "m1", "reasoning_effort_level": "{{reasoningEffort}}" } }]
            """);
    }

    private List<AgentTemplateConfig> ReadConfig()
        => JsonSerializer.Deserialize<List<AgentTemplateConfig>>(File.ReadAllText(ConfigFile),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private FileRepository CreateRepository()
    {
        var settings = new BotSharpDatabaseSettings { FileRepository = _repository };
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        return new FileRepository(services, settings, new AgentSettings(), new ConversationSetting(),
            NullLogger<FileRepository>.Instance);
    }

    [Fact]
    public async Task ContentOnlyPatchKeepsTheStoredLlmConfig()
    {
        WriteConfig("none");

        var patched = await CreateRepository().PatchAgentTemplate(AgentId, new AgentTemplate("t1", "new content"));

        Assert.True(patched);
        Assert.Equal("new content", File.ReadAllText(Path.Combine(_agentDir, "templates", "t1.liquid")));
        var config = Assert.Single(ReadConfig());
        Assert.Equal(("openai", "m1", "none"), (config.LlmConfig!.Provider, config.LlmConfig.Model, config.LlmConfig.ReasoningEffortLevel));
    }

    [Fact]
    public async Task PatchWithLlmConfigReplacesIt()
    {
        WriteConfig("none");
        var template = new AgentTemplate("t1", "new content")
        {
            LlmConfig = new AgentTemplateLlmConfig { Provider = "openai", Model = "m2", ReasoningEffortLevel = "low" }
        };

        await CreateRepository().PatchAgentTemplate(AgentId, template);

        var config = Assert.Single(ReadConfig());
        Assert.Equal(("openai", "m2", "low"), (config.LlmConfig!.Provider, config.LlmConfig.Model, config.LlmConfig.ReasoningEffortLevel));
    }

    [Fact]
    public async Task ContentOnlyPatchDoesNotAddAnEmptyConfig()
    {
        await CreateRepository().PatchAgentTemplate(AgentId, new AgentTemplate("t1", "new content"));

        Assert.False(File.Exists(ConfigFile));
    }
}
