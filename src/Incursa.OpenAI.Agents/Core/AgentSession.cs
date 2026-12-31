using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Incursa.OpenAI.Agents;

/// <summary>Represents persisted state for a running conversation session.</summary>
public sealed class AgentSession
{
    /// <summary>Remaining run limit at interruption.</summary>
    public int? MaxTurns { get; set; }

    /// <summary>Reason for a provider pause.</summary>
    public string? CheckpointReason { get; set; }

    // The admitted update may be identical to updates from earlier expired windows.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal int? RenewalIndex { get; set; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool HistoryChanged { get; set; }

    /// <summary>Guardrail evaluations completed through this checkpoint.</summary>
    public IReadOnlyList<GuardrailResult> GuardrailResults { get; set; } = [];

    /// <summary>User messages staged for the next model call.</summary>
    public IReadOnlyList<string> PendingInput { get; set; } = [];

    /// <summary>Transfer to complete after pending tool decisions.</summary>
    public AgentConversationItem? PendingHandoff { get; set; }

    /// <summary>Whether destination input checks must remain enabled on resume.</summary>
    public bool RequiresHandoffInputGuardrails { get; set; }

    /// <summary>Model usage recorded for the current run.</summary>
    public AgentUsage Usage { get; set; } = new();

    /// <summary>Gets or sets the unique session key.</summary>
    public required string SessionKey { get; init; }

    /// <summary>Gets or sets the persisted conversation items.</summary>
    public List<AgentConversationItem> Conversation { get; set; } = [];

    /// <summary>Gets or sets the last active agent name.</summary>
    public string? CurrentAgentName { get; set; }

    /// <summary>Gets or sets the last model response identifier.</summary>
    public string? LastResponseId { get; set; }

    /// <summary>Gets or sets turn count already executed.</summary>
    public int TurnsExecuted { get; set; }

    /// <summary>Gets or sets pending approvals for resumed runs.</summary>
    public List<AgentSessionPendingApproval> PendingApprovals { get; set; } = [];

    /// <summary>Gets or sets session creation time.</summary>
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Gets or sets session update time.</summary>
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Gets or sets session expiration timestamp.</summary>
    public DateTimeOffset? ExpiresUtc { get; set; }

    /// <summary>Gets or sets number of trimmed items from compaction.</summary>
    public int TrimmedItemCount { get; set; }

    /// <summary>Gets or sets optimistic concurrency version.</summary>
    public long Version { get; set; }

    /// <summary>Creates a detached copy of session state for immutable operations.</summary>
    /// <returns>A cloned session instance.</returns>
    public AgentSession Clone() => new()
    {
        SessionKey = SessionKey,
        MaxTurns = MaxTurns,
        CheckpointReason = CheckpointReason,
        RenewalIndex = RenewalIndex,
        HistoryChanged = HistoryChanged,
        Conversation = Snapshot(Conversation),
        Usage = Usage.Snapshot(),
        GuardrailResults = GuardrailResults.Select(result => result.Snapshot()).ToArray(),
        PendingInput = PendingInput.ToArray(),
        PendingHandoff = PendingHandoff is null ? null : PendingHandoff with { Data = PendingHandoff.Data?.DeepClone() },
        RequiresHandoffInputGuardrails = RequiresHandoffInputGuardrails,
        CurrentAgentName = CurrentAgentName,
        LastResponseId = LastResponseId,
        TurnsExecuted = TurnsExecuted,
        PendingApprovals = PendingApprovals.Select(item => item with { Arguments = item.Arguments?.DeepClone() }).ToList(),
        CreatedUtc = CreatedUtc,
        UpdatedUtc = UpdatedUtc,
        ExpiresUtc = ExpiresUtc,
        TrimmedItemCount = TrimmedItemCount,
        Version = Version,
    };

    internal static List<AgentConversationItem> Snapshot(IEnumerable<AgentConversationItem> items)
        => items.Where(item => item is not null).Select(item => item with { Data = item.Data?.DeepClone() }).ToList();

    internal bool MatchesHistory(IReadOnlyList<AgentConversationItem> expected)
        => Conversation.Count == expected.Count && StartsWith(Conversation, expected);

