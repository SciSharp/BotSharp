using BotSharp.Abstraction.MLTasks.Settings;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BotSharp.Core.UnitTests.Plugins;

/// <summary>
/// OpenAI shut down gpt-image-1 on 2026-10-23 and gpt-image-1-mini on 2026-12-01, so the
/// WebStarter sample must not point ImageHandler at either of them (or at other retired
/// image models) and must resolve the configured model from its openai model list.
/// </summary>
public class WebStarterImageDefaultsTests
{
    private static readonly string[] RetiredImageModels =
    [
        "gpt-image-1",
        "gpt-image-1.5",
        "gpt-image-1-mini"
    ];

    private static IConfigurationRoot LoadSample()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "WebStarter", "appsettings.json")))
        {
            dir = dir.Parent;
        }

        var path = Path.Combine(dir!.FullName, "src", "WebStarter", "appsettings.json");
        return new ConfigurationBuilder().AddJsonFile(path).Build();
    }

    private static List<LlmProviderSetting> LoadProviders(IConfiguration config)
    {
        var providers = new List<LlmProviderSetting>();
        config.Bind("LlmProviders", providers);
        return providers;
    }

    [Fact]
    public void Image_handler_defaults_to_an_image_model_declared_by_the_sample()
    {
        var sample = LoadSample();
        var providerName = sample["ImageHandler:Composition:Provider"];
        var modelName = sample["ImageHandler:Composition:Model"];

        Assert.Equal("openai", providerName);
        Assert.False(string.IsNullOrWhiteSpace(modelName));
        Assert.DoesNotContain(RetiredImageModels, x => string.Equals(x, modelName, StringComparison.OrdinalIgnoreCase));

        var provider = LoadProviders(sample).Single(x => x.Provider == providerName);
        var model = provider.Models.Single(x =>
            string.Equals(x.Name, modelName, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(LlmModelType.Image, model.Type);
        Assert.Contains(LlmModelCapability.ImageComposition, model.Capabilities);
    }

    [Fact]
    public void Sample_image_models_do_not_offer_retired_models()
    {
        var sample = LoadSample();
        var openAi = LoadProviders(sample).Single(x => x.Provider == "openai");
        var imageModels = openAi.Models.Where(x => x.Type == LlmModelType.Image).ToList();

        Assert.NotEmpty(imageModels);
        Assert.DoesNotContain(imageModels, x => RetiredImageModels.Contains(x.Name, StringComparer.OrdinalIgnoreCase));
        Assert.DoesNotContain(imageModels, x => RetiredImageModels.Contains(x.Version, StringComparer.OrdinalIgnoreCase));
    }
}
