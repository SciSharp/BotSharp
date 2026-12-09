using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Anthropic.SDK.Messaging;
using BotSharp.Abstraction.Agents.Models;
using BotSharp.Abstraction.MLTasks;
using BotSharp.Abstraction.MLTasks.Settings;
using BotSharp.Core.Infrastructures;
using BotSharp.Core.Infrastructures.Credentials;
using BotSharp.Plugin.Google.Core;
using BotSharp.Plugin.MiniMaxAI;
using BotSharp.Plugin.MiniMaxAI.Providers.Chat;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using AnthropicProviderHelper = BotSharp.Plugin.AnthropicAI.Providers.ProviderHelper;

namespace BotSharp.LLM.Tests;

public class MiniMaxProviderTests
{
    private static readonly Dictionary<string, string> ExpectedEndpoints = new()
    {
        ["minimax"] = "https://api.minimax.io/v1",
        ["minimax-cn"] = "https://api.minimaxi.com/v1",
        ["minimax-anthropic"] = "https://api.minimax.io/anthropic",
        ["minimax-anthropic-cn"] = "https://api.minimaxi.com/anthropic"
    };

    [Fact]
    public void RegistersEveryProtocolAndRegionAlias()
    {
        var services = new ServiceCollection();
        new MiniMaxAiPlugin().RegisterDI(services, new ConfigurationBuilder().Build());

        var providerTypes = services
            .Where(x => x.ServiceType == typeof(IChatCompletion))
            .Select(x => x.ImplementationType)
            .ToArray();

        providerTypes.ShouldBe([
            typeof(ChatCompletionProvider),
            typeof(OpenAiCnChatCompletionProvider),
            typeof(AnthropicChatCompletionProvider),
            typeof(AnthropicCnChatCompletionProvider)
        ]);
    }

    [Fact]
    public void WebStarterSettingsCoverModelsEndpointsAndCapabilities()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("WebStarter.appsettings.json")
            .AddLlmCredentials()
            .Build();
        var providers = configuration.GetSection("LlmProviders").Get<List<LlmProviderSetting>>();

        providers.ShouldNotBeNull();
        foreach (var expected in ExpectedEndpoints)
        {
            var provider = providers.Single(x => x.Provider == expected.Key);
            provider.Models.Select(x => x.Id).ShouldBe(["MiniMax-M3.1-Flash", "MiniMax-M4", "MiniMax-M3", "MiniMax-M2.7"]);
            provider.Models.ShouldAllBe(x => x.Endpoint == expected.Value);

            var flash = provider.Models.Single(x => x.Id == "MiniMax-M3.1-Flash");
            flash.ContextWindow.ShouldBe(1_000_000);
            flash.MultiModal.ShouldBeTrue();
            flash.InputModalities.ShouldBe(["text", "image", "video"]);
            flash.Reasoning!.Parameters!["ThinkingType"].Default.ShouldBe("adaptive");
            flash.Reasoning.Parameters["EffortLevel"].Default.ShouldBe("max");
            flash.Reasoning.Parameters["EffortLevel"].Options.ShouldBe(["low", "medium", "high", "xhigh", "max"]);
            flash.Cost.TextInputCost.ShouldBe(0.00015f);
            flash.Cost.CachedTextInputCost.ShouldBe(0.000015f);
            flash.Cost.TextOutputCost.ShouldBe(0.0006f);
            flash.Cost.TextTokenCostTiers.ShouldBeNull();

            var m4 = provider.Models.Single(x => x.Id == "MiniMax-M4");
            m4.ContextWindow.ShouldBe(1_000_000);
            m4.MultiModal.ShouldBeTrue();
            m4.InputModalities.ShouldBe(["text", "image"]);
            m4.Reasoning!.Parameters!["ThinkingType"].Options.ShouldBe(["adaptive"]);
            m4.Reasoning.Parameters["EffortLevel"].Default.ShouldBe("max");
            m4.Reasoning.Parameters["EffortLevel"].Options.ShouldBe(["low", "medium", "high", "xhigh", "max"]);
            m4.Cost.TextInputCost.ShouldBe(0.0008f);
            m4.Cost.CachedTextInputCost.ShouldBe(0.00005f);
            m4.Cost.TextOutputCost.ShouldBe(0.0031f);

            var m3 = provider.Models.Single(x => x.Id == "MiniMax-M3");
            m3.ContextWindow.ShouldBe(1_000_000);
            m3.MultiModal.ShouldBeTrue();
            m3.InputModalities.ShouldBe(["text", "image", "video"]);
            m3.Reasoning!.Parameters!["ThinkingType"].Default.ShouldBe(
                expected.Key.Contains("anthropic", StringComparison.Ordinal)
                    ? "disabled"
                    : "adaptive");
            m3.Cost.TextTokenCostTiers!.Count.ShouldBe(4);

            var m27 = provider.Models.Single(x => x.Id == "MiniMax-M2.7");
            m27.ContextWindow.ShouldBe(204_800);
            m27.MultiModal.ShouldBeFalse();
            m27.InputModalities.ShouldBe(["text"]);
            m27.Reasoning!.Parameters!["ThinkingType"].Default.ShouldBe("always_on");
            m27.Cost.CachedTextInputWriteCost.ShouldBe(0.000375f);
        }
    }

    [Theory]
    [InlineData(null, "max")]
    [InlineData("low", "low")]
    [InlineData("medium", "medium")]
    [InlineData("high", "high")]
    [InlineData("xhigh", "xhigh")]
    [InlineData("max", "max")]
    [InlineData("none", "max")]
    [InlineData("disable", null)]
    public void AnthropicMessagesCarryConfiguredEffortAlongsideTools(string? requested, string? expected)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("WebStarter.appsettings.json")
            .Build();
        var providers = configuration.GetSection("LlmProviders").Get<List<LlmProviderSetting>>()!;
        var provider = providers.Single(x => x.Provider == "minimax-anthropic-cn");
        using var services = new ServiceCollection().BuildServiceProvider();
        var adapter = new TestAnthropicProvider(services);
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        foreach (var model in provider.Models)
        {
            adapter.SetModelName(model.Name);
            var agent = new Agent { LlmConfig = new() { Model = model.Name, ReasoningEffortLevel = requested } };
            var parameters = adapter.Parameters(agent, model);
            parameters.Tools = [new Anthropic.SDK.Common.Function("lookup_color", "Read a color.", new JsonObject())];
            var body = JsonSerializer.SerializeToElement((object)parameters, options);
            body.GetProperty("tools")[0].GetProperty("name").GetString().ShouldBe("lookup_color");
            if (expected != null && model.Id is ("MiniMax-M4" or "MiniMax-M3.1-Flash"))
            {
                body.EnumerateObject().Count(p => p.Name == "output_config").ShouldBe(1);
                body.GetProperty("output_config").GetProperty("effort").GetString().ShouldBe(expected);
            }
            else
            {
                body.TryGetProperty("output_config", out _).ShouldBeFalse();
            }
        }
    }

    [Fact]
    public void ChatKeepsEffortOmittedWhenTheBaseProviderClearsIt()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("WebStarter.appsettings.json")
            .Build();
        var models = configuration.GetSection("LlmProviders").Get<List<LlmProviderSetting>>()!;
        var model = models.Single(p => p.Provider == "minimax").Models.Single(m => m.Id == "MiniMax-M4");
        using var services = new ServiceCollection().BuildServiceProvider();
        var adapter = new TestChatProvider(services);
        var options = new global::OpenAI.Chat.ChatCompletionOptions();
        adapter.Configure(options, model);
