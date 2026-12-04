using BotSharp.Abstraction.Models;

namespace BotSharp.Core.Agents.Services;

public partial class AgentService
{
    /// <summary>
    /// Resolve the provider, model and reasoning effort level for an inner completion.
    /// Fallback: provider/model arguments -> template llm_config -> agent llmConfig -> defaultConfig (when valid) -> global AgentSettings.
    /// The reasoning effort level is taken from the config that supplied the resolved model, so it never crosses models.
    /// </summary>
    public async Task<AgentLlmConfig> ResolveLlmConfig(string? agentId, string? templateName = null, string? provider = null, string? model = null, LlmConfigBase? defaultConfig = null)
    {
        var agent = !string.IsNullOrEmpty(agentId) ? await GetAgent(agentId) : null;
        return ResolveLlmConfig(agent, templateName, provider, model, defaultConfig);
    }

    /// <summary>
    /// Resolve the provider, model and reasoning effort level for an inner completion.
    /// Fallback: provider/model arguments -> template llm_config -> agent llmConfig -> defaultConfig (when valid) -> global AgentSettings.
    /// The reasoning effort level is taken from the config that supplied the resolved model, so it never crosses models.
    /// </summary>
    public AgentLlmConfig ResolveLlmConfig(Agent? agent, string? templateName = null, string? provider = null, string? model = null, LlmConfigBase? defaultConfig = null)
    {
        var templateLlmConfig = agent?.Templates?.FirstOrDefault(x => x.Name.IsEqualTo(templateName))?.LlmConfig;
        var llmConfig = templateLlmConfig?.IsValid == true ? new AgentLlmConfig(templateLlmConfig) : agent?.LlmConfig;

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

        // Priority: provider/model arguments -> template llm_config -> agent llmConfig -> defaultConfig (when valid) -> global AgentSettings
        var resolvedProvider = provider ?? llmConfig?.Provider ?? fallback.Provider;
        var resolvedModel = model ?? llmConfig?.Model ?? fallback.Model;

        // Effort level and output limit are model specific: take them from the config whose model is used;
        // a caller model that matches neither gets none
        var source = resolvedModel == llmConfig?.Model ? llmConfig
            : resolvedModel == fallback.Model ? fallback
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
    }
}
