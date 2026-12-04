using BotSharp.Abstraction.Models;

namespace BotSharp.Core.Agents.Services;

public partial class AgentService
{
    /// <inheritdoc/>
    public async Task<AgentLlmConfig> ResolveLlmConfig(string? agentId, string? templateName = null, string? provider = null, string? model = null, LlmConfigBase? defaultConfig = null, bool ignoreAgentLlmConfig = false)
    {
        var agent = !string.IsNullOrEmpty(agentId) ? await GetAgent(agentId) : null;
        return ResolveLlmConfigFromAgent(agent, templateName, provider, model, defaultConfig, ignoreAgentLlmConfig);
    }

    /// <inheritdoc/>
    public AgentLlmConfig ResolveLlmConfigFromAgent(Agent? agent, string? templateName = null, string? provider = null, string? model = null, LlmConfigBase? defaultConfig = null, bool ignoreAgentLlmConfig = false)
    {
        // A blank provider/model (e.g. an empty field in a request body) means not set
        provider = string.IsNullOrWhiteSpace(provider) ? null : provider;
        model = string.IsNullOrWhiteSpace(model) ? null : model;

        var templateLlmConfig = agent?.Templates?.FirstOrDefault(x => x.Name.IsEqualTo(templateName))?.LlmConfig;
        // An inherited agent config is only a copy of the global settings, so it must not shadow the caller's default
        var agentLlmConfig = ignoreAgentLlmConfig || agent?.LlmConfig?.IsInherit == true ? null : agent?.LlmConfig;
        var llmConfig = templateLlmConfig?.IsValid == true ? new AgentLlmConfig(templateLlmConfig) : agentLlmConfig;

        // The caller's own default (e.g. a plugin setting) wins over the global agent settings
        var fallback = defaultConfig?.IsValid == true
            ? new AgentLlmConfig
            {
                Provider = defaultConfig.Provider,
                Model = defaultConfig.Model,
                ReasoningEffortLevel = defaultConfig.ReasoningEffortLevel,
                MaxOutputTokens = defaultConfig.MaxOutputTokens,
                ResponseFormat = defaultConfig.ResponseFormat
            }
            : _agentSettings.LlmConfig;

        // Priority: provider/model arguments -> template llm_config -> agent llmConfig (unless ignored or inherited) -> defaultConfig (when valid) -> global AgentSettings
        var resolvedProvider = provider ?? llmConfig?.Provider ?? fallback.Provider;
        var resolvedModel = model ?? llmConfig?.Model ?? fallback.Model;

        // Effort level and output limit are model specific: take them from the config whose provider and model are used;
        // a caller model that matches neither gets none
        var source = IsUsedBy(llmConfig) ? llmConfig
            : IsUsedBy(fallback) ? fallback
            : null;

        return new AgentLlmConfig
        {
            Provider = resolvedProvider,
            Model = resolvedModel,
            ReasoningEffortLevel = source?.ReasoningEffortLevel,
            MaxOutputTokens = source?.MaxOutputTokens,
            // The response format follows the prompt, not the model, so it is kept even when the model is overridden
            ResponseFormat = llmConfig?.ResponseFormat ?? fallback.ResponseFormat
        };

        bool IsUsedBy(AgentLlmConfig? config) =>
            config != null && resolvedModel.IsEqualTo(config.Model) && resolvedProvider.IsEqualTo(config.Provider);
    }
}
