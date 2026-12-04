using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace BotSharp.Core.Infrastructures.Credentials;

/// <summary>
/// Adds the model fields <see cref="LlmCredentialResolver"/> fills in. Everything that reads a model's key binds
/// <c>LlmProviders</c> from the configuration, so filling the values in here reaches every reader.
/// It has to be the last source: it decides from the sources added before it.
/// </summary>
public sealed class LlmCredentialConfigurationSource : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        // Private copies of the earlier sources. Reading through the shared configuration would also read this
        // provider's own output, so a value it filled in would look like the model's own and outlive its credential.
        var earlier = builder.Sources
            .TakeWhile(source => !ReferenceEquals(source, this))
            .Select(source => source.Build(builder))
            .ToList();
        return new LlmCredentialConfigurationProvider(earlier);
    }
}

public sealed class LlmCredentialConfigurationProvider : ConfigurationProvider, IDisposable
{
    private readonly ConfigurationRoot _earlier;
    private readonly IDisposable _reloadSubscription;

    public LlmCredentialConfigurationProvider(IList<IConfigurationProvider> earlier)
    {
        _earlier = new ConfigurationRoot(earlier);
        // A reloaded source (a settings file rewritten at run time) changes what is filled in
        _reloadSubscription = ChangeToken.OnChange(_earlier.GetReloadToken, () =>
        {
            Load();
            OnReload();
        });
    }

    /// <summary>The latest fill-in.</summary>
    public LlmCredentialResolution Resolution { get; private set; } = LlmCredentialResolution.Empty;

    /// <summary>Raised after every fill-in; one subscribed after startup sees those that follow a reload.</summary>
    public event Action<LlmCredentialResolution>? Resolved;

    public override void Load()
    {
        var resolution = LlmCredentialResolver.Resolve(_earlier);
        Data = new Dictionary<string, string?>(resolution.Values, StringComparer.OrdinalIgnoreCase);
        Resolution = resolution;
        Resolved?.Invoke(resolution);
    }

    public void Dispose()
    {
        _reloadSubscription.Dispose();
        _earlier.Dispose();
    }
}

public static class LlmCredentialConfigurationExtensions
{
    /// <summary>
    /// Fills each <c>LlmProviders</c> model's ApiKey, Endpoint and ApiVersion from the <c>LlmCredentials</c> entry the
    /// model or its provider names in <c>Credential</c>. Call it after every other configuration source.
    /// </summary>
    public static IConfigurationBuilder AddLlmCredentials(this IConfigurationBuilder builder)
    {
        return builder.Add(new LlmCredentialConfigurationSource());
    }

    /// <summary>
    /// Logs what the fill-in did, now and after each reload: per provider how many models got each field, every
    /// credential name that does not resolve, and every credential that gives its models no key. Values are never
    /// logged. Returns false, logging nothing, when <see cref="AddLlmCredentials"/> was not called.
    /// </summary>
    public static bool LogLlmCredentials(this IConfiguration configuration, ILogger logger)
    {
        var provider = (configuration as IConfigurationRoot)?.Providers.OfType<LlmCredentialConfigurationProvider>().LastOrDefault();
        if (provider == null)
        {
            return false;
        }

        provider.Resolved += resolution => Write(logger, resolution);
        Write(logger, provider.Resolution);
        return true;
    }

    private static void Write(ILogger logger, LlmCredentialResolution resolution)
    {
        foreach (var summary in resolution.Providers)
        {
            logger.LogInformation("LLM provider {Provider}: {Models} models, filled in from credentials: {Filled}",
                summary.Provider, summary.Models, string.Join(", ", summary.Filled.Select(x => $"{x.Key} {x.Value}")));
        }

        foreach (var warning in resolution.Warnings)
        {
            logger.LogWarning("LLM credentials: {Problem}", warning);
        }

        foreach (var error in resolution.Errors)
        {
            logger.LogError("LLM credentials: {Problem}", error);
        }
    }
}
