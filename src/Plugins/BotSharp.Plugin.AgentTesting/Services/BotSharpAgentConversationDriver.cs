using System.Text.Encodings.Web;
using System.Text.Json;
using BotSharp.Abstraction.Agents;
using BotSharp.Abstraction.Agents.Enums;
using BotSharp.Abstraction.Conversations.Enums;
using BotSharp.Abstraction.Files.Models;
using BotSharp.Abstraction.Infrastructures.Enums;
using BotSharp.Abstraction.Instructs;
using BotSharp.Abstraction.Messaging;
using BotSharp.Abstraction.Models;
using BotSharp.Abstraction.Repositories;
using BotSharp.Abstraction.Routing;
using BotSharp.Plugin.AgentTesting.Runtime;

namespace BotSharp.Plugin.AgentTesting.Services;

/// <summary>
/// The layer that talks to a real BotSharp conversation. Deliberately untested by unit tests --
/// testing it would amount to testing BotSharp itself, and its correctness is established by the
/// end-to-end smoke run instead. The one exception is which instruct states InstructAsync sets
/// before Execute (BotSharpAgentConversationDriverTests), since nothing else catches a missing one.
/// Before changing anything here, check the real signatures in the BotSharp source: they have
/// changed between versions, and this implementation was written against
/// the sibling worktree's source rather than from documentation.
///
/// How `ct` is handled: neither SendMessage nor InvokeFunction takes a CancellationToken, and
/// BotSharp's internal routing/tool-invocation loop ignores cancellation entirely. So this only
/// fails fast with a single ct.ThrowIfCancellationRequested() at method entry, before any real call
/// has gone out and while there is therefore no orphan risk. It must never wrap the returned Task
/// in .WaitAsync(ct): that would make "the caller stopped waiting" look identical to "the call
/// actually stopped", and AgentTestCaseRunner needs the raw Task itself so that on a timeout it can
/// keep it running in the background and only remove the registry entry once it truly finishes --
/// otherwise the mock seam vanishes while an orphaned call is still running and its next tool call
/// lands on the real implementation. Anyone about to add a .WaitAsync to these two methods should
/// read this paragraph again first.
/// </summary>
public class BotSharpAgentConversationDriver : IAgentConversationDriver
{
    private readonly IConversationService _conversations;
    private readonly IRoutingService _routing;
    private readonly IBotSharpRepository _repository;
    private readonly IAgentService _agents;
    private readonly IInstructService _instructs;
    private readonly ILogger<BotSharpAgentConversationDriver> _logger;

    // Set at most once per instance: this driver is scoped per-case (a fresh DI scope per case,
    // see AgentTestRunQueue.ScopedCaseRunner), so exactly one conversation ever passes through it.
    private bool _conversationTagged;

    /// <summary>See <see cref="ResolveAgentNameAsync"/>. Scoped to one case, like the driver itself.</summary>
    private readonly Dictionary<string, string> _agentNameCache = new(StringComparer.Ordinal);

    public BotSharpAgentConversationDriver(
        IConversationService conversations,
        IRoutingService routing,
        IBotSharpRepository repository,
        IAgentService agents,
        IInstructService instructs,
        ILogger<BotSharpAgentConversationDriver> logger)
    {
        _conversations = conversations;
        _routing = routing;
        _repository = repository;
        _agents = agents;
        _instructs = instructs;
        _logger = logger;
    }

    public async Task PrepareAsync(string conversationId, string agentId, IReadOnlyList<TestState> initialStates)
    {
        // SendMessage (called later, per turn) is what actually creates the conversation row via
        // GetConversationRecordOrCreateNew(agentId) -- this step only has to bind the ambient
        // conversation id and seed its initial states before that happens.
        //
        // Deliberately does NOT seed a "channel" state. An earlier version of this method did,
        // to stamp Conversation.Channel as synthetic before the row was created -- but "channel"
        // is CustomStateKeys.Channel, a load-bearing PRODUCTION state key with ~30 readers across
        // this codebase (IntelligentDiagnosisRoutingHook.OnRoutingRulesLoaded branches on it
        // against ConversationChannel.OpenAPI before routing rules even load; several Functions
        // gate visibility/behavior on it too), none of which recognize "agent-test" as a value --
        // forcing it changed real routing/business-logic branches mid-case. It also silently
        // corrupted recording: AgentTestRecorder.BuildDraft copies every seeded (MessageId == null)
        // state into InitialStates, so a recorded case's OWN real channel was overwritten by this
        // marker on every recording, and replaying that case then ran a DIFFERENT code path than
        // the one actually recorded. The "test-set" conversation tag (EnsureConversationTaggedAsync
        // below) already satisfies "make a harness conversation identifiable after the fact" on its
        // own -- see AgentTestConversationMarker's remaining doc comment. Do not reintroduce a
        // channel/other state-key marker without first grepping every reader of that key.
        var states = initialStates
            .Select(s => new MessageState(s.Key, s.Value, s.ActiveRounds, s.Global))
            .ToList();

        await _conversations.SetConversationId(conversationId, states);
    }

