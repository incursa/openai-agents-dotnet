#pragma warning disable OPENAI001
#pragma warning disable SCME0001

using System.ClientModel.Primitives;
using OpenAI.Responses;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Incursa.OpenAI.Agents;

internal sealed class OpenAiResponsesResponseMapper
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    internal AgentTurnResponse<TContext> Map<TContext>(OpenAiResponsesResponse response, OpenAiResponsesTurnPlan<TContext> plan)
    {
        bool preserveRaw = plan.EffectiveAgent.ModelSettings.TryGetValue("preserve_raw_usage", out object? raw) && raw is true;
        bool persistent = OpenAiPersistentReasoning.Validate(plan.EffectiveAgent, false);
        bool checkpoint = persistent && OpenAiPersistentReasoning.IsCheckpoint(response.Raw);
        bool continuing = persistent && response.Raw["end_turn"]?.GetValue<bool>() == false;
        if (!checkpoint && (response.Raw["status"]?.GetValue<string>() is "failed" or "incomplete" or "cancelled" or "canceled" or "queued" or "in_progress"
            || response.Raw["error"] is not null || response.Raw["incomplete_details"] is not null))
        {
            throw new OpenAiResponseException(response.Raw["status"]?.ToString() ?? "unfinished output", response.Raw, preserveRaw);
        }

        List<AgentToolCall<TContext>> toolCalls = [];
        List<AgentHandoffRequest<TContext>> handoffs = [];
        List<AgentRunItem> items = [];
        string? finalText = null;
        JsonNode? structured = null;

        ResponseResult? result = response.Result;
        if (result is null)
        {
            try
            {
                result = OpenAiSdkSerialization.ReadModel<ResponseResult>(response.Raw);
            }
            catch
            {
            }
        }

        bool hosted = plan.EffectiveAgent.HostedTools.Count > 0;
        bool hasCaller = (response.Raw["output"] as JsonArray)?.OfType<JsonObject>().Any(item => item["caller"] is not null || item["phase"] is not null || item["approval_required"] is not null) == true;
        if (result is not null && !persistent && !hosted && !hasCaller)
        {
            foreach (ResponseItem outputItem in result.OutputItems)
            {
                switch (outputItem)
                {
                    case MessageResponseItem message:
                        JsonObject rawMessage = SerializeModelSafely(message, "message");
                        finalText ??= ExtractText(rawMessage["content"]);
                        structured ??= ExtractStructured(rawMessage["content"]);
                        items.Add(new AgentRunItem(AgentItemTypes.MessageOutput, "assistant", plan.EffectiveAgent.Name)
                        {
                            Text = finalText,
                            Data = structured,
                            TimestampUtc = DateTimeOffset.UtcNow,
                        });
                        break;

                    case ReasoningResponseItem reasoning:
                        items.Add(MapReasoningItem(plan.EffectiveAgent.Name, reasoning));
                        break;

                    case FunctionCallResponseItem functionCall:
                        MapToolCall(plan, toolCalls, handoffs, functionCall.CallId, functionCall.FunctionName, functionCall.FunctionArguments?.ToString(), functionCall.Status?.ToString().ToLowerInvariant(), false, null, "function", CreateToolOrigin("function"));
                        break;

                    case McpToolCallApprovalRequestItem approvalRequest:
                        JsonObject approvalRequestJson = SerializeModelSafely(approvalRequest, "mcp_approval_request");
                        toolCalls.Add(new AgentToolCall<TContext>(
                            approvalRequest.Id ?? Guid.NewGuid().ToString("n"),
                            approvalRequest.ToolName,
                            ParseJsonNode(approvalRequest.ToolArguments is null ? null : JsonValue.Create(approvalRequest.ToolArguments.ToString())),
                            true,
                            TryGetPatchString(approvalRequest.Patch, "$.approval_reason"u8),
                            "mcp",
                            CreateToolOrigin("mcp", approvalRequestJson)));
                        break;

                    case McpToolCallItem mcpCall:
                        MapToolCall(plan, toolCalls, handoffs, mcpCall.Id ?? Guid.NewGuid().ToString("n"), mcpCall.ToolName, mcpCall.ToolArguments?.ToString(), TryGetPatchString(mcpCall.Patch, "$.status"u8), false, null, "mcp", CreateToolOrigin("mcp", SerializeModelSafely(mcpCall, "mcp_call")));
                        break;

                    case McpToolDefinitionListItem mcpList:
                        items.Add(new AgentRunItem(AgentItemTypes.McpListTools, "system", plan.EffectiveAgent.Name)
                        {
                            Data = SerializeModelSafely(mcpList, "mcp_list_tools"),
                            TimestampUtc = DateTimeOffset.UtcNow,
                        });
                        break;

                    default:
                        MapRawOutputItem(plan, SerializeModelSafely(outputItem, "unknown"), toolCalls, handoffs, items, ref finalText, ref structured);
                        break;
                }
            }
        }
        else if (response.Raw["output"] is JsonArray rawOutput)
        {
            foreach (JsonObject rawItem in rawOutput.OfType<JsonObject>())
            {
                MapRawOutputItem(plan, rawItem, toolCalls, handoffs, items, ref finalText, ref structured);
            }
        }

        if (plan.EffectiveAgent.HostedMcpTools.Count > 0)
        {
            for (int i = toolCalls.Count - 1; i >= 0; i--)
            {
                var call = toolCalls[i];
                if (call.ToolType != "mcp")
                {
                    continue;
                }

                var server = plan.EffectiveAgent.HostedMcpTools.SingleOrDefault(item => item.ServerLabel == call.ToolOrigin?.McpServerName)
                    ?? throw new InvalidOperationException("Unknown hosted MCP server.");
                if (!call.RequiresApproval)
                {
                    // The hosted server has already executed this call.
                    toolCalls.RemoveAt(i);
                    items.Add(new AgentRunItem("mcp_call", "assistant", plan.EffectiveAgent.Name)
                    {
                        Name = call.ToolName,
                        ToolCallId = call.CallId,
                        ToolOrigin = call.ToolOrigin,
                        Data = (response.Raw["output"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(item => item["id"]?.ToString() == call.CallId)?.DeepClone(),
                    });
                    continue;
                }

                toolCalls[i] = call with
                {
                    ToolType = "hosted_mcp",
                    ToolOrigin = call.ToolOrigin! with { RecipientId = McpRecipient.Id(server.ServerUrl, server.ConnectorId, call.ToolName) },
                };
            }
        }

        AgentFinalOutput? finalOutput = null;
        if (!checkpoint && !continuing && handoffs.Count == 0
            && toolCalls.Count == 0
            && (finalText is not null || structured is not null))
        {
            if (finalText is null && structured is not null)
            {
                finalText = structured.ToJsonString(SerializerOptions);
            }

            finalOutput = new AgentFinalOutput(finalText, structured, plan.EffectiveAgent.OutputContract?.ClrType, NormalizeId(response.Id));
        }

        return new AgentTurnResponse<TContext>(finalOutput, toolCalls, handoffs, items, NormalizeId(response.Id), plan.EffectiveAgent)
        {
            CheckpointReason = checkpoint ? OpenAiPersistentReasoning.Expired : null,
            ContinueTurn = continuing,
            Usage = AgentUsage.FromResponse(response.Raw["usage"] as JsonObject, preserveRaw),
        };
    }

    internal static string? NormalizeId(string? id)
        => string.IsNullOrWhiteSpace(id) || id == "__fake_id__" ? null : id;

    internal static AgentRunItem? TryMapStreamingOutputItem(string agentName, JsonObject item)
    {
        ResponseItem typedItem;
        try
        {
            typedItem = OpenAiSdkSerialization.ReadModel<ResponseItem>(item);
        }
        catch
        {
            return TryMapUnknownStreamingOutputItem(agentName, item);
        }

        return typedItem switch
        {
            MessageResponseItem => new AgentRunItem(AgentItemTypes.MessageOutput, "assistant", agentName)
            {
                Text = ExtractText(item["content"]),
                Data = ExtractStructured(item["content"]),
                TimestampUtc = DateTimeOffset.UtcNow,
            },
            ReasoningResponseItem reasoning => MapReasoningItem(agentName, reasoning),
            FunctionCallResponseItem functionCall => new AgentRunItem(AgentItemTypes.ToolCall, "assistant", agentName)
            {
                Name = functionCall.FunctionName,
                ToolCallId = functionCall.CallId ?? functionCall.Id,
                Data = ParseJsonNode(JsonValue.Create(functionCall.FunctionArguments?.ToString())),
                Status = item["status"]?.GetValue<string>(),
                ToolOrigin = CreateToolOrigin("function"),
                TimestampUtc = DateTimeOffset.UtcNow,
            },
            McpToolCallItem mcpCall => new AgentRunItem(AgentItemTypes.ToolCall, "assistant", agentName)
            {
                Name = mcpCall.ToolName,
                ToolCallId = mcpCall.Id,
                Data = ParseJsonNode(JsonValue.Create(mcpCall.ToolArguments?.ToString())),
                Status = item["status"]?.GetValue<string>(),
                ToolOrigin = CreateToolOrigin("mcp", item),
                TimestampUtc = DateTimeOffset.UtcNow,
            },
            McpToolDefinitionListItem => new AgentRunItem(AgentItemTypes.McpListTools, "system", agentName)
            {
                Data = item.DeepClone(),
                TimestampUtc = DateTimeOffset.UtcNow,
            },
            _ => TryMapUnknownStreamingOutputItem(agentName, item),
        };
    }

    private static void MapToolCall<TContext>(
        OpenAiResponsesTurnPlan<TContext> plan,
        List<AgentToolCall<TContext>> toolCalls,
        List<AgentHandoffRequest<TContext>> handoffs,
        string? callId,
        string toolName,
        string? argumentsJson,
        string? status,
        bool requiresApproval,
        string? approvalReason,
        string toolType,
        ToolOrigin toolOrigin)
    {
        JsonNode? arguments = ParseJsonNode(argumentsJson is null ? null : JsonValue.Create(argumentsJson));
        if (plan.HandoffMap.TryGetValue(toolName, out AgentHandoff<TContext>? handoff))
        {
            handoffs.Add(new AgentHandoffRequest<TContext>(handoff.Name, handoff.TargetAgent, arguments, status) { CallId = callId });
            return;
        }

        toolCalls.Add(new AgentToolCall<TContext>(
            callId ?? Guid.NewGuid().ToString("n"),
            toolName,
            arguments,
            requiresApproval,
            approvalReason,
            toolType,
            toolOrigin));
    }

    private static void MapRawOutputItem<TContext>(
        OpenAiResponsesTurnPlan<TContext> plan,
        JsonObject rawItem,
        List<AgentToolCall<TContext>> toolCalls,
        List<AgentHandoffRequest<TContext>> handoffs,
        List<AgentRunItem> items,
        ref string? finalText,
        ref JsonNode? structured)
    {
        string? type = rawItem["type"]?.GetValue<string>();

        switch (type)
        {
            case "program" or "program_output" or "web_search_call" or "image_generation_call" when plan.EffectiveAgent.HostedTools.Count > 0:
                string? programId = rawItem["call_id"]?.ToString();
                if (type is "program" or "program_output")
                {
                    if (string.IsNullOrWhiteSpace(programId) || !plan.EffectiveAgent.HostedTools.Any(tool => tool["type"]?.ToString() == "programmatic_tool_calling"))
                    {
                        throw new InvalidOperationException("Unexpected program item.");
                    }

                    if (type == "program")
                    {
                        plan.ActivePrograms.Add(programId);
                    }
                    else
                    {
                        plan.ActivePrograms.Remove(programId);
                    }
                }

                items.Add(new AgentRunItem(type, "assistant", plan.EffectiveAgent.Name) { Data = rawItem.DeepClone(), ToolCallId = programId });
                break;
            case "reasoning_deadline" or "current_time_reminder" or "clock_call" or "clock_call_output" or "configuration_update" or "compaction":
                items.Add(new AgentRunItem(type, "assistant", plan.EffectiveAgent.Name) { Data = rawItem.DeepClone() });
                break;
            case "message":
                var messageText = ExtractText(rawItem["content"]);
                var messageValue = ExtractStructured(rawItem["content"]);
                if (rawItem["phase"]?.ToString() != "commentary")
                {
                    finalText ??= messageText;
                    structured ??= messageValue;
                }

                items.Add(new AgentRunItem(AgentItemTypes.MessageOutput, "assistant", plan.EffectiveAgent.Name)
                {
                    Text = rawItem["phase"] is null ? finalText : messageText,
                    Data = rawItem["phase"] is null ? structured : messageValue,
                    Status = rawItem["phase"]?.ToString(),
                    TimestampUtc = DateTimeOffset.UtcNow,
                });
                break;

            case "reasoning":
                items.Add(new AgentRunItem(AgentItemTypes.Reasoning, "assistant", plan.EffectiveAgent.Name)
                {
                    Data = rawItem.DeepClone(),
                    TimestampUtc = DateTimeOffset.UtcNow,
                });
                break;

            case "function_call" or "tool_call":
                string functionToolType = rawItem["tool_type"]?.GetValue<string>() ?? "function";
                var origin = CreateToolOrigin(functionToolType, rawItem);
                if (rawItem["caller"] is JsonObject caller && caller["type"]?.ToString() != "direct")
                {
                    if (caller["type"]?.ToString() != "program" || caller["caller_id"]?.ToString() is not string parent
                        || !plan.ActivePrograms.Contains(parent) || plan.HandoffMap.ContainsKey(rawItem["name"]?.ToString() ?? ""))
                    {
                        throw new InvalidOperationException("The tool caller has no active parent program.");
                    }

                    origin = origin with { ProgramCallId = parent };
                }

                MapToolCall(plan, toolCalls, handoffs, rawItem["call_id"]?.GetValue<string>() ?? rawItem["id"]?.GetValue<string>(), rawItem["name"]?.GetValue<string>() ?? string.Empty, rawItem["arguments"]?.GetValue<string>(), rawItem["status"]?.GetValue<string>(), rawItem["approval_required"]?.GetValue<bool>() ?? false, rawItem["approval_reason"]?.GetValue<string>(), functionToolType, origin);
                break;

            case "mcp_approval_request":
                JsonObject mcpApprovalJson = rawItem;
                toolCalls.Add(new AgentToolCall<TContext>(
                    rawItem["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("n"),
                    rawItem["name"]?.GetValue<string>() ?? string.Empty,
                    ParseJsonNode(rawItem["arguments"]),
                    true,
                    rawItem["approval_reason"]?.GetValue<string>(),
                    "mcp",
                    CreateToolOrigin("mcp", mcpApprovalJson)));
                break;

            case "mcp_call" or "mcp_tool_call":
                MapToolCall(plan, toolCalls, handoffs, rawItem["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("n"), rawItem["name"]?.GetValue<string>() ?? string.Empty, rawItem["arguments"]?.GetValue<string>(), rawItem["status"]?.GetValue<string>(), false, null, "mcp", CreateToolOrigin("mcp", rawItem));
                break;

            case "mcp_list_tools":
                items.Add(new AgentRunItem(AgentItemTypes.McpListTools, "system", plan.EffectiveAgent.Name)
                {
                    Data = rawItem.DeepClone(),
                    TimestampUtc = DateTimeOffset.UtcNow,
                });
                break;
        }
    }

    private static AgentRunItem? TryMapUnknownStreamingOutputItem(string agentName, JsonObject item)
    {
        string? type = item["type"]?.GetValue<string>();
        return type switch
        {
            "message" => new AgentRunItem(AgentItemTypes.MessageOutput, "assistant", agentName)
            {
                Text = ExtractText(item["content"]),
                Data = ExtractStructured(item["content"]),
                TimestampUtc = DateTimeOffset.UtcNow,
            },
            "reasoning" => new AgentRunItem(AgentItemTypes.Reasoning, "assistant", agentName)
            {
                Data = item.DeepClone(),
                TimestampUtc = DateTimeOffset.UtcNow,
            },
            "function_call" or "tool_call" => new AgentRunItem(AgentItemTypes.ToolCall, "assistant", agentName)
            {
                Name = item["name"]?.GetValue<string>(),
                ToolCallId = item["call_id"]?.GetValue<string>() ?? item["id"]?.GetValue<string>(),
                Data = ParseJsonNode(item["arguments"]),
                Status = item["status"]?.GetValue<string>(),
                ToolOrigin = CreateToolOrigin(item["tool_type"]?.GetValue<string>() ?? "function", item),
                TimestampUtc = DateTimeOffset.UtcNow,
            },
            "mcp_list_tools" => new AgentRunItem(AgentItemTypes.McpListTools, "system", agentName)
            {
                Data = item.DeepClone(),
                TimestampUtc = DateTimeOffset.UtcNow,
            },
            _ => null,
        };
    }

    private static AgentRunItem MapReasoningItem(string agentName, ReasoningResponseItem item)
        => new(AgentItemTypes.Reasoning, "assistant", agentName)
        {
            Data = SerializeModelSafely(item, "reasoning"),
            TimestampUtc = DateTimeOffset.UtcNow,
        };

    private static ToolOrigin CreateToolOrigin(string? toolType, JsonObject? item = null)
    {
        if (string.Equals(toolType, "mcp", StringComparison.OrdinalIgnoreCase))
        {
            return new ToolOrigin(ToolOriginType.Mcp, item?["server_label"]?.GetValue<string>(), null, null);
        }

        if (string.Equals(toolType, "agent_as_tool", StringComparison.OrdinalIgnoreCase))
        {
            return new ToolOrigin(
                ToolOriginType.AgentAsTool,
                null,
                item?["agent_name"]?.GetValue<string>(),
                item?["agent_tool_name"]?.GetValue<string>());
        }

        return new ToolOrigin(ToolOriginType.Function);
    }

    private static string? TryGetPatchString(JsonPatch patch, ReadOnlySpan<byte> path)
        => patch.Contains(path) ? patch.GetString(path) : null;

    private static JsonObject SerializeModelSafely<T>(T value, string fallbackType)
    {
        try
        {
            return OpenAiSdkSerialization.ToJsonObject(value);
        }
        catch
        {
            return new JsonObject
            {
                ["type"] = fallbackType,
            };
        }
    }

    private static string? ExtractText(JsonNode? content)
    {
        if (content is JsonArray array)
        {
            string[] parts = array
                .OfType<JsonObject>()
                .Select(node => node["text"]?.GetValue<string>())
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .ToArray()!;
            return parts.Length > 0 ? string.Join(Environment.NewLine, parts) : null;
        }

        return content?["text"]?.GetValue<string>();
    }

    private static JsonNode? ExtractStructured(JsonNode? content)
    {
        if (content is JsonArray array)
        {
            return array.OfType<JsonObject>().FirstOrDefault(node => node["type"]?.GetValue<string>() is not "output_text");
        }

        return null;
    }

    private static JsonNode? ParseJsonNode(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out string? text) && !string.IsNullOrWhiteSpace(text))
        {
            try
            {
                return JsonNode.Parse(text);
            }
            catch
            {
                return new JsonObject { ["value"] = text };
            }
        }

        return node.DeepClone();
    }
}
