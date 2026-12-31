#pragma warning disable OPENAI001
#pragma warning disable SCME0001

using System.ClientModel.Primitives;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Incursa.OpenAI.Agents.Mcp;
using OpenAI.Responses;

namespace Incursa.OpenAI.Agents;

internal sealed class OpenAiResponsesRequestMapper
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly HostedMcpToolFactory? hostedMcpToolFactory;
    private readonly Func<object?, McpAuthContext?>? authContextFactory;

    internal OpenAiResponsesRequestMapper(
        HostedMcpToolFactory? hostedMcpToolFactory = null,
        Func<object?, McpAuthContext?>? authContextFactory = null)
    {
        this.hostedMcpToolFactory = hostedMcpToolFactory;
        this.authContextFactory = authContextFactory;
    }

    internal async ValueTask<OpenAiResponsesTurnPlan<TContext>> CreateAsync<TContext>(
        AgentTurnRequest<TContext> request,
        CancellationToken cancellationToken = default)
    {
        string model = request.Agent.Model ?? OpenAiModelDefaults.DefaultModel;
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException($"Agent '{request.Agent.Name}' must specify a model for OpenAI Responses runs.");
        }

        AgentRunOptions<TContext> options = request.Options ?? new AgentRunOptions<TContext>();
        string? instructions = request.Agent.Instructions is null
            ? null
            : await request.Agent.Instructions.ResolveAsync(
                new AgentInstructionContext<TContext>(request.Agent, request.Context, request.SessionKey, request.Conversation),
                cancellationToken).ConfigureAwait(false);

        CreateResponseOptions requestOptions = new()
        {
            Model = model,
            Instructions = instructions,
            PreviousResponseId = OpenAiResponsesResponseMapper.NormalizeId(request.PreviousResponseId),
        };

        requestOptions.Metadata["session_key"] = request.SessionKey;
        requestOptions.Metadata["agent_name"] = request.Agent.Name;
        requestOptions.Metadata["turn_number"] = request.TurnNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);

        IReadOnlyList<ResponseItem> inputItems = await BuildInputItemsAsync(request, options, cancellationToken).ConfigureAwait(false);
        foreach (ResponseItem inputItem in inputItems)
        {
            requestOptions.InputItems.Add(inputItem);
        }

        Dictionary<string, AgentHandoff<TContext>> handoffMap = new(StringComparer.Ordinal);

        HashSet<string> hosted = new(StringComparer.Ordinal);
        foreach (var definition in request.Agent.HostedTools)
        {
            string? type = definition["type"]?.GetValue<string>();
            if (type is not ("programmatic_tool_calling" or "web_search" or "image_generation") || !hosted.Add(type))
            {
                throw new InvalidOperationException("Unknown or duplicate hosted Responses tool.");
            }

            requestOptions.Tools.Add(OpenAiSdkSerialization.ReadModel<ResponseTool>(definition));
        }

        bool programmatic = hosted.Contains("programmatic_tool_calling");
        bool callable = false;
        HashSet<string> functions = new(StringComparer.Ordinal);
        foreach (IAgentTool<TContext> tool in request.Agent.Tools.ToArray())
        {
            if (!await tool.IsEnabledAsync(new AgentToolAvailabilityContext<TContext>(request.Agent, request.Context, request.SessionKey, request.Conversation), cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            if (!functions.Add(tool.Name))
            {
                throw new InvalidOperationException("Multiple enabled tools have the same name.");
            }

            var function = ResponseTool.CreateFunctionTool(
                tool.Name,
                BinaryData.FromString((tool.InputSchema?.DeepClone() ?? CreateDefaultToolSchema()).ToJsonString(SerializerOptions)),
                strictModeEnabled: null,
                functionDescription: tool.Description);
            if (tool is AgentTool<TContext> local)
            {
                if (local.AllowedCallers is { } callers)
                {
                    if (callers.Count == 0 || callers.Any(caller => caller is not ("direct" or "programmatic")))
                    {
                        throw new ArgumentException("Invalid function callers.", nameof(request));
                    }

                    callable |= callers.Contains("programmatic");
                    function.Patch.Set("$.allowed_callers"u8, BinaryData.FromObjectAsJson(callers));
                }

                if (local.OutputSchema is { } schema)
                {
                    if (schema["type"]?.ToString() != "object" && !(schema["type"] is JsonArray types && types.Count == 1 && types[0]?.ToString() == "object"))
                    {
                        throw new ArgumentException("Tool output schemas must describe objects.", nameof(request));
                    }

                    function.Patch.Set("$.output_schema"u8, BinaryData.FromString(schema.ToJsonString()));
                }
            }

            requestOptions.Tools.Add(function);
        }

        if (programmatic && !callable)
        {
            throw new InvalidOperationException("Programmatic tool calling requires an enabled program-callable function.");
        }

        foreach (AgentHandoff<TContext> handoff in request.Agent.Handoffs)
        {
            if (!await IsEnabledAsync(handoff, request, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            string toolName = handoff.ToolNameOverride ?? ToHandoffToolName(handoff.TargetAgent.Name);
            if (!functions.Add(toolName))
            {
                throw new InvalidOperationException("Handoff and tool names must be unique.");
            }

            handoffMap[toolName] = handoff;

            requestOptions.Tools.Add(ResponseTool.CreateFunctionTool(
                toolName,
                BinaryData.FromString((handoff.InputSchema?.DeepClone() ?? CreateDefaultToolSchema()).ToJsonString(SerializerOptions)),
                strictModeEnabled: null,
                functionDescription: handoff.Description ?? handoff.TargetAgent.HandoffDescription ?? $"Transfer to {handoff.TargetAgent.Name}."));
        }

        foreach (HostedMcpToolDefinition hostedMcp in request.Agent.HostedMcpTools)
        {
            HostedMcpToolDefinition resolved = hostedMcp;
            McpAuthContext? authContext = authContextFactory?.Invoke(request);
            if (hostedMcpToolFactory is not null)
            {
                resolved = await hostedMcpToolFactory.CreateAsync(hostedMcp, authContext, cancellationToken).ConfigureAwait(false);
            }

            requestOptions.Tools.Add(CreateHostedMcpTool(resolved));
        }

        if (request.Agent.OutputContract is not null)
        {
            requestOptions.TextOptions ??= new ResponseTextOptions();
            requestOptions.TextOptions.TextFormat = ResponseTextFormat.CreateJsonSchemaFormat(
                request.Agent.OutputContract.Name ?? "structured_output",
                BinaryData.FromString(request.Agent.OutputContract.Schema.ToJsonString(SerializerOptions)),
                jsonSchemaIsStrict: true);
        }

        JsonObject settings = OpenAiModelDefaults.Resolve(model, request.Agent.ModelSettings);
        if (OpenAiPersistentReasoning.Validate(request.Agent, request.Conversation.Any(item => OpenAiPersistentReasoning.IsTiming(item.ItemType))))
        {
            if (options.PreviousResponseId is not null)
            {
                throw new InvalidOperationException("Persistent reasoning requires local history.");
            }

            OpenAiPersistentReasoning.ValidateUpdates(request.Conversation);
            requestOptions.PreviousResponseId = null;
            requestOptions.Tools.Add(OpenAiSdkSerialization.ReadModel<ResponseTool>(new JsonObject { ["type"] = "clock" }));
            (settings["include"] ??= new JsonArray()).AsArray().Add("reasoning.encrypted_content");
        }

        if (requestOptions.Tools.Count == 0 && settings["prompt"] is null)
        {
            settings.Remove("parallel_tool_calls");
        }

        if (settings["tool_choice"] is JsonValue choice && choice.TryGetValue<string>(out string? name)
            && name is not ("auto" or "required" or "none"))
        {
            if (name == "programmatic_tool_calling" && !programmatic && !functions.Contains(name))
            {
                throw new InvalidOperationException("The programmatic tool is unavailable.");
            }

            settings["tool_choice"] = functions.Contains(name) && !hosted.Contains(name) && !(name == "mcp" && request.Agent.HostedMcpTools.Count > 0)
                ? new JsonObject { ["type"] = "function", ["name"] = name }
                : new JsonObject { ["type"] = name };
        }

        if (settings.Remove("include", out JsonNode? includes) && includes is JsonArray entries)
        {
            foreach (string entry in entries.Select(value => value!.GetValue<string>()).Distinct(StringComparer.Ordinal))
            {
                requestOptions.IncludedProperties.Add(entry);
            }
        }

        ApplyModelSettings(ref requestOptions, settings);
        var plan = new OpenAiResponsesTurnPlan<TContext>(requestOptions, request.Agent, handoffMap)
        {
            SendsFunctionOutputToServerHistory = (requestOptions.PreviousResponseId is not null || settings["conversation"] is not null)
                && inputItems.Any(item => item is FunctionCallOutputResponseItem),
        };
        foreach (var item in request.Conversation)
        {
            if (item.ItemType == "program" && item.ToolCallId is string id)
            {
                plan.ActivePrograms.Add(id);
            }
            else if (item.ItemType == "program_output" && item.ToolCallId is string completed)
            {
                plan.ActivePrograms.Remove(completed);
            }
        }

        return plan;
    }

    private static async ValueTask<IReadOnlyList<ResponseItem>> BuildInputItemsAsync<TContext>(
        AgentTurnRequest<TContext> request,
        AgentRunOptions<TContext> options,
        CancellationToken cancellationToken)
    {
        var conversation = await PrepareConversationAsync(request, options, cancellationToken).ConfigureAwait(false);
        return MapInput(conversation, options.ReasoningItemIdPolicy);
    }

    internal static IReadOnlyList<ResponseItem> MapInput(IReadOnlyList<AgentConversationItem> conversation, ReasoningItemIdPolicy policy)
    {
        List<ResponseItem> input = [];
        AgentConversationItem? previous = null;
        foreach (AgentConversationItem item in conversation)
        {
            if (item.ItemType == AgentItemTypes.ApprovalRequired
                || (item.ItemType == AgentItemTypes.FinalOutput && previous?.ItemType == AgentItemTypes.MessageOutput
                    && previous.Role == item.Role && previous.Text == item.Text && previous.AgentName == item.AgentName))
            {
                continue;
            }

            previous = item;
            input.Add(MapConversationItem(item, policy));
        }

        return input;
    }

    internal static async ValueTask<IReadOnlyList<AgentConversationItem>> PrepareConversationAsync<TContext>(
        AgentTurnRequest<TContext> request,
        AgentRunOptions<TContext> options,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentConversationItem> conversation = request.Conversation;

        if (ShouldNormalizeHandoffInput(request, options))
        {
            conversation = options.HandoffHistoryTransformerAsync is not null
                ? await options.HandoffHistoryTransformerAsync(
                    new AgentHandoffHistoryTransformContext<TContext>(
                        FindLastHandoffSourceAgentName(request.Conversation) ?? request.Agent.Name,
                        request.Agent.Name,
                        request.Context,
                        request.SessionKey,
                        FindLastHandoffArguments(request.Conversation, request.Agent.Name),
                        request.Conversation),
                    cancellationToken).ConfigureAwait(false)
                : NormalizeConversationForHandoff(request.Conversation);
        }

        if (options.ModelInputFilterAsync is not null)
        {
            conversation = await options.ModelInputFilterAsync(
                new AgentModelInputFilterContext<TContext>(
                    request.Agent,
                    request.Context,
                    request.SessionKey,
                    request.TurnNumber,
                    request.PreviousResponseId,
                    conversation),
                cancellationToken).ConfigureAwait(false);
        }

        return conversation;
    }

    private static ResponseItem MapConversationItem(AgentConversationItem item, ReasoningItemIdPolicy reasoningItemIdPolicy)
        => item.ItemType switch
        {
            _ when (OpenAiPersistentReasoning.IsTiming(item.ItemType) || item.ItemType is "compacted_input" or "compaction" or "mcp_call" or "program" or "program_output" or "web_search_call" or "image_generation_call" or AgentItemTypes.McpListTools)
                && item.Data is JsonObject raw => Replay(raw, reasoningItemIdPolicy),
            "mcp_approval_request" => OpenAiSdkSerialization.ReadModel<ResponseItem>(new JsonObject
            {
                ["type"] = item.ItemType,
                ["id"] = item.ToolCallId,
                ["server_label"] = item.ToolOrigin?.McpServerName,
                ["name"] = item.Name,
                ["arguments"] = item.Data?.ToJsonString(SerializerOptions) ?? "{}",
            }),
            "mcp_approval_response" => OpenAiSdkSerialization.ReadModel<ResponseItem>(new JsonObject
            {
                ["type"] = item.ItemType,
                ["approval_request_id"] = item.ToolCallId,
                ["approve"] = item.Data?.DeepClone(),
                ["reason"] = item.Text,
            }),
            AgentItemTypes.HandoffRequested when item.ToolCallId is not null => CreateFunctionCallItem(item),
            AgentItemTypes.HandoffOccurred when item.ToolCallId is not null => CreateFunctionCallOutputItem(item with { Text = $"Transferred to {item.AgentName}." }),
            AgentItemTypes.ApprovalRejected when item.ToolCallId is not null => CreateFunctionCallOutputItem(item),
            AgentItemTypes.UserInput or AgentItemTypes.MessageOutput or AgentItemTypes.FinalOutput or AgentItemTypes.GuardrailTripwire or AgentItemTypes.ApprovalRejected
                => CreateMessageItem(item),
            AgentItemTypes.ToolCall
                => CreateFunctionCallItem(item),
            AgentItemTypes.ToolOutput
                => CreateFunctionCallOutputItem(item),
            AgentItemTypes.Reasoning
                => CreateReasoningItem(item.Data, reasoningItemIdPolicy),
            _ => OpenAiSdkSerialization.ReadModel<ResponseItem>(new JsonObject
            {
                ["type"] = item.ItemType,
                ["role"] = item.Role,
                ["name"] = item.Name,
                ["content"] = item.Text,
                ["tool_call_id"] = item.ToolCallId,
                ["data"] = item.Data?.DeepClone(),
            }),
        };

    private static ResponseItem Replay(JsonObject raw, ReasoningItemIdPolicy policy)
    {
        var copy = raw.DeepClone().AsObject();
        copy.Remove("created_by");
        if (copy["id"]?.ToString() == "__fake_id__" || (policy == ReasoningItemIdPolicy.Omit && copy["type"]?.ToString() == "reasoning"))
        {
            copy.Remove("id");
        }

        return OpenAiSdkSerialization.ReadModel<ResponseItem>(copy);
    }

    private static MessageResponseItem CreateMessageItem(AgentConversationItem item)
    {
        ResponseContentPart contentPart = item.Role == "assistant"
            ? ResponseContentPart.CreateOutputTextPart(item.Text ?? string.Empty, [])
            : ResponseContentPart.CreateInputTextPart(item.Text ?? string.Empty);

        MessageResponseItem message = item.Role switch
        {
            "assistant" => ResponseItem.CreateAssistantMessageItem([contentPart]),
            "system" => ResponseItem.CreateSystemMessageItem([contentPart]),
            "developer" => ResponseItem.CreateDeveloperMessageItem([contentPart]),
            _ => ResponseItem.CreateUserMessageItem([contentPart]),
        };

        if (item.Role == "assistant" && item.Status is "commentary" or "final_answer")
        {
            message.Patch.Set("$.phase"u8, item.Status);
        }

        return message;
    }

    private static FunctionCallResponseItem CreateFunctionCallItem(AgentConversationItem item)
    {
        FunctionCallResponseItem toolCall = ResponseItem.CreateFunctionCallItem(
            item.ToolCallId ?? Guid.NewGuid().ToString("n"),
            item.Name ?? string.Empty,
            BinaryData.FromString((item.Data?.DeepClone() ?? new JsonObject()).ToJsonString(SerializerOptions)));

        if (TryParseFunctionCallStatus(item.Status, out FunctionCallStatus status))
        {
            toolCall.Status = status;
        }

        if (item.ToolOrigin?.ProgramCallId is string program)
        {
            toolCall.Patch.Set("$.caller"u8, BinaryData.FromObjectAsJson(new { type = "program", caller_id = program }));
        }

        return toolCall;
    }

    private static FunctionCallOutputResponseItem CreateFunctionCallOutputItem(AgentConversationItem item)
    {
        item = AgentToolResult.ForReplay(item);
        FunctionCallOutputResponseItem toolOutput = ResponseItem.CreateFunctionCallOutputItem(
            item.ToolCallId ?? Guid.NewGuid().ToString("n"),
            item.Text ?? item.Data?.ToJsonString(SerializerOptions) ?? string.Empty);

        if (TryParseFunctionCallOutputStatus(item.Status, out FunctionCallOutputStatus status))
        {
            toolOutput.Status = status;
        }

        if (item.ToolOrigin?.ProgramCallId is string program)
        {
            toolOutput.Patch.Set("$.caller"u8, BinaryData.FromObjectAsJson(new { type = "program", caller_id = program }));
        }

        return toolOutput;
    }

    private static ReasoningResponseItem CreateReasoningItem(JsonNode? node, ReasoningItemIdPolicy policy)
    {
        JsonObject normalized = NormalizeReasoningNode(node, policy);
        string summaryText = ExtractReasoningSummaryText(normalized["summary"]);
        ReasoningResponseItem reasoning = ResponseItem.CreateReasoningItem(summaryText);

        if (normalized["id"] is JsonValue idValue && idValue.TryGetValue<string>(out string? id) && !string.IsNullOrWhiteSpace(id))
        {
            reasoning.Id = id;
        }

        if (normalized["status"] is JsonValue statusValue
            && statusValue.TryGetValue<string>(out string? status)
            && Enum.TryParse(status, ignoreCase: true, out ReasoningStatus reasoningStatus))
        {
            reasoning.Status = reasoningStatus;
        }

        if (normalized["encrypted_content"] is JsonValue encryptedValue
            && encryptedValue.TryGetValue<string>(out string? encryptedContent)
            && !string.IsNullOrWhiteSpace(encryptedContent))
        {
            reasoning.EncryptedContent = encryptedContent;
        }

        return reasoning;
    }

    private static McpTool CreateHostedMcpTool(HostedMcpToolDefinition resolved)
    {
        McpTool tool = resolved.ServerUrl is not null
            ? new McpTool(resolved.ServerLabel, resolved.ServerUrl)
            : new McpTool(resolved.ServerLabel, resolved.ConnectorId ?? string.Empty);

        if (!string.IsNullOrWhiteSpace(resolved.ConnectorId))
        {
            tool.ConnectorId = resolved.ConnectorId;
        }

        tool.AuthorizationToken = resolved.Authorization;
        tool.ServerDescription = resolved.Description;
        if (resolved.Headers is not null)
        {
            tool.Headers = new Dictionary<string, string>(resolved.Headers, StringComparer.Ordinal);
        }
        tool.ToolCallApprovalPolicy = resolved.ApprovalRequired
            ? GlobalMcpToolCallApprovalPolicy.AlwaysRequireApproval
            : GlobalMcpToolCallApprovalPolicy.NeverRequireApproval;

        if (!string.IsNullOrWhiteSpace(resolved.ApprovalReason))
        {
            tool.Patch.Set("$.approval_reason"u8, resolved.ApprovalReason);
        }

        return tool;
    }

    private static void ApplyModelSettings(ref CreateResponseOptions options, JsonObject modelSettings)
    {
        ref JsonPatch patch = ref options.Patch;
        foreach (var pair in modelSettings)
        {
            if (IsExplicitTopLevelField(pair.Key))
            {
                continue;
            }

            ApplyJsonPatchValue(ref patch, BuildJsonPath(pair.Key), pair.Value);
        }
    }

    private static void ApplyJsonPatchValue(ref JsonPatch patch, string path, JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (KeyValuePair<string, JsonNode?> property in obj)
            {
                ApplyJsonPatchValue(ref patch, $"{path}.{property.Key}", property.Value);
            }

            return;
        }

        byte[] jsonPath = Encoding.UTF8.GetBytes(path);
        switch (node)
        {
            case null:
                patch.SetNull(jsonPath);
                return;
            case JsonValue value when value.TryGetValue<string>(out string? text):
                patch.Set(jsonPath, text);
                return;
            case JsonValue value when value.TryGetValue<bool>(out bool boolean):
                patch.Set(jsonPath, boolean);
                return;
            case JsonValue value when value.TryGetValue<int>(out int int32):
                patch.Set(jsonPath, int32);
                return;
            case JsonValue value when value.TryGetValue<long>(out long int64):
                patch.Set(jsonPath, int64);
                return;
            case JsonValue value when value.TryGetValue<decimal>(out decimal preciseNumber):
                patch.Set(jsonPath, preciseNumber);
                return;
            case JsonValue value when value.TryGetValue<double>(out double number):
                patch.Set(jsonPath, number);
                return;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++)
                {
                    ApplyJsonPatchValue(ref patch, $"{path}[{i}]", array[i]);
                }
                return;
            default:
                patch.Set(jsonPath, BinaryData.FromString(node.ToJsonString(SerializerOptions)));
                return;
        }
    }

    private static string BuildJsonPath(string propertyName)
        => $"$.{propertyName}";

    private static bool IsExplicitTopLevelField(string propertyName)
        => propertyName is "model" or "instructions" or "previous_response_id" or "metadata" or "input" or "tools" or "stream";

    private static bool TryParseFunctionCallStatus(string? value, out FunctionCallStatus status)
        => Enum.TryParse(value, ignoreCase: true, out status);

    private static bool TryParseFunctionCallOutputStatus(string? value, out FunctionCallOutputStatus status)
        => Enum.TryParse(value, ignoreCase: true, out status);

    private static bool ShouldNormalizeHandoffInput<TContext>(AgentTurnRequest<TContext> request, AgentRunOptions<TContext> options)
        => options.HandoffHistoryMode == AgentHandoffHistoryMode.NormalizeModelInputAfterHandoff
            && string.IsNullOrWhiteSpace(request.PreviousResponseId)
            && request.Conversation.Any(item => item.ItemType == AgentItemTypes.HandoffOccurred && string.Equals(item.AgentName, request.Agent.Name, StringComparison.Ordinal));

    private static IReadOnlyList<AgentConversationItem> NormalizeConversationForHandoff(IReadOnlyList<AgentConversationItem> conversation)
    {
        List<AgentConversationItem> retained = [];
        bool removedReasoning = false;
        foreach (var item in conversation)
        {
            string? type = item.ItemType == "compacted_input" ? item.Data?["type"]?.ToString() : item.ItemType;
            if (type == AgentItemTypes.Reasoning)
            {
                removedReasoning = true;
                continue;
            }

            if (removedReasoning && item.ItemType == "compacted_input" && type == "message"
                && item.Role == "assistant" && item.Data is JsonObject message && message.ContainsKey("id"))
            {
                var copy = message.DeepClone().AsObject();
                copy.Remove("id");
                retained.Add(item with { Data = copy });
            }
            else if (!OpenAiPersistentReasoning.IsTiming(item.ItemType) && item.ItemType is not AgentItemTypes.ToolCall
                and not "program" and not "program_output" and not AgentItemTypes.ToolOutput
                and not AgentItemTypes.ApprovalRequired and not AgentItemTypes.McpListTools)
            {
                retained.Add(item);
            }

            removedReasoning = false;
        }

        return retained;
    }

    private static string? FindLastHandoffSourceAgentName(IReadOnlyList<AgentConversationItem> conversation)
        => conversation.LastOrDefault(item => item.ItemType == AgentItemTypes.HandoffRequested)?.AgentName;

    private static JsonNode? FindLastHandoffArguments(IReadOnlyList<AgentConversationItem> conversation, string targetAgentName)
        => conversation.LastOrDefault(item => item.ItemType == AgentItemTypes.HandoffOccurred && string.Equals(item.AgentName, targetAgentName, StringComparison.Ordinal))?.Data?.DeepClone();

    private static JsonObject NormalizeReasoningNode(JsonNode? node, ReasoningItemIdPolicy policy)
    {
        JsonObject clone = node?.DeepClone() as JsonObject ?? new JsonObject { ["type"] = "reasoning" };
        if (policy == ReasoningItemIdPolicy.Omit || clone["id"]?.ToString() == "__fake_id__")
        {
            clone.Remove("id");
        }

        return clone;
    }

    private static string ExtractReasoningSummaryText(JsonNode? node)
    {
        if (node is not JsonArray summary)
        {
            return string.Empty;
        }

        List<string> parts = [];
        foreach (JsonNode? entry in summary)
        {
            switch (entry)
            {
                case JsonValue value when value.TryGetValue<string>(out string? text) && !string.IsNullOrWhiteSpace(text):
                    parts.Add(text);
                    break;
                case JsonObject obj when obj["text"] is JsonValue textValue && textValue.TryGetValue<string>(out string? text) && !string.IsNullOrWhiteSpace(text):
                    parts.Add(text);
                    break;
            }
        }

        return string.Join(Environment.NewLine, parts);
    }

    private static async ValueTask<bool> IsEnabledAsync<TContext>(AgentHandoff<TContext> handoff, AgentTurnRequest<TContext> request, CancellationToken cancellationToken)
    {
        if (handoff.IsEnabledAsync is null)
        {
            return true;
        }

        return await handoff.IsEnabledAsync(new AgentHandoffContext<TContext>(request.Agent, request.Context, request.SessionKey, request.Conversation), cancellationToken).ConfigureAwait(false);
    }

    private static JsonObject CreateDefaultToolSchema()
        => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(),
            ["additionalProperties"] = true,
        };

    private static string ToHandoffToolName(string agentName)
    {
        char[] chars = agentName.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray();
        return $"transfer_to_{new string(chars).Trim('_')}";
    }
}
