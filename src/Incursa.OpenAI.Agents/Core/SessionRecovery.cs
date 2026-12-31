namespace Incursa.OpenAI.Agents;

/// <summary>Helper methods for resuming runs from persisted session state.</summary>
public static class AgentSessionRecovery
{
    /// <summary>Gets whether the session has any pending tool approvals.</summary>
    /// <param name="session">Session to inspect.</param>
    /// <returns><see langword="true"/> when there are pending approvals.</returns>
    public static bool RequiresApproval(this AgentSession session)
        => session.PendingApprovals.Count > 0;

    /// <summary>
    /// Maps a persisted session into a runnable state object for the current agent.
    /// </summary>
    /// <param name="session">The stored session.</param>
    /// <param name="currentAgent">Agent to resume execution with.</param>
    /// <typeparam name="TContext">Context type.</typeparam>
    /// <returns>An <see cref="AgentRunState{TContext}"/> that represents this session state.</returns>
    public static AgentRunState<TContext> ToRunState<TContext>(this AgentSession session, Agent<TContext> currentAgent)
    {
        if (session.CurrentAgentName is string owner)
        {
            HashSet<Agent<TContext>> visited = [];
            Queue<Agent<TContext>> targets = new([currentAgent]);
            while (targets.TryDequeue(out var candidate))
            {
                if (visited.Add(candidate))
                {
                    foreach (var handoff in candidate.Handoffs)
                    {
                        targets.Enqueue(handoff.TargetAgent);
                    }
                }
            }

            currentAgent = visited.Where(agent => agent.Name == owner).ToArray() switch
            {
                [var match] => match,
                [] => throw new InvalidOperationException("The saved agent is unavailable."),
                _ => throw new InvalidOperationException("Ambiguous handoff destination. Use unique agent names for persisted runs."),
            };
        }

        if (session.PendingHandoff is { } transfer)
        {
            ResolveHandoff(currentAgent, transfer);
        }

        foreach (var approval in session.PendingApprovals.Where(item => item.ToolType == "hosted_mcp"))
        {
            ValidateHostedRecipient(currentAgent, approval.ToolName, approval.ToolOrigin);
        }

        session = session.Clone();
        return new(
            session.SessionKey,
            currentAgent,
            session.Conversation,
            session.TurnsExecuted,
            session.LastResponseId,
            session.PendingApprovals.Select(item => new AgentPendingApproval<TContext>(
                currentAgent,
                item.ToolName,
                item.ToolCallId,
                item.Arguments?.DeepClone(),
                item.Reason,
                item.ToolType,
                item.ToolOrigin) { InvocationStarted = item.InvocationStarted }).ToArray())
        {
            Usage = session.Usage,
            MaxTurns = session.MaxTurns,
            CheckpointReason = session.CheckpointReason,
            RenewalIndex = session.RenewalIndex,
            HistoryChanged = session.HistoryChanged,
            GuardrailResults = session.GuardrailResults,
            PendingInput = session.PendingInput,
            PendingHandoff = session.PendingHandoff,
            RequiresHandoffInputGuardrails = session.RequiresHandoffInputGuardrails,
        };
    }

    internal static void ValidateHostedRecipient<TContext>(Agent<TContext> agent, string toolName, ToolOrigin? origin)
    {
        if (origin?.McpServerName is not string label
            || agent.HostedMcpTools.SingleOrDefault(server => server.ServerLabel == label) is not { } server
            || origin.RecipientId != McpRecipient.Id(server.ServerUrl, server.ConnectorId, toolName))
        {
            throw new InvalidOperationException("Hosted MCP approval recipient has changed.");
        }
    }

    internal static AgentHandoff<TContext> ResolveHandoff<TContext>(Agent<TContext> agent, AgentConversationItem transfer)
        => agent.Handoffs.Where(item => item.Name == transfer.Name && item.TargetAgent.Name == transfer.AgentName).ToArray() switch
        {
            [var match] => match,
            [] => throw new InvalidOperationException("The requested handoff target is unavailable."),
            _ => throw new InvalidOperationException("Ambiguous handoff destination. Use unique handoff and agent names."),
        };

    /// <summary>
    /// Creates a resume request that indicates a previously blocked tool call was approved.
    /// </summary>
    /// <param name="session">Session containing pending approval data.</param>
    /// <param name="currentAgent">Agent handling the resumed run.</param>
    /// <param name="context">Runtime context.</param>
    /// <param name="toolCallId">Tool call identifier to resume.</param>
    /// <typeparam name="TContext">Context type.</typeparam>
    /// <returns>A run request prepared for the resumed approval.</returns>
    public static AgentRunRequest<TContext> ResumeApproved<TContext>(
        this AgentSession session,
        Agent<TContext> currentAgent,
        TContext context,
        string toolCallId)
        => ResumeApproved(session, currentAgent, context, toolCallId, null, null);

    /// <summary>
    /// Creates a resume request that indicates a previously blocked tool call was approved.
    /// </summary>
    /// <param name="session">Session containing pending approval data.</param>
    /// <param name="currentAgent">Agent handling the resumed run.</param>
    /// <param name="context">Runtime context.</param>
    /// <param name="toolCallId">Tool call identifier to resume.</param>
    /// <param name="maxTurns">Optional override for maximum turns in the resumed run.</param>
    /// <typeparam name="TContext">Context type.</typeparam>
    /// <returns>A run request prepared for the resumed approval.</returns>
    public static AgentRunRequest<TContext> ResumeApproved<TContext>(
        this AgentSession session,
        Agent<TContext> currentAgent,
        TContext context,
        string toolCallId,
        int? maxTurns)
        => ResumeApproved(session, currentAgent, context, toolCallId, maxTurns, null);

