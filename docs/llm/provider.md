# LLM Provider

`BotSharp` can support multiple LLM providers through plug-ins, one `provider` could contain several `model` settings.
```json
[{
  "Provider": "azure-openai",
  "Models": [
    {
      "Id": "",
      "Name": "gpt-35-turbo",
      "Group": "",
      "ApiKey": "",
      "Endpoint": "https://gpt-35-turbo.openai.azure.com/",
      "Type": "chat",
      "PromptCost": 0.0015,
      "CompletionCost": 0.002
    },
    {
      "Name": "gpt-35-turbo-instruct",
      "ApiKey": "",
      "Endpoint": "https://gpt-35-turbo-instruct.openai.azure.com/",
      "Type": "text",
      "PromptCost": 0.0015,
      "CompletionCost": 0.002
    }
  ]
}]
```

You can set the names of `Provider` and `Model` in each round of dialogue to control the LLM that should be used in the current dialogue, or you can also specify the LLM used in subsequent dialogues once during dialogue initialization.

```json
{
  "text": "Good morning!",
  "provider": "google-ai",
  "model": "palm2"
}
```

## Shared credentials

The models of a provider usually share one key. Instead of repeating `ApiKey` (and `Endpoint`) on every model, write them once under `LlmCredentials` and name the entry in `Credential`, on the provider or on a model:

```json
"LlmCredentials": {
  "openai": { "ApiKey": "<your-openai-key>" },
  "azure-east": { "ApiKey": "<your-azure-key>", "Endpoint": "https://<your-resource>.openai.azure.com/" }
},
"LlmProviders": [
  {
    "Provider": "openai",
    "Credential": "openai",
    "Models": [
      { "Name": "gpt-4o-mini" },
      { "Name": "gpt-4o" }
    ]
  },
  {
    "Provider": "azure-openai",
    "Models": [
      { "Name": "gpt-4o", "Credential": "azure-east" }
    ]
  }
]
```

Each of `ApiKey`, `Endpoint` and `ApiVersion` takes the first value that is set: the model's own, then the credential the model names, then the credential its provider names. A model that sets its own values and names no credential works as before.

The sample `src/WebStarter/appsettings.json` is written this way: one credential per provider that needs a key, holding the endpoint too when all of the provider's models use the same one.

The fill-in is a configuration source. Add it in `Program.cs` after every other configuration source:

```csharp
using BotSharp.Core.Infrastructures.Credentials;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddLlmCredentials();
```

When the application starts, `UseBotSharp()` logs how many models of each provider got each field. It also warns when a model or provider names a credential that is not defined (its models get nothing filled in, not even from the provider's credential) and when a credential leaves models without a key. Values are never logged.

The keys can stay out of `appsettings.json`: list the credential there with an empty key, such as `"openai": { "ApiKey": "" }`, and set `LlmCredentials:openai:ApiKey` in user secrets, an environment variable (`LlmCredentials__openai__ApiKey`) or your secret store.

## Load balancing

If you have deployed models with the same functions in multiple regions and want to establish a load balance among these regions to reduce the resource constraints of large model providers, you need to set a consistent Group value in the model configuration.