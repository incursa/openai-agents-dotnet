namespace Incursa.OpenAI.Agents;

/// <summary>Application decision after a failed model attempt.</summary>
public sealed class ModelRetryDecision
{
    /// <summary>Whether to retry within the turn budget.</summary>
    public bool Retry { get; init; }

    /// <summary>Delay before the next request.</summary>
    public TimeSpan Delay { get; init; }

    /// <summary>Explicitly permit repeating potentially completed provider-side work.</summary>
    public bool ApproveUnsafeReplay { get; init; }
}
