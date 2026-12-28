namespace Incursa.OpenAI.Agents;

/// <summary>
/// Coordinates agent turns, approvals, guardrails, and session persistence.
/// </summary>

public sealed partial class AgentRunner
{
    private static async Task SeedInputAsync<TContext>(
        AgentRunRequest<TContext> request,
        Agent<TContext> currentAgent,
        List<AgentConversationItem> conversation,
        List<AgentRunItem> items,
        Func<AgentStreamEvent, ValueTask>? emitAsync,
        CancellationToken cancellationToken)
    {
        if (request.InputItems is { Count: > 0 })
        {
            foreach (AgentConversationItem item in request.InputItems)
            {
                await AppendItemAsync(item.ToRunItem(), conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(request.UserInput))
        {
            return;
        }

        await AppendItemAsync(
            new AgentRunItem(AgentItemTypes.UserInput, "user", currentAgent.Name) { Text = request.UserInput, TimestampUtc = DateTimeOffset.UtcNow },
            conversation,
            items,
            emitAsync,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> RunInputGuardrailsAsync<TContext>(
        Agent<TContext> agent,
        TContext context,
        string sessionKey,
        string userInput,
        bool handoff,
        List<AgentConversationItem> conversation,
        List<AgentRunItem> items,
        AgentRunOptions<TContext> options,
        List<GuardrailResult> checks,
        Func<AgentStreamEvent, ValueTask>? emitAsync,
        CancellationToken cancellationToken)
    {
        foreach (IInputGuardrail<TContext> guardrail in handoff ? agent.InputGuardrails : GetInputGuardrails(agent, options))
        {
            GuardrailResult result = await guardrail.EvaluateAsync(new GuardrailContext<TContext>(agent, context, sessionKey, userInput, conversation.AsReadOnly())
            {
                Input = handoff || conversation.Count != 1 || conversation[0].ItemType != AgentItemTypes.UserInput
                    || options.InputGuardrailInputFormat == InputGuardrailInputFormat.InputItems
                    || (options.InputGuardrailInputFormat is null && emitAsync is not null)
                    ? conversation.AsReadOnly() : userInput,
            }, cancellationToken).ConfigureAwait(false);
            checks.Add(result.Snapshot());
            if (result.TripwireTriggered)
            {
                var message = result.Reason ?? "Input guardrail triggered.";
                await AppendItemAsync(new AgentRunItem(AgentItemTypes.GuardrailTripwire, "system", agent.Name) { Text = message, TimestampUtc = DateTimeOffset.UtcNow }, conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                return message;
            }
        }

        return null;
    }

    private static async Task<string?> RunOutputGuardrailsAsync<TContext>(
        Agent<TContext> agent,
        TContext context,
        string sessionKey,
        AgentFinalOutput output,
        List<AgentConversationItem> conversation,
        List<AgentRunItem> items,
        AgentRunOptions<TContext> options,
        List<GuardrailResult> checks,
        Func<AgentStreamEvent, ValueTask>? emitAsync,
        CancellationToken cancellationToken)
    {
        int firstCheck = checks.Count;
        foreach (IOutputGuardrail<TContext> guardrail in GetOutputGuardrails(agent, options))
        {
            GuardrailResult result = await guardrail.EvaluateAsync(new OutputGuardrailContext<TContext>(agent, context, sessionKey, output, conversation.AsReadOnly()), cancellationToken).ConfigureAwait(false);
            checks.Add(result.Snapshot());
            if (result.TripwireTriggered)
            {
                // A guardrail may have included the rejected output in its diagnostics.
                for (int i = firstCheck; i < checks.Count; i++)
                {
                    checks[i] = new GuardrailResult(checks[i].TripwireTriggered);
                }

                await AppendItemAsync(new AgentRunItem(AgentItemTypes.GuardrailTripwire, "system", agent.Name)
                {
                    Text = "Output guardrail triggered.",
                    TimestampUtc = DateTimeOffset.UtcNow,
                }, conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                return result.Reason ?? "Output guardrail triggered.";
            }
        }

        return null;
    }

    private async Task<Agent<TContext>> ProcessHandoffAsync<TContext>(
        Agent<TContext> currentAgent,
        TContext context,
        string sessionKey,
        List<AgentConversationItem> conversation,
        List<AgentRunItem> items,
        AgentHandoffRequest<TContext> request,
        int turns,
        Func<AgentStreamEvent, ValueTask>? emitAsync,
        CancellationToken cancellationToken)
    {
        AgentHandoff<TContext> handoff = currentAgent.Handoffs.FirstOrDefault(item => string.Equals(item.Name, request.HandoffName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Handoff '{request.HandoffName}' was requested but not found on agent '{currentAgent.Name}'.");

        await AppendItemAsync(
            new AgentRunItem(AgentItemTypes.HandoffRequested, "assistant", currentAgent.Name, handoff.Name, request.Reason, request.CallId, request.Arguments, null, DateTimeOffset.UtcNow),
            conversation,
            items,
            emitAsync,
            cancellationToken).ConfigureAwait(false);

        if (handoff.OnHandoffAsync is not null)
        {
            try
            {
                await handoff.OnHandoffAsync(new AgentHandoffInvocation<TContext>(currentAgent, handoff.TargetAgent, context, sessionKey, request.Arguments, conversation.AsReadOnly()), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && handoff.FailureErrorFormatter is not null)
            {
                await AppendItemAsync(new AgentRunItem(AgentItemTypes.ToolOutput, "tool", currentAgent.Name)
                {
                    Text = handoff.FailureErrorFormatter(ex),
                    Name = handoff.Name,
                    ToolCallId = request.CallId,
                }, conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                return currentAgent;
            }
        }

        if (handoff.HistoryTransformerAsync is not null)
        {
            IReadOnlyList<AgentConversationItem> transformed = await handoff.HistoryTransformerAsync(new AgentHandoffHistoryContext<TContext>(currentAgent, handoff.TargetAgent, context, sessionKey, request.Arguments, conversation.AsReadOnly()), cancellationToken).ConfigureAwait(false);
            // The matching handoff output is appended below.
            var retained = AgentSession.PruneOrphans(transformed, request.CallId);
            conversation.Clear();
            conversation.AddRange(retained);
        }

        await AppendItemAsync(
            new AgentRunItem(AgentItemTypes.HandoffOccurred, "system", handoff.TargetAgent.Name, handoff.Name, request.Reason, request.CallId, request.Arguments, null, DateTimeOffset.UtcNow),
            conversation,
            items,
            emitAsync,
            cancellationToken).ConfigureAwait(false);

        if (emitAsync is not null)
        {
            await emitAsync(new AgentStreamEvent(AgentStreamEventTypes.AgentUpdated, handoff.TargetAgent.Name) { Message = $"Switched to {handoff.TargetAgent.Name}.", TimestampUtc = DateTimeOffset.UtcNow }).ConfigureAwait(false);
        }

        await ObserveAsync(new AgentRuntimeObservation(AgentRuntimeEventNames.HandoffApplied, sessionKey, handoff.TargetAgent.Name)
        {
            TurnNumber = turns,
            FromAgentName = currentAgent.Name,
            ToAgentName = handoff.TargetAgent.Name,
            Detail = handoff.Name,
        },
            cancellationToken).ConfigureAwait(false);

        return handoff.TargetAgent;
    }

    private async Task<string?> ProcessToolCallsAsync<TContext>(
        Agent<TContext> agent,
        TContext context,
        AgentSession session,
        List<AgentConversationItem> conversation,
        List<AgentRunItem> items,
        List<GuardrailResult> checks,
        List<AgentPendingApproval<TContext>> pending,
        IReadOnlyList<AgentToolCall<TContext>> calls,
        IReadOnlyList<AgentApprovalResponse>? decisions,
        AgentRunOptions<TContext> options,
        Func<Task> checkpoint,
        Func<AgentStreamEvent, ValueTask>? emitAsync,
        CancellationToken cancellationToken)
    {
        string sessionKey = session.SessionKey;
        var responses = decisions?.ToDictionary(item => item.ToolCallId, StringComparer.Ordinal);
        bool resuming = responses is not null;
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (var call in calls)
        {
            if (string.IsNullOrWhiteSpace(call.CallId) || !ids.Add(call.CallId))
            {
                throw new InvalidOperationException("Tool call identifiers must be unique within a turn.");
            }
        }

        foreach (var call in calls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AgentApprovalResponse? response = null;
            if (responses is not null && !responses.TryGetValue(call.CallId, out response))
            {
                continue;
            }

            var original = resuming ? pending.Single(item => item.ToolCallId == call.CallId) : null;
            if (original is not null && original.Agent.Name != agent.Name)
            {
                throw new InvalidOperationException("The approval belongs to another agent.");
            }

            if (call.ToolType == "hosted_mcp")
            {
                if (!resuming)
                {
                    await AppendItemAsync(new AgentRunItem("mcp_approval_request", "assistant", agent.Name)
                    {
                        Name = call.ToolName,
                        ToolCallId = call.CallId,
                        ToolOrigin = call.ToolOrigin,
                        Data = call.Arguments,
                    }, conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                    pending.Add(new(agent, call.ToolName, call.CallId, call.Arguments?.DeepClone(), call.ApprovalReason, call.ToolType, call.ToolOrigin));
                }
                else
                {
                    if (call.ToolOrigin?.McpServerName is not string label
                        || agent.HostedMcpTools.SingleOrDefault(server => server.ServerLabel == label) is not { } server
                        || call.ToolOrigin.RecipientId != McpRecipient.Id(server.ServerUrl, server.ConnectorId, call.ToolName))
                    {
                        throw new InvalidOperationException("Hosted MCP approval recipient has changed.");
                    }

                    await AppendItemAsync(new AgentRunItem("mcp_approval_response", "system", agent.Name)
                    {
                        ToolCallId = call.CallId,
                        Data = System.Text.Json.Nodes.JsonValue.Create(response!.Approved),
                        Text = response.Reason,
                        ToolOrigin = call.ToolOrigin,
                    }, conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                    pending.Remove(original!);
                    await checkpoint().ConfigureAwait(false);
                }

                continue;
            }

            if (response is { Approved: false })
            {
                string rejection = FormatToolError(options, new AgentToolErrorContext("approval_rejected", call.ToolType, call.ToolName, call.CallId,
                    response.Reason ?? "Tool call rejected during approval.", call.ToolOrigin));
                await AppendItemAsync(new AgentRunItem(AgentItemTypes.ApprovalRejected, "system", agent.Name, call.ToolName, rejection, call.CallId, null, null, DateTimeOffset.UtcNow, call.ToolOrigin),
                    conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                pending.Remove(original!);
                await checkpoint().ConfigureAwait(false);
                await ObserveAsync(new AgentRuntimeObservation(AgentRuntimeEventNames.ApprovalRejected, sessionKey, agent.Name)
                {
                    TurnNumber = session.TurnsExecuted,
                    ToolName = call.ToolName,
                    ToolCallId = call.CallId,
                    Detail = rejection,
                }, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var tool = await FindToolAsync(agent, context, sessionKey, conversation, call.ToolName, cancellationToken).ConfigureAwait(false);
            if (tool is null)
            {
                if (resuming && call.ToolOrigin?.Type == ToolOriginType.Function && session.LastResponseId is not null)
                {
                    string missing = FormatToolError(options, new AgentToolErrorContext("tool_not_found", call.ToolType, call.ToolName, call.CallId,
                        "Tool not found.", call.ToolOrigin));
                    await AppendItemAsync(new AgentRunItem(AgentItemTypes.ToolOutput, "tool", agent.Name, call.ToolName, missing, call.CallId, null, null, DateTimeOffset.UtcNow, call.ToolOrigin),
                        conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                    pending.Remove(original!);
                    await checkpoint().ConfigureAwait(false);
                    continue;
                }

                throw new InvalidOperationException($"Tool '{call.ToolName}' was requested but not found on agent '{agent.Name}'.");
            }

            if (tool.InputSchema is { } inputSchema && !AgentSchema.Matches(call.Arguments ?? new System.Text.Json.Nodes.JsonObject(), inputSchema))
            {
                throw new InvalidOperationException("Tool arguments do not match the input schema.");
            }

            string? parent = call.ToolOrigin?.ProgramCallId;
            var configured = tool as AgentTool<TContext>;
            if (!(configured?.AllowedCallers ?? ["direct"]).Contains(parent is null ? "direct" : "programmatic")
                || (parent is not null && (!agent.HostedTools.Any(item => item["type"]?.ToString() == "programmatic_tool_calling")
                    || conversation.LastOrDefault(item => item.ToolCallId == parent)?.ItemType != "program")))
            {
                throw new InvalidOperationException("The caller is not allowed to invoke this tool.");
            }

            ToolOrigin origin = ResolveToolOrigin(tool, resuming ? null : call.ToolOrigin) with { ProgramCallId = parent };
            if (resuming)
            {
                if (origin != original!.ToolOrigin)
                {
                    throw new InvalidOperationException("Approved tool recipient has changed.");
                }

                if (original.InvocationStarted)
                {
                    throw new InvalidOperationException("This invocation already started without a committed output.");
                }

                // Claim the invocation under the session version before callbacks can have side effects.
                int index = pending.IndexOf(original);
                original = original with { InvocationStarted = true };
                pending[index] = original;
                await checkpoint().ConfigureAwait(false);
                await ObserveAsync(new AgentRuntimeObservation(AgentRuntimeEventNames.ApprovalResumed, sessionKey, agent.Name)
                {
                    TurnNumber = session.TurnsExecuted,
                    ToolName = call.ToolName,
                    ToolCallId = call.CallId,
                }, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await AppendItemAsync(new AgentRunItem(AgentItemTypes.ToolCall, "assistant", agent.Name)
                {
                    Name = call.ToolName,
                    ToolCallId = call.CallId,
                    Data = call.Arguments?.DeepClone(),
                    ToolOrigin = origin,
                }, conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);

                if (tool.RequiresApproval || call.RequiresApproval)
                {
                    AgentPendingApproval<TContext> approval = new(agent, call.ToolName, call.CallId, call.Arguments?.DeepClone(), call.ApprovalReason, GetToolTypeFromOrigin(origin), origin);
                    ApprovalDecision decision = await approvalService.EvaluateAsync(new AgentApprovalContext<TContext>(agent, context, sessionKey, approval, tool, conversation.AsReadOnly()), cancellationToken).ConfigureAwait(false);
                    if (decision.RequiresApproval)
                    {
                        string? reason = decision.Reason ?? call.ApprovalReason;
                        pending.Add(approval with { Arguments = call.Arguments?.DeepClone(), Reason = reason });
                        await AppendItemAsync(new AgentRunItem(AgentItemTypes.ApprovalRequired, "system", agent.Name, call.ToolName, reason, call.CallId, call.Arguments?.DeepClone(), null, DateTimeOffset.UtcNow, origin),
                            conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }
            }

            var blocked = await RunToolInputGuardrailsAsync(agent, context, sessionKey, call, tool, conversation, items, checks, emitAsync, cancellationToken).ConfigureAwait(false);
            if (blocked is not null)
            {
                return blocked;
            }

            cancellationToken.ThrowIfCancellationRequested();
            AgentToolInvocation<TContext> invocation = new(agent, context, sessionKey, call.CallId, call.ToolName, call.Arguments?.DeepClone(), conversation.AsReadOnly());
            AgentToolResult result;
            try
            {
                result = await tool.ExecuteAsync(invocation, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or TimeoutException)
                && (parent is null || configured?.OutputSchema is null)
                && origin.Type == ToolOriginType.Function && tool is AgentTool<TContext> { PropagateExceptions: false })
            {
                result = AgentToolResult.FromText(FormatToolError(options, new AgentToolErrorContext(
                    "tool_exception", "function", call.ToolName, call.CallId, "An error occurred while running the tool.", origin) { Error = ex }));
            }

            if (configured?.OutputSchema is { } schema)
            {
                if (!AgentSchema.Matches(result.StructuredValue, schema))
                {
                    throw new InvalidOperationException("Tool result does not match its output schema.");
                }

                result = result with { Text = null };
            }

            blocked = await RunToolOutputGuardrailsAsync(agent, context, sessionKey, call, tool, result, conversation, items, checks, emitAsync, cancellationToken).ConfigureAwait(false);
            if (blocked is not null)
            {
                return blocked;
            }

            await AppendItemAsync(new AgentRunItem(AgentItemTypes.ToolOutput, "tool", agent.Name, call.ToolName, result.Text, call.CallId, result.StructuredValue, null, DateTimeOffset.UtcNow, origin),
                conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
            foreach (AgentRunItem item in result.Items ?? [])
            {
                await AppendItemAsync(item with { ToolOrigin = item.ToolOrigin ?? origin }, conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
            }

            if (original is not null)
            {
                pending.Remove(original);
                await checkpoint().ConfigureAwait(false);
            }
        }

        return null;
    }

    private static async Task<string?> RunToolInputGuardrailsAsync<TContext>(
        Agent<TContext> agent,
        TContext context,
        string sessionKey,
        AgentToolCall<TContext> toolCall,
        IAgentTool<TContext> tool,
        List<AgentConversationItem> conversation,
        List<AgentRunItem> items,
        List<GuardrailResult> checks,
        Func<AgentStreamEvent, ValueTask>? emitAsync,
        CancellationToken cancellationToken)
    {
        ToolOrigin toolOrigin = ResolveToolOrigin(tool, toolCall.ToolOrigin);
        foreach (IToolInputGuardrail<TContext> guardrail in tool.InputGuardrails)
        {
            GuardrailResult result = await guardrail.EvaluateAsync(new ToolInputGuardrailContext<TContext>(agent, context, sessionKey, toolCall.ToolName, toolCall.CallId, toolCall.Arguments, conversation.AsReadOnly()), cancellationToken).ConfigureAwait(false);
            checks.Add(result.Snapshot());
            if (result.TripwireTriggered)
            {
                var message = result.Reason ?? "Tool input guardrail triggered.";
                await AppendItemAsync(new AgentRunItem(AgentItemTypes.GuardrailTripwire, "system", agent.Name, toolCall.ToolName, message, toolCall.CallId, toolCall.Arguments, null, DateTimeOffset.UtcNow, toolOrigin), conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                return message;
            }
        }

        return null;
    }

    private static async Task<string?> RunToolOutputGuardrailsAsync<TContext>(
        Agent<TContext> agent,
        TContext context,
        string sessionKey,
        AgentToolCall<TContext> toolCall,
        IAgentTool<TContext> tool,
        AgentToolResult result,
        List<AgentConversationItem> conversation,
        List<AgentRunItem> items,
        List<GuardrailResult> checks,
        Func<AgentStreamEvent, ValueTask>? emitAsync,
        CancellationToken cancellationToken)
    {
        ToolOrigin toolOrigin = ResolveToolOrigin(tool, toolCall.ToolOrigin);
        foreach (IToolOutputGuardrail<TContext> guardrail in tool.OutputGuardrails)
        {
            GuardrailResult output = await guardrail.EvaluateAsync(new ToolOutputGuardrailContext<TContext>(agent, context, sessionKey, toolCall.ToolName, toolCall.CallId, toolCall.Arguments, result, conversation.AsReadOnly()), cancellationToken).ConfigureAwait(false);
            checks.Add(output.Snapshot());
            if (output.TripwireTriggered)
            {
                var message = output.Reason ?? "Tool output guardrail triggered.";
                await AppendItemAsync(new AgentRunItem(AgentItemTypes.GuardrailTripwire, "system", agent.Name, toolCall.ToolName, message, toolCall.CallId, toolCall.Arguments, null, DateTimeOffset.UtcNow, toolOrigin), conversation, items, emitAsync, cancellationToken).ConfigureAwait(false);
                return message;
            }
        }

        return null;
    }

    private static string FormatToolError<TContext>(AgentRunOptions<TContext> options, AgentToolErrorContext context)
    {
        try
        {
            return options.ToolErrorFormatter?.Invoke(context) ?? context.DefaultMessage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return context.DefaultMessage;
        }
    }

    private static IReadOnlyList<IInputGuardrail<TContext>> GetInputGuardrails<TContext>(Agent<TContext> agent, AgentRunOptions<TContext> options)
    {
        if (options.InputGuardrails is not { Count: > 0 })
        {
            return agent.InputGuardrails;
        }

        return [.. agent.InputGuardrails, .. options.InputGuardrails];
    }

    private static IReadOnlyList<IOutputGuardrail<TContext>> GetOutputGuardrails<TContext>(Agent<TContext> agent, AgentRunOptions<TContext> options)
    {
        if (options.OutputGuardrails is not { Count: > 0 })
        {
            return agent.OutputGuardrails;
        }

        return [.. agent.OutputGuardrails, .. options.OutputGuardrails];
    }

    private static async ValueTask AppendItemAsync(
        AgentRunItem item,
        List<AgentConversationItem> conversation,
        List<AgentRunItem> items,
        Func<AgentStreamEvent, ValueTask>? emitAsync,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AgentRunItem normalized = item with { TimestampUtc = item.TimestampUtc ?? DateTimeOffset.UtcNow };
        items.Add(normalized);
        conversation.Add(normalized.ToConversationItem());

        if (emitAsync is not null)
        {
            await emitAsync(new AgentStreamEvent(AgentStreamEventTypes.RunItem, normalized.AgentName, normalized, null, null, normalized.TimestampUtc)).ConfigureAwait(false);
        }
    }

    private static ToolOrigin ResolveToolOrigin<TContext>(IAgentTool<TContext> tool, ToolOrigin? fallbackOrigin = null)
    {
        if (tool.Metadata.TryGetValue("tool_origin", out object? metadataOrigin) && metadataOrigin is ToolOrigin toolOrigin)
        {
            return toolOrigin;
        }

        if (tool.Metadata.TryGetValue("mcp_server", out object? mcpServer) && mcpServer is string serverName && !string.IsNullOrWhiteSpace(serverName))
        {
            return new ToolOrigin(ToolOriginType.Mcp, serverName, null, null);
        }

        if (tool.Metadata.TryGetValue("agent_name", out object? agentName) && agentName is string agentNameValue && !string.IsNullOrWhiteSpace(agentNameValue))
        {
            string? agentToolName = tool.Metadata.TryGetValue("agent_tool_name", out object? agentToolNameValue) && agentToolNameValue is string agentToolNameString && !string.IsNullOrWhiteSpace(agentToolNameString)
                ? agentToolNameString
                : null;
            return new ToolOrigin(ToolOriginType.AgentAsTool, null, agentNameValue, agentToolName);
        }

        return fallbackOrigin ?? new ToolOrigin(ToolOriginType.Function);
    }

    private static async Task<IAgentTool<TContext>?> FindToolAsync<TContext>(
        Agent<TContext> agent,
        TContext context,
        string sessionKey,
        List<AgentConversationItem> conversation,
        string toolName,
        CancellationToken cancellationToken)
    {
        IAgentTool<TContext>? found = null;
        foreach (IAgentTool<TContext> tool in agent.Tools.ToArray())
        {
            if (!string.Equals(tool.Name, toolName, StringComparison.Ordinal))
            {
                continue;
            }

            var isEnabled = await tool.IsEnabledAsync(new AgentToolAvailabilityContext<TContext>(agent, context, sessionKey, conversation.AsReadOnly()), cancellationToken).ConfigureAwait(false);
            if (isEnabled)
            {
                if (found is not null)
                {
                    throw new InvalidOperationException("Multiple enabled tools have the same name.");
                }

                found = tool;
            }
        }

        return found;
    }
}
