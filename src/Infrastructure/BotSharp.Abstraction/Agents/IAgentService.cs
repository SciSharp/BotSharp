using BotSharp.Abstraction.Agents.Options;
using BotSharp.Abstraction.Coding.Models;
using BotSharp.Abstraction.Coding.Options;
using BotSharp.Abstraction.Functions.Models;
using BotSharp.Abstraction.Instructs.Enums;
using BotSharp.Abstraction.Plugins.Models;
using BotSharp.Abstraction.Repositories.Filters;

namespace BotSharp.Abstraction.Agents;

/// <summary>
/// Agent management service
/// </summary>
public interface IAgentService
{
    Task<Agent> CreateAgent(Agent agent);
    Task<string> RefreshAgents(IEnumerable<string>? agentIds = null);

    /// <summary>
    /// Agents in the file repository that <see cref="RefreshAgents"/> can migrate
    /// </summary>
    Task<List<IdName>> GetFileAgents() => Task.FromResult<List<IdName>>([]);
    Task<PagedItems<Agent>> GetAgents(AgentFilter filter);
    Task<List<IdName>> GetAgentOptions(List<string>? agentIds = null, bool byName = false);
    Task<IEnumerable<AgentUtility>> GetAgentUtilityOptions();

    /// <summary>
    /// Load agent configurations and trigger hooks
    /// </summary>
    /// <param name="id"></param>
    /// <returns></returns>
    Task<Agent> LoadAgent(string id, bool loadUtility = true);

    /// <summary>
    /// Inherit from an agent
    /// </summary>
    /// <param name="agent"></param>
    /// <returns></returns>
    Task InheritAgent(Agent agent);

    string RenderInstruction(Agent agent, IDictionary<string, object>? renderData = null);

    string RenderTemplate(Agent agent, string templateName, IDictionary<string, object>? renderData = null);

    bool RenderFunction(Agent agent, FunctionDef def, IDictionary<string, object>? renderData = null);

    FunctionParametersDef? RenderFunctionProperty(Agent agent, FunctionDef def, IDictionary<string, object>? renderData = null);

    (string, IEnumerable<FunctionDef>) PrepareInstructionAndFunctions(Agent agent, IDictionary<string, object>? renderData = null, StringComparer? comparer = null);

    bool RenderVisibility(string? visibilityExpression, IDictionary<string, object> dict);
    IDictionary<string, object> CollectRenderData(Agent agent);


    /// <summary>
    /// Get agent detail without trigger any hook.
    /// </summary>
    /// <param name="id"></param>
    /// <returns>Original agent information</returns>
    Task<Agent> GetAgent(string id);
    Task<AgentTemplate?> GetAgentTemplateDetail(string agentId, string templateName);

    /// <summary>
    /// Resolve the provider, model and reasoning effort level for an inner completion.
    /// Fallback: provider/model arguments -> template llm_config -> agent llmConfig (skipped when inherited) -> defaultConfig (when valid) -> global AgentSettings.
    /// The reasoning effort level and max output tokens are taken from the config whose provider and model are used, so they never cross models;
    /// the response format comes from the template/agent config, else the default config.
    /// A blank provider/model argument counts as not set.
    /// </summary>
    /// <param name="ignoreAgentLlmConfig">Skip the agent's own llmConfig, for a caller whose models differ from the agent's chat model;
    /// only the template llm_config, the default config and the global settings are used.</param>
    Task<AgentLlmConfig> ResolveLlmConfig(string? agentId, string? templateName = null, string? provider = null, string? model = null, LlmConfigBase? defaultConfig = null, bool ignoreAgentLlmConfig = false);

    /// <summary>
    /// Same as <see cref="ResolveLlmConfig(string?, string?, string?, string?, LlmConfigBase?, bool)"/>, for a caller that already has the agent.
    /// </summary>
    AgentLlmConfig ResolveLlmConfigFromAgent(Agent? agent, string? templateName = null, string? provider = null, string? model = null, LlmConfigBase? defaultConfig = null, bool ignoreAgentLlmConfig = false);

    Task<bool> DeleteAgent(string id, AgentDeleteOptions? options = null);
    Task UpdateAgent(Agent agent, AgentField updateField);

    /// <summary>
    /// Path existing templates of agent, cannot create new or delete templates
    /// </summary>
    /// <param name="agent"></param>
    /// <returns></returns>
    Task<string> PatchAgentTemplate(Agent agent);
    string GetDataDir();
    string GetAgentDataDir(string agentId);

    Task<List<UserAgent>> GetUserAgents(string userId);

    Task<PluginDef> GetPlugin(string agentId);

    Task<List<AgentCodeScript>> GetAgentCodeScripts(string agentId, AgentCodeScriptFilter? filter = null)
        => Task.FromResult(new List<AgentCodeScript>());

    Task<AgentCodeScript?> GetAgentCodeScript(string agentId, string scriptName, string scriptType = AgentCodeScriptType.Src)
        => Task.FromResult((AgentCodeScript?)null);

    Task<bool> UpdateAgentCodeScripts(string agentId, List<AgentCodeScript> codeScripts, AgentCodeScriptUpdateOptions? options = null)
        => Task.FromResult(false);

    Task<bool> DeleteAgentCodeScripts(string agentId, List<AgentCodeScript>? codeScripts = null)
        => Task.FromResult(false);

    Task<CodeGenerationResult> GenerateCodeScript(string agentId, string text, CodeGenHandleOptions? options = null)
        => Task.FromResult(new CodeGenerationResult());
    ResponseFormatType GetTemplateResponseFormat(Agent agent, string templateName);
}
