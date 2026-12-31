#pragma warning disable OPENAI001
#pragma warning disable SCME0001

using System.Text.Json.Nodes;
using Incursa.OpenAI.Agents.Mcp;
using OpenAI.Responses;

namespace Incursa.OpenAI.Agents;

internal sealed class OpenAiResponsesTurnExecutor<TContext> : IStreamingAgentTurnExecutor<TContext>
{
    private readonly IOpenAiResponsesClient client;
    private readonly Func<AgentTurnRequest<TContext>, McpAuthContext?>? authContextFactory;
    private readonly IUserScopedMcpAuthResolver? authResolver;
    private readonly HttpClient mcpHttpClient;
    private readonly IMcpToolMetadataResolver? mcpToolMetadataResolver;
    private readonly McpClientOptions? mcpClientOptions;

    // Creates the executor with optional MCP/session dependencies used when runtime tool discovery
    // and authorization are required for a turn.
    internal OpenAiResponsesTurnExecutor(
        IOpenAiResponsesClient client,
        HttpClient? mcpHttpClient = null,
        IUserScopedMcpAuthResolver? authResolver = null,
        Func<AgentTurnRequest<TContext>, McpAuthContext?>? authContextFactory = null,
        IMcpToolMetadataResolver? mcpToolMetadataResolver = null,
        McpClientOptions? mcpClientOptions = null)
    {
        this.client = client;
        this.authResolver = authResolver;
        this.authContextFactory = authContextFactory;
        this.mcpHttpClient = mcpHttpClient ?? new HttpClient();
        this.mcpToolMetadataResolver = mcpToolMetadataResolver;
        this.mcpClientOptions = mcpClientOptions;
    }

    /// <summary>
    /// Creates a streaming turn executor that can resolve runtime MCP tools and auth context.
    /// </summary>

