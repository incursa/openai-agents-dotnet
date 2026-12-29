using System.Text.Json;
using System.Text.Json.Nodes;

namespace Incursa.OpenAI.Agents;

internal static class OpenAiPersistentReasoning
{
    internal const string Expired = "reasoning_deadline_exceeded";
    internal const string Unrecoverable = "unrecoverable_tool_invocation";

    internal static bool IsTiming(string type)
        => type is "reasoning_deadline" or "current_time_reminder" or "clock_call" or "clock_call_output" or "configuration_update";

    internal static bool Validate<TContext>(Agent<TContext> agent, bool renewal)
    {
        var settings = agent.ModelSettings;
        var reasoning = settings.TryGetValue("reasoning", out var value) ? JsonSerializer.SerializeToNode(value) as JsonObject : null;
        var persistent = (reasoning?["experimental"] as JsonObject)?["persistent"];
        if (!renewal && persistent is null)
        {
            return false;
        }

        if (persistent is not JsonObject config || config["deadline"]?.ToString() != "24h" || reasoning?["effort"] is not null)
        {
            throw new InvalidOperationException("Persistent reasoning requires a 24h deadline and no reasoning effort.");
        }

        if (settings.ContainsKey("truncation") || settings.ContainsKey("conversation"))
        {
            throw new InvalidOperationException("Persistent reasoning requires local history without truncation.");
        }

        foreach (string key in new[] { "extra_args", "extra_body" })
        {
            if (settings.TryGetValue(key, out object? extra) && JsonSerializer.SerializeToNode(extra) is JsonObject body
                && body.Any(pair => pair.Key is "reasoning" or "include" or "tools" or "input" or "previous_response_id" or "truncation" or "conversation"))
            {
                throw new InvalidOperationException("Request overrides conflict with persistent reasoning.");
            }
        }

        if (agent.Tools.Select(tool => tool.Name).Concat(agent.HostedMcpTools.Select(tool => tool.ServerLabel))
            .Concat(agent.Handoffs.Select(item => item.ToolNameOverride ?? item.Name))
            .Any(name => name.Split('.').FirstOrDefault(part => part != "functions") == "clock"))
        {
            throw new InvalidOperationException("The clock namespace is reserved for persistent reasoning.");
        }

        return true;
    }

    internal static void ValidateUpdates(IEnumerable<AgentConversationItem> conversation)
    {
        foreach (var item in conversation)
        {
            if (item.ItemType == "configuration_update" && item.Data is JsonObject update && update["reasoning"] is not null
                && !JsonNode.DeepEquals(update, Renewal()))
            {
                throw new InvalidOperationException("Invalid persistent reasoning configuration update.");
            }
        }
    }

    internal static void ValidateCheckpoint<TContext>(AgentSession session, AgentRunState<TContext> state)
    {
        if (session.Version == 0)
        {
            return;
        }

        // A failed write may have saved either the entire admission or none of it.
        bool matches = session.RenewalIndex == state.RenewalIndex
            ? session.MatchesHistory(state.Conversation)
            : session.RenewalIndex is null && state.RenewalIndex == session.Conversation.Count
                && session.MatchesHistory(state.Conversation.Take(session.Conversation.Count).ToArray());
        if (!matches || session.CheckpointReason != Expired || session.TurnsExecuted != state.TurnsExecuted
            || session.CurrentAgentName != state.CurrentAgent.Name)
        {
            throw new InvalidOperationException("The renewal no longer matches the saved checkpoint.");
        }
    }

    internal static async ValueTask<AgentTurnRequest<TContext>> PrepareRenewalAsync<TContext>(
        AgentTurnRequest<TContext> request, int index, CancellationToken cancellationToken)
    {
        static bool IsRenewal(AgentConversationItem item)
            => item.ItemType == "configuration_update" && JsonNode.DeepEquals(item.Data, Renewal());

        var source = AgentSession.Snapshot(request.Conversation);
        if ((uint)index >= source.Count || !IsRenewal(source[index]))
        {
            throw new InvalidOperationException("The saved reasoning renewal is missing.");
        }

        var options = request.Options!;
        var updates = source.Where(IsRenewal).ToArray();
        var originals = source.ToHashSet(ReferenceEqualityComparer.Instance);
        var prepared = await OpenAiResponsesRequestMapper.PrepareConversationAsync(
            request with { Conversation = source.AsReadOnly() }, options, cancellationToken).ConfigureAwait(false);
        ValidateUpdates(prepared);
        // A copied subset of identical updates cannot identify which deadline it renews.
        var retained = prepared.ToHashSet(ReferenceEqualityComparer.Instance);
        bool preserved = retained.Contains(source[index])
            ? IsRenewal(source[index])
            : prepared.Count(item => !originals.Contains(item) && IsRenewal(item)) == updates.Count(item => !retained.Contains(item));
        if (!preserved)
        {
            throw new InvalidOperationException("Model input must preserve the fresh reasoning deadline renewal.");
        }

        return request with
        {
            Conversation = AgentSession.Snapshot(prepared),
            Options = options with { ModelInputFilterAsync = null, HandoffHistoryMode = AgentHandoffHistoryMode.PreserveFullHistory },
        };
    }

    internal static JsonObject Renewal() => new()
    {
        ["type"] = "configuration_update",
        ["reasoning"] = new JsonObject
        {
            ["experimental"] = new JsonObject { ["persistent"] = new JsonObject { ["deadline"] = "24h" } },
        },
    };

    internal static bool IsCheckpoint(JsonObject response)
    {
        if (response["status"]?.ToString() != "incomplete" || response["error"] is not null
            || response["incomplete_details"]?["reason"]?.ToString() != Expired || response["output"] is not JsonArray output)
        {
            return false;
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        HashSet<string> clocks = new(StringComparer.Ordinal);
        string? previous = null;
        foreach (JsonNode? node in output)
        {
            if (node is not JsonObject item || item["status"]?.ToString() is "in_progress" or "incomplete" or "pending")
            {
                return false;
            }

            var kind = item["type"]?.ToString();
            string? id = item["call_id"]?.ToString();
            bool valid = kind switch
            {
                "reasoning_deadline" => item["deadline"] is not null && item["reason"] is not null,
                "current_time_reminder" => item["current_time"] is not null,
                "clock_call" => !string.IsNullOrWhiteSpace(id) && seen.Add(id) && clocks.Add(id),
                "clock_call_output" => id is not null && clocks.Remove(id) && item["output"] is not null,
                "configuration_update" => previous == "compaction" && item["reasoning"] is null && item["text"] is not null,
                "reasoning" or "compaction" => !string.IsNullOrEmpty(item["encrypted_content"]?.ToString()),
                "message" => item["phase"]?.ToString() == "commentary" && item["status"]?.ToString() == "completed"
                    && item["content"] is JsonArray parts && parts.All(part => part?["type"]?.ToString() == "output_text" && part["text"] is not null),
                _ => false,
            };
            if (!valid)
            {
                return false;
            }

            previous = kind;
        }

        return clocks.Count == 0;
    }
}