#pragma warning disable OPENAI001
        options.ReasoningEffortLevel.ShouldBeNull();
#pragma warning restore OPENAI001
    }

    private sealed class TestChatProvider(IServiceProvider services) : ChatCompletionProvider(
        NullLogger<BotSharp.Plugin.OpenAI.Providers.Chat.ChatCompletionProvider>.Instance,
        services, new NullConversationStateService(), null!)
    {
        public void Configure(global::OpenAI.Chat.ChatCompletionOptions options, LlmModelSetting model) =>
            ConfigureChatCompletionOptions(options, model);
    }

    private sealed class TestAnthropicProvider(IServiceProvider services) : AnthropicChatCompletionProvider(
        services, NullLogger<BotSharp.Plugin.AnthropicAI.Providers.ChatCompletionProvider>.Instance, new NullConversationStateService())
    {
        public MessageParameters Parameters(Agent agent, LlmModelSetting model) => CreateMessageParameters(agent, model);
    }

    [Fact]
    public void ReadsVisibleTextAfterAnAdaptiveThinkingBlock()
    {
        var response = new MessageResponse
        {
            Content = [
                new ThinkingContent { Thinking = "private reasoning" },
                new TextContent { Text = "4" },
                new TextContent { Text = "3" }
            ]
        };
        AnthropicProviderHelper.GetResponseText(response).ShouldBe("43");
    }

    [Fact]
    public void AnthropicClientUsesConfiguredBaseUrl()
    {
        const string providerName = "minimax-anthropic";
        const string modelName = "MiniMax-M3";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new List<LlmProviderSetting>
        {
            new()
            {
                Provider = providerName,
                Models =
                [
                    new()
                    {
                        Id = modelName,
                        Name = modelName,
                        ApiKey = "test-key",
                        Endpoint = "https://api.minimax.io/anthropic"
                    }
                ]
            }
        });
        services.AddSingleton<ILlmProviderService, LlmProviderService>();

        using var serviceProvider = services.BuildServiceProvider();
        using var client = AnthropicProviderHelper.GetAnthropicClient(providerName, modelName, serviceProvider);

        client.ApiUrlFormat.ShouldBe("https://api.minimax.io/anthropic/{0}/{1}");
    }

    [Fact]
    public void SelectsTextCostTierByServiceTierAndInputLength()
    {
        var cost = new LlmCostSetting
        {
            DefaultServiceTier = "standard",
            TextTokenCostTiers =
            [
                new() { ServiceTier = "standard", InputTokensLessThanOrEqual = 512_000, TextInputCost = 0.0003f },
                new() { ServiceTier = "standard", InputTokensGreaterThan = 512_000, TextInputCost = 0.0006f },
                new() { ServiceTier = "priority", InputTokensLessThanOrEqual = 512_000, TextInputCost = 0.00045f },
                new() { ServiceTier = "priority", InputTokensGreaterThan = 512_000, TextInputCost = 0.0009f }
            ]
        };

        cost.GetTextTokenCostTier(512_000)!.TextInputCost.ShouldBe(0.0003f);
        cost.GetTextTokenCostTier(512_001)!.TextInputCost.ShouldBe(0.0006f);
        cost.GetTextTokenCostTier(512_000, "priority")!.TextInputCost.ShouldBe(0.00045f);
        cost.GetTextTokenCostTier(512_001, "priority")!.TextInputCost.ShouldBe(0.0009f);
    }
}