    public async ValueTask<AgentTurnResponse<TContext>> ExecuteTurnAsync(AgentTurnRequest<TContext> request, CancellationToken cancellationToken)
    {
        // 1) Expand agent tools from any configured streamable MCP servers.
        Agent<TContext> effectiveAgent = await AugmentWithRuntimeMcpToolsAsync(request, cancellationToken).ConfigureAwait(false);
        AgentTurnRequest<TContext> effectiveRequest = request with { Agent = effectiveAgent };

        // 2) Build MCP-aware tool factory only when auth plumbing is actually configured.
        HostedMcpToolFactory? hostedFactory = authContextFactory is null && authResolver is null
            ? null
            : new HostedMcpToolFactory(authResolver, () => authContextFactory?.Invoke(request) ?? new McpAuthContext());
        OpenAiResponsesRequestMapper mapper = new(hostedFactory, authContextFactory is null ? null : _ => authContextFactory(request));

        // 3) Translate the turn request into the OpenAI responses wire format and execute once.
        OpenAiResponsesTurnPlan<TContext> plan = await mapper.CreateAsync(effectiveRequest, cancellationToken).ConfigureAwait(false);
        using var timeout = OpenAiModelDefaults.CreateTimeout(effectiveAgent.ModelSettings, cancellationToken);
        OpenAiResponsesResponse response;
        try
        {
            response = await client.CreateResponseAsync(CreateRequest(plan, false), timeout?.Token ?? cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeout?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Model call timed out.", ex);
        }

        return MapCompleted(response, plan);
    }

    public async ValueTask<AgentTurnResponse<TContext>> ExecuteStreamingTurnAsync(
        AgentTurnRequest<TContext> request,
        Func<AgentStreamEvent, ValueTask> emitAsync,
        CancellationToken cancellationToken)
    {
        // Same execution pipeline as non-streaming, but keep raw model events and intermediate items live.
        Agent<TContext> effectiveAgent = await AugmentWithRuntimeMcpToolsAsync(request, cancellationToken).ConfigureAwait(false);
        AgentTurnRequest<TContext> effectiveRequest = request with { Agent = effectiveAgent };

        HostedMcpToolFactory? hostedFactory = authContextFactory is null && authResolver is null
            ? null
            : new HostedMcpToolFactory(authResolver, () => authContextFactory?.Invoke(request) ?? new McpAuthContext());
        OpenAiResponsesRequestMapper mapper = new(hostedFactory, authContextFactory is null ? null : _ => authContextFactory(request));
        OpenAiResponsesTurnPlan<TContext> plan = await mapper.CreateAsync(effectiveRequest, cancellationToken).ConfigureAwait(false);

        using var timeout = OpenAiModelDefaults.CreateTimeout(effectiveAgent.ModelSettings, cancellationToken);
        CancellationToken token = timeout?.Token ?? cancellationToken;
        bool preserve = effectiveAgent.ModelSettings.TryGetValue("preserve_raw_usage", out object? raw) && raw is true;
        StreamingResponseAccumulator accumulator = new();
        JsonObject? completed = null;
        OpenAiResponseException? failure = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (plan.SendsFunctionOutputToServerHistory)
            {
                request.OnFunctionOutputDispatch?.Invoke();
            }

            await foreach (var frame in client.StreamResponseAsync(CreateRequest(plan, true), token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var response = frame.Data["response"] as JsonObject;
                await emitAsync(new AgentStreamEvent(AgentStreamEventTypes.RawModelEvent, effectiveAgent.Name)
                {
                    Data = frame.Data.DeepClone(),
                    Usage = frame.Type is "response.completed" or "response.failed" or "response.cancelled" or "response.incomplete"
                        ? AgentUsage.FromResponse(response?["usage"] as JsonObject, preserve) : null,
                    TimestampUtc = DateTimeOffset.UtcNow,
                }).ConfigureAwait(false);

                if (frame.Type == "response.incomplete" && response is not null && OpenAiPersistentReasoning.IsCheckpoint(response)
                    && OpenAiPersistentReasoning.Validate(effectiveAgent, false))
                {
                    completed = response;
                    break;
                }

                if (frame.Type is "response.failed" or "response.incomplete" or "response.cancelled" or "error" or "response.error"
                    || response?["status"]?.ToString() is "cancelled" or "canceled" or "failed" or "incomplete")
                {
                    failure = new OpenAiResponseException(frame.Type, response, preserve);
                    break;
                }

                if (frame.Type == "response.completed")
                {
                    completed = response is null ? null : accumulator.Complete(response);
                    continue;
                }

                if (accumulator.Accept(frame) is JsonObject output
                    && OpenAiResponsesResponseMapper.TryMapStreamingOutputItem(effectiveAgent.Name, output) is AgentRunItem item
                    && !(item.ItemType == AgentItemTypes.ToolCall && item.Name is not null && plan.HandoffMap.ContainsKey(item.Name)))
                {
                    await emitAsync(new AgentStreamEvent(AgentStreamEventTypes.RunItem, effectiveAgent.Name, item, null, null, item.TimestampUtc)).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (failure is not null)
        {
            // The terminal event takes precedence over an error disposing the stream.
            throw failure;
        }
        catch (OperationCanceledException ex) when (timeout?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Model call timed out.", ex);
        }
        catch (Exception ex) when (completed is not null)
        {
            ex.Data[nameof(AgentUsage)] = AgentUsage.FromResponse(completed["usage"] as JsonObject, preserve);
            throw;
        }

        token.ThrowIfCancellationRequested();
        if (failure is not null || completed is null)
        {
            throw failure ?? new OpenAiResponseException("missing response.completed", null, preserve);
        }

        var result = new OpenAiResponsesResponse(completed["id"]?.ToString() ?? string.Empty, completed);
        return MapCompleted(result, plan);
    }

    private static AgentTurnResponse<TContext> MapCompleted(OpenAiResponsesResponse response, OpenAiResponsesTurnPlan<TContext> plan)
    {
        var turn = new OpenAiResponsesResponseMapper().Map(response, plan);
        if (response.Raw["output"] is not JsonArray output)
        {
            return turn;
        }

        // Validate the whole batch before exposing any call to the approval service or a local tool.
        foreach (var item in output.OfType<JsonObject>())
        {
            string? reason = item["type"]?.ToString() switch
            {
                "function_call" or "tool_call" when item["status"]?.ToString() is not (null or "completed") => "unfinished tool call",
                "function_call" or "tool_call" when !ValidArguments(item["arguments"]) => "invalid tool arguments",
                "mcp_call" or "mcp_tool_call" or "mcp_approval_request" when plan.EffectiveAgent.HostedMcpTools.Count == 0 => "unknown hosted MCP server",
                "configuration_update" when item["reasoning"] is not null => "invalid reasoning update",
                _ => null,
            };
            if (reason is not null)
            {
                throw new OpenAiResponseException(reason, response.Raw, false) { Usage = turn.Usage };
            }
        }

        return turn;
    }

    private static bool ValidArguments(JsonNode? arguments)
    {
        if (arguments is null || arguments.ToString().Length == 0)
        {
            return true;
        }

        try
        {
            return JsonNode.Parse(arguments.ToString()) is JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static OpenAiResponsesRequest CreateRequest(OpenAiResponsesTurnPlan<TContext> plan, bool stream)
        => new(plan.Options, stream)
        {
            SingleAttempt = plan.EffectiveAgent.HostedMcpTools.Count > 0
                || plan.EffectiveAgent.HostedTools.Any(tool => tool["type"]?.ToString() == "programmatic_tool_calling"),
        };

    internal async Task<Agent<TContext>> AugmentWithRuntimeMcpToolsAsync(AgentTurnRequest<TContext> request, CancellationToken cancellationToken)
    {
        if (request.Agent.StreamableMcpServers.Count == 0)
        {
            return request.Agent;
        }

        // Resolve auth context once per turn and construct a streamable MCP client factory.
        McpAuthContext authContext = authContextFactory?.Invoke(request) ?? new McpAuthContext
        {
            SessionKey = request.SessionKey,
            AgentName = request.Agent.Name,
        };
        StreamableMcpClientFactory factory = new(mcpHttpClient, authResolver, () => authContext, mcpToolMetadataResolver, mcpClientOptions);
        List<IAgentTool<TContext>> tools = request.Agent.Tools.Where(tool => !tool.Metadata.ContainsKey("runtime_mcp_proxy")).ToList();

        // For each MCP server, enumerate tools and register proxy tools that invoke the server tool through the MCP client.
        foreach (StreamableHttpMcpServerDefinition server in request.Agent.StreamableMcpServers)
        {
            IStreamableMcpClient client = factory.Create(server, authContext);
            IReadOnlyList<McpToolDescriptor> descriptors = await client.ListToolsAsync(cancellationToken).ConfigureAwait(false);
            foreach (McpToolDescriptor descriptor in descriptors)
            {
                var proxyName = CreateMcpProxyToolName(server.ServerLabel, descriptor.Name);
                tools.Add(new AgentTool<TContext>
                {
                    Name = proxyName,
                    Description = descriptor.Description ?? $"Call {descriptor.Name} on MCP server {server.ServerLabel}.",
                    RequiresApproval = descriptor.RequiresApproval || server.ApprovalRequired || request.Agent.McpApprovalRequired?.Invoke(server, descriptor) == true,
                    InputGuardrails = request.Agent.McpInputGuardrails.GetValueOrDefault(server.ServerLabel) ?? [],
                    OutputGuardrails = request.Agent.McpOutputGuardrails.GetValueOrDefault(server.ServerLabel) ?? [],
                    InputSchema = descriptor.InputSchema,
                    Metadata = new Dictionary<string, object?>
                    {
                        ["runtime_mcp_proxy"] = true,
                        ["mcp_annotations"] = descriptor.Annotations?.DeepClone(),
                        ["mcp_server"] = server.ServerLabel,
                        ["mcp_tool_name"] = descriptor.Name,
                        ["tool_origin"] = new ToolOrigin(ToolOriginType.Mcp, server.ServerLabel, null, null)
                        {
                            RecipientId = McpRecipient.Id(server.ServerUrl, server.ConnectorId, descriptor.Name, descriptor.InputSchema),
                        },
                    },
                    ExecuteAsync = async (invocation, ct) =>
                    {
                        // Invoke the remote MCP tool and wrap the transport result in the agent tool contract.
                        McpToolCallResult result = await client.CallToolAsync(descriptor.Name, invocation.Arguments, ct).ConfigureAwait(false);
                        if (result.IsError)
                        {
                            return new AgentToolResult(result.Text, new JsonArray(result.Content.Select(item => item.DeepClone()).ToArray()));
                        }

                        if (server.UseStructuredContent && result.StructuredContent is { } structured
                            && structured is not (JsonObject { Count: 0 } or JsonArray { Count: 0 }) && structured.ToString().Length > 0)
                        {
                            return AgentToolResult.FromStructured(structured);
                        }

                        return new AgentToolResult(result.Text, result.StructuredContent ?? result.Raw);
                    },
                });
            }
        }

        return request.Agent.CloneWith(tools);
    }

    private static string CreateMcpProxyToolName(string serverLabel, string toolName)
    {
        // Normalize MCP metadata into safe function names with deterministic underscore separators.
        static string Normalize(string value) => new string(value.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray()).Trim('_');
        return $"mcp_{Normalize(serverLabel)}__{Normalize(toolName)}";
    }

    private sealed class StreamingResponseAccumulator
    {
        private readonly Dictionary<int, JsonObject> pendingByOutputIndex = [];
        private readonly Dictionary<int, JsonObject> completedCalls = [];

        public JsonObject Complete(JsonObject response)
        {
            if (completedCalls.Count == 0 || response["output"] is not JsonArray)
            {
                return response;
            }

            var copy = response.DeepClone().AsObject();
            var items = copy["output"]!.AsArray();
            foreach (var (index, call) in completedCalls)
            {
                if (index >= 0 && index < items.Count && items[index] is JsonObject item
                    && item["type"]?.ToString() == "function_call" && item["call_id"]?.ToString() is string id
                    && id == call["call_id"]?.ToString() && item["name"]?.ToString() == call["name"]?.ToString()
                    && string.IsNullOrWhiteSpace(item["arguments"]?.ToString()))
                {
                    item["arguments"] = call["arguments"]?.DeepClone();
                }
            }

            return copy;
        }

        public JsonObject? Accept(OpenAiResponsesStreamEvent frame)
        {
            int index = frame.Data["output_index"]?.GetValue<int>() ?? 0;
            switch (frame.Type)
            {
                case "response.output_item.added" when frame.Data["item"] is JsonObject added:
                    pendingByOutputIndex[index] = added.DeepClone().AsObject();
                    break;
                case "response.function_call_arguments.delta" or "response.mcp_call_arguments.delta":
                    AppendArgumentsDelta(index, frame.Data["delta"]?.ToString());
                    break;
                case "response.function_call_arguments.done" or "response.mcp_call_arguments.done":
                    CompleteArguments(index, frame.Data["arguments"]?.ToString());
                    break;
                case "response.output_item.done" when frame.Data["item"] is JsonObject done:
                    JsonObject merged = MergePendingArguments(done, index);
                    pendingByOutputIndex.Remove(index);
                    if (merged["type"]?.ToString() == "function_call")
                    {
                        completedCalls[index] = merged;
                    }

                    return merged;
            }

            return null;
        }

        private void AppendArgumentsDelta(int outputIndex, string? delta)
        {
            if (!pendingByOutputIndex.TryGetValue(outputIndex, out JsonObject? item))
            {
                return;
            }

            var current = item["arguments"]?.GetValue<string>() ?? string.Empty;
            item["arguments"] = current + (delta ?? string.Empty);
        }

        private void CompleteArguments(int outputIndex, string? arguments)
        {
            if (!pendingByOutputIndex.TryGetValue(outputIndex, out JsonObject? item))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(arguments))
            {
                item["arguments"] = arguments;
            }
        }

        private JsonObject MergePendingArguments(JsonObject doneItem, int outputIndex)
        {
            if (!pendingByOutputIndex.TryGetValue(outputIndex, out JsonObject? pending))
            {
                return doneItem.DeepClone() as JsonObject ?? new JsonObject();
            }

            JsonObject merged = pending.DeepClone() as JsonObject ?? new JsonObject();
            foreach (KeyValuePair<string, JsonNode?> pair in doneItem)
            {
                merged[pair.Key] = pair.Value?.DeepClone();
            }

            var doneArguments = doneItem["arguments"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(doneArguments) && pending["arguments"] is JsonValue pendingArguments && pendingArguments.TryGetValue<string>(out var pendingValue) && !string.IsNullOrWhiteSpace(pendingValue))
            {
                merged["arguments"] = pendingValue;
            }

            return merged;
        }
    }
}
