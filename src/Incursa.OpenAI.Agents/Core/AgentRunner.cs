using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace Incursa.OpenAI.Agents;

/// <summary>
/// Coordinates agent turns, approvals, guardrails, and session persistence.
/// </summary>

public sealed partial class AgentRunner
{
    private readonly IAgentSessionStore sessionStore;
    private readonly IAgentApprovalService approvalService;
    private readonly IAgentRuntimeObserver observer;

    /// <summary>Creates a runner with default session store, approval service, and observer.</summary>
    public AgentRunner()
        : this(null, null, null)
    {
    }

    /// <summary>Creates a runner using a specified session store.</summary>
    public AgentRunner(IAgentSessionStore? sessionStore)
        : this(sessionStore, null, null)
    {
    }

    /// <summary>Creates a runner using a specified approval service.</summary>
    public AgentRunner(IAgentApprovalService? approvalService)
        : this(null, approvalService, null)
    {
    }

    /// <summary>Creates a runner using a specified runtime observer.</summary>
    public AgentRunner(IAgentRuntimeObserver? observer)
        : this(null, null, observer)
    {
    }

    /// <summary>Creates a runner with session store and approval service.</summary>
    public AgentRunner(IAgentSessionStore? sessionStore, IAgentApprovalService? approvalService)
        : this(sessionStore, approvalService, null)
    {
    }

    /// <summary>Creates a runner with full dependency configuration.</summary>
    public AgentRunner(IAgentSessionStore? sessionStore, IAgentApprovalService? approvalService, IAgentRuntimeObserver? observer)
    {
        this.sessionStore = sessionStore ?? new InMemoryAgentSessionStore();
        this.approvalService = approvalService ?? new AllowAllAgentApprovalService();
        this.observer = observer ?? new NullAgentRuntimeObserver();
    }

    /// <summary>Runs a request using default cancellation token.</summary>
    public Task<AgentRunResult<TContext>> RunAsync<TContext>(
        AgentRunRequest<TContext> request,
        IAgentTurnExecutor<TContext> turnExecutor)
        => RunAsync(request, turnExecutor, CancellationToken.None);

    /// <summary>Runs a request with cancellation support.</summary>
    public Task<AgentRunResult<TContext>> RunAsync<TContext>(
        AgentRunRequest<TContext> request,
        IAgentTurnExecutor<TContext> turnExecutor,
        CancellationToken cancellationToken)
        => RunCoreAsync(request, turnExecutor, null, cancellationToken);

    /// <summary>Runs a request and returns a streaming event sequence.</summary>
    public IAsyncEnumerable<AgentStreamEvent> RunStreamingAsync<TContext>(
        AgentRunRequest<TContext> request,
        IAgentTurnExecutor<TContext> turnExecutor)
        => RunStreamingAsync(request, turnExecutor, CancellationToken.None);

