#pragma warning disable OPENAI001

using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Incursa.OpenAI.Agents;

/// <summary>Compact retained conversation history with an authenticated Responses HTTP client.</summary>
public sealed class OpenAiResponsesCompaction
{
    private readonly HttpClient client;

    /// <summary>Use a client with an API base address and authorization headers.</summary>
    public OpenAiResponsesCompaction(HttpClient client)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
    }

    /// <summary>Model identifier sent to the compaction endpoint.</summary>
    public string Model { get; init; } = "gpt-6-luna";

    /// <summary>Relative or absolute compact endpoint.</summary>
    public string Path { get; init; } = "v1/responses/compact";

    /// <summary>Largest complete snapshot eligible for replacement.</summary>
    public int? MaxRollbackItems { get; init; }

    /// <summary>Minimum number of non-user, non-summary items for automatic compaction.</summary>
    public int Threshold { get; init; } = 10;

    /// <summary>Compact a complete session snapshot and save it with its original version.</summary>
    public async Task<AgentUsage> CompactAsync(IAgentSessionStore store, string sessionKey, CancellationToken cancellationToken)
    {
        var session = await store.LoadAsync(sessionKey, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return new AgentUsage();
        }

        var (replacement, compactionUsage, _) = await PrepareAsync(session, false, ReasoningItemIdPolicy.Preserve,
            () => store.LoadAsync(sessionKey, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (replacement is null)
        {
            return compactionUsage;
        }

        try
        {
            replacement.Usage = session.Usage.Add(compactionUsage);
            await store.SaveAsync(replacement, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            error.Data[nameof(AgentUsage)] = compactionUsage;
            throw;
        }

        return compactionUsage;
    }

    internal async Task<(AgentSession? Replacement, AgentUsage Usage, IReadOnlyList<AgentConversationItem>? SurvivingHistory)> PrepareAsync(
        AgentSession session, bool automatic, ReasoningItemIdPolicy policy, Func<ValueTask<AgentSession?>> reload, CancellationToken token)
    {
        if (MaxRollbackItems is <= 0 || Threshold < 1)
        {
            throw new InvalidOperationException("Compaction limits must be positive.");
        }

        string model = Model.Trim().Split('/')[^1];
        string root = model.StartsWith("ft:", StringComparison.Ordinal) ? model[3..] : model;
        if (!root.StartsWith("gpt-", StringComparison.Ordinal) && !(root.Length > 1 && root[0] == 'o' && char.IsAsciiDigit(root[1])))
        {
            throw new InvalidOperationException("Compaction requires an OpenAI model.");
        }

        if (session.Conversation.Count == 0 || session.HasPendingWork() || session.Conversation.Count > MaxRollbackItems
            || session.ExpiresUtc <= DateTimeOffset.UtcNow)
        {
            return (null, new(), null);
        }

        // A custom store may expose a live collection instead of a detached snapshot.
        session = session.Clone();
        var input = new JsonArray();
        int candidates = 0;
        foreach (var item in OpenAiResponsesRequestMapper.MapInput(session.Conversation, policy))
        {
            JsonObject raw = OpenAiSdkSerialization.ToJsonObject(item);
            raw.Remove("created_by");
            if (raw["role"]?.ToString() != "user" && raw["type"]?.ToString() != "compaction")
            {
                candidates++;
            }

            input.Add(raw);
        }

        if (candidates == 0 || (automatic && candidates < Threshold))
        {
            return (null, new(), null);
        }

        var usage = new AgentUsage { Requests = 1 };
        try
        {
            using var response = await client.PostAsJsonAsync(Path, new { model = Model, input }, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonObject>(token).ConfigureAwait(false);
            usage = AgentUsage.FromResponse(body?["usage"] as JsonObject, false);
            var replacement = CreateReplacement(session, body);

            // Expiration can change the visible items without advancing the store version.
            var current = await reload().ConfigureAwait(false);
            if (current is null || current.ExpiresUtc <= DateTimeOffset.UtcNow || session.ExpiresUtc <= DateTimeOffset.UtcNow)
            {
                return (null, usage, []);
            }

            if (current.Version != session.Version || current.HasPendingWork())
            {
                return (null, usage, null);
            }

            return current.MatchesHistory(session.Conversation)
                ? (replacement, usage, null)
                : (null, usage, current.Conversation);
        }
        catch (Exception error)
        {
            error.Data[nameof(AgentUsage)] = usage;
            throw;
        }
    }

    private static AgentSession CreateReplacement(AgentSession session, JsonObject? body)
    {
        if (body?["output"] is not JsonArray { Count: > 0 } output || output.Any(item => item is not JsonObject entry
            || (string.IsNullOrWhiteSpace(entry["type"]?.ToString()) && (entry["role"] is null || entry["content"] is null))
            || (entry["type"]?.ToString() == "compaction" && string.IsNullOrWhiteSpace(entry["encrypted_content"]?.ToString()))))
        {
            throw new InvalidOperationException("The compaction response did not contain replayable output.");
        }

        var replacement = session.Clone();
        replacement.Conversation.Clear();
        foreach (JsonObject item in output.Cast<JsonObject>())
        {
            item.Remove("created_by");
            if (item["id"]?.ToString() == "__fake_id__")
            {
                item.Remove("id");
            }

            replacement.Conversation.Add(new AgentConversationItem("compacted_input", item["role"]?.ToString() ?? "assistant", session.CurrentAgentName ?? string.Empty)
            {
                Data = item.DeepClone(),
            });
        }

        replacement.LastResponseId = null;
        return replacement;
    }
}
