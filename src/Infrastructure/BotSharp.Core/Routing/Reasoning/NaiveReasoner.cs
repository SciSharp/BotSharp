/*****************************************************************************
  Copyright 2024 Written by Haiping Chen. All Rights Reserved.

  Licensed under the Apache License, Version 2.0 (the "License");
  you may not use this file except in compliance with the License.
  You may obtain a copy of the License at

      http://www.apache.org/licenses/LICENSE-2.0

  Unless required by applicable law or agreed to in writing, software
  distributed under the License is distributed on an "AS IS" BASIS,
  WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
  See the License for the specific language governing permissions and
  limitations under the License.
******************************************************************************/

using BotSharp.Abstraction.Infrastructures.Enums;
using BotSharp.Abstraction.Routing.Models;
using BotSharp.Abstraction.Routing.Reasoning;
using BotSharp.Abstraction.Templating;

namespace BotSharp.Core.Routing.Reasoning;

/// <summary>
/// simple or unsophisticated methods used to decide which specialized model or module in a system to engage for a given task.
/// </summary>
public class NaiveReasoner : IRoutingReasoner
{
    private readonly IServiceProvider _services;
    private readonly ILogger _logger;

    public string Name => "Naive Reasoner";

    /// <summary>
    /// Calls to the router per instruction when its reply cannot be read as JSON.
    /// </summary>
    public const int MaxInstructionAttempts = 2;

    public NaiveReasoner(IServiceProvider services, ILogger<NaiveReasoner> logger)
    {
        _services = services;
        _logger = logger;
    }

    public async Task<FunctionCallFromLlm> GetNextInstruction(Agent router, string messageId, List<RoleDialogModel> dialogs)
    {
        var next = GetNextStepPrompt(router);

        // chat completion
        var completion = CompletionProvider.GetChatCompletion(_services,
            provider: router?.LlmConfig?.Provider,
            model: router?.LlmConfig?.Model);

        dialogs = new List<RoleDialogModel>
        {
            new RoleDialogModel(AgentRole.User, next)
            {
                FunctionName = nameof(NaiveReasoner),
                MessageId = messageId
            }
        };
        FunctionCallFromLlm inst;
        for (var attempt = 1; ; attempt++)
        {
            var response = await completion.GetChatCompletions(router, dialogs);
            var reply = response.FunctionArgs ?? response.Content;
            try
            {
                inst = reply.JsonContent<FunctionCallFromLlm>();
                break;
            }
            catch (JsonException ex)
            {
                // An unreadable instruction used to fail the whole turn. The reply differs from one call to the next,
                // so ask again once; the reply is logged so the shape that could not be read can be looked at.
                _logger.LogWarning(ex, "Router {Router} returned an instruction that is not readable JSON (attempt {Attempt} of {MaxAttempts}). Function: {Function}, reply: {Reply}",
                    router?.Name, attempt, MaxInstructionAttempts, response.FunctionName, reply?.SubstringMax(2000));
                if (attempt >= MaxInstructionAttempts)
                {
                    throw;
                }
            }
        }

        // Fix LLM malformed response
        await ReasonerHelper.FixMalformedResponse(_services, inst);

        return inst;
    }

    public Task<bool> AgentExecuting(Agent router, FunctionCallFromLlm inst, RoleDialogModel message, List<RoleDialogModel> dialogs)
    {
        // Set user content as Planner's question
        message.FunctionName = inst.Function;
        message.FunctionArgs = inst.Arguments == null ? "{}" : JsonSerializer.Serialize(inst.Arguments);

        return Task.FromResult(true);
    }

    public async Task<bool> AgentExecuted(Agent router, FunctionCallFromLlm inst, RoleDialogModel message, List<RoleDialogModel> dialogs)
    {
        var context = _services.GetRequiredService<IRoutingContext>();
        if (inst.UnmatchedAgent)
        {
            var unmatchedAgentId = context.GetCurrentAgentId();

            // Exclude the wrong routed agent
            var agents = router.TemplateDict["routing_agents"] as RoutableAgent[];
            router.TemplateDict["routing_agents"] = agents.Where(x => x.AgentId != unmatchedAgentId).ToArray();

            // Handover to Router;
            await context.Pop();
        }
        else
        {
            await context.Empty(reason: $"Agent queue is cleared by {nameof(NaiveReasoner)}");
            // context.Push(inst.OriginalAgent, "Push user goal agent");
        }
        return true;
    }

    private string GetNextStepPrompt(Agent router)
    {
        var template = router.Templates.First(x => x.Name == "reasoner.naive").Content;

        var states = _services.GetRequiredService<IConversationStateService>();
        var render = _services.GetRequiredService<ITemplateRender>();
        return render.Render(template, new Dictionary<string, object>
        {
            { StateConst.EXPECTED_ACTION_AGENT,  states.GetState(StateConst.EXPECTED_ACTION_AGENT) },
            { StateConst.EXPECTED_GOAL_AGENT,  states.GetState(StateConst.EXPECTED_GOAL_AGENT) },
            { StateConst.USER_GOAL_AGENT,  states.GetState(StateConst.USER_GOAL_AGENT) }
        });
    }
}