    /// <summary>Runs a request and yields streaming events.</summary>
    public async IAsyncEnumerable<AgentStreamEvent> RunStreamingAsync<TContext>(
        AgentRunRequest<TContext> request,
        IAgentTurnExecutor<TContext> turnExecutor,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Channel<AgentStreamEvent> channel = Channel.CreateUnbounded<AgentStreamEvent>();
        Exception? failure = null;
        Task runTask = Task.Run(async () =>
        {
            try
            {
                await RunCoreAsync(request, turnExecutor, evt => channel.Writer.WriteAsync(evt), lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        try
        {
            // Let the producer finish checkpointing. Channel cancellation would lose its recovery state.
            await foreach (AgentStreamEvent item in channel.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    yield return item;
                }
            }

            if (failure is not null)
            {
                ExceptionDispatchInfo.Throw(failure);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await runTask.ConfigureAwait(false);
        }
    }

    private async Task<AgentRunResult<TContext>> RunCoreAsync<TContext>(
        AgentRunRequest<TContext> request,
        IAgentTurnExecutor<TContext> turnExecutor,
        Func<AgentStreamEvent, ValueTask>? emitAsync,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Stopwatch runStart = Stopwatch.StartNew();

        var sessionKey = request.ResumeState?.SessionKey
            ?? request.SessionKey
            ?? Guid.NewGuid().ToString("n");
        AgentRunOptions<TContext> options = request.Options ?? new AgentRunOptions<TContext>();
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxModelRetries);
        var remote = options.RemoteInputQueue;
        if (remote is not null && options.InputQueue is not null)
        {
            throw new InvalidOperationException("Only one live input queue may be attached to a run.");
        }

        Guid owner = default;
        string[] applying = [];
        var contextual = sessionStore as IContextualAgentSessionStore<TContext>;
        ValueTask<AgentSession?> LoadAsync(CancellationToken token) => contextual?.LoadAsync(sessionKey, request.Context, token)
            ?? sessionStore.LoadAsync(sessionKey, token);
        AgentSession session = (await LoadAsync(cancellationToken).ConfigureAwait(false))?.Clone()
            ?? new AgentSession { SessionKey = sessionKey };

        if (request.ExpectedSessionVersion is long expectedVersion && session.Version != expectedVersion)
        {
            throw new AgentSessionVersionMismatchException(sessionKey, expectedVersion, session.Version);
        }

        AgentRunState<TContext>? state = request.ResumeState;
        if (state is null && (session.RequiresApproval() || session.CheckpointReason is not null || session.PendingHandoff is not null))
        {
            state = session.ToRunState(request.StartingAgent);
        }

        if (state?.RequiresHandoffInputGuardrails == true && !options.RunHandoffInputGuardrails)
        {
            throw new InvalidOperationException("Resume requires handoff input guardrails.");
        }

        if (options.OutputGuardrailBlockedMessage is "")
        {
            throw new ArgumentException("The blocked output message cannot be empty.", nameof(request));
        }

        Agent<TContext> currentAgent = state?.CurrentAgent ?? request.StartingAgent;
        string? checkpointReason = state?.CheckpointReason;
        int? renewalIndex = state?.RenewalIndex;
        bool renew = state?.RenewReasoningDeadline == true && renewalIndex is null;
        if (checkpointReason == OpenAiPersistentReasoning.Unrecoverable || session.CheckpointReason == OpenAiPersistentReasoning.Unrecoverable)
        {
            throw new InvalidOperationException("This run is unrecoverable because a tool output cannot be replayed safely.");
        }

        if (renew || renewalIndex is not null || checkpointReason is not null || session.CheckpointReason is not null)
        {
            if (turnExecutor is not OpenAiResponsesTurnExecutor<TContext> || (!renew && renewalIndex is null)
                || state is null || !state.HasRemainingTurns || request.MaxTurns <= state.TurnsExecuted || options.PreviousResponseId is not null
                || checkpointReason != OpenAiPersistentReasoning.Expired)
            {
                throw new InvalidOperationException("Resume this checkpoint with a deadline renewal and remaining model turns.");
            }

            OpenAiPersistentReasoning.Validate(currentAgent, true);
            OpenAiPersistentReasoning.ValidateCheckpoint(session, state);
        }

        var pause = state?.FailedPause;
        bool pauseCommitted = pause?.WasCommitted(session, state!) == true;
        if (pause is not null && (request.ApprovalResponses is { Count: > 0 } || request.UserInput is not null))
        {
            throw new InvalidOperationException("Recover the pending approval write before submitting decisions or input.");
        }

        List<AgentConversationItem> conversation = AgentSession.Snapshot(state?.Conversation ?? session.Conversation);
        List<AgentRunItem> items = [];
        List<GuardrailResult> checks = state?.GuardrailResults.Select(result => result.Snapshot()).ToList() ?? [];
        List<AgentPendingApproval<TContext>> pending = (pause?.Approvals ?? state?.PendingApprovals)?.Select(call => call with { Arguments = call.Arguments?.DeepClone() }).ToList() ?? [];
        List<string> staged = state?.PendingInput.ToList() ?? [];
        AgentConversationItem? transfer = state?.PendingHandoff;
        AgentUsage usage = state?.Usage.Snapshot() ?? new();
        int turns = state?.TurnsExecuted ?? 0;
        bool lastTurnSaved = false;
        bool uncommittedDelivery = false;
        // A checkpoint can deliberately clear a chain that no longer covers the stored history.
        string? previousResponseId = OpenAiResponsesResponseMapper.NormalizeId(
            state?.LastResponseId ?? options.PreviousResponseId ?? (state is null ? session.LastResponseId : null));
        bool firstResumedWrite = state is not null;
        bool historyChanged = state?.HistoryChanged == true;
        HashSet<AgentConversationItem> generatedMarkers = new(ReferenceEqualityComparer.Instance);
        if (state is not null && pause is null && session.PendingApprovals.Any(saved =>
            pending.All(call => call.ToolCallId != saved.ToolCallId)
            && !(saved.InvocationStarted && conversation.Any(item => item.ItemType == AgentItemTypes.ToolOutput && item.ToolCallId == saved.ToolCallId))))
        {
            throw new InvalidOperationException("The resumed run is missing a pending approval.");
        }

        if (state is not null && pause is null && checkpointReason is null && session.Conversation.Count > 0
            && !AgentSession.StartsWith(conversation, session.Conversation))
        {
            if (!AgentSession.StartsWith(session.Conversation, conversation) || session.PendingApprovals.Count != pending.Count
                || session.PendingHandoff is not null || session.CheckpointReason is not null)
            {
                throw new InvalidOperationException("The resumed history no longer matches the saved session.");
            }

            conversation = AgentSession.Snapshot(session.Conversation);
            historyChanged = true;
            previousResponseId = null;
        }

        bool externalHistory = previousResponseId is not null;
        bool afterHandoff = state?.Conversation.LastOrDefault()?.ItemType == AgentItemTypes.HandoffOccurred;
        string? userInput = request.UserInput;
        string? stage = null;
        var completedCalls = new Dictionary<string, AgentConversationItem>(StringComparer.Ordinal);
        if (state is not null)
        {
            foreach (var item in conversation.Where(item => item.ItemType == AgentItemTypes.ToolCall && item.ToolCallId is not null))
            {
                completedCalls[item.ToolCallId!] = item;
            }
        }

        AgentRunState<TContext> Snapshot() => new(sessionKey, currentAgent, AgentSession.Snapshot(conversation), turns, previousResponseId,
            pending.Select(call => call with { Arguments = call.Arguments?.DeepClone() }).ToArray())
        {
            MaxTurns = request.MaxTurns,
            CheckpointReason = checkpointReason,
            RenewalIndex = renewalIndex,
            HistoryChanged = historyChanged,
            PendingInput = staged.ToArray(),
            PendingHandoff = transfer is null ? null : transfer with { Data = transfer.Data?.DeepClone() },
            RequiresHandoffInputGuardrails = options.RunHandoffInputGuardrails,
            Usage = usage.Snapshot(),
            GuardrailResults = checks.Select(check => check.Snapshot()).ToArray(),
        };

        void ValidateOutputHistory()
        {
            if (turnExecutor is OpenAiResponsesTurnExecutor<TContext> && GetOutputGuardrails(currentAgent, options).Count > 0)
            {
                if (OpenAiResponsesResponseMapper.NormalizeId(options.PreviousResponseId) is not null
                    || currentAgent.ModelSettings.GetValueOrDefault("conversation") is not null)
                {
                    throw new InvalidOperationException("Output guardrails require local conversation history.");
                }

                // An automatically saved response may contain output rejected by a later check.
                previousResponseId = null;
            }
        }

        Task SaveAsync() => PersistAsync(cancellationToken);

        async Task RefreshHistoryAsync(CancellationToken token)
        {
            var latest = await LoadAsync(token).ConfigureAwait(false);
            if (latest is null)
            {
                if (session.Version != 0 || session.Conversation.Count != 0)
                {
                    throw new InvalidOperationException("The original session is no longer available.");
                }

                return;
            }

            if (latest.Version == session.Version && latest.MatchesHistory(session.Conversation) && session.MatchesApprovals(latest))
            {
                return;
            }

            // Only an append can be reconciled. Never adopt another writer's approval claim or replacement.
            if (request.ExpectedSessionVersion is not null || !session.CanMergeAppend(latest)
                || !AgentSession.StartsWith(conversation, session.Conversation))
            {
                throw new AgentSessionVersionMismatchException(sessionKey, session.Version, latest.Version);
            }

            conversation.InsertRange(session.Conversation.Count, AgentSession.Snapshot(latest.Conversation.Skip(session.Conversation.Count)));
            session = latest.Clone();
            historyChanged = true;
            previousResponseId = null;
        }

        async Task PersistAsync(CancellationToken saveToken)
        {
            int previousTrim = session.TrimmedItemCount;
            try
            {
                if (firstResumedWrite || (sessionStore is not IVersionedAgentSessionStore && turns > 0))
                {
                    await RefreshHistoryAsync(saveToken).ConfigureAwait(false);
                }

                for (int attempt = 0; ; attempt++)
                {
                    if (historyChanged && generatedMarkers.Count > 0)
                    {
                        conversation.RemoveAll(generatedMarkers.Contains);
                        previousResponseId = null;
                    }

                    var next = session.Clone();
                    UpdateSession(next, conversation, currentAgent.Name, previousResponseId, turns, pending);
                    next.MaxTurns = request.MaxTurns;
                    next.CheckpointReason = checkpointReason;
                    next.RenewalIndex = renewalIndex;
                    next.HistoryChanged = historyChanged;
                    next.Usage = usage.Snapshot();
                    next.GuardrailResults = checks.Select(check => check.Snapshot()).ToArray();
                    next.PendingInput = staged.ToArray();
                    next.PendingHandoff = transfer;
                    next.RequiresHandoffInputGuardrails = options.RunHandoffInputGuardrails;
                    try
                    {
                        await (contextual?.SaveAsync(next, request.Context, saveToken)
                            ?? sessionStore.SaveAsync(next, saveToken)).ConfigureAwait(false);
                        session = next;
                        generatedMarkers.Clear();
                        firstResumedWrite = false;
                        break;
                    }
                    catch (AgentSessionVersionMismatchException) when (attempt == 0 && request.ExpectedSessionVersion is null)
                    {
                        await RefreshHistoryAsync(saveToken).ConfigureAwait(false);
                    }
                }

                uncommittedDelivery = false;
                if (applying.Length > 0)
                {
                    if (remote is not null)
                    {
                        await remote.AcceptAsync(owner, saveToken).ConfigureAwait(false);
                    }

                    applying = [];
                }

                if (session.TrimmedItemCount != previousTrim)
                {
                    conversation = AgentSession.Snapshot(session.Conversation);
                    previousResponseId = null;
                }
            }
            catch (Exception ex)
            {
                ex.Data[nameof(AgentRunState<TContext>)] = Snapshot();
                throw;
            }
        }

        async Task<AgentRunResult<TContext>> FinishAsync(AgentRunStatus status, AgentFinalOutput? output = null, string? blocked = null)
        {
            AgentApprovalRequest? approval = null;
            if (status == AgentRunStatus.ApprovalRequired)
            {
                var first = pending[0];
                approval = new(currentAgent.Name, first.ToolName, first.ToolCallId, first.Reason, first.Arguments?.DeepClone(), first.ToolOrigin);
            }
            else if (status == AgentRunStatus.GuardrailTriggered)
            {
                pending.Clear();
                transfer = null;
            }

            if (status == AgentRunStatus.ApprovalRequired && (pause is not null || (state is null && emitAsync is not null)))
            {
                if (!pauseCommitted)
                {
                    try
                    {
                        await SaveAsync().ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        var failed = Snapshot();
                        error.Data[nameof(AgentRunState<TContext>)] = failed with
                        {
                            FailedPause = new(sessionKey, session.Version, session.Conversation.Count, failed.PendingApprovals),
                            PendingApprovals = [],
                        };
                        throw;
                    }
                }

                if (emitAsync is not null)
                {
                    foreach (var item in conversation.Where(item => (item.ItemType is AgentItemTypes.ApprovalRequired or "mcp_approval_request")
                        && pending.Any(call => call.ToolCallId == item.ToolCallId)))
                    {
                        await emitAsync(new AgentStreamEvent(AgentStreamEventTypes.RunItem, item.AgentName, item.ToRunItem(), null, null, item.TimestampUtc)).ConfigureAwait(false);
                    }
                }
            }
            else if (!lastTurnSaved || status is not (AgentRunStatus.MaxTurnsExceeded or AgentRunStatus.Completed))
            {
                await SaveAsync().ConfigureAwait(false);
            }

            if (status == AgentRunStatus.Completed && options.Compaction is not null && options.ModelInputFilterAsync is null
                && options.HandoffHistoryMode == AgentHandoffHistoryMode.PreserveFullHistory)
            {
                // Compact only the acknowledged, retained snapshot. The version check protects concurrent appends.
                ValueTask<AgentSession?> ReloadAsync() => LoadAsync(cancellationToken);
                var retained = await ReloadAsync().ConfigureAwait(false);
                if (retained is null || retained.Version != session.Version || !retained.MatchesHistory(session.Conversation))
                {
                    previousResponseId = null;
                    conversation = AgentSession.Snapshot(retained?.Conversation ?? []);
                }
                else
                {
                    var (replacement, billed, surviving) = await options.Compaction.PrepareAsync(retained, true, options.ReasoningItemIdPolicy,
                        ReloadAsync, cancellationToken).ConfigureAwait(false);
                    usage = usage.Add(billed);
                    if (replacement is not null)
                    {
                        replacement.Usage = usage.Snapshot();
                        await (contextual?.SaveAsync(replacement, request.Context, cancellationToken)
                            ?? sessionStore.SaveAsync(replacement, cancellationToken)).ConfigureAwait(false);
                        previousResponseId = null;
                        conversation = AgentSession.Snapshot(replacement.Conversation);
                    }
                    else if (surviving is not null)
                    {
                        // A stale response chain or run state could reintroduce expired input on resume.
                        previousResponseId = null;
                        conversation = AgentSession.Snapshot(surviving);
                    }
                }
            }

            if (status is not (AgentRunStatus.Completed or AgentRunStatus.Checkpoint))
            {
                string eventName = status switch
                {
                    AgentRunStatus.ApprovalRequired => AgentRuntimeEventNames.ApprovalRequired,
                    AgentRunStatus.MaxTurnsExceeded => AgentRuntimeEventNames.MaxTurnsExceeded,
                    _ => AgentRuntimeEventNames.GuardrailTriggered,
                };
                await ObserveAsync(new AgentRuntimeObservation(eventName, sessionKey, currentAgent.Name)
                {
                    TurnNumber = turns,
                    Status = status,
                    ToolName = approval?.ToolName,
                    ToolCallId = approval?.ToolCallId,
                    Detail = blocked ?? approval?.Reason,
                }, cancellationToken).ConfigureAwait(false);
            }

            await ObserveAsync(new AgentRuntimeObservation(AgentRuntimeEventNames.RunCompleted, sessionKey, currentAgent.Name)
            {
                Status = status,
                Duration = runStart.Elapsed,
                ResponseId = previousResponseId,
            }, cancellationToken).ConfigureAwait(false);
            return new(status, sessionKey, currentAgent, items, conversation, turns, output, approval, blocked, previousResponseId, Snapshot())
            {
                Usage = usage,
                CheckpointReason = checkpointReason,
                GuardrailResults = checks.ToArray(),
            };
        }

        async Task<string?> CheckInputAsync(bool destination, List<AgentConversationItem> input)
        {
            string text = input.LastOrDefault(item => item.Role == "user")?.Text ?? string.Empty;
            stage = "input_guardrail";
            var guardrailOptions = request.InputItems is { Count: > 0 }
                ? options with { InputGuardrailInputFormat = InputGuardrailInputFormat.InputItems }
                : options;
            var verdict = await RunInputGuardrailsAsync(currentAgent, request.Context, sessionKey, text, destination,
                input, items, guardrailOptions, checks, emitAsync, cancellationToken).ConfigureAwait(false);
            stage = null;
            return verdict;
        }

        async Task ApplyTransferAsync()
        {
            if (transfer is null)
            {
                return;
            }

            var handoff = AgentSessionRecovery.ResolveHandoff(currentAgent, transfer);
            var source = currentAgent;
            currentAgent = await ProcessHandoffAsync(source, request.Context, sessionKey, conversation, items, handoff,
                new AgentHandoffRequest<TContext>(handoff.Name, handoff.TargetAgent, transfer.Data, transfer.Text) { CallId = transfer.ToolCallId },
                turns, emitAsync, cancellationToken).ConfigureAwait(false);
            transfer = null;
            afterHandoff = currentAgent == handoff.TargetAgent;
            if (afterHandoff && handoff.HistoryTransformerAsync is not null)
            {
                previousResponseId = null;
            }
        }

        await ObserveAsync(new AgentRuntimeObservation(AgentRuntimeEventNames.RunStarted, sessionKey, currentAgent.Name), cancellationToken).ConfigureAwait(false);
        if (remote is not null)
        {
            owner = await remote.ClaimAsync(cancellationToken).ConfigureAwait(false);
        }

        options.InputQueue?.SetActive(true);
        try
        {
            ValidateOutputHistory();
            if (state is null)
            {
                await SeedInputAsync(request, currentAgent, conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                if (items.Count > 0 && await CheckInputAsync(false, conversation).ConfigureAwait(false) is string blocked)
                {
                    return await FinishAsync(AgentRunStatus.GuardrailTriggered, blocked: blocked).ConfigureAwait(false);
                }

                if (items.Count > 0)
                {
                    await SaveAsync().ConfigureAwait(false);
                }
            }
            else if (!string.IsNullOrWhiteSpace(userInput))
            {
                staged.Add(userInput);
            }

            if (transfer is not null)
            {
                AgentSessionRecovery.ResolveHandoff(currentAgent, transfer);
            }

            if (pending.Count > 0)
            {
                ValidateApprovals(session, currentAgent, pending, conversation, pauseCommitted || (pause is null && session.Version > 0));
                if (conversation.Any(item => OpenAiPersistentReasoning.IsTiming(item.ItemType)))
                {
                    if (turnExecutor is not OpenAiResponsesTurnExecutor<TContext> || options.PreviousResponseId is not null)
                    {
                        throw new InvalidOperationException("Resuming persistent reasoning requires local Responses history.");
                    }

                    OpenAiPersistentReasoning.Validate(currentAgent, true);
                    OpenAiPersistentReasoning.ValidateUpdates(conversation);
                }
                if (request.ApprovalResponses is { Count: > 0 })
                {
                    if (turnExecutor is OpenAiResponsesTurnExecutor<TContext> responses && pending.Any(item => item.ToolOrigin?.Type == ToolOriginType.Mcp))
                    {
                        currentAgent = await responses.AugmentWithRuntimeMcpToolsAsync(
                            new(currentAgent, request.Context, sessionKey, turns, conversation, userInput, previousResponseId, options), cancellationToken).ConfigureAwait(false);
                    }

                    var calls = pending.Select(item => new AgentToolCall<TContext>(item.ToolCallId, item.ToolName, item.Arguments)
                    {
                        ToolType = item.ToolType,
                        ToolOrigin = item.ToolOrigin,
                    }).ToArray();
                    string? blocked;
                    try
                    {
                        blocked = await ProcessToolCallsAsync(currentAgent, request.Context, session, conversation, items, checks, pending,
                            calls, request.ApprovalResponses, options, PersistAsync, emitAsync, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        error.Data[nameof(AgentRunState<TContext>)] = Snapshot();
                        throw;
                    }
                    if (blocked is not null)
                    {
                        return await FinishAsync(AgentRunStatus.GuardrailTriggered, blocked: blocked).ConfigureAwait(false);
                    }
                }

                if (pending.Count > 0)
                {
                    return await FinishAsync(AgentRunStatus.ApprovalRequired).ConfigureAwait(false);
                }
            }

            if (transfer is not null)
            {
                await ApplyTransferAsync().ConfigureAwait(false);
                await SaveAsync().ConfigureAwait(false);
            }

            while (turns < request.MaxTurns)
            {
                cancellationToken.ThrowIfCancellationRequested();
                applying = remote is not null
                    ? await remote.ReserveAsync(owner, cancellationToken).ConfigureAwait(false)
                    : options.InputQueue?.Drain() ?? [];
                staged.AddRange(applying);

                bool addingInput = renew || staged.Count > 0;
                if (addingInput)
                {
                    int inputStart = conversation.Count;
                    if (renew)
                    {
                        renewalIndex = inputStart;
                        await AppendItemAsync(new AgentRunItem("configuration_update", "system", currentAgent.Name)
                        {
                            Data = OpenAiPersistentReasoning.Renewal(),
                        }, conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                        renew = false;
                    }

                    foreach (string message in staged)
                    {
                        await AppendItemAsync(new AgentRunItem(AgentItemTypes.UserInput, "user", currentAgent.Name) { Text = message },
                            conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                    }

                    userInput = staged.LastOrDefault();
                    staged.Clear();
                    var checkedInput = renewalIndex is null ? conversation : conversation.GetRange(inputStart, conversation.Count - inputStart);
                    if (await CheckInputAsync(false, checkedInput).ConfigureAwait(false) is string stopped)
                    {
                        if (renewalIndex is not null)
                        {
                            conversation.RemoveRange(inputStart, conversation.Count - inputStart);
                            renewalIndex = session.RenewalIndex;
                        }

                        return await FinishAsync(AgentRunStatus.GuardrailTriggered, blocked: stopped).ConfigureAwait(false);
                    }
                }

                ValidateOutputHistory();
                AgentTurnRequest<TContext> turnRequest = new(currentAgent, request.Context, sessionKey, turns + 1,
                    conversation.AsReadOnly(), userInput, previousResponseId, options);
                if (renewalIndex is int update)
                {
                    // Persistent reasoning always replays local history, including after steering.
                    previousResponseId = null;
                    turnRequest = turnRequest with { PreviousResponseId = null };
                    turnRequest = await OpenAiPersistentReasoning.PrepareRenewalAsync(turnRequest, update, cancellationToken).ConfigureAwait(false);
                }

                if (addingInput || (renewalIndex is not null && session.RenewalIndex is null))
                {
                    await SaveAsync().ConfigureAwait(false);
                    if (renewalIndex is null)
                    {
                        turnRequest = turnRequest with { Conversation = conversation.AsReadOnly(), PreviousResponseId = previousResponseId };
                    }
                }

                if (afterHandoff && options.RunHandoffInputGuardrails && currentAgent.InputGuardrails.Count > 0)
                {
                    if (externalHistory || currentAgent.ModelSettings.ContainsKey("conversation"))
                    {
                        throw new InvalidOperationException("Destination input guardrails require local conversation history.");
                    }

                    var prepared = await OpenAiResponsesRequestMapper.PrepareConversationAsync(turnRequest, options, cancellationToken).ConfigureAwait(false);
                    if (await CheckInputAsync(true, prepared.ToList()).ConfigureAwait(false) is string rejected)
                    {
                        return await FinishAsync(AgentRunStatus.GuardrailTriggered, blocked: rejected).ConfigureAwait(false);
                    }

                    turnRequest = turnRequest with
                    {
                        Conversation = prepared,
                        Options = options with { ModelInputFilterAsync = null, HandoffHistoryMode = AgentHandoffHistoryMode.PreserveFullHistory },
                    };
                }

                afterHandoff = false;
                lastTurnSaved = false;
                turns++;
                Stopwatch turnStart = Stopwatch.StartNew();
                bool streaming = emitAsync is not null && turnExecutor is IStreamingAgentTurnExecutor<TContext>;
                stage = "model";
                HashSet<string> emittedCalls = new(StringComparer.Ordinal);
                ValueTask ForwardAsync(AgentStreamEvent evt)
                {
                    if (evt.Item is { ItemType: AgentItemTypes.ToolCall, ToolCallId: string id })
                    {
                        if (completedCalls.ContainsKey(id) || !emittedCalls.Add(id))
                        {
                            return ValueTask.CompletedTask;
                        }
                    }

                    return emitAsync!(evt);
                }

                AgentTurnResponse<TContext> turnResponse;
                using (var steering = (options.InputQueue is not null || remote is not null) && currentAgent.HostedMcpTools.Count == 0 && currentAgent.HostedTools.Count == 0
                    && previousResponseId is null && !currentAgent.ModelSettings.ContainsKey("conversation")
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null)
                {
                    using var watch = remote is not null && steering is not null
                        ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
                    if (watch is not null)
                    {
                        await remote!.BeginRequestAsync(owner, cancellationToken).ConfigureAwait(false);
                    }

                    Task? monitor = watch is null ? null : remote!.WatchAsync(owner, steering!, watch.Token);
                    options.InputQueue?.SetModelCall(steering);
                    var token = steering?.Token ?? cancellationToken;
                    bool dispatched = false;
                    try
                    {
                        await ObserveAsync(new AgentRuntimeObservation(AgentRuntimeEventNames.TurnStarted, sessionKey, currentAgent.Name)
                        {
                            TurnNumber = turns,
                        }, cancellationToken).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (streaming)
                        {
                            // Responses checks the actual filtered payload immediately before dispatch.
                            if (turnExecutor is OpenAiResponsesTurnExecutor<TContext>)
                            {
                                turnRequest = turnRequest with { OnFunctionOutputDispatch = () => uncommittedDelivery = true };
                            }
                            else
                            {
                                uncommittedDelivery = (turnRequest.PreviousResponseId is not null || currentAgent.ModelSettings.GetValueOrDefault("conversation") is not null)
                                    && turnRequest.Conversation.Any(item => item.ItemType is AgentItemTypes.ToolOutput or AgentItemTypes.ApprovalRejected);
                            }
                        }

                        dispatched = true;
                        turnResponse = await ExecuteModelAsync(turnExecutor, turnRequest, streaming ? ForwardAsync : null, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException) when (steering?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
                    {
                        if (dispatched)
                        {
                            usage = usage.Add(new AgentUsage { Requests = 1 });
                            if (renewalIndex is not null)
                            {
                                await SaveAsync().ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            turns--;
                        }

                        continue;
                    }
                    finally
                    {
                        options.InputQueue?.SetModelCall(null);
                        if (watch is not null)
                        {
                            await watch.CancelAsync().ConfigureAwait(false);
                            await monitor!.ConfigureAwait(false);
                        }
                    }
                }

                stage = null;
                bool renewedTurn = renewalIndex is not null;
                renewalIndex = null;
                checkpointReason = null;
                currentAgent = turnResponse.EffectiveAgent ?? currentAgent;
                usage = usage.Add(turnResponse.Usage);
                string? priorId = previousResponseId;
                previousResponseId = OpenAiResponsesResponseMapper.NormalizeId(turnResponse.ResponseId) ?? previousResponseId;
                await ObserveAsync(new AgentRuntimeObservation(AgentRuntimeEventNames.TurnCompleted, sessionKey, currentAgent.Name)
                {
                    TurnNumber = turns,
                    ResponseId = turnResponse.ResponseId,
                    Duration = turnStart.Elapsed,
                }, cancellationToken).ConfigureAwait(false);

                async Task AppendModelItemsAsync()
                {
                    foreach (var item in turnResponse.Items ?? [])
                    {
                        await AppendItemAsync(item, conversation, items, streaming ? null : emitAsync, cancellationToken).ConfigureAwait(false);
                        if (item.ItemType == "compaction")
                        {
                            generatedMarkers.Add(conversation[^1]);
                        }
                    }
                }

                bool needsAnswer = turnResponse.ToolCalls.Count == 0 && turnResponse.Handoffs.Count == 0
                    && !turnResponse.ContinueTurn && turnResponse.CheckpointReason is null;
                if (needsAnswer && (turnResponse.FinalOutput is not null || (currentAgent.OutputContract is not null && options.InvalidOutputHandlerAsync is not null)))
                {
                    AgentFinalOutput output = turnResponse.FinalOutput ?? new();
                    if (currentAgent.OutputContract is { } contract && options.InvalidOutputHandlerAsync is not null)
                    {
                        if (AgentSchema.ReadOutput(output, contract) is { } parsed)
                        {
                            output = parsed;
                        }
                        else
                        {
                            var replacement = await options.InvalidOutputHandlerAsync(output, cancellationToken).ConfigureAwait(false);
                            output = AgentSchema.ReadOutput(replacement, contract)
                                ?? throw new InvalidOperationException("The replacement does not match the output contract.");
                            turnResponse = turnResponse with { Items = [] };
                            previousResponseId = priorId;
                        }
                    }

                    stage = "output_guardrail";
                    string? blocked = await RunOutputGuardrailsAsync(currentAgent, request.Context, sessionKey, output, conversation, items,
                        options, checks, emitAsync, cancellationToken).ConfigureAwait(false);
                    stage = null;
                    if (blocked is not null)
                    {
                        previousResponseId = priorId;
                        if (options.OutputGuardrailBlockedMessage is string placeholder)
                        {
                            await AppendItemAsync(new AgentRunItem(AgentItemTypes.MessageOutput, "assistant", currentAgent.Name) { Text = placeholder },
                                conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                        }

                        return await FinishAsync(AgentRunStatus.GuardrailTriggered, blocked: blocked).ConfigureAwait(false);
                    }

                    await AppendModelItemsAsync().ConfigureAwait(false);

                    await AppendItemAsync(new AgentRunItem(AgentItemTypes.FinalOutput, "assistant", currentAgent.Name)
                    {
                        Text = output.Text,
                        Data = output.StructuredValue,
                    }, conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                    if (renewedTurn && remote is not null && turns < request.MaxTurns)
                    {
                        // Preserve the verified answer even if the following queue read fails.
                        await SaveAsync().ConfigureAwait(false);
                        lastTurnSaved = true;
                    }

                    if (turns < request.MaxTurns && (options.InputQueue?.PendingInput.Count > 0
                        || (remote is not null && (await remote.InspectAsync(cancellationToken).ConfigureAwait(false)).Pending.Count > 0)))
                    {
                        if (!lastTurnSaved)
                        {
                            await SaveAsync().ConfigureAwait(false);
                        }

                        continue;
                    }

                    return await FinishAsync(AgentRunStatus.Completed, output).ConfigureAwait(false);
                }

                await AppendModelItemsAsync().ConfigureAwait(false);

                if (turnResponse.CheckpointReason is not null)
                {
                    checkpointReason = turnResponse.CheckpointReason;
                    return await FinishAsync(AgentRunStatus.Checkpoint).ConfigureAwait(false);
                }

                if (turnResponse.Handoffs.FirstOrDefault() is { } handoff)
                {
                    transfer = new AgentConversationItem(AgentItemTypes.HandoffRequested, "assistant", handoff.TargetAgent.Name)
                    {
                        Name = handoff.HandoffName,
                        Data = handoff.Arguments?.DeepClone(),
                        Text = handoff.Reason,
                        ToolCallId = handoff.CallId,
                    };
                }

                if (turnResponse.ToolCalls.Count > 0)
                {
                    var fresh = SelectNewCalls(currentAgent, turnResponse.ToolCalls, completedCalls);
                    int before = conversation.Count;
                    void TrackPublication(bool published)
                        => checkpointReason = published ? null : OpenAiPersistentReasoning.Unrecoverable;

                    string? blocked;
                    try
                    {
                        blocked = await ProcessToolCallsAsync(currentAgent, request.Context, session, conversation, items, checks, pending,
                            fresh, null, options, PersistAsync, emitAsync is null ? null :
                                evt => (evt.Item is { ItemType: AgentItemTypes.ToolCall, ToolCallId: string id } && emittedCalls.Contains(id))
                                    || (state is null && evt.Item?.ItemType is AgentItemTypes.ApprovalRequired or "mcp_approval_request")
                                    ? ValueTask.CompletedTask : emitAsync(evt), cancellationToken,
                            renewedTurn ? TrackPublication : null).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        // A later invocation can fail after an earlier sibling committed its output.
                        int last = conversation.FindLastIndex(item => item.ItemType == AgentItemTypes.ToolOutput);
                        if (last >= before || checkpointReason == OpenAiPersistentReasoning.Unrecoverable)
                        {
                            last = Math.Max(last, before - 1);
                            conversation.RemoveRange(last + 1, conversation.Count - last - 1);
                            transfer = null;
                            previousResponseId = priorId;
                            pending.RemoveAll(call => !conversation.Any(item => item.ToolCallId == call.ToolCallId));
                            try
                            {
                                await PersistAsync(CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception saveError)
                            {
                                error.Data[nameof(AgentRunState<TContext>)] = AgentRunFailure.GetState<TContext>(saveError);
                            }
                        }

                        throw;
                    }

                    foreach (var call in conversation.Skip(before).Where(item => item.ItemType == AgentItemTypes.ToolCall && item.ToolCallId is not null))
                    {
                        completedCalls[call.ToolCallId!] = call;
                    }

                    if (blocked is not null)
                    {
                        if (checkpointReason == OpenAiPersistentReasoning.Unrecoverable)
                        {
                            previousResponseId = priorId;
                            conversation = AgentSession.PruneOrphans(conversation);
                        }

                        return await FinishAsync(AgentRunStatus.GuardrailTriggered, blocked: blocked).ConfigureAwait(false);
                    }

                    if (pending.Count > 0)
                    {
                        return await FinishAsync(AgentRunStatus.ApprovalRequired).ConfigureAwait(false);
                    }
                }
                else if (transfer is null && !turnResponse.ContinueTurn)
                {
                    throw new InvalidOperationException($"Turn {turns} for agent '{currentAgent.Name}' produced neither a final output nor actionable tool calls/handoffs.");
                }

                try
                {
                    await ApplyTransferAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (turnResponse.ToolCalls.Count > 0)
                {
                    // A handoff filter may already have replaced or removed the tool results.
                    conversation = AgentSession.PruneOrphans(conversation);
                    transfer = null;
                    previousResponseId = priorId;
                    await PersistAsync(CancellationToken.None).ConfigureAwait(false);
                    throw;
                }

                await PersistAsync(turnResponse.ToolCalls.Count > 0 ? CancellationToken.None : cancellationToken).ConfigureAwait(false);
                lastTurnSaved = true;
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (options.MaxTurnsHandlerAsync is not null && await options.MaxTurnsHandlerAsync(Snapshot(), cancellationToken).ConfigureAwait(false) is { } fallback)
            {
                lastTurnSaved = false;
                stage = "output_guardrail";
                string? blocked = await RunOutputGuardrailsAsync(currentAgent, request.Context, sessionKey, fallback, conversation, items,
                    options, checks, emitAsync, cancellationToken).ConfigureAwait(false);
                stage = null;
                if (blocked is not null)
                {
                    return await FinishAsync(AgentRunStatus.GuardrailTriggered, blocked: blocked).ConfigureAwait(false);
                }

                await AppendItemAsync(new AgentRunItem(AgentItemTypes.FinalOutput, "assistant", currentAgent.Name)
                {
                    Text = fallback.Text,
                    Data = fallback.StructuredValue,
                }, conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                return await FinishAsync(AgentRunStatus.Completed, fallback).ConfigureAwait(false);
            }

            return await FinishAsync(AgentRunStatus.MaxTurnsExceeded).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (uncommittedDelivery && cancellationToken.IsCancellationRequested)
        {
            // Server history may already include the output. Never send it again from the prior checkpoint.
            checkpointReason = OpenAiPersistentReasoning.Unrecoverable;
            await PersistAsync(CancellationToken.None).ConfigureAwait(false);
            error.Data[nameof(AgentRunState<TContext>)] = Snapshot();
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is OpenAiResponseException failure)
            {
                failure.Usage = usage.Add(failure.Usage);
            }

            if (emitAsync is not null && stage is not null)
            {
                ex.Data[nameof(AgentRunFailure)] = stage;
            }

            if (ex.Data[nameof(AgentUsage)] is AgentUsage reported)
            {
                ex.Data[nameof(AgentUsage)] = usage.Add(reported);
            }
            else
            {
                ex.Data[nameof(AgentUsage)] = stage == "model" ? usage.Add(new AgentUsage { Requests = 1 }) : usage;
            }

            ex.Data[nameof(GuardrailResult)] = checks.ToArray();
            await ObserveAsync(new AgentRuntimeObservation(AgentRuntimeEventNames.RunFailed, sessionKey, currentAgent.Name)
            {
                Duration = runStart.Elapsed,
                Exception = ex,
                Detail = ex.GetType().Name,
            }, cancellationToken).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (remote is not null)
            {
                await remote.ReleaseAsync(owner).ConfigureAwait(false);
            }

            options.InputQueue?.Restore(applying);
            options.InputQueue?.SetActive(false);
        }
    }

    private static IReadOnlyList<AgentToolCall<TContext>> SelectNewCalls<TContext>(
        Agent<TContext> agent,
        IReadOnlyList<AgentToolCall<TContext>> calls,
        Dictionary<string, AgentConversationItem> completed)
    {
        Dictionary<string, AgentToolCall<TContext>> fresh = new(StringComparer.Ordinal);
        foreach (var call in calls)
        {
            if (completed.TryGetValue(call.CallId, out var previous))
            {
                if (previous.AgentName != agent.Name || previous.Name != call.ToolName || previous.ToolOrigin?.ProgramCallId != call.ToolOrigin?.ProgramCallId
                    || !System.Text.Json.Nodes.JsonNode.DeepEquals(previous.Data, call.Arguments))
                {
                    throw new InvalidOperationException("A completed tool call identifier was reused for a different invocation.");
                }

                continue;
            }

            if (!fresh.TryAdd(call.CallId, call))
            {
                var sibling = fresh[call.CallId];
                if (call.ToolName != sibling.ToolName || call.ToolOrigin != sibling.ToolOrigin
                    || call.RequiresApproval != sibling.RequiresApproval || !System.Text.Json.Nodes.JsonNode.DeepEquals(call.Arguments, sibling.Arguments))
                {
                    throw new InvalidOperationException("Conflicting tool calls share an identifier.");
                }
            }
        }

        return fresh.Values.ToArray();
    }

    private static void ValidateApprovals<TContext>(AgentSession session, Agent<TContext> agent,
        IReadOnlyList<AgentPendingApproval<TContext>> pending, IReadOnlyList<AgentConversationItem> conversation, bool checkPersisted)
    {
        foreach (var approval in pending)
        {
            if (approval.ToolType == "hosted_mcp")
            {
                AgentSessionRecovery.ValidateHostedRecipient(agent, approval.ToolName, approval.ToolOrigin);
            }

            var item = conversation.LastOrDefault(item => item.ToolCallId == approval.ToolCallId
                && item.ItemType is AgentItemTypes.ToolCall or "mcp_approval_request");
            var persisted = session.PendingApprovals.SingleOrDefault(call => call.ToolCallId == approval.ToolCallId);
            if (item is null || item.AgentName != agent.Name || item.Name != approval.ToolName || item.ToolOrigin != approval.ToolOrigin
                || !System.Text.Json.Nodes.JsonNode.DeepEquals(item.Data, approval.Arguments)
                || (checkPersisted && (session.CurrentAgentName != agent.Name || persisted is null || persisted.ToolName != approval.ToolName
                    || persisted.InvocationStarted != approval.InvocationStarted || persisted.ToolOrigin != approval.ToolOrigin || persisted.ToolType != approval.ToolType
                    || !System.Text.Json.Nodes.JsonNode.DeepEquals(persisted.Arguments, approval.Arguments))))
            {
                throw new InvalidOperationException("The approval does not match the pending invocation.");
            }
        }
    }

    private ValueTask ObserveAsync(AgentRuntimeObservation observation, CancellationToken cancellationToken)
        => observer.ObserveAsync(observation, cancellationToken);

    private static void UpdateSession<TContext>(
        AgentSession session,
        IReadOnlyList<AgentConversationItem> conversation,
        string currentAgentName,
        string? responseId,
        int turns,
        IReadOnlyList<AgentPendingApproval<TContext>> pendingApprovals)
    {
        session.Conversation = conversation.ToList();
        session.CurrentAgentName = currentAgentName;
        session.LastResponseId = responseId;
        session.TurnsExecuted = turns;
        session.PendingApprovals = pendingApprovals
            .Select(item => new AgentSessionPendingApproval(item.ToolName, item.ToolCallId, item.Arguments?.DeepClone(), item.Reason, item.ToolType, item.ToolOrigin) { InvocationStarted = item.InvocationStarted })
            .ToList();
        session.UpdatedUtc = DateTimeOffset.UtcNow;
    }

    private static string GetToolTypeFromOrigin(ToolOrigin? toolOrigin)
        => toolOrigin?.Type switch
        {
            ToolOriginType.Mcp => "mcp",
            ToolOriginType.AgentAsTool => "agent_as_tool",
            _ => "function",
        };
}