    /// <summary>
    /// Creates a resume request that indicates a previously blocked tool call was approved.
    /// </summary>
    /// <param name="session">Session containing pending approval data.</param>
    /// <param name="currentAgent">Agent handling the resumed run.</param>
    /// <param name="context">Runtime context.</param>
    /// <param name="toolCallId">Tool call identifier to resume.</param>
    /// <param name="maxTurns">Optional override for maximum turns in the resumed run.</param>
    /// <param name="options">Optional run options.</param>
    /// <typeparam name="TContext">Context type.</typeparam>
    /// <returns>A run request prepared for the resumed approval.</returns>
    public static AgentRunRequest<TContext> ResumeApproved<TContext>(
        this AgentSession session,
        Agent<TContext> currentAgent,
        TContext context,
        string toolCallId,
        int? maxTurns,
        AgentRunOptions<TContext>? options)
        => AgentRunRequest<TContext>
            .ResumeApproved(session.ToRunState(currentAgent), context, toolCallId, maxTurns, options)
            .WithExpectedSessionVersion(session.Version);

    /// <summary>
    /// Creates a resume request that indicates a previously blocked tool call was rejected.
    /// </summary>
    /// <param name="session">Session containing pending approval data.</param>
    /// <param name="currentAgent">Agent handling the resumed run.</param>
    /// <param name="context">Runtime context.</param>
    /// <param name="toolCallId">Tool call identifier to resume.</param>
    /// <typeparam name="TContext">Context type.</typeparam>
    /// <returns>A run request prepared for the resumed rejection.</returns>
    public static AgentRunRequest<TContext> ResumeRejected<TContext>(
        this AgentSession session,
        Agent<TContext> currentAgent,
        TContext context,
        string toolCallId)
        => ResumeRejected(session, currentAgent, context, toolCallId, null, null, null);

    /// <summary>
    /// Creates a resume request that indicates a previously blocked tool call was rejected.
    /// </summary>
    /// <param name="session">Session containing pending approval data.</param>
    /// <param name="currentAgent">Agent handling the resumed run.</param>
    /// <param name="context">Runtime context.</param>
    /// <param name="toolCallId">Tool call identifier to resume.</param>
    /// <param name="reason">Optional rejection reason.</param>
    /// <typeparam name="TContext">Context type.</typeparam>
    /// <returns>A run request prepared for the resumed rejection.</returns>
    public static AgentRunRequest<TContext> ResumeRejected<TContext>(
        this AgentSession session,
        Agent<TContext> currentAgent,
        TContext context,
        string toolCallId,
        string? reason)
        => ResumeRejected(session, currentAgent, context, toolCallId, reason, null, null);

    /// <summary>
    /// Creates a resume request that indicates a previously blocked tool call was rejected.
    /// </summary>
    /// <param name="session">Session containing pending approval data.</param>
    /// <param name="currentAgent">Agent handling the resumed run.</param>
    /// <param name="context">Runtime context.</param>
    /// <param name="toolCallId">Tool call identifier to resume.</param>
    /// <param name="reason">Optional rejection reason.</param>
    /// <param name="maxTurns">Optional override for maximum turns in the resumed run.</param>
    /// <typeparam name="TContext">Context type.</typeparam>
    /// <returns>A run request prepared for the resumed rejection.</returns>
    public static AgentRunRequest<TContext> ResumeRejected<TContext>(
        this AgentSession session,
        Agent<TContext> currentAgent,
        TContext context,
        string toolCallId,
        string? reason,
        int? maxTurns)
        => ResumeRejected(session, currentAgent, context, toolCallId, reason, maxTurns, null);

    /// <summary>
    /// Creates a resume request that indicates a previously blocked tool call was rejected.
    /// </summary>
    /// <param name="session">Session containing pending approval data.</param>
    /// <param name="currentAgent">Agent handling the resumed run.</param>
    /// <param name="context">Runtime context.</param>
    /// <param name="toolCallId">Tool call identifier to resume.</param>
    /// <param name="reason">Optional rejection reason.</param>
    /// <param name="maxTurns">Optional override for maximum turns in the resumed run.</param>
    /// <param name="options">Optional run options.</param>
    /// <typeparam name="TContext">Context type.</typeparam>
    /// <returns>A run request prepared for the resumed rejection.</returns>
    public static AgentRunRequest<TContext> ResumeRejected<TContext>(
        this AgentSession session,
        Agent<TContext> currentAgent,
        TContext context,
        string toolCallId,
        string? reason,
        int? maxTurns,
        AgentRunOptions<TContext>? options)
        => AgentRunRequest<TContext>
            .ResumeRejected(session.ToRunState(currentAgent), context, toolCallId, reason, maxTurns, options)
            .WithExpectedSessionVersion(session.Version);
}

// A failed save can leave either the predecessor or the whole approval batch in the store.
internal sealed record UnconfirmedPause<TContext>(
    string SessionKey, long Version, int HistoryCount, IReadOnlyList<AgentPendingApproval<TContext>> Approvals)
{
    internal bool WasCommitted(AgentSession session, AgentRunState<TContext> state)
    {
        if (session.SessionKey == SessionKey && state.SessionKey == SessionKey && Approvals.Count > 0)
        {
            if (session.PendingApprovals.Count == Approvals.Count && session.MatchesHistory(state.Conversation))
            {
                return true;
            }

            if (session.Version == Version && session.Conversation.Count == HistoryCount
                && session.PendingApprovals.Count == 0 && AgentSession.StartsWith(state.Conversation, session.Conversation))
            {
                return false;
            }
        }

        throw new InvalidOperationException("The failed approval write no longer matches the original session.");
    }
}