    public async Task<int> InjectHistoryAsync(
        string conversationId, string agentId, IReadOnlyList<TestHistoryMessage> history)
    {
        if (history.Count == 0)
        {
            return 0;
        }

        // The conversation's dialog document has to exist before AppendConversationDialogs can push
        // into it -- see the interface note. Created through the same call SendMessage itself uses,
        // so the row a history-bearing case runs against is identical to the row it would have got
        // anyway, rather than one this method invented.
        await _conversations.GetConversationRecordOrCreateNew(agentId);

        var elements = history
            .Select(message => new DialogElement
            {
                MetaData = new DialogMetaData
                {
                    // Already normalised and rejected at save time; falling back to user here just
                    // avoids writing a role BotSharp would not recognise if that ever slipped through.
                    Role = HistoryRoles.Normalize(message.Role) ?? AgentRole.User,
                    AgentId = agentId,
                    MessageId = Guid.NewGuid().ToString(),
                    MessageType = MessageTypeName.Plain,
                    CreatedTime = DateTime.UtcNow
                },
                Content = message.Content
            })
            .ToList();

        await _repository.AppendConversationDialogs(conversationId, elements);

        // Read back and count only the messages this call generated, matched by their own message
        // ids. Counting every dialog in the conversation would also count anything else that got
        // there, which is exactly the confusion this verification exists to avoid.
        var written = elements
            .Select(e => e.MetaData!.MessageId)
            .ToHashSet(StringComparer.Ordinal);

        var stored = await _repository.GetConversationDialogs(conversationId);
        return stored.Count(d => d.MetaData?.MessageId != null && written.Contains(d.MetaData.MessageId));
    }

    public async Task<AgentReply> SendAsync(
        string conversationId, string agentId, string userMessage, IReadOnlyList<TestFile> files, CancellationToken ct)
    {
        // Fail fast only if the case had already timed out before we ever got here (e.g. a prior
        // turn ran long). Once the real call below starts, there is no cancellation hook left to
        // reach -- see the class-level note.
        ct.ThrowIfCancellationRequested();

        RoleDialogModel? last = null;

        await _conversations.SendMessage(
            agentId,
            new RoleDialogModel(AgentRole.User, userMessage)
            {
                Files = files.Select(f => new BotSharpFile { FileName = f.FileName, FileUrl = f.FileUrl }).ToList()
            },
            replyMessage: null,
            onResponseReceived: r =>
            {
                last = r;
                return Task.CompletedTask;
            });

        // The conversation row is only guaranteed to exist once the first SendMessage call above
        // has returned (see PrepareAsync's note) -- tagging any earlier would either no-op against
        // a row that doesn't exist yet or race its creation. Tagging is best-effort: a failure here
        // must never fail the case itself, since the case's own assertions -- not a housekeeping
        // label -- are what decide pass/fail.
        await EnsureConversationTaggedAsync(conversationId);

        var message = last?.RichContent?.Message;
        return new AgentReply(message?.Text ?? last?.Content, SerializeRichMessage(message));
    }

    private const string TemplateInstruction = "#TEMPLATE#";

    public async Task<AgentReply> InstructAsync(
        string agentId, string templateName, string userMessage, IReadOnlyList<TestFile> files, CancellationToken ct)
    {
        // Same fail-fast-only cancellation as SendAsync: Execute takes no token either.
        ct.ThrowIfCancellationRequested();

        // "#TEMPLATE#" makes the rendered template the system instruction and userMessage the user
        // message. Without it InstructService sends the template as the user message and drops
        // userMessage entirely, which is not how code that calls a template in production uses it.
        // InstructModeController sets these states before Execute; instruct hooks read them to tell a
        // template call apart (e.g. which template it is), so set them the same way here.
        _conversations.States
            .SetState(InstructStateConst.INSTRUCTION, TemplateInstruction, source: StateSource.External)
            .SetState(InstructStateConst.INPUT_TEXT, userMessage, source: StateSource.External)
            .SetState(InstructStateConst.TEMPLATE_NAME, templateName, source: StateSource.External);

        var result = await _instructs.Execute(
            agentId,
            new RoleDialogModel(AgentRole.User, userMessage),
            instruction: TemplateInstruction,
            templateName: templateName,
            files: files.Select(f => new InstructFileModel { FileName = f.FileName, FileUrl = f.FileUrl }).ToList());

        return new AgentReply(result.Text, null);
    }

    // Unescaped so apostrophes and dashes stay literal: assertions match against this text and a
    // judge reads it, and neither should have to see "it's".
    private static readonly JsonSerializerOptions RichMessageJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private string? SerializeRichMessage(IRichMessage? message)
    {
        if (message == null) return null;

        try
        {
            // By runtime type: serializing as IRichMessage would drop every property the concrete
            // message adds, which is exactly the content a richContent assertion is after.
            return JsonSerializer.Serialize(message, message.GetType(), RichMessageJsonOptions);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException)
        {
            // Only richContent assertions read this; a message that cannot be serialized must not
            // fail a case whose assertions never look at it.
            _logger.LogWarning(ex, "Could not serialize rich message {Type} for agent-test output.", message.GetType().Name);
            return null;
        }
    }

