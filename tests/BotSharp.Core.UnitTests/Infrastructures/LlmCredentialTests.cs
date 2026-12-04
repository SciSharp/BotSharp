using System.Text.Json;
using BotSharp.Abstraction.MLTasks;
using BotSharp.Abstraction.MLTasks.Settings;
using BotSharp.Abstraction.Settings;
using BotSharp.Core.Infrastructures;
using BotSharp.Core.Infrastructures.Credentials;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BotSharp.Core.UnitTests.Infrastructures;

/// <summary>
/// LlmProviders models take ApiKey/Endpoint/ApiVersion from a named LlmCredentials entry: the model's own value, then
/// the model's Credential, then its provider's Credential. The original layout (every model carries its own key) must
/// come out exactly as before.
/// </summary>
public class LlmCredentialTests
{
    private static IConfigurationRoot Build(Dictionary<string, string?> values)
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(values);
        config.AddLlmCredentials();
        return config;
    }

    private static List<LlmProviderSetting> Bind(IConfiguration config)
    {
        var settings = new List<LlmProviderSetting>();
        config.Bind(LlmCredentialResolver.ProvidersSection, settings);
        return settings;
    }

    [Fact]
    public void The_original_layout_binds_exactly_as_before()
    {
        var values = new Dictionary<string, string?>
        {
            ["LlmProviders:0:Provider"] = "azure-openai",
            ["LlmProviders:0:Models:0:Name"] = "deploy-a",
            ["LlmProviders:0:Models:0:ApiKey"] = "azure-key-1",
            ["LlmProviders:0:Models:0:Endpoint"] = "https://resource-1.example.test/",
            ["LlmProviders:0:Models:1:Name"] = "deploy-b",
            ["LlmProviders:0:Models:1:apiKey"] = "azure-key-2",
            ["LlmProviders:0:Models:1:Endpoint"] = "https://resource-2.example.test/",
            ["LlmProviders:0:Models:1:ApiVersion"] = "2024-10-21",
            ["LlmProviders:1:Provider"] = "openai",
            ["LlmProviders:1:Models:0:Name"] = "model-a",
            ["LlmProviders:1:Models:0:ApiKey"] = "openai-key",
            ["LlmProviders:1:Models:1:Name"] = "model-b",
            ["LlmProviders:1:Models:1:ApiKey"] = "",
        };
        var before = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var after = Build(values);

        Assert.Empty(LlmCredentialResolver.Resolve(before).Values);
        Assert.Equal(JsonSerializer.Serialize(Bind(before)), JsonSerializer.Serialize(Bind(after)));
    }

    [Fact]
    public void A_provider_credential_fills_every_model_that_sets_no_key()
    {
        var config = Build(new()
        {
            ["LlmCredentials:openai-main:ApiKey"] = "shared-key",
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:Credential"] = "openai-main",
            ["LlmProviders:0:Models:0:Name"] = "model-a",
            ["LlmProviders:0:Models:1:Name"] = "model-b",
            ["LlmProviders:0:Models:2:Name"] = "model-c",
            ["LlmProviders:0:Models:2:ApiKey"] = "",
        });

        Assert.All(Bind(config).Single().Models, model => Assert.Equal("shared-key", model.ApiKey));
    }

    [Fact]
    public void Each_field_takes_the_model_value_then_the_model_credential_then_the_provider_credential()
    {
        var config = Build(new()
        {
            ["LlmCredentials:region-east:ApiKey"] = "east-key",
            ["LlmCredentials:region-east:Endpoint"] = "https://east.example.test/",
            ["LlmCredentials:region-west:ApiKey"] = "west-key",
            ["LlmCredentials:defaults:ApiKey"] = "default-key",
            ["LlmCredentials:defaults:Endpoint"] = "https://default.example.test/",
            ["LlmCredentials:defaults:ApiVersion"] = "2024-10-21",
            ["LlmProviders:0:Provider"] = "azure-openai",
            ["LlmProviders:0:Credential"] = "defaults",
            ["LlmProviders:0:Models:0:Name"] = "own-key",
            ["LlmProviders:0:Models:0:ApiKey"] = "own-key-value",
            ["LlmProviders:0:Models:0:Credential"] = "region-east",
            ["LlmProviders:0:Models:1:Name"] = "east",
            ["LlmProviders:0:Models:1:Credential"] = "region-east",
            ["LlmProviders:0:Models:2:Name"] = "west",
            ["LlmProviders:0:Models:2:Credential"] = "Region-West",
            ["LlmProviders:0:Models:3:Name"] = "provider-only",
        });

        var models = Bind(config).Single().Models.ToDictionary(x => x.Name);

        Assert.Equal(("own-key-value", "https://east.example.test/", "2024-10-21"), Fields(models["own-key"]));
        Assert.Equal(("east-key", "https://east.example.test/", "2024-10-21"), Fields(models["east"]));
        // region-west has no endpoint, so that one field comes from the provider's credential
        Assert.Equal(("west-key", "https://default.example.test/", "2024-10-21"), Fields(models["west"]));
        Assert.Equal(("default-key", "https://default.example.test/", "2024-10-21"), Fields(models["provider-only"]));
    }

    private static (string, string?, string?) Fields(LlmModelSetting model) => (model.ApiKey, model.Endpoint, model.ApiVersion);

    [Fact]
    public void One_credential_serves_several_providers()
    {
        var config = Build(new()
        {
            ["LlmCredentials:gateway:ApiKey"] = "gateway-key",
            ["LlmCredentials:gateway:Endpoint"] = "https://gateway.example.test/",
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:Credential"] = "gateway",
            ["LlmProviders:0:Models:0:Name"] = "model-a",
            ["LlmProviders:1:Provider"] = "anthropic",
            ["LlmProviders:1:Credential"] = "gateway",
            ["LlmProviders:1:Models:0:Name"] = "model-b",
        });

        Assert.All(Bind(config).SelectMany(x => x.Models), model =>
            Assert.Equal(("gateway-key", "https://gateway.example.test/", (string?)null), Fields(model)));
    }

    [Fact]
    public void An_unknown_model_credential_fills_nothing_in_and_is_reported()
    {
        var config = Build(new()
        {
            ["LlmCredentials:main:ApiKey"] = "main-key",
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:Credential"] = "main",
            ["LlmProviders:0:Models:0:Name"] = "typo",
            ["LlmProviders:0:Models:0:Credential"] = "mian",
            ["LlmProviders:0:Models:1:Name"] = "fine",
        });

        var models = Bind(config).Single().Models.ToDictionary(x => x.Name);
        var errors = LlmCredentialResolver.Resolve(config).Errors;

        // Not the provider's key either: a typo must not quietly call with a different key or endpoint
        Assert.Null(models["typo"].ApiKey);
        Assert.Equal("main-key", models["fine"].ApiKey);
        Assert.Contains(errors, error => error.Contains("LlmProviders:0:Models:0") && error.Contains("'mian'"));
    }

    [Fact]
    public void An_unknown_provider_credential_fills_nothing_in_and_is_reported()
    {
        var config = Build(new()
        {
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:Credential"] = "missing",
            ["LlmProviders:0:Models:0:Name"] = "model-a",
        });

        Assert.Null(Bind(config).Single().Models.Single().ApiKey);
        Assert.Single(LlmCredentialResolver.Resolve(config).Errors, error => error.Contains("LlmProviders:0 (openai)"));
    }

    [Fact]
    public void A_credential_left_with_its_empty_placeholder_key_is_reported()
    {
        // The settings file lists the credential with an empty ApiKey; this environment never set it
        var config = Build(new()
        {
            ["LlmCredentials:openai:ApiKey"] = "",
            ["LlmCredentials:floxi:ApiKey"] = "",
            ["LlmCredentials:floxi:Endpoint"] = "https://floxi.example.test/v1",
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:Credential"] = "openai",
            ["LlmProviders:0:Models:0:Name"] = "model-a",
            ["LlmProviders:0:Models:1:Name"] = "own-key",
            ["LlmProviders:0:Models:1:ApiKey"] = "own-key-value",
            ["LlmProviders:1:Provider"] = "floxi-ai",
            ["LlmProviders:1:Models:0:Name"] = "model-b",
            ["LlmProviders:1:Models:0:Credential"] = "floxi",
        });

        var resolution = LlmCredentialResolver.Resolve(config);

        Assert.Single(resolution.Warnings, warning => warning.StartsWith("LlmProviders:0 (openai): 1 of 2 models get no ApiKey from credential 'openai'"));
        Assert.Single(resolution.Warnings, warning => warning.StartsWith("LlmProviders:1 (floxi-ai): 1 of 1 models get no ApiKey from credential 'floxi'"));
        // The endpoint still comes from the credential
        Assert.Equal("https://floxi.example.test/v1", Bind(config)[1].Models.Single().Endpoint);
    }

    [Fact]
    public void Credentials_that_supply_the_key_raise_no_warning()
    {
        var config = Build(new()
        {
            ["LlmCredentials:openai:ApiKey"] = "shared-key",
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:Credential"] = "openai",
            ["LlmProviders:0:Models:0:Name"] = "model-a",
            ["LlmProviders:1:Provider"] = "local-llm",
            ["LlmProviders:1:Models:0:Name"] = "no-auth",
            ["LlmProviders:1:Models:0:Endpoint"] = "https://local-llm.example.test/v1",
        });

        Assert.Empty(LlmCredentialResolver.Resolve(config).Warnings);
    }

    [Fact]
    public void A_key_written_on_the_provider_itself_is_reported_as_unused()
    {
        var config = Build(new()
        {
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:ApiKey"] = "provider-key",
            ["LlmProviders:0:Models:0:Name"] = "model-a",
        });

        var resolution = LlmCredentialResolver.Resolve(config);

        Assert.Null(Bind(config).Single().Models.Single().ApiKey);
        Assert.Single(resolution.Warnings, warning => warning.Contains("sets ApiKey on the provider"));
    }

    [Fact]
    public void A_reload_refills_and_a_removed_own_key_falls_back_to_the_credential()
    {
        var source = new MutableSource(new()
        {
            ["LlmCredentials:main:ApiKey"] = "key-1",
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:Credential"] = "main",
            ["LlmProviders:0:Models:0:Name"] = "model-a",
            ["LlmProviders:0:Models:0:ApiKey"] = "own-key",
        });
        var config = new ConfigurationManager();
        ((IConfigurationBuilder)config).Add(source);
        config.AddLlmCredentials();
        const string key = "LlmProviders:0:Models:0:ApiKey";
        Assert.Equal("own-key", config[key]);

        source.Set(key, null);
        Assert.Equal("key-1", config[key]);

        source.Set("LlmCredentials:main:ApiKey", "key-2");
        Assert.Equal("key-2", config[key]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Each_reload_notifies_once_and_the_notification_already_sees_the_refilled_key(bool configurationManager)
    {
        var source = new MutableSource(new()
        {
            ["LlmCredentials:main:ApiKey"] = "key-1",
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:Credential"] = "main",
            ["LlmProviders:0:Models:0:Name"] = "model-a",
            ["LlmProviders:0:Models:0:ApiKey"] = "own-key",
        });
        IConfigurationRoot config;
        if (configurationManager)
        {
            var manager = new ConfigurationManager();
            ((IConfigurationBuilder)manager).Add(source);
            manager.AddLlmCredentials();
            config = manager;
        }
        else
        {
            config = new ConfigurationBuilder().Add(source).AddLlmCredentials().Build();
        }
        const string key = "LlmProviders:0:Models:0:ApiKey";
        var seen = new List<string?>();
        using var subscription = Microsoft.Extensions.Primitives.ChangeToken.OnChange(config.GetReloadToken, () => seen.Add(config[key]));

        source.Set(key, null);
        source.Set("LlmCredentials:main:ApiKey", "key-2");

        // One notification per reload, each already with the new value: never the removed key or the old credential
        Assert.Equal(["key-1", "key-2"], seen);
        // The earlier source was built once, for the configuration itself, not again for the fill-in
        Assert.Equal(1, source.Builds);
    }

    [Fact]
    public void A_source_inserted_ahead_of_it_later_is_read_too()
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:Credential"] = "main",
            ["LlmProviders:0:Models:0:Name"] = "model-a",
        });
        config.AddLlmCredentials();
        Assert.Null(config["LlmProviders:0:Models:0:ApiKey"]);

        // Changing the sources makes the ConfigurationManager build every provider again
        config.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?> { ["LlmCredentials:main:ApiKey"] = "main-key" }
        });

        Assert.Equal("main-key", config["LlmProviders:0:Models:0:ApiKey"]);
        Assert.Equal("main-key", Bind(config).Single().Models.Single().ApiKey);
    }

    [Fact]
    public void The_webstarter_sample_names_only_defined_credentials_and_each_key_reaches_its_models()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "WebStarter", "appsettings.json")))
        {
            dir = dir.Parent;
        }
        var path = Path.Combine(dir!.FullName, "src", "WebStarter", "appsettings.json");
        var sample = new ConfigurationBuilder().AddJsonFile(path).Build();

        var listed = LlmCredentialResolver.Resolve(sample);
        Assert.Empty(listed.Errors);
        Assert.DoesNotContain(listed.Warnings, warning => warning.Contains("on the provider"));

        // What a deployment adds to the sample: only the keys
        var keys = sample.GetSection(LlmCredentialResolver.CredentialsSection).GetChildren()
            .ToDictionary(credential => $"{LlmCredentialResolver.CredentialsSection}:{credential.Key}:ApiKey",
                credential => (string?)$"key-for-{credential.Key}");
        Assert.NotEmpty(keys);
        var withKeys = new ConfigurationBuilder().AddJsonFile(path).AddInMemoryCollection(keys).Build();
        Assert.DoesNotContain(LlmCredentialResolver.Resolve(withKeys).Warnings, warning => warning.Contains("get no ApiKey"));
    }

    [Fact]
    public void Works_on_a_plain_configuration_builder_too()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LlmCredentials:main:ApiKey"] = "main-key",
                ["LlmProviders:0:Provider"] = "openai",
                ["LlmProviders:0:Credential"] = "main",
                ["LlmProviders:0:Models:0:Name"] = "model-a",
            })
            .AddLlmCredentials()
            .Build();

        Assert.Equal("main-key", config["LlmProviders:0:Models:0:ApiKey"]);
    }

    [Fact]
    public void Every_lookup_of_the_llm_provider_service_gets_the_filled_in_key()
    {
        var config = Build(new()
        {
            ["LlmCredentials:openai-main:ApiKey"] = "shared-key",
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:Credential"] = "openai-main",
            ["LlmProviders:0:Models:0:Id"] = "model-a",
            ["LlmProviders:0:Models:0:Name"] = "model-a",
        });
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .AddScoped<ISettingService, SettingService>()
            .AddScoped<ILlmProviderService, LlmProviderService>();
        new LlmProviderPlugin().RegisterDI(services, config);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var llm = scope.ServiceProvider.GetRequiredService<ILlmProviderService>();

        Assert.Equal("shared-key", llm.GetSetting("openai", "model-a")?.ApiKey);
        Assert.Equal("shared-key", llm.GetProviderModel("openai", "model-a")?.ApiKey);
        Assert.Equal("shared-key", llm.GetLlmConfigs().Single().Models.Single().ApiKey);
    }

    [Fact]
    public void The_log_reports_counts_and_problems_but_no_values()
    {
        var config = Build(new()
        {
            ["LlmCredentials:main:ApiKey"] = "secret-value-1",
            ["LlmCredentials:main:Endpoint"] = "https://secret-host.example.test/",
            ["LlmProviders:0:Provider"] = "openai",
            ["LlmProviders:0:Credential"] = "main",
            ["LlmProviders:0:Models:0:Name"] = "model-a",
            ["LlmProviders:0:Models:1:Name"] = "model-b",
            ["LlmProviders:0:Models:1:Credential"] = "nope",
        });
        var logger = new ListLogger();

        Assert.True(config.LogLlmCredentials(logger));

        Assert.Contains(logger.Lines, line => line == "Information: LLM provider openai: 2 models, filled in from credentials: ApiKey 1, Endpoint 1, ApiVersion 0");
        Assert.Contains(logger.Lines, line => line.StartsWith("Error: ") && line.Contains("'nope'"));
        Assert.DoesNotContain(logger.Lines, line => line.Contains("secret-value-1") || line.Contains("secret-host"));
    }

    [Fact]
    public void A_host_without_the_source_logs_nothing()
    {
        var logger = new ListLogger();

        Assert.False(new ConfigurationBuilder().Build().LogLlmCredentials(logger));
        Assert.Empty(logger.Lines);
    }

    /// <summary>An in-memory source whose values change at run time, reloading every provider built from it.</summary>
    private sealed class MutableSource(Dictionary<string, string?> values) : IConfigurationSource
    {
        private readonly Dictionary<string, string?> _values = new(values, StringComparer.OrdinalIgnoreCase);
        private readonly List<MutableProvider> _built = [];

        /// <summary>How many providers were built from this source.</summary>
        public int Builds => _built.Count;

        public IConfigurationProvider Build(IConfigurationBuilder builder)
        {
            var provider = new MutableProvider(this);
            _built.Add(provider);
            return provider;
        }

        public void Set(string key, string? value)
        {
            if (value == null)
            {
                _values.Remove(key);
            }
            else
            {
                _values[key] = value;
            }

            foreach (var provider in _built)
            {
                provider.Reload();
            }
        }

        private sealed class MutableProvider(MutableSource source) : ConfigurationProvider
        {
            public override void Load() => Data = new Dictionary<string, string?>(source._values, StringComparer.OrdinalIgnoreCase);

            public void Reload()
            {
                Load();
                OnReload();
            }
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Lines.Add($"{logLevel}: {formatter(state, exception)}");
        }
    }
}