    internal static bool StartsWith(IReadOnlyList<AgentConversationItem> history, IReadOnlyList<AgentConversationItem> prefix)
        => history.Count >= prefix.Count && history.Zip(prefix).All(pair =>
            pair.First with { Data = pair.Second.Data } == pair.Second
            && JsonNode.DeepEquals(pair.First.Data, pair.Second.Data));

    internal bool CanMergeAppend(AgentSession latest)
        => latest.Conversation.Count > Conversation.Count && StartsWith(latest.Conversation, Conversation)
            && latest.CheckpointReason is null && CheckpointReason is null
            && latest.PendingHandoff is null && PendingHandoff is null
            && latest.PendingInput.SequenceEqual(PendingInput)
            && MatchesApprovals(latest);

    internal bool MatchesApprovals(AgentSession latest)
        => (PendingApprovals.Count == 0 || latest.CurrentAgentName == CurrentAgentName)
            && latest.PendingApprovals.Count == PendingApprovals.Count
            && latest.PendingApprovals.Zip(PendingApprovals).All(pair =>
                pair.First with { Arguments = pair.Second.Arguments } == pair.Second
                && JsonNode.DeepEquals(pair.First.Arguments, pair.Second.Arguments));

    internal bool HasPendingWork()
    {
        if (PendingApprovals.Count > 0 || PendingHandoff is not null || CheckpointReason is not null || PendingInput.Count > 0)
        {
            return true;
        }

        var open = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Conversation)
        {
            if (item.ToolCallId is string id)
            {
                if (item.ItemType is AgentItemTypes.ToolCall or "mcp_approval_request" or "program")
                {
                    open.Add(id);
                }
                else if (item.ItemType is AgentItemTypes.ToolOutput or AgentItemTypes.ApprovalRejected or "mcp_approval_response" or "program_output")
                {
                    open.Remove(id);
                }
            }
        }

        return open.Count != 0;
    }

    /// <summary>Return a detached history window, deferring compaction until tool decisions and calls finish.</summary>
    public AgentSession Compact(AgentSessionStoreOptions options)
    {
        AgentSession copy = Clone();
        if (options.CompactionMode == Sessions.None || copy.HasPendingWork())
        {
            return copy;
        }

        int count = copy.Conversation.Count;
        int start = options.MaxConversationItems is int limit ? Math.Max(0, count - Math.Max(0, limit)) : 0;
        if (options.MaxTurns is int turns && turns > 0)
        {
            for (int i = count - 1; i >= start; i--)
            {
                if (copy.Conversation[i].ItemType == AgentItemTypes.UserInput && --turns == 0)
                {
                    start = i;
                    break;
                }
            }
        }

        if (start > 0)
        {
            copy.Conversation.RemoveRange(0, start);
            copy.Conversation = PruneOrphans(copy.Conversation);
            copy.TrimmedItemCount += count - copy.Conversation.Count;
            copy.LastResponseId = null;
        }

        return copy;
    }

    internal static List<AgentConversationItem> PruneOrphans(IReadOnlyList<AgentConversationItem> items, string? activeHandoff = null)
    {
        var calls = new Dictionary<string, int>(StringComparer.Ordinal);
        var keep = new bool[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            AgentConversationItem item = items[i];
            if (item.ToolCallId is string id)
            {
                if (item.ItemType is AgentItemTypes.ToolCall or "mcp_approval_request" or "program" or AgentItemTypes.HandoffRequested)
                {
                    if (item.ItemType == AgentItemTypes.HandoffRequested && id == activeHandoff)
                    {
                        keep[i] = true;
                    }

                    calls[id] = i;
                    continue;
                }

                if (item.ItemType is AgentItemTypes.ToolOutput or AgentItemTypes.ApprovalRejected or "mcp_approval_response" or "program_output" or AgentItemTypes.HandoffOccurred)
                {
                    if (!calls.Remove(id, out int index))
                    {
                        continue;
                    }

                    keep[index] = true;
                }
            }

            keep[i] = true;
        }

        return items.Where((_, index) => keep[index]).ToList();
    }
}