    private async Task EnsureConversationTaggedAsync(string conversationId)
    {
        if (_conversationTagged)
        {
            return;
        }

        _conversationTagged = true;
        try
        {
            await _repository.AppendConversationTags(conversationId, [AgentTestConversationMarker.Tag]);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to tag agent test conversation {ConversationId} with {Tag}; the case's own "
                + "result is unaffected, but this conversation will not be reverse-traceable as synthetic.",
                conversationId, AgentTestConversationMarker.Tag);
        }
    }

    public async Task<bool> RunCanaryAsync(string conversationId, string agentId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var message = new RoleDialogModel(AgentRole.Assistant, string.Empty)
        {
            FunctionName = AgentTestCanary.FunctionName,
            CurrentAgentId = agentId
        };

        // The bool RoutingService.InvokeFunction returns is not the signal we want here: it is
        // whether some executor ran, not whether OUR mock seam was the one that ran it. The seam
        // is only proven live by the content it stamps onto the message -- see MockFunctionExecutor.
        await _routing.InvokeFunction(AgentTestCanary.FunctionName, message);

        return message.Content == AgentTestCanary.ExpectedContent;
    }

    public Task<IReadOnlyDictionary<string, string?>> ReadStatesAsync(string conversationId)
    {
        // Fix round 1, Finding 2: MockFunctionExecutor's StateWrites (and PrepareAsync's
        // InitialStates) go through IConversationStateService.SetState, which only mutates the
        // in-memory _curStates dictionary. The single writer of the PERSISTED store --
        // ConversationStateService.Save() -> IBotSharpRepository.UpdateConversationStates -- is
        // never called anywhere on the SendMessage/InstructDirect/InstructLoop/InvokeFunction call
        // chain this driver drives (confirmed by reading every caller of Save()/
        // UpdateConversationStates in both BotSharp.Core and the Mongo storage plugin: it is
        // transport middleware, controllers, the rule engine, and onebrain's own hooks/functions --
        // none of which run here). So reading via IBotSharpRepository.GetConversationStates (the
        // original implementation) would see a brand-new conversation's states as permanently
        // empty, and every stateEquals assertion would report "state 'X' is not set" against a
        // correctly-behaving agent.
        //
        // IConversationService.States is the SAME IConversationStateService instance
        // (ConversationService.States => _state, constructor-injected) that TestMockExecutorProvider
        // handed to MockFunctionExecutor -- both come out of the one DI scope this whole
        // conversation turn runs in, so GetStates() observes those writes directly, with no
        // persistence round-trip and no risk of a silent no-op (ConversationStateService.Save()
        // early-returns under some conditions -- e.g. sidecar mode -- that reading live state
        // sidesteps entirely). GetStates() also correctly excludes values whose ActiveRounds window
        // has already expired (StateValue.Active == false), which the old repository-based read did
        // not.
        var states = _conversations.States.GetStates();

        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in states)
        {
            result[pair.Key] = pair.Value;
        }

        return Task.FromResult<IReadOnlyDictionary<string, string?>>(result);
    }

    public async Task<IReadOnlyList<AgentChainHop>> ReadAssistantAgentSequenceAsync(string conversationId)
    {
        var dialogs = await _repository.GetConversationDialogs(conversationId);

        var sequence = new List<AgentChainHop>();
        foreach (var dialog in dialogs)
        {
            if (dialog.MetaData?.Role != AgentRole.Assistant)
            {
                continue;
            }

            var agentId = dialog.MetaData?.AgentId;
            if (string.IsNullOrEmpty(agentId))
            {
                // An assistant message with no agent attribution cannot be placed in the chain.
                // Skipped rather than recorded as a blank hop, which would make an agentChain
                // assertion fail for a reason the author has no way to act on.
                continue;
            }

            sequence.Add(new AgentChainHop
            {
                Id = agentId,
                Name = await ResolveAgentNameAsync(agentId)
            });
        }

        return sequence;
    }

    /// <summary>
    /// Agent id to display name, cached for the lifetime of this driver -- which is one case, since
    /// the driver is resolved from the per-case DI scope AgentTestRunQueue.ScopedCaseRunner opens.
    /// The chain is re-read after every turn and a long conversation revisits the same few agents
    /// many times, so without the cache one case would issue GetAgent once per assistant message per
    /// turn.
    ///
    /// Falls back to the id when the agent cannot be loaded (deleted since the conversation ran, or
    /// a permission-scoped lookup): a chain entry that names something is far more actionable than a
    /// silently dropped hop, and an assertion against it fails with a message the author can read.
    /// </summary>
    private async Task<string> ResolveAgentNameAsync(string agentId)
    {
        if (_agentNameCache.TryGetValue(agentId, out var cached))
        {
            return cached;
        }

        string name;
        try
        {
            var agent = await _agents.GetAgent(agentId);
            name = string.IsNullOrWhiteSpace(agent?.Name) ? agentId : agent!.Name;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not resolve agent {AgentId} while building an agent test chain; using the id.",
                agentId);
            name = agentId;
        }

        _agentNameCache[agentId] = name;
        return name;
    }
}
