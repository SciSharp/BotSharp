using BotSharp.Abstraction.Models;

namespace BotSharp.Plugin.ImageHandler.Helpers;

internal static class AiResponseHelper
{
    internal static async Task<string> GetImageGenerationResponse(IServiceProvider services, Agent agent, string description, IEnumerable<string>? files = null)
    {
        var text = $"Please generate a user-friendly response from the following description to " +
                   $"inform user that you have completed the required image: {description}";

        var settingService = services.GetRequiredService<ISettingService>();
        var llmConfig = services.GetRequiredService<IAgentService>().ResolveLlmConfigFromAgent(agent);
        var completion = CompletionProvider.GetChatCompletion(services, provider: llmConfig.Provider, model: llmConfig.Model);
        // The provider reads the generation settings from the agent: give it the resolved ones on a copy, not the cached agent
        var replyAgent = agent.ShallowCopy();
        replyAgent.LlmConfig = llmConfig;
        var response = await completion.GetChatCompletions(replyAgent, [new RoleDialogModel(AgentRole.User, text)]);
        return response.Content.IfNullOrEmptyAs(GetDefaultResponse(files)) ?? string.Empty;
    }

    internal static string GetDefaultResponse(IEnumerable<string>? files)
    {
        if (files.IsNullOrEmpty())
        {
            return $"No image is generated.";
        }

        if (files.Count() > 1)
        {
            return $"Here are the images you asked for: {string.Join(", ", files)}";
        }

        return $"Here is the image you asked for: {string.Join(", ", files)}";
    }
}
