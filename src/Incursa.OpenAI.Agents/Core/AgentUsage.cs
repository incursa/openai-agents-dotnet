using System.Text.Json.Nodes;

namespace Incursa.OpenAI.Agents;

/// <summary>Model request and token totals for a turn or run.</summary>
public sealed record AgentUsage
{
    /// <summary>Number of model requests, including requests without token reports.</summary>
    public int Requests { get; init; }

    /// <summary>Input token count.</summary>
    public long InputTokens { get; init; }

    /// <summary>Output token count.</summary>
    public long OutputTokens { get; init; }

    /// <summary>Reported total or the sum of input and output when omitted.</summary>
    public long TotalTokens { get; init; }

    /// <summary>Cached input tokens.</summary>
    public long CachedTokens { get; init; }

    /// <summary>Tokens written to the prompt cache.</summary>
    public long CacheWriteTokens { get; init; }

    /// <summary>Tokens written with a thirty-minute lifetime when fully reported.</summary>
    public long? CacheWriteTokens30Minutes { get; init; }

    /// <summary>Tokens written with a twelve-hour lifetime when fully reported.</summary>
    public long? CacheWriteTokens12Hours { get; init; }

    /// <summary>Reasoning tokens included in output.</summary>
    public long ReasoningTokens { get; init; }

    /// <summary>Detached per-request reports when raw usage preservation is enabled.</summary>
    public IReadOnlyList<JsonObject> RawUsage { get; init; } = [];

    internal AgentUsage Snapshot() => this with
    {
        RawUsage = RawUsage.Select(report => report.DeepClone().AsObject()).ToArray(),
    };

    internal AgentUsage Add(AgentUsage other)
    {
        bool split = (CacheWriteTokens == 0 || CacheWriteTokens30Minutes.HasValue)
            && (other.CacheWriteTokens == 0 || other.CacheWriteTokens30Minutes.HasValue)
            && (CacheWriteTokens30Minutes.HasValue || other.CacheWriteTokens30Minutes.HasValue);
        return new()
        {
            Requests = Requests + other.Requests,
            InputTokens = InputTokens + other.InputTokens,
            OutputTokens = OutputTokens + other.OutputTokens,
            TotalTokens = TotalTokens + other.TotalTokens,
            CachedTokens = CachedTokens + other.CachedTokens,
            CacheWriteTokens = CacheWriteTokens + other.CacheWriteTokens,
            CacheWriteTokens30Minutes = split ? (CacheWriteTokens30Minutes ?? 0) + (other.CacheWriteTokens30Minutes ?? 0) : null,
            CacheWriteTokens12Hours = split ? (CacheWriteTokens12Hours ?? 0) + (other.CacheWriteTokens12Hours ?? 0) : null,
            ReasoningTokens = ReasoningTokens + other.ReasoningTokens,
            RawUsage = [.. RawUsage, .. other.RawUsage],
        };
    }

    internal static AgentUsage FromResponse(JsonObject? report, bool preserveRaw)
    {
        static long? Count(JsonNode? node) => node is JsonValue value
            ? value.TryGetValue<long>(out long number) ? number
                : value.TryGetValue<int>(out int small) ? small : null
            : null;

        long? input = Count(report?["input_tokens"]);
        long? output = Count(report?["output_tokens"]);
        JsonObject? details = report?["input_tokens_details"] as JsonObject;
        long writes = Count(details?["cache_write_tokens"]) ?? 0;
        JsonObject? split = details?["cache_write_tokens_details"] as JsonObject;
        long? shortLived = Count(split?["ttl_30m_tokens"]);
        long? longLived = Count(split?["ttl_12h_tokens"]);
        return new()
        {
            Requests = 1,
            InputTokens = input ?? 0,
            OutputTokens = output ?? 0,
            TotalTokens = (report?.ContainsKey("total_tokens") == true ? Count(report["total_tokens"]) : input + output) ?? 0,
            CachedTokens = Count(details?["cached_tokens"]) ?? 0,
            CacheWriteTokens = writes,
            CacheWriteTokens30Minutes = shortLived + longLived == writes ? shortLived : null,
            CacheWriteTokens12Hours = shortLived + longLived == writes ? longLived : null,
            ReasoningTokens = Count((report?["output_tokens_details"] as JsonObject)?["reasoning_tokens"]) ?? 0,
            RawUsage = preserveRaw && report is not null ? [report.DeepClone().AsObject()] : [],
        };
    }
}
