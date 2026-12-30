using System.Text.Json.Serialization;
using Anthropic.SDK.Extensions;
using Anthropic.SDK.Messaging;
using BotSharp.Abstraction.Agents.Models;
using BotSharp.Abstraction.Infrastructures.Enums;

namespace BotSharp.Plugin.MiniMaxAI.Providers.Chat;

public class AnthropicChatCompletionProvider : global::BotSharp.Plugin.AnthropicAI.Providers.ChatCompletionProvider
{
    public override string Provider => "minimax-anthropic";

    public AnthropicChatCompletionProvider(
        IServiceProvider services,
        ILogger<global::BotSharp.Plugin.AnthropicAI.Providers.ChatCompletionProvider> logger,
        IConversationStateService state) : base(new(), services, logger, state)
    {
    }

    protected override MessageParameters CreateMessageParameters(Agent agent, LlmModelSetting? settings)
    {
        if (settings?.Reasoning?.Parameters is not { } parameters ||
            !parameters.TryGetValue("EffortLevel", out var parameter))
        {
            return base.CreateMessageParameters(agent, settings);
        }

        var requested = _state.GetState(LlmStateConst.REASONING_EFFORT_LEVEL);
        if (string.IsNullOrEmpty(requested) && agent.LlmConfig is { } config && Model == config.Model)
        {
            requested = config.ReasoningEffortLevel;
        }

        if (string.Equals(requested, "disable", StringComparison.OrdinalIgnoreCase))
        {
            return new MessageParameters();
        }

        var effort = LlmUtility.VerifyModelParameter(requested, parameter.Default, parameter.Options);
        return string.IsNullOrEmpty(effort) ? new MessageParameters() : new MiniMaxMessageParameters(effort);
    }

    // Anthropic.SDK's ThinkingEffort enum cannot represent MiniMax's xhigh.
    // Keep the SDK serializer for the rest of the message, including tools.
    [JsonConverter(typeof(MessageParametersConverter<MiniMaxMessageParameters>))]
    private sealed class MiniMaxMessageParameters(string effort) : MessageParameters
    {
        [JsonPropertyName("output_config")]
        public object MiniMaxOutputConfig => new { effort };
    }
}
