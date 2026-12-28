namespace Incursa.OpenAI.Agents.Mcp;

/// <summary>
/// Configures retry and observation behavior for MCP calls.
/// </summary>

public sealed class McpClientOptions
{
    /// <summary>
    /// Gets or sets the number of retry attempts for transient MCP failures.
    /// </summary>

    public int RetryCount { get; init; } = 2;

    /// <summary>
    /// Gets or sets the delay between retry attempts.
    /// </summary>

    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Gets or sets the observer that receives MCP client telemetry.
    /// </summary>

    public IMcpClientObserver? Observer { get; init; }

    /// <summary>Maximum number of pages per tool listing, or null for no limit.</summary>
    public int? MaxListPages { get; init; }

    /// <summary>Optional ceiling on exponential retry delays.</summary>
    public TimeSpan? MaxRetryDelay { get; init; }

    /// <summary>Clear expired session identifiers for subsequent requests without repeating a tool call.</summary>
    public bool RenewExpiredSession { get; init; }
}
