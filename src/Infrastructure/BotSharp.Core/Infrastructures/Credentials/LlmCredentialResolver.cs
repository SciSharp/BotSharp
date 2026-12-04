using Microsoft.Extensions.Configuration;

namespace BotSharp.Core.Infrastructures.Credentials;

/// <summary>
/// Fills the connection fields of each model under <c>LlmProviders</c> from a named entry under <c>LlmCredentials</c>,
/// so a key is written once and shared by every model and provider that names it. Per field, the first non-empty
/// value wins: the model's own value, then the model's <c>Credential</c>, then its provider's <c>Credential</c>.
/// A model that sets its own values and names no credential (the original layout) is left exactly as it is.
/// </summary>
public static class LlmCredentialResolver
{
    public const string ProvidersSection = "LlmProviders";
    public const string CredentialsSection = "LlmCredentials";
    public const string CredentialKey = "Credential";

    /// <summary>The <see cref="BotSharp.Abstraction.MLTasks.Settings.LlmModelSetting"/> fields a credential supplies.</summary>
    public static readonly IReadOnlyList<string> Fields = ["ApiKey", "Endpoint", "ApiVersion"];

    public static LlmCredentialResolution Resolve(IConfiguration config)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var providers = new List<LlmProviderCredentialSummary>();
        var errors = new List<string>();
        var warnings = new List<string>();
        var credentials = config.GetSection(CredentialsSection);

        foreach (var provider in config.GetSection(ProvidersSection).GetChildren())
        {
            var providerName = provider["Provider"] ?? provider.Path;
            foreach (var field in Fields.Where(field => !string.IsNullOrWhiteSpace(provider[field])))
            {
                warnings.Add($"{provider.Path} ({providerName}) sets {field} on the provider, which nothing reads; " +
                             $"put it in a {CredentialsSection} entry and name that entry in {CredentialKey}");
            }

            var providerCredential = Find(credentials, provider, providerName, errors, out var providerCredentialMissing);
            var filled = Fields.ToDictionary(field => field, _ => 0, StringComparer.OrdinalIgnoreCase);
            var models = provider.GetSection("Models").GetChildren().ToList();
            var withoutKey = new List<string>();

            foreach (var model in models)
            {
                var modelCredential = Find(credentials, model, providerName, errors, out var modelCredentialMissing);
                // A credential name that does not resolve fills nothing in, not even from the provider's credential:
                // the model then fails like one with no key, instead of quietly calling with another key or endpoint.
                if (modelCredentialMissing || (modelCredential == null && providerCredentialMissing))
                {
                    continue;
                }

                foreach (var field in Fields.Where(field => string.IsNullOrWhiteSpace(model[field])))
                {
                    var value = new[] { modelCredential?[field], providerCredential?[field] }
                        .FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate));
                    if (value == null)
                    {
                        continue;
                    }

                    values[ConfigurationPath.Combine(model.Path, field)] = value;
                    filled[field]++;
                }

                // A credential can be listed with an empty ApiKey for each environment to fill in; one an environment
                // leaves empty gives its models no key, which is reported instead of failing only when a model is called
                var credentialName = (modelCredential ?? providerCredential)?.Key;
                if (credentialName != null && string.IsNullOrWhiteSpace(model["ApiKey"])
                    && !values.ContainsKey(ConfigurationPath.Combine(model.Path, "ApiKey")))
                {
                    withoutKey.Add(credentialName);
                }
            }

            if (withoutKey.Count > 0)
            {
                warnings.Add($"{provider.Path} ({providerName}): {withoutKey.Count} of {models.Count} models get no ApiKey from " +
                             $"credential {string.Join(", ", withoutKey.Distinct().Select(name => $"'{name}'"))}; " +
                             "calls to them fail until the key is set");
            }

            providers.Add(new LlmProviderCredentialSummary(providerName, models.Count, filled));
        }

        return new LlmCredentialResolution(values, providers, errors, warnings);
    }

    /// <summary>The LlmCredentials entry the section names in its Credential key; null when it names none or the name is unknown.</summary>
    private static IConfigurationSection? Find(IConfigurationSection credentials, IConfigurationSection referrer, string providerName,
        List<string> errors, out bool missing)
    {
        missing = false;
        var name = referrer[CredentialKey];
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var credential = credentials.GetSection(name.Trim());
        if (credential.Exists())
        {
            return credential;
        }

        missing = true;
        errors.Add($"{referrer.Path} ({providerName}) names credential '{name.Trim()}', which is not defined under {CredentialsSection}; " +
                   "nothing is filled in for it");
        return null;
    }
}

/// <summary>The outcome of one fill-in: the configuration values to add, and what to report about them (no values).</summary>
public sealed record LlmCredentialResolution(
    IReadOnlyDictionary<string, string?> Values,
    IReadOnlyList<LlmProviderCredentialSummary> Providers,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings)
{
    public static readonly LlmCredentialResolution Empty = new(
        new Dictionary<string, string?>(), Array.Empty<LlmProviderCredentialSummary>(), Array.Empty<string>(), Array.Empty<string>());
}

/// <summary>How many of a provider's models got each field from a credential.</summary>
public sealed record LlmProviderCredentialSummary(string Provider, int Models, IReadOnlyDictionary<string, int> Filled);
