using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Incursa.OpenAI.Agents;

/// <summary>
/// Controls whether reasoning item IDs are preserved when mapping model output.
/// </summary>

public enum ReasoningItemIdPolicy
{
    /// <summary>Keep existing reasoning IDs in mapped payloads.</summary>
    Preserve,

    /// <summary>Remove reasoning IDs from mapped payloads.</summary>
    Omit,
}

/// <summary>
/// Controls how conversation history is prepared after a handoff.
/// </summary>

public enum AgentHandoffHistoryMode
{
    /// <summary>Preserve full conversation history after handoff.</summary>
    PreserveFullHistory,

    /// <summary>Normalize model input after handoff to trim internal entries.</summary>
    NormalizeModelInputAfterHandoff,
}

/// <summary>
/// Describes the terminal or intermediate state of an agent run.
/// </summary>

public enum AgentRunStatus
{
    /// <summary>Run completed successfully.</summary>
    Completed,

    /// <summary>Tool execution requires approval before continuing.</summary>
    ApprovalRequired,

    /// <summary>Guardrail blocked execution.</summary>
    GuardrailTriggered,

    /// <summary>Turn limit was exceeded before completion.</summary>
    MaxTurnsExceeded,

    /// <summary>Run ended while cancelled.</summary>
    Cancelled,

    /// <summary>A replayable provider deadline paused the run.</summary>
    Checkpoint,
}

/// <summary>
/// Defines canonical conversation item type names used by the runtime.
/// </summary>

public static class AgentItemTypes
{
    /// <summary>User provided text input item.</summary>
    public const string UserInput = "user_input";

    /// <summary>Assistant message output item.</summary>
    public const string MessageOutput = "message_output";

    /// <summary>Reasoning item emitted by the model.</summary>
    public const string Reasoning = "reasoning";

    /// <summary>Tool call request item.</summary>
    public const string ToolCall = "tool_call";

    /// <summary>Tool output item.</summary>
    public const string ToolOutput = "tool_output";

    /// <summary>Request to hand off to another agent.</summary>
    public const string HandoffRequested = "handoff_requested";

    /// <summary>Handoff completion item.</summary>
    public const string HandoffOccurred = "handoff_occurred";

    /// <summary>Approval requirement item.</summary>
    public const string ApprovalRequired = "approval_required";

    /// <summary>Tool approval rejection item.</summary>
    public const string ApprovalRejected = "approval_rejected";

    /// <summary>Guardrail tripwire triggered item.</summary>
    public const string GuardrailTripwire = "guardrail_tripwire";

    /// <summary>Final output item.</summary>
    public const string FinalOutput = "final_output";

    /// <summary>List MCP tools tool result.</summary>
    public const string McpListTools = "mcp_list_tools";
}

/// <summary>
/// Describes where a function-tool-backed item originated.
/// </summary>
public enum ToolOriginType
{
    /// <summary>Function tool defined on the agent.</summary>
    [JsonStringEnumMemberName("function")]
    Function,

    /// <summary>Tool invoked through MCP.</summary>
    [JsonStringEnumMemberName("mcp")]
    Mcp,

    /// <summary>Tool representing another agent wrapped as a tool.</summary>
    [JsonStringEnumMemberName("agent_as_tool")]
    AgentAsTool,
}

/// <summary>
/// Carries origin metadata for tool-backed items and approvals.
/// </summary>
public sealed record ToolOrigin
{
    /// <summary>Parent program call identifier for a program-owned function.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProgramCallId { get; init; }

    /// <summary>Opaque recipient identity used to bind an MCP approval to its discovery target.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecipientId { get; init; }

    /// <summary>Creates an origin with only the origin type.</summary>
    [JsonConstructor]
    public ToolOrigin(ToolOriginType type)
        : this(type, null, null, null)
    {
    }

    /// <summary>Creates an origin with explicit metadata.</summary>
    public ToolOrigin(ToolOriginType type, string? mcpServerName, string? agentName, string? agentToolName)
    {
        Type = type;
        McpServerName = mcpServerName;
        AgentName = agentName;
        AgentToolName = agentToolName;
    }

    /// <summary>Gets the origin type.</summary>
    [JsonPropertyName("type")]
    public ToolOriginType Type { get; init; }

