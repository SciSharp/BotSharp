using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace BotSharp.Core.Infrastructures.Credentials;

/// <summary>
/// Adds the model fields <see cref="LlmCredentialResolver"/> fills in. Everything that reads a model's key binds
/// <c>LlmProviders</c> from the configuration, so filling the values in here reaches every reader.
/// It has to be the last source: it decides from the sources added before it. Created by
/// <see cref="LlmCredentialConfigurationExtensions.AddLlmCredentials"/>.
/// </summary>
public sealed class LlmCredentialConfigurationSource : IConfigurationSource
{
    // With a plain ConfigurationBuilder: the earlier sources, each noting the provider it builds
    private readonly IReadOnlyList<CapturingSource> _earlier;

    internal LlmCredentialConfigurationSource(IReadOnlyList<CapturingSource> earlier)
    {
        _earlier = earlier;
    }

    public IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        // A ConfigurationManager is the configuration too: read its providers as they are at each read. A plain builder
        // has just built the earlier providers for the configuration it is building, the same instances that
        // configuration reads. Either way nothing is built a second time.
        return builder is IConfigurationRoot root
            ? new LlmCredentialConfigurationProvider(root, null)
            : new LlmCredentialConfigurationProvider(null, _earlier.Select(x => x.Built).OfType<IConfigurationProvider>().ToList());
    }
}

/// <summary>
/// A source that notes the provider it last built, so the credential fill-in can read the same instance.
/// </summary>
internal sealed class CapturingSource(IConfigurationSource inner) : IConfigurationSource
{
    public IConfigurationProvider? Built { get; private set; }

    public IConfigurationProvider Build(IConfigurationBuilder builder) => Built = inner.Build(builder);
}

/// <summary>
/// Decides the fill-in from the configuration's own earlier providers when <c>LlmProviders</c> is read, and again on
/// the first such read after any of them reloads. A provider swaps its reload token before it tells anyone it
/// reloaded, so whoever reads the configuration because of that notification already gets the refilled values.
/// </summary>
public sealed class LlmCredentialConfigurationProvider : ConfigurationProvider
{
    private static readonly string ProvidersPrefix = LlmCredentialResolver.ProvidersSection + ConfigurationPath.KeyDelimiter;
    private static readonly IChangeToken NeverChanges = new CancellationChangeToken(CancellationToken.None);

    // Exactly one is set: the live configuration (ConfigurationManager), or the earlier providers of a built one
    private readonly IConfigurationRoot? _root;
    private readonly IReadOnlyList<IConfigurationProvider>? _fixed;

    private readonly object _gate = new();
    // What the current fill-in was decided from: the configuration's reload token and each earlier provider with its
    // reload token. Any token that has changed since means a reload or a different set of providers.
    private IChangeToken? _rootToken;
    private (IConfigurationProvider Provider, IChangeToken Token)[]? _basis;
    private LlmCredentialResolution _resolution = LlmCredentialResolution.Empty;

    internal LlmCredentialConfigurationProvider(IConfigurationRoot? root, IReadOnlyList<IConfigurationProvider>? earlier)
    {
        _root = root;
        _fixed = earlier;
    }

    /// <summary>The current fill-in, decided now if it is out of date.</summary>
    public LlmCredentialResolution Resolution => Current();

    /// <summary>Raised each time the fill-in is decided; one subscribed after startup sees those that follow a reload.</summary>
    public event Action<LlmCredentialResolution>? Resolved;

    /// <summary>The configuration (re)loads its providers: decide again on the next read.</summary>
    public override void Load()
    {
        lock (_gate)
        {
            _basis = null;
        }
    }

    public override bool TryGet(string key, out string? value)
    {
        if (key.StartsWith(ProvidersPrefix, StringComparison.OrdinalIgnoreCase))
        {
            Current();
        }
        return base.TryGet(key, out value);
    }