    /// <summary>Gets the MCP server name, if any.</summary>
    [JsonPropertyName("mcp_server_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? McpServerName { get; init; }

    /// <summary>Gets the originating agent name, if any.</summary>
    [JsonPropertyName("agent_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentName { get; init; }

    /// <summary>Gets the originating agent tool name, if any.</summary>
    [JsonPropertyName("agent_tool_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentToolName { get; init; }
}

internal static class ToolOriginMetadata
{
    public static ToolOrigin FromToolType(string? toolType)
        => toolType switch
        {
            string value when string.Equals(value, "mcp", StringComparison.OrdinalIgnoreCase) => new ToolOrigin(ToolOriginType.Mcp),
            string value when string.Equals(value, "agent_as_tool", StringComparison.OrdinalIgnoreCase) => new ToolOrigin(ToolOriginType.AgentAsTool),
            _ => new ToolOrigin(ToolOriginType.Function),
        };
}

/// <summary>
/// Defines canonical stream event type names used by the runtime.
/// </summary>

public static class AgentStreamEventTypes
{
    /// <summary>Stream event for a run item payload.</summary>
    public const string RunItem = "run_item";

    /// <summary>Stream event for agent metadata updates.</summary>
    public const string AgentUpdated = "agent_updated";

    /// <summary>Stream event for raw model output.</summary>
    public const string RawModelEvent = "raw_model_event";
}

/// <summary>
/// Carries the data contract for AgentConversationItem.
/// </summary>

public sealed record AgentConversationItem
{
    /// <summary>Creates a run item from explicit type, role, and agent name.</summary>
    [JsonConstructor]
    public AgentConversationItem(string itemType, string role, string agentName)
        : this(itemType, role, agentName, null, null, null, null, null, null, null)
    {
    }

    /// <summary>Creates a conversation item with full metadata.</summary>
    public AgentConversationItem(
        string itemType,
        string role,
        string agentName,
        string? name,
        string? text,
        string? toolCallId,
        JsonNode? data,
        string? status,
        DateTimeOffset? timestampUtc)
        : this(itemType, role, agentName, name, text, toolCallId, data, status, timestampUtc, null)
    {
    }

    /// <summary>Creates a conversation item with full metadata.</summary>
    public AgentConversationItem(
        string itemType,
        string role,
        string agentName,
        string? name,
        string? text,
        string? toolCallId,
        JsonNode? data,
        string? status,
        DateTimeOffset? timestampUtc,
        ToolOrigin? toolOrigin = null)
    {
        ItemType = itemType;
        Role = role;
        AgentName = agentName;
        Name = name;
        Text = text;
        ToolCallId = toolCallId;
        Data = data;
        Status = status;
        ToolOrigin = toolOrigin ?? (itemType is AgentItemTypes.ToolCall or AgentItemTypes.ToolOutput or AgentItemTypes.ApprovalRequired or AgentItemTypes.ApprovalRejected
            ? new ToolOrigin(ToolOriginType.Function)
            : null);
        TimestampUtc = timestampUtc;
    }

    /// <summary>Gets the item type identifier.</summary>
    public string ItemType { get; init; }

    /// <summary>Gets message role.</summary>
    public string Role { get; init; }

    /// <summary>Gets agent name that generated the item.</summary>
    public string AgentName { get; init; }

    /// <summary>Gets optional tool/function name.</summary>
    public string? Name { get; init; }

    /// <summary>Gets message text payload.</summary>
    public string? Text { get; init; }

    /// <summary>Gets optional tool-call identifier.</summary>
    public string? ToolCallId { get; init; }

    /// <summary>Gets optional data payload.</summary>
    public JsonNode? Data { get; init; }

    /// <summary>Gets optional status for item-specific result.</summary>
    public string? Status { get; init; }

    /// <summary>Gets optional origin metadata for tool-backed items.</summary>
    [JsonPropertyName("tool_origin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolOrigin? ToolOrigin { get; init; }

    /// <summary>Gets optional UTC timestamp.</summary>
    public DateTimeOffset? TimestampUtc { get; init; }

    /// <summary>Converts to a run item equivalent.</summary>
    public AgentRunItem ToRunItem()
        => new(ItemType, Role, AgentName, Name, Text, ToolCallId, Data, Status, TimestampUtc, ToolOrigin);
}

/// <summary>
/// Carries the data contract for AgentRunItem.
/// </summary>

public sealed record AgentRunItem
{
    /// <summary>Creates a run item from explicit type, role, and agent name.</summary>
    [JsonConstructor]
    public AgentRunItem(string itemType, string role, string agentName)
        : this(itemType, role, agentName, null, null, null, null, null, null, null)
    {
    }

    /// <summary>Creates a run item with full metadata.</summary>
    public AgentRunItem(
        string itemType,
        string role,
        string agentName,
        string? name,
        string? text,
        string? toolCallId,
        JsonNode? data,
        string? status,
        DateTimeOffset? timestampUtc)
        : this(itemType, role, agentName, name, text, toolCallId, data, status, timestampUtc, null)
    {
    }

    /// <summary>Creates a run item with full metadata.</summary>
    public AgentRunItem(
        string itemType,
        string role,
        string agentName,
        string? name,
        string? text,
        string? toolCallId,
        JsonNode? data,
        string? status,
        DateTimeOffset? timestampUtc,
        ToolOrigin? toolOrigin = null)
    {
        ItemType = itemType;
        Role = role;
        AgentName = agentName;
        Name = name;
        Text = text;
        ToolCallId = toolCallId;
        Data = data;
        Status = status;
        ToolOrigin = toolOrigin ?? (itemType is AgentItemTypes.ToolCall or AgentItemTypes.ToolOutput or AgentItemTypes.ApprovalRequired or AgentItemTypes.ApprovalRejected
            ? new ToolOrigin(ToolOriginType.Function)
            : null);
        TimestampUtc = timestampUtc;
    }

    /// <summary>Gets the item type identifier.</summary>
    public string ItemType { get; init; }

    /// <summary>Gets message role.</summary>
    public string Role { get; init; }

    /// <summary>Gets name of agent that created the item.</summary>
    public string AgentName { get; init; }

    /// <summary>Gets optional tool/function name.</summary>
    public string? Name { get; init; }

    /// <summary>Gets optional text content.</summary>
    public string? Text { get; init; }

    /// <summary>Gets optional tool call id.</summary>
    public string? ToolCallId { get; init; }

    /// <summary>Gets optional JSON data payload.</summary>
    public JsonNode? Data { get; init; }

    /// <summary>Gets optional status value.</summary>
    public string? Status { get; init; }

    /// <summary>Gets optional origin metadata for tool-backed items.</summary>
    [JsonPropertyName("tool_origin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolOrigin? ToolOrigin { get; init; }

    /// <summary>Gets optional UTC event timestamp.</summary>
    public DateTimeOffset? TimestampUtc { get; init; }

    /// <summary>Converts this run item to a conversation item.</summary>
    public AgentConversationItem ToConversationItem()
        => AgentToolResult.ForReplay(new(ItemType, Role, AgentName, Name, Text, ToolCallId, Data, Status, TimestampUtc, ToolOrigin));
}

/// <summary>
/// Carries the data contract for AgentFinalOutput.
/// </summary>

public sealed record AgentFinalOutput
{
    /// <summary>Creates an empty final output.</summary>
    public AgentFinalOutput()
        : this(null, null, null, null)
    {
    }

    /// <summary>Creates a final output from text.</summary>
    public AgentFinalOutput(string? text)
        : this(text, null, null, null)
    {
    }

    /// <summary>Creates a typed final output.</summary>
    public AgentFinalOutput(string? text, JsonNode? structuredValue, Type? outputType, string? responseId)
    {
        Text = text;
        StructuredValue = structuredValue;
        OutputType = outputType;
        ResponseId = responseId;
    }

    /// <summary>Gets plain-text final output.</summary>
    public string? Text { get; init; }

    /// <summary>Gets structured final output.</summary>
    public JsonNode? StructuredValue { get; init; }

    /// <summary>Gets expected output CLR type.</summary>
    public Type? OutputType { get; init; }

    /// <summary>Gets response identifier.</summary>
    public string? ResponseId { get; init; }
}

/// <summary>
/// Carries the context used by agent handoff history transform.
/// </summary>

public sealed record AgentHandoffHistoryTransformContext<TContext>
{
    /// <summary>Creates a context for handoff history transformation.</summary>
    public AgentHandoffHistoryTransformContext(
        string currentAgentName,
        string targetAgentName,
        TContext context,
        string sessionKey,
        JsonNode? arguments,
        IReadOnlyList<AgentConversationItem> conversation)
    {
        CurrentAgentName = currentAgentName;
        TargetAgentName = targetAgentName;
        Context = context;
        SessionKey = sessionKey;
        Arguments = arguments;
        Conversation = conversation;
    }

    /// <summary>Gets source agent name.</summary>
    public string CurrentAgentName { get; init; }

    /// <summary>Gets target agent name.</summary>
    public string TargetAgentName { get; init; }

    /// <summary>Gets context.</summary>
    public TContext Context { get; init; }

    /// <summary>Gets session key.</summary>
    public string SessionKey { get; init; }

    /// <summary>Gets handoff arguments.</summary>
    public JsonNode? Arguments { get; init; }

    /// <summary>Gets conversation to transform.</summary>
    public IReadOnlyList<AgentConversationItem> Conversation { get; init; }
}

/// <summary>
/// Carries the context used by agent model input.
/// </summary>

public sealed record AgentModelInputFilterContext<TContext>
{
    /// <summary>Creates a model input filter context.</summary>
    public AgentModelInputFilterContext(
        Agent<TContext> agent,
        TContext context,
        string sessionKey,
        int turnNumber,
        string? previousResponseId,
        IReadOnlyList<AgentConversationItem> conversation)
    {
        Agent = agent;
        Context = context;
        SessionKey = sessionKey;
        TurnNumber = turnNumber;
        PreviousResponseId = previousResponseId;
        Conversation = conversation;
    }

    /// <summary>Gets current agent.</summary>
    public Agent<TContext> Agent { get; init; }

    /// <summary>Gets user-provided context.</summary>
    public TContext Context { get; init; }

    /// <summary>Gets session key.</summary>
    public string SessionKey { get; init; }

    /// <summary>Gets current turn number.</summary>
    public int TurnNumber { get; init; }

    /// <summary>Gets previous response identifier.</summary>
    public string? PreviousResponseId { get; init; }

    /// <summary>Gets conversation items passed to model.</summary>
    public IReadOnlyList<AgentConversationItem> Conversation { get; init; }
}

/// <summary>
/// Configures agent run.
/// </summary>

public sealed record AgentRunOptions<TContext>
{
    /// <summary>Optional automatic Responses compaction after a completed run.</summary>
    public OpenAiResponsesCompaction? Compaction { get; init; }

    /// <summary>Number of additional model attempts allowed within one turn.</summary>
    public int MaxModelRetries { get; init; }

    /// <summary>Decide whether to retry given the failure, one-based attempt and unsafe replay flag.</summary>
    public Func<Exception, int, bool, ModelRetryDecision>? ModelRetryPolicy { get; init; }

    /// <summary>Check destination input guardrails after each handoff.</summary>
    public bool RunHandoffInputGuardrails { get; init; }

    /// <summary>Controls whether initial guardrails receive prepared text or input items.</summary>
    public InputGuardrailInputFormat? InputGuardrailInputFormat { get; init; }

    /// <summary>Fallback text for an output withheld by a guardrail.</summary>
    public string? OutputGuardrailBlockedMessage { get; init; }

    /// <summary>Allow recovery with a final answer after exhausting the turn budget.</summary>
    public Func<AgentRunState<TContext>, CancellationToken, ValueTask<AgentFinalOutput?>>? MaxTurnsHandlerAsync { get; init; }

    /// <summary>Recover a rejected structured response with a replacement final answer.</summary>
    public Func<AgentFinalOutput, CancellationToken, ValueTask<AgentFinalOutput>>? InvalidOutputHandlerAsync { get; init; }

    /// <summary>Supply additional user messages while this run is active.</summary>
    public AgentRunInputQueue? InputQueue { get; init; }

    /// <summary>Use a shared queue in place of a local input queue.</summary>
    public RemoteAgentRunInputQueue? RemoteInputQueue { get; init; }

    /// <summary>Creates default run options.</summary>
    public AgentRunOptions()
        : this(null, null, AgentHandoffHistoryMode.PreserveFullHistory, null, null, ReasoningItemIdPolicy.Preserve, null, null)
    {
    }

    /// <summary>Creates fully initialized run options.</summary>
    public AgentRunOptions(
        string? previousResponseId,
        Func<AgentToolErrorContext, string?>? toolErrorFormatter,
        AgentHandoffHistoryMode handoffHistoryMode,
        Func<AgentHandoffHistoryTransformContext<TContext>, CancellationToken, ValueTask<IReadOnlyList<AgentConversationItem>>>? handoffHistoryTransformerAsync,
        Func<AgentModelInputFilterContext<TContext>, CancellationToken, ValueTask<IReadOnlyList<AgentConversationItem>>>? modelInputFilterAsync,
        ReasoningItemIdPolicy reasoningItemIdPolicy,
        IReadOnlyList<IInputGuardrail<TContext>>? inputGuardrails,
        IReadOnlyList<IOutputGuardrail<TContext>>? outputGuardrails)
    {
        PreviousResponseId = previousResponseId;
        ToolErrorFormatter = toolErrorFormatter;
        HandoffHistoryMode = handoffHistoryMode;
        HandoffHistoryTransformerAsync = handoffHistoryTransformerAsync;
        ModelInputFilterAsync = modelInputFilterAsync;
        ReasoningItemIdPolicy = reasoningItemIdPolicy;
        InputGuardrails = inputGuardrails;
        OutputGuardrails = outputGuardrails;
    }

    /// <summary>Gets previous response identifier for continuation.</summary>
    public string? PreviousResponseId { get; init; }

    /// <summary>Gets optional tool error formatter.</summary>
    public Func<AgentToolErrorContext, string?>? ToolErrorFormatter { get; init; }

    /// <summary>Gets handoff history handling mode.</summary>
    public AgentHandoffHistoryMode HandoffHistoryMode { get; init; }

    /// <summary>Gets handoff history transform callback.</summary>
    public Func<AgentHandoffHistoryTransformContext<TContext>, CancellationToken, ValueTask<IReadOnlyList<AgentConversationItem>>>? HandoffHistoryTransformerAsync { get; init; }

    /// <summary>Gets model input filter callback.</summary>
    public Func<AgentModelInputFilterContext<TContext>, CancellationToken, ValueTask<IReadOnlyList<AgentConversationItem>>>? ModelInputFilterAsync { get; init; }

    /// <summary>Gets reasoning item id policy.</summary>
    public ReasoningItemIdPolicy ReasoningItemIdPolicy { get; init; }

    /// <summary>Gets input guardrails to evaluate.</summary>
    public IReadOnlyList<IInputGuardrail<TContext>>? InputGuardrails { get; init; }

    /// <summary>Gets output guardrails to evaluate.</summary>
    public IReadOnlyList<IOutputGuardrail<TContext>>? OutputGuardrails { get; init; }
}

/// <summary>
/// Carries the context used by agent tool error.
/// </summary>

public sealed record AgentToolErrorContext
{
    /// <summary>Original function failure for trusted formatters. This may contain sensitive data.</summary>
    public Exception? Error { get; init; }

    /// <summary>Creates a tool error context.</summary>
    public AgentToolErrorContext(string kind, string toolType, string toolName, string callId, string defaultMessage)
        : this(kind, toolType, toolName, callId, defaultMessage, ToolOriginMetadata.FromToolType(toolType))
    {
    }

    /// <summary>Creates a tool error context with explicit origin metadata.</summary>
    public AgentToolErrorContext(string kind, string toolType, string toolName, string callId, string defaultMessage, ToolOrigin? toolOrigin)
    {
        Kind = kind;
        ToolType = toolType;
        ToolName = toolName;
        CallId = callId;
        DefaultMessage = defaultMessage;
        ToolOrigin = toolOrigin ?? ToolOriginMetadata.FromToolType(toolType);
    }

    /// <summary>Gets kind of tool error.</summary>
    public string Kind { get; init; }

    /// <summary>Gets tool type string.</summary>
    public string ToolType { get; init; }

    /// <summary>Gets tool name.</summary>
    public string ToolName { get; init; }

    /// <summary>Gets tool call id.</summary>
    public string CallId { get; init; }

    /// <summary>Gets default formatter fallback message.</summary>
    public string DefaultMessage { get; init; }

    /// <summary>Gets optional origin metadata for the erroring tool.</summary>
    [JsonPropertyName("tool_origin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolOrigin? ToolOrigin { get; init; }
}

/// <summary>
/// Represents the response from agent approval.
/// </summary>

public sealed record AgentApprovalResponse
{
    /// <summary>Creates an approval response.</summary>
    [JsonConstructor]
    public AgentApprovalResponse(string toolCallId, bool approved)
        : this(toolCallId, approved, null)
    {
    }

    /// <summary>Creates an approval response with reason.</summary>
    public AgentApprovalResponse(string toolCallId, bool approved, string? reason)
    {
        ToolCallId = toolCallId;
        Approved = approved;
        Reason = reason;
    }

    /// <summary>Gets the tool call id being responded to.</summary>
    public string ToolCallId { get; init; }

    /// <summary>Gets whether approval was granted.</summary>
    public bool Approved { get; init; }

    /// <summary>Gets optional reason.</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// Carries the data contract for AgentPendingApproval.
/// </summary>

public sealed record AgentPendingApproval<TContext>
{
    /// <summary>Dispatch began without a committed output. Verify the external outcome before retrying.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InvocationStarted { get; init; }

    /// <summary>Creates a pending approval request for a default function tool call.</summary>
    public AgentPendingApproval(Agent<TContext> agent, string toolName, string toolCallId)
        : this(agent, toolName, toolCallId, null, null, "function", new ToolOrigin(ToolOriginType.Function))
    {
    }

    /// <summary>Creates a pending approval request with arguments.</summary>
    public AgentPendingApproval(Agent<TContext> agent, string toolName, string toolCallId, JsonNode? arguments)
        : this(agent, toolName, toolCallId, arguments, null, "function", new ToolOrigin(ToolOriginType.Function))
    {
    }

    /// <summary>Creates a pending approval request with arguments and reason.</summary>
    public AgentPendingApproval(Agent<TContext> agent, string toolName, string toolCallId, JsonNode? arguments, string? reason)
        : this(agent, toolName, toolCallId, arguments, reason, "function", new ToolOrigin(ToolOriginType.Function))
    {
    }

    /// <summary>Creates a pending approval request with explicit tool type metadata.</summary>
    public AgentPendingApproval(
        Agent<TContext> agent,
        string toolName,
        string toolCallId,
        JsonNode? arguments,
        string? reason,
        string toolType)
        : this(agent, toolName, toolCallId, arguments, reason, toolType, ToolOriginMetadata.FromToolType(toolType))
    {
    }

    /// <summary>Creates a pending approval request with explicit metadata.</summary>
    public AgentPendingApproval(
        Agent<TContext> agent,
        string toolName,
        string toolCallId,
        JsonNode? arguments,
        string? reason,
        string toolType,
        ToolOrigin? toolOrigin = null)
    {
        Agent = agent;
        ToolName = toolName;
        ToolCallId = toolCallId;
        Arguments = arguments;
        Reason = reason;
        ToolType = toolType;
        ToolOrigin = toolOrigin ?? ToolOriginMetadata.FromToolType(toolType);
    }

    /// <summary>Gets the agent executing this call.</summary>
    public Agent<TContext> Agent { get; init; }

    /// <summary>Gets the tool name that requires approval.</summary>
    public string ToolName { get; init; }

    /// <summary>Gets the tool call identifier.</summary>
    public string ToolCallId { get; init; }

    /// <summary>Gets arguments associated with the pending approval.</summary>
    public JsonNode? Arguments { get; init; }

    /// <summary>Gets optional reason for requesting approval.</summary>
    public string? Reason { get; init; }

    /// <summary>Gets the tool type string.</summary>
    public string ToolType { get; init; }

    /// <summary>Gets the origin metadata for the approved tool.</summary>
    [JsonPropertyName("tool_origin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolOrigin? ToolOrigin { get; init; }
}

/// <summary>
/// Carries the data contract for AgentRunState.
/// </summary>

public sealed record AgentRunState<TContext>
{
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal UnconfirmedPause<TContext>? FailedPause { get; init; }

    /// <summary>Provider reason for an intermediate checkpoint.</summary>
    public string? CheckpointReason { get; init; }

    /// <summary>Guardrail evaluations completed through this checkpoint.</summary>
    public IReadOnlyList<GuardrailResult> GuardrailResults { get; init; } = [];

    /// <summary>User messages staged for the next model call.</summary>
    public IReadOnlyList<string> PendingInput { get; init; } = [];

    /// <summary>Transfer to complete after pending tool decisions.</summary>
    public AgentConversationItem? PendingHandoff { get; init; }

    /// <summary>Whether destination input checks must remain enabled on resume.</summary>
    public bool RequiresHandoffInputGuardrails { get; init; }

    /// <summary>Turn budget recorded when the run paused.</summary>
    public int? MaxTurns { get; init; }

    /// <summary>Whether another model request fits the turn budget.</summary>
    public bool HasRemainingTurns => MaxTurns is null || TurnsExecuted < MaxTurns;

    /// <summary>Whether a deadline renewal is staged for the next model call.</summary>
    public bool RenewReasoningDeadline { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal int? RenewalIndex { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool HistoryChanged { get; init; }

    /// <summary>Request a fresh reasoning window without resetting the turn budget.</summary>
    public AgentRunState<TContext> RenewDeadline()
    {
        if (CheckpointReason != OpenAiPersistentReasoning.Expired || !HasRemainingTurns || PendingInput.Count > 0)
        {
            throw new InvalidOperationException("A renewal must precede follow-up messages at a resumable reasoning deadline.");
        }

        return this with { RenewReasoningDeadline = true };
    }

    /// <summary>Return a new checkpoint with additional user input staged after tool decisions.</summary>
    public AgentRunState<TContext> AddInput(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (!HasRemainingTurns || FailedPause is not null || CheckpointReason == OpenAiPersistentReasoning.Unrecoverable
            || (CheckpointReason is null && PendingApprovals.Count == 0 && PendingHandoff is null))
        {
            throw new InvalidOperationException("Input requires a resumable checkpoint with remaining turns.");
        }

        return this with { PendingInput = [.. PendingInput, text] };
    }

    /// <summary>Gets the model usage recorded for this operation.</summary>
    public AgentUsage Usage { get; init; } = new();

    /// <summary>Creates run state with no previous response id and no pending approvals.</summary>
    public AgentRunState(string sessionKey, Agent<TContext> currentAgent, IReadOnlyList<AgentConversationItem> conversation, int turnsExecuted)
        : this(sessionKey, currentAgent, conversation, turnsExecuted, null, [])
    {
    }

    /// <summary>Creates run state with a prior response id and no pending approvals.</summary>
    public AgentRunState(string sessionKey, Agent<TContext> currentAgent, IReadOnlyList<AgentConversationItem> conversation, int turnsExecuted, string? lastResponseId)
        : this(sessionKey, currentAgent, conversation, turnsExecuted, lastResponseId, [])
    {
    }

    /// <summary>Creates run state with all fields set.</summary>
    public AgentRunState(
        string sessionKey,
        Agent<TContext> currentAgent,
        IReadOnlyList<AgentConversationItem> conversation,
        int turnsExecuted,
        string? lastResponseId,
        IReadOnlyList<AgentPendingApproval<TContext>> pendingApprovals)
    {
        SessionKey = sessionKey;
        CurrentAgent = currentAgent;
        Conversation = conversation;
        TurnsExecuted = turnsExecuted;
        LastResponseId = lastResponseId;
        PendingApprovals = pendingApprovals;
    }

    /// <summary>Gets the session key.</summary>
    public string SessionKey { get; init; }

    /// <summary>Gets the active agent.</summary>
    public Agent<TContext> CurrentAgent { get; init; }

    /// <summary>Gets the conversation history at the point of resumption.</summary>
    public IReadOnlyList<AgentConversationItem> Conversation { get; init; }

    /// <summary>Gets the number of turns already executed.</summary>
    public int TurnsExecuted { get; init; }

    /// <summary>Gets the last response id associated with this state.</summary>
    public string? LastResponseId { get; init; }

    /// <summary>Gets pending tool approvals blocking execution.</summary>
    public IReadOnlyList<AgentPendingApproval<TContext>> PendingApprovals { get; init; }
}

/// <summary>
/// Represents a request for agent approval.
/// </summary>

public sealed record AgentApprovalRequest
{
    /// <summary>Creates an approval request record.</summary>
    public AgentApprovalRequest(string agentName, string toolName, string toolCallId, string? reason, JsonNode? arguments)
        : this(agentName, toolName, toolCallId, reason, arguments, new ToolOrigin(ToolOriginType.Function))
    {
    }

    /// <summary>Creates an approval request record with explicit origin metadata.</summary>
    public AgentApprovalRequest(string agentName, string toolName, string toolCallId, string? reason, JsonNode? arguments, ToolOrigin? toolOrigin)
    {
        AgentName = agentName;
        ToolName = toolName;
        ToolCallId = toolCallId;
        Reason = reason;
        Arguments = arguments;
        ToolOrigin = toolOrigin ?? new ToolOrigin(ToolOriginType.Function);
    }

    /// <summary>Gets the agent name associated with the approval request.</summary>
    public string AgentName { get; init; }

    /// <summary>Gets the tool name requiring approval.</summary>
    public string ToolName { get; init; }

    /// <summary>Gets the id for the tool call.</summary>
    public string ToolCallId { get; init; }

    /// <summary>Gets the approval reason.</summary>
    public string? Reason { get; init; }

    /// <summary>Gets the arguments for the requested tool call.</summary>
    public JsonNode? Arguments { get; init; }

    /// <summary>Gets the origin metadata for the requested tool.</summary>
    [JsonPropertyName("tool_origin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolOrigin? ToolOrigin { get; init; }
}

/// <summary>
/// Represents a request for agent run.
/// </summary>

public sealed record AgentRunRequest<TContext>
{
    /// <summary>Creates a default run request from an agent and context.</summary>
    public AgentRunRequest(Agent<TContext> startingAgent, TContext context)
        : this(startingAgent, context, null, null, null, null, null, 8, null, null)
    {
    }

    /// <summary>Creates a run request with explicit run parameters.</summary>
    public AgentRunRequest(
        Agent<TContext> startingAgent,
        TContext context,
        string? userInput,
        IReadOnlyList<AgentConversationItem>? inputItems,
        AgentRunState<TContext>? resumeState,
        IReadOnlyList<AgentApprovalResponse>? approvalResponses,
        string? sessionKey,
        int maxTurns,
        AgentRunOptions<TContext>? options,
        long? expectedSessionVersion)
    {
        StartingAgent = startingAgent;
        Context = context;
        UserInput = userInput;
        InputItems = inputItems;
        ResumeState = resumeState;
        ApprovalResponses = approvalResponses;
        SessionKey = sessionKey;
        MaxTurns = maxTurns;
        Options = options;
        ExpectedSessionVersion = expectedSessionVersion;
    }

    /// <summary>Gets the starting agent.</summary>
    public Agent<TContext> StartingAgent { get; init; }

    /// <summary>Gets the run context.</summary>
    public TContext Context { get; init; }

    /// <summary>Gets optional direct user input.</summary>
    public string? UserInput { get; init; }

    /// <summary>Gets explicit input items.</summary>
    public IReadOnlyList<AgentConversationItem>? InputItems { get; init; }

    /// <summary>Gets resume state for continuation.</summary>
    public AgentRunState<TContext>? ResumeState { get; init; }

    /// <summary>Gets responses to pending tool approvals.</summary>
    public IReadOnlyList<AgentApprovalResponse>? ApprovalResponses { get; init; }

    /// <summary>Gets the session key.</summary>
    public string? SessionKey { get; init; }

    /// <summary>Gets maximum turns for this run.</summary>
    public int MaxTurns { get; init; }

    /// <summary>Gets run options.</summary>
    public AgentRunOptions<TContext>? Options { get; init; }

    /// <summary>Gets expected session version.</summary>
    public long? ExpectedSessionVersion { get; init; }

    /// <summary>Creates a request from user input.</summary>
    public static AgentRunRequest<TContext> FromUserInput(
        Agent<TContext> agent,
        string userInput,
        TContext context)
        => FromUserInput(agent, userInput, context, null, 8, null);

    /// <summary>Creates a request from user input with an optional session key.</summary>
    public static AgentRunRequest<TContext> FromUserInput(
        Agent<TContext> agent,
        string userInput,
        TContext context,
        string? sessionKey)
        => FromUserInput(agent, userInput, context, sessionKey, 8, null);

    /// <summary>Creates a request from user input with max turn override.</summary>
    public static AgentRunRequest<TContext> FromUserInput(
        Agent<TContext> agent,
        string userInput,
        TContext context,
        string? sessionKey,
        int maxTurns)
        => FromUserInput(agent, userInput, context, sessionKey, maxTurns, null);

    /// <summary>Creates a request from user input with an optional session key and options.</summary>
    public static AgentRunRequest<TContext> FromUserInput(
        Agent<TContext> agent,
        string userInput,
        TContext context,
        string? sessionKey,
        int maxTurns,
        AgentRunOptions<TContext>? options)
        => new(agent, context, userInput, null, null, null, sessionKey, maxTurns, options, null);

    /// <summary>Creates a request from stored run state.</summary>
    public static AgentRunRequest<TContext> FromState(
        AgentRunState<TContext> state,
        TContext context)
        => FromState(state, context, null, null, null);

    /// <summary>Creates a request from stored state and approval responses.</summary>
    public static AgentRunRequest<TContext> FromState(
        AgentRunState<TContext> state,
        TContext context,
        IReadOnlyList<AgentApprovalResponse>? approvalResponses)
        => FromState(state, context, approvalResponses, null, null);

    /// <summary>Creates a request from state with optional max turns.</summary>
    public static AgentRunRequest<TContext> FromState(
        AgentRunState<TContext> state,
        TContext context,
        IReadOnlyList<AgentApprovalResponse>? approvalResponses,
        int? maxTurns)
        => FromState(state, context, approvalResponses, maxTurns, null);

    /// <summary>Creates a request from state with options.</summary>
    public static AgentRunRequest<TContext> FromState(
        AgentRunState<TContext> state,
        TContext context,
        IReadOnlyList<AgentApprovalResponse>? approvalResponses,
        int? maxTurns,
        AgentRunOptions<TContext>? options)
        => new(state.CurrentAgent, context, null, null, state, approvalResponses, state.SessionKey, maxTurns ?? state.MaxTurns ?? Math.Max(state.TurnsExecuted + 1, 8), options, null);

    /// <summary>Creates a request to resume an approved tool call.</summary>
    public static AgentRunRequest<TContext> ResumeApproved(
        AgentRunState<TContext> state,
        TContext context,
        string toolCallId)
        => ResumeApproved(state, context, toolCallId, null, null);

    /// <summary>Creates a request to resume an approved tool call with max turns.</summary>
    public static AgentRunRequest<TContext> ResumeApproved(
        AgentRunState<TContext> state,
        TContext context,
        string toolCallId,
        int? maxTurns)
        => ResumeApproved(state, context, toolCallId, maxTurns, null);

    /// <summary>Creates a request to resume an approved tool call with options.</summary>
    public static AgentRunRequest<TContext> ResumeApproved(
        AgentRunState<TContext> state,
        TContext context,
        string toolCallId,
        int? maxTurns,
        AgentRunOptions<TContext>? options)
        => FromState(state, context, [new AgentApprovalResponse(toolCallId, true)], maxTurns, options);

    /// <summary>Creates a request to resume a rejected tool call.</summary>
    public static AgentRunRequest<TContext> ResumeRejected(
        AgentRunState<TContext> state,
        TContext context,
        string toolCallId)
        => ResumeRejected(state, context, toolCallId, null, null, null);

    /// <summary>Creates a request to resume a rejected tool call.</summary>
    public static AgentRunRequest<TContext> ResumeRejected(
        AgentRunState<TContext> state,
        TContext context,
        string toolCallId,
        string? reason)
        => ResumeRejected(state, context, toolCallId, reason, null, null);

    /// <summary>Creates a request to resume a rejected tool call with max turns.</summary>
    public static AgentRunRequest<TContext> ResumeRejected(
        AgentRunState<TContext> state,
        TContext context,
        string toolCallId,
        string? reason,
        int? maxTurns)
        => ResumeRejected(state, context, toolCallId, reason, maxTurns, null);

    /// <summary>Creates a request to resume a rejected tool call with options.</summary>
    public static AgentRunRequest<TContext> ResumeRejected(
        AgentRunState<TContext> state,
        TContext context,
        string toolCallId,
        string? reason,
        int? maxTurns,
        AgentRunOptions<TContext>? options)
        => FromState(state, context, [new AgentApprovalResponse(toolCallId, false, reason)], maxTurns, options);

    /// <summary>Returns a new run request with an updated session key.</summary>
    public AgentRunRequest<TContext> WithSession(string sessionKey)
        => this with { SessionKey = sessionKey };

    /// <summary>Returns a new run request with updated previous response id.</summary>
    public AgentRunRequest<TContext> WithPreviousResponse(string? previousResponseId)
    {
        AgentRunOptions<TContext> options = (Options ?? new AgentRunOptions<TContext>()) with
        {
            PreviousResponseId = previousResponseId,
        };

        return this with { Options = options };
    }

    /// <summary>Returns a new run request with expected session version.</summary>
    public AgentRunRequest<TContext> WithExpectedSessionVersion(long? expectedSessionVersion)
        => this with { ExpectedSessionVersion = expectedSessionVersion };
}

/// <summary>
/// Carries the data contract for AgentToolCall.
/// </summary>

public sealed record AgentToolCall<TContext>
{
    /// <summary>Creates a tool call for a default function.</summary>
    public AgentToolCall(string callId, string toolName)
        : this(callId, toolName, null, false, null, "function", new ToolOrigin(ToolOriginType.Function))
    {
    }

    /// <summary>Creates a tool call with arguments.</summary>
    public AgentToolCall(string callId, string toolName, JsonNode? arguments)
        : this(callId, toolName, arguments, false, null, "function", new ToolOrigin(ToolOriginType.Function))
    {
    }

    /// <summary>Creates a tool call with an approval requirement.</summary>
    public AgentToolCall(string callId, string toolName, JsonNode? arguments, bool requiresApproval)
        : this(callId, toolName, arguments, requiresApproval, null, "function", new ToolOrigin(ToolOriginType.Function))
    {
    }

    /// <summary>Creates a tool call with approval reason.</summary>
    public AgentToolCall(string callId, string toolName, JsonNode? arguments, bool requiresApproval, string? approvalReason)
        : this(callId, toolName, arguments, requiresApproval, approvalReason, "function", new ToolOrigin(ToolOriginType.Function))
    {
    }

    /// <summary>Creates a tool call with explicit tool type metadata.</summary>
    public AgentToolCall(
        string callId,
        string toolName,
        JsonNode? arguments,
        bool requiresApproval,
        string? approvalReason,
        string toolType)
        : this(callId, toolName, arguments, requiresApproval, approvalReason, toolType, ToolOriginMetadata.FromToolType(toolType))
    {
    }

    /// <summary>Creates a tool call with explicit metadata.</summary>
    public AgentToolCall(
        string callId,
        string toolName,
        JsonNode? arguments,
        bool requiresApproval,
        string? approvalReason,
        string toolType,
        ToolOrigin? toolOrigin = null)
    {
        CallId = callId;
        ToolName = toolName;
        Arguments = arguments;
        RequiresApproval = requiresApproval;
        ApprovalReason = approvalReason;
        ToolType = toolType;
        ToolOrigin = toolOrigin ?? ToolOriginMetadata.FromToolType(toolType);
    }

    /// <summary>Gets the call identifier.</summary>
    public string CallId { get; init; }

    /// <summary>Gets the tool name.</summary>
    public string ToolName { get; init; }

    /// <summary>Gets arguments for the tool call.</summary>
    public JsonNode? Arguments { get; init; }

    /// <summary>Gets whether approval is required.</summary>
    public bool RequiresApproval { get; init; }

    /// <summary>Gets the approval reason, if any.</summary>
    public string? ApprovalReason { get; init; }

    /// <summary>Gets the tool type.</summary>
    public string ToolType { get; init; }

    /// <summary>Gets the origin metadata for the tool call.</summary>
    [JsonPropertyName("tool_origin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolOrigin? ToolOrigin { get; init; }
}

/// <summary>
/// Represents a request for agent handoff.
/// </summary>

public sealed record AgentHandoffRequest<TContext>
{
    /// <summary>Underlying function call identifier, when supplied by the model.</summary>
    public string? CallId { get; init; }

    /// <summary>Creates a handoff request with defaults.</summary>
    public AgentHandoffRequest(string handoffName, Agent<TContext> targetAgent)
        : this(handoffName, targetAgent, null, null)
    {
    }

    /// <summary>Creates a handoff request with arguments.</summary>
    public AgentHandoffRequest(string handoffName, Agent<TContext> targetAgent, JsonNode? arguments)
        : this(handoffName, targetAgent, arguments, null)
    {
    }

    /// <summary>Creates a handoff request with reason.</summary>
    public AgentHandoffRequest(string handoffName, Agent<TContext> targetAgent, JsonNode? arguments, string? reason)
    {
        HandoffName = handoffName;
        TargetAgent = targetAgent;
        Arguments = arguments;
        Reason = reason;
    }

    /// <summary>Gets the handoff name.</summary>
    public string HandoffName { get; init; }

    /// <summary>Gets the target agent.</summary>
    public Agent<TContext> TargetAgent { get; init; }

    /// <summary>Gets handoff arguments.</summary>
    public JsonNode? Arguments { get; init; }

    /// <summary>Gets handoff reason.</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// Represents a request for agent turn.
/// </summary>

public sealed record AgentTurnRequest<TContext>
{
    internal Action? OnFunctionOutputDispatch { get; init; }

    /// <summary>Creates a turn request with default options.</summary>
    public AgentTurnRequest(Agent<TContext> agent, TContext context, string sessionKey, int turnNumber, IReadOnlyList<AgentConversationItem> conversation)
        : this(agent, context, sessionKey, turnNumber, conversation, null, null, null)
    {
    }

    /// <summary>Creates a turn request with full parameters.</summary>
    public AgentTurnRequest(
        Agent<TContext> agent,
        TContext context,
        string sessionKey,
        int turnNumber,
        IReadOnlyList<AgentConversationItem> conversation,
        string? userInput,
        string? previousResponseId,
        AgentRunOptions<TContext>? options)
    {
        Agent = agent;
        Context = context;
        SessionKey = sessionKey;
        TurnNumber = turnNumber;
        Conversation = conversation;
        UserInput = userInput;
        PreviousResponseId = previousResponseId;
        Options = options;
    }

    /// <summary>Gets the request agent.</summary>
    public Agent<TContext> Agent { get; init; }

    /// <summary>Gets the request context.</summary>
    public TContext Context { get; init; }

    /// <summary>Gets the session key.</summary>
    public string SessionKey { get; init; }

    /// <summary>Gets the turn number.</summary>
    public int TurnNumber { get; init; }

    /// <summary>Gets the conversation to execute.</summary>
    public IReadOnlyList<AgentConversationItem> Conversation { get; init; }

    /// <summary>Gets optional user input.</summary>
    public string? UserInput { get; init; }

    /// <summary>Gets optional previous response id.</summary>
    public string? PreviousResponseId { get; init; }

    /// <summary>Gets run options for this turn.</summary>
    public AgentRunOptions<TContext>? Options { get; init; }
}

/// <summary>
/// Represents the response from agent turn.
/// </summary>

public sealed record AgentTurnResponse<TContext>
{
    internal bool ContinueTurn { get; init; }

    /// <summary>Provider reason for an intermediate checkpoint.</summary>
    public string? CheckpointReason { get; init; }

    /// <summary>Gets the model usage recorded for this operation.</summary>
    public AgentUsage Usage { get; init; } = new();

    /// <summary>Creates an empty turn response.</summary>
    public AgentTurnResponse()
        : this(null, [], [], [], null, null)
    {
    }

    /// <summary>Creates a turn response with explicit values.</summary>
    public AgentTurnResponse(
        AgentFinalOutput? finalOutput,
        IReadOnlyList<AgentToolCall<TContext>> toolCalls,
        IReadOnlyList<AgentHandoffRequest<TContext>> handoffs,
        IReadOnlyList<AgentRunItem>? items,
        string? responseId,
        Agent<TContext>? effectiveAgent)
    {
        FinalOutput = finalOutput;
        ToolCalls = toolCalls;
        Handoffs = handoffs;
        Items = items;
        ResponseId = responseId;
        EffectiveAgent = effectiveAgent;
    }

    /// <summary>Gets the final output.</summary>
    public AgentFinalOutput? FinalOutput { get; init; }

    /// <summary>Gets the tool calls.</summary>
    public IReadOnlyList<AgentToolCall<TContext>> ToolCalls { get; init; }

    /// <summary>Gets the handoff requests.</summary>
    public IReadOnlyList<AgentHandoffRequest<TContext>> Handoffs { get; init; }

    /// <summary>Gets emitted run items.</summary>
    public IReadOnlyList<AgentRunItem>? Items { get; init; }

    /// <summary>Gets response id.</summary>
    public string? ResponseId { get; init; }

    /// <summary>Gets effective agent for output.</summary>
    public Agent<TContext>? EffectiveAgent { get; init; }

    /// <summary>Gets an empty default response value.</summary>
    public static AgentTurnResponse<TContext> Empty => new(null, [], [], [], null, null);
}

/// <summary>
/// Represents the result of agent run.
/// </summary>

public sealed record AgentRunResult<TContext>
{
    /// <summary>Provider reason for an intermediate checkpoint.</summary>
    public string? CheckpointReason { get; init; }

    /// <summary>Guardrail evaluations completed through this checkpoint.</summary>
    public IReadOnlyList<GuardrailResult> GuardrailResults { get; init; } = [];

    /// <summary>Gets the model usage recorded for this operation.</summary>
    public AgentUsage Usage { get; init; } = new();

    /// <summary>Creates a run result with full execution values.</summary>
    public AgentRunResult(
        AgentRunStatus status,
        string sessionKey,
        Agent<TContext> finalAgent,
        IReadOnlyList<AgentRunItem> items,
        IReadOnlyList<AgentConversationItem> conversation,
        int turnsExecuted,
        AgentFinalOutput? finalOutput,
        AgentApprovalRequest? approvalRequest,
        string? guardrailMessage,
        string? responseId,
        AgentRunState<TContext>? state)
    {
        Status = status;
        SessionKey = sessionKey;
        FinalAgent = finalAgent;
        Items = items;
        Conversation = conversation;
        TurnsExecuted = turnsExecuted;
        FinalOutput = finalOutput;
        ApprovalRequest = approvalRequest;
        GuardrailMessage = guardrailMessage;
        ResponseId = responseId;
        State = state;
    }

    /// <summary>Gets run status.</summary>
    public AgentRunStatus Status { get; init; }

    /// <summary>Gets session key.</summary>
    public string SessionKey { get; init; }

    /// <summary>Gets final agent.</summary>
    public Agent<TContext> FinalAgent { get; init; }

    /// <summary>Gets all run items.</summary>
    public IReadOnlyList<AgentRunItem> Items { get; init; }

    /// <summary>Gets conversation at completion.</summary>
    public IReadOnlyList<AgentConversationItem> Conversation { get; init; }

    /// <summary>Gets number of turns executed.</summary>
    public int TurnsExecuted { get; init; }

    /// <summary>Gets final output.</summary>
    public AgentFinalOutput? FinalOutput { get; init; }

    /// <summary>Gets the active approval request when applicable.</summary>
    public AgentApprovalRequest? ApprovalRequest { get; init; }

    /// <summary>Gets guardrail message when triggered.</summary>
    public string? GuardrailMessage { get; init; }

    /// <summary>Gets response id.</summary>
    public string? ResponseId { get; init; }

    /// <summary>Gets saved state for resumability.</summary>
    public AgentRunState<TContext>? State { get; init; }

    /// <summary>Gets whether run is waiting on approval.</summary>
    public bool RequiresApproval => Status == AgentRunStatus.ApprovalRequired;

    /// <summary>Gets whether final output was produced.</summary>
    public bool HasFinalOutput => FinalOutput is not null;

    /// <summary>Gets whether execution was interrupted.</summary>
    public bool IsInterrupted => Status is AgentRunStatus.ApprovalRequired or AgentRunStatus.GuardrailTriggered or AgentRunStatus.MaxTurnsExceeded or AgentRunStatus.Cancelled or AgentRunStatus.Checkpoint;
}

/// <summary>
/// Represents an agent stream event.
/// </summary>

public sealed record AgentStreamEvent
{
    /// <summary>Per-request usage on a terminal Responses event, when available.</summary>
    public AgentUsage? Usage { get; init; }

    /// <summary>Creates a stream event with required values.</summary>
    public AgentStreamEvent(string eventType, string agentName)
        : this(eventType, agentName, null, null, null, null)
    {
    }

    /// <summary>Creates a stream event with all values.</summary>
    public AgentStreamEvent(
        string eventType,
        string agentName,
        AgentRunItem? item,
        JsonNode? data,
        string? message,
        DateTimeOffset? timestampUtc)
    {
        EventType = eventType;
        AgentName = agentName;
        Item = item;
        Data = data;
        Message = message;
        TimestampUtc = timestampUtc;
    }

    /// <summary>Gets the event type.</summary>
    public string EventType { get; init; }

    /// <summary>Gets the agent name.</summary>
    public string AgentName { get; init; }

    /// <summary>Gets the associated run item.</summary>
    public AgentRunItem? Item { get; init; }

    /// <summary>Gets event data.</summary>
    public JsonNode? Data { get; init; }

    /// <summary>Gets event message.</summary>
    public string? Message { get; init; }

    /// <summary>Gets event timestamp.</summary>
    public DateTimeOffset? TimestampUtc { get; init; }
}