    public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath)
    {
        if (parentPath != null && (parentPath.Equals(LlmCredentialResolver.ProvidersSection, StringComparison.OrdinalIgnoreCase)
            || parentPath.StartsWith(ProvidersPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            Current();
        }
        return base.GetChildKeys(earlierKeys, parentPath);
    }

    private LlmCredentialResolution Current()
    {
        LlmCredentialResolution? decided = null;
        LlmCredentialResolution current;
        lock (_gate)
        {
            var rootToken = _root?.GetReloadToken();
            if (!IsUpToDate(rootToken))
            {
                var earlier = (_root?.Providers ?? _fixed!)
                    .TakeWhile(provider => provider is not LlmCredentialConfigurationProvider)
                    .ToList();
                // Tokens before values: a reload that lands while deciding swaps a token, so the next read decides again
                var basis = earlier.Select(provider => (provider, provider.GetReloadToken())).ToArray();
                _resolution = LlmCredentialResolver.Resolve(new ProvidersView(earlier));
                Data = new Dictionary<string, string?>(_resolution.Values, StringComparer.OrdinalIgnoreCase);
                _rootToken = rootToken;
                _basis = basis;
                decided = _resolution;
            }
            current = _resolution;
        }

        if (decided != null)
        {
            Resolved?.Invoke(decided);
        }
        return current;
    }

    private bool IsUpToDate(IChangeToken? rootToken)
    {
        if (_basis == null || !ReferenceEquals(rootToken, _rootToken))
        {
            return false;
        }

        foreach (var (provider, token) in _basis)
        {
            if (!ReferenceEquals(provider.GetReloadToken(), token))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The earlier providers read as one configuration, without loading them again or listening to them.
    /// </summary>
    private sealed class ProvidersView(List<IConfigurationProvider> providers) : IConfigurationRoot
    {
        public IEnumerable<IConfigurationProvider> Providers => providers;

        public string? this[string key]
        {
            get
            {
                for (var i = providers.Count - 1; i >= 0; i--)
                {
                    if (providers[i].TryGet(key, out var value))
                    {
                        return value;
                    }
                }
                return null;
            }
            set => throw new NotSupportedException("The credential fill-in only reads the earlier providers");
        }

        public IConfigurationSection GetSection(string key) => new ConfigurationSection(this, key);

        public IEnumerable<IConfigurationSection> GetChildren() => providers
            .Aggregate(Enumerable.Empty<string>(), (keys, provider) => provider.GetChildKeys(keys, null))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(GetSection);

        public IChangeToken GetReloadToken() => NeverChanges;

        public void Reload() => throw new NotSupportedException("The credential fill-in only reads the earlier providers");
    }
}

public static class LlmCredentialConfigurationExtensions
{
    /// <summary>
    /// Fills each <c>LlmProviders</c> model's ApiKey, Endpoint and ApiVersion from the <c>LlmCredentials</c> entry the
    /// model or its provider names in <c>Credential</c>. Call it after every other configuration source. On a plain
    /// <see cref="ConfigurationBuilder"/> it wraps the sources added before it, to read the providers they build.
    /// </summary>
    public static IConfigurationBuilder AddLlmCredentials(this IConfigurationBuilder builder)
    {
        var earlier = new List<CapturingSource>();
        if (builder is not IConfigurationRoot)
        {
            for (var i = 0; i < builder.Sources.Count && builder.Sources[i] is not LlmCredentialConfigurationSource; i++)
            {
                var capturing = new CapturingSource(builder.Sources[i]);
                builder.Sources[i] = capturing;
                earlier.Add(capturing);
            }
        }
        return builder.Add(new LlmCredentialConfigurationSource(earlier));
    }

    /// <summary>
    /// Logs what the fill-in did, now and each time it is decided again after a reload: per provider how many models
    /// got each field, every credential name that does not resolve, and every credential that gives its models no
    /// key. Values are never logged. Returns false, logging nothing, when <see cref="AddLlmCredentials"/> was not called.
    /// </summary>
    public static bool LogLlmCredentials(this IConfiguration configuration, ILogger logger)
    {
        var provider = (configuration as IConfigurationRoot)?.Providers.OfType<LlmCredentialConfigurationProvider>().LastOrDefault();
        if (provider == null)
        {
            return false;
        }

        var current = provider.Resolution;
        provider.Resolved += resolution => Write(logger, resolution);
        Write(logger, current);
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
