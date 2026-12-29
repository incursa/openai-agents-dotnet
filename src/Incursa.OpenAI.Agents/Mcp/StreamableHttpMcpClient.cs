using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Incursa.OpenAI.Agents.Mcp;

/// <summary>
/// Implements client operations for StreamableHttpMcp.
/// </summary>

public sealed class StreamableHttpMcpClient : IStreamableMcpClient
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient httpClient;
    private readonly IReadOnlyDictionary<string, string> staticHeaders;
    private readonly IUserScopedMcpAuthResolver? authResolver;
    private readonly IMcpToolMetadataResolver? metadataResolver;
    private readonly McpToolFilter? toolFilter;
    private readonly bool cacheToolsList;
    private readonly McpAuthContext authContext;
    private readonly McpClientOptions options;
    private readonly object cacheLock = new();
    private long generation;
    private string? sessionId;
    private IReadOnlyList<McpToolDescriptor>? cachedTools;

    /// <summary>
    /// Creates a streamable MCP client for the specified server.
    /// </summary>
    public StreamableHttpMcpClient(
        HttpClient httpClient,
        string serverLabel,
        Uri serverUrl)
        : this(httpClient, serverLabel, serverUrl, null, null, null, null, null, false, null)
    {
    }

    /// <summary>
    /// Creates a streamable MCP client with explicit auth, metadata, filtering, and client options.
    /// </summary>
    public StreamableHttpMcpClient(
        HttpClient httpClient,
        string serverLabel,
        Uri serverUrl,
        IReadOnlyDictionary<string, string>? staticHeaders,
        IUserScopedMcpAuthResolver? authResolver,
        McpAuthContext? authContext,
        IMcpToolMetadataResolver? metadataResolver,
        McpToolFilter? toolFilter,
        bool cacheToolsList,
        McpClientOptions? options)
    {
        this.httpClient = httpClient;
        ServerLabel = serverLabel;
        ServerUrl = serverUrl;
        this.staticHeaders = staticHeaders ?? new Dictionary<string, string>(StringComparer.Ordinal);
        this.authResolver = authResolver;
        this.authContext = authContext ?? new McpAuthContext();
        this.metadataResolver = metadataResolver;
        this.toolFilter = toolFilter;
        this.cacheToolsList = cacheToolsList;
        this.options = options ?? new McpClientOptions();
        if (this.options.MaxListPages is <= 0 || this.options.MaxRetryDelay < TimeSpan.Zero || this.options.RetryDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }
    }

    /// <summary>
    /// Gets the MCP server URL.
    /// </summary>

    public Uri ServerUrl { get; }

    /// <summary>
    /// Gets the label used to identify the MCP server.
    /// </summary>

    public string ServerLabel { get; }

    /// <summary>
    /// Lists tools without requiring an explicit cancellation token.
    /// </summary>

    public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync()
        => ListToolsAsync(CancellationToken.None);

    /// <summary>
    /// Lists tools using the supplied cancellation token.
    /// </summary>

    public async Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long refresh;
        IReadOnlyList<McpToolDescriptor>? descriptors;
        lock (cacheLock)
        {
            descriptors = cachedTools;
            refresh = descriptors is null ? ++generation : generation;
        }

        if (descriptors is null)
        {
            descriptors = await FetchToolsAsync(cancellationToken).ConfigureAwait(false);
            lock (cacheLock)
            {
                if (cacheToolsList && generation == refresh)
                {
                    cachedTools = descriptors;
                }
            }
        }

        List<McpToolDescriptor> tools = [];
        foreach (var tool in descriptors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var descriptor = tool with
            {
                InputSchema = tool.InputSchema?.DeepClone(),
                Annotations = tool.Annotations?.DeepClone().AsObject(),
            };
            try
            {
                if (toolFilter is null || await toolFilter.AllowsAsync(ServerLabel, authContext, descriptor, cancellationToken).ConfigureAwait(false))
                {
                    tools.Add(descriptor);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A failed filter excludes only this tool.
            }
        }

        return tools;
    }

    /// <summary>Invalidate cached discovery, including listings currently in flight.</summary>
    public void InvalidateToolsCache()
    {
        lock (cacheLock)
        {
            generation++;
            cachedTools = null;
        }
    }

    private async Task<IReadOnlyList<McpToolDescriptor>> FetchToolsAsync(CancellationToken cancellationToken)
    {
        List<McpToolDescriptor> tools = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        string? pageToken = null;
        do
        {
            if (seen.Count >= options.MaxListPages)
            {
                throw new McpServerException(ServerLabel, "tools/list", null, "MCP tool listing exceeded the configured page limit.");
            }

            JsonObject parameters = new();
            if (pageToken is not null)
            {
                parameters["cursor"] = pageToken;
            }

            var response = await SendAsync("tools/list", null, new StreamableHttpMcpRequest("tools/list", parameters), cancellationToken).ConfigureAwait(false);
            if (response?["tools"] is JsonArray page)
            {
                foreach (var node in page.OfType<JsonObject>())
                {
                    tools.Add(new McpToolDescriptor(
                        node["name"]?.GetValue<string>() ?? string.Empty,
                        node["description"]?.GetValue<string>(),
                        node["inputSchema"]?.DeepClone(),
                        node["approval_required"]?.GetValue<bool>() ?? false)
                    {
                        Annotations = node["annotations"]?.DeepClone() as JsonObject,
                    });
                }
            }

            pageToken = (response?["nextCursor"] ?? response?["next_cursor"])?.GetValue<string>();
            if (pageToken is not null && !seen.Add(pageToken))
            {
                throw new McpServerException(ServerLabel, "tools/list", null, "MCP server repeated a page token.");
            }
        }
        while (pageToken is not null);

        return tools;
    }

    /// <summary>
    /// Lists resources without requiring an explicit cancellation token.
    /// </summary>

    public Task<ListResourcesResult> ListResourcesAsync()
        => ListResourcesAsync(null, CancellationToken.None);

    /// <summary>
    /// Lists resources with an optional cursor and without requiring an explicit cancellation token.
    /// </summary>

    public Task<ListResourcesResult> ListResourcesAsync(string? cursor)
        => ListResourcesAsync(cursor, CancellationToken.None);

    /// <summary>
    /// Lists resources using the supplied cancellation token.
    /// </summary>

    public async Task<ListResourcesResult> ListResourcesAsync(string? cursor, CancellationToken cancellationToken)
    {
        JsonObject parameters = new();
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            parameters["cursor"] = cursor;
        }

        JsonObject? response = await SendAsync("resources/list", null, new StreamableHttpMcpRequest("resources/list", parameters), cancellationToken).ConfigureAwait(false);
        ListResourcesResult result = response?.Deserialize<ListResourcesResult>(SerializerOptions) ?? new ListResourcesResult();
        result.Resources ??= new List<Resource>();
        return result;
    }

    /// <summary>
    /// Lists resource templates without requiring an explicit cancellation token.
    /// </summary>

    public Task<ListResourceTemplatesResult> ListResourceTemplatesAsync()
        => ListResourceTemplatesAsync(null, CancellationToken.None);

    /// <summary>
    /// Lists resource templates with an optional cursor and without requiring an explicit cancellation token.
    /// </summary>

    public Task<ListResourceTemplatesResult> ListResourceTemplatesAsync(string? cursor)
        => ListResourceTemplatesAsync(cursor, CancellationToken.None);

    /// <summary>
    /// Lists resource templates using the supplied cancellation token.
    /// </summary>

    public async Task<ListResourceTemplatesResult> ListResourceTemplatesAsync(string? cursor, CancellationToken cancellationToken)
    {
        JsonObject parameters = new();
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            parameters["cursor"] = cursor;
        }

        JsonObject? response = await SendAsync("resources/templates/list", null, new StreamableHttpMcpRequest("resources/templates/list", parameters), cancellationToken).ConfigureAwait(false);
        ListResourceTemplatesResult result = response?.Deserialize<ListResourceTemplatesResult>(SerializerOptions) ?? new ListResourceTemplatesResult();
        result.ResourceTemplates ??= new List<ResourceTemplate>();
        return result;
    }

    /// <summary>
    /// Reads a resource without requiring an explicit cancellation token.
    /// </summary>

    public Task<ReadResourceResult> ReadResourceAsync(string uri)
        => ReadResourceAsync(uri, CancellationToken.None);

    /// <summary>
    /// Reads a resource using the supplied cancellation token.
    /// </summary>

    public async Task<ReadResourceResult> ReadResourceAsync(string uri, CancellationToken cancellationToken)
    {
        JsonObject parameters = new()
        {
            ["uri"] = uri,
        };

        JsonObject? response = await SendAsync("resources/read", null, new StreamableHttpMcpRequest("resources/read", parameters), cancellationToken).ConfigureAwait(false);
        ReadResourceResult result = response?.Deserialize<ReadResourceResult>(SerializerOptions) ?? new ReadResourceResult();
        result.Contents ??= new List<ResourceContents>();
        return result;
    }

    /// <summary>
    /// Calls a tool without requiring an explicit cancellation token.
    /// </summary>

    public Task<McpToolCallResult> CallToolAsync(string toolName)
        => CallToolAsync(toolName, null, CancellationToken.None);

    /// <summary>
    /// Calls a tool with arguments without requiring an explicit cancellation token.
    /// </summary>

    public Task<McpToolCallResult> CallToolAsync(string toolName, JsonNode? arguments)
        => CallToolAsync(toolName, arguments, CancellationToken.None);

    /// <summary>
    /// Calls a tool with arguments using the supplied cancellation token.
    /// </summary>

    public async Task<McpToolCallResult> CallToolAsync(string toolName, JsonNode? arguments, CancellationToken cancellationToken)
    {
        JsonNode? mergedArgs = arguments?.DeepClone();

        // Inject optional metadata (for tracing/authorization context) before forwarding the tool invocation.
        if (metadataResolver is not null)
        {
            JsonObject? meta = await metadataResolver.ResolveAsync(new McpToolMetadataContext(ServerLabel, toolName, authContext, arguments), cancellationToken).ConfigureAwait(false);
            if (meta is not null)
            {
                JsonObject obj = mergedArgs as JsonObject ?? new JsonObject();
                JsonObject merged = meta.DeepClone().AsObject();
                if (obj["_meta"] is JsonObject perCall)
                {
                    foreach (var pair in perCall)
                    {
                        merged[pair.Key] = pair.Value?.DeepClone();
                    }
                }

                obj["_meta"] = merged;
                mergedArgs = obj;
            }
        }

        JsonObject? response = await SendAsync(
            "tools/call",
            toolName,
            new StreamableHttpMcpRequest("tools/call", new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = mergedArgs,
            }),
            cancellationToken).ConfigureAwait(false);

        if (response is null)
        {
            return new McpToolCallResult();
        }

        string? text = null;
        List<JsonNode> content = [];

        // Normalize tool response content arrays into a single text blob for human-readable run item display.
        if (response["content"] is JsonArray contentArray)
        {
            content.AddRange(contentArray.Select(item => item?.DeepClone()).OfType<JsonNode>());

            var parts = contentArray
                .OfType<JsonObject>()
                .Select(item => item["text"]?.GetValue<string>() ?? item.ToJsonString(SerializerOptions))
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .ToArray();
            if (parts.Length > 0)
            {
                text = string.Join(Environment.NewLine, parts);
            }
        }

        JsonNode? structuredContent = response["structuredContent"]?.DeepClone()
            ?? response["structured_content"]?.DeepClone();
        JsonNode? responseMeta = response["_meta"]?.DeepClone();

        return new McpToolCallResult(text, response, content, structuredContent, responseMeta)
        {
            IsError = (response["isError"] ?? response["is_error"])?.GetValue<bool>() ?? false,
        };
    }

    private async Task<JsonObject?> SendAsync(
        string method,
        string? toolName,
        StreamableHttpMcpRequest request,
        CancellationToken cancellationToken)
    {
        // Retry loop with bounded attempts and adaptive outcome observation hooks.
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using HttpRequestMessage message = await CreateRequestMessageAsync(request, cancellationToken).ConfigureAwait(false);
            DateTimeOffset start = DateTimeOffset.UtcNow;

            try
            {
                using HttpResponseMessage response = await httpClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode && response.Headers.TryGetValues("Mcp-Session-Id", out var ids))
                {
                    Interlocked.Exchange(ref sessionId, ids.FirstOrDefault());
                }
                else if (options.RenewExpiredSession && response.StatusCode == HttpStatusCode.NotFound
                    && message.Headers.TryGetValues("Mcp-Session-Id", out var sent))
                {
                    Interlocked.CompareExchange(ref sessionId, null, sent.FirstOrDefault());
                    InvalidateToolsCache();
                }

                var payloadText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                JsonObject? payload = null;
                if (!string.IsNullOrWhiteSpace(payloadText))
                {
                    try
                    {
                        payload = JsonNode.Parse(payloadText) as JsonObject;
                    }
                    catch
                    {
                        payload = null;
                    }
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    // Auth failures are terminal for this call and surfaced as explicit auth exceptions.
                    McpAuthenticationException authException = new(
                        ServerLabel,
                        method,
                        toolName,
                        $"MCP server '{ServerLabel}' rejected authentication for method '{method}'.",
                        response.StatusCode);
                    await ObserveAsync(method, toolName, attempt, start, McpCallOutcome.AuthenticationFailure, response.StatusCode, authException.Message, cancellationToken).ConfigureAwait(false);
                    throw authException;
                }

                if (!response.IsSuccessStatusCode)
                {
                    // Retry only configured transient failures; otherwise map to server exception and fail fast.
                    if (IsRetryableStatusCode(response.StatusCode) && attempt <= options.RetryCount)
                    {
                        await ObserveAsync(method, toolName, attempt, start, McpCallOutcome.RetryScheduled, response.StatusCode, $"Retrying HTTP {(int)response.StatusCode}.", cancellationToken).ConfigureAwait(false);
                        await Task.Delay(RetryDelay(attempt), cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    McpServerException serverException = new(
                        ServerLabel,
                        method,
                        toolName,
                        $"MCP server '{ServerLabel}' returned HTTP {(int)response.StatusCode}.",
                        response.StatusCode);
                    await ObserveAsync(method, toolName, attempt, start, McpCallOutcome.ServerFailure, response.StatusCode, null, cancellationToken).ConfigureAwait(false);
                    throw serverException;
                }

                if (payload?["error"] is JsonObject error)
                {
                    // JSON-RPC error envelopes are mapped to server exceptions with error code context.
                    var code = error["code"]?.GetValue<int?>();
                    string? detail = error["message"]?.GetValue<string>();
                    McpServerException serverException = new(
                        ServerLabel,
                        method,
                        toolName,
                        $"MCP server '{ServerLabel}' returned JSON-RPC error {code}: {detail}",
                        response.StatusCode,
                        code);
                    await ObserveAsync(method, toolName, attempt, start, McpCallOutcome.ServerFailure, response.StatusCode, null, cancellationToken).ConfigureAwait(false);
                    throw serverException;
                }

                await ObserveAsync(method, toolName, attempt, start, McpCallOutcome.Success, response.StatusCode, null, cancellationToken).ConfigureAwait(false);
                return payload?["result"] as JsonObject;
            }
            catch (Exception ex) when (ShouldRetry(ex, attempt, cancellationToken))
            {
                await ObserveAsync(method, toolName, attempt, start, McpCallOutcome.RetryScheduled, null, "Transient MCP transport failure.", cancellationToken).ConfigureAwait(false);
                await Task.Delay(RetryDelay(attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is HttpRequestException or IOException)
            {
                McpTransportException transportException = new(
                    ServerLabel,
                    method,
                    toolName,
                    $"MCP transport failed for server '{ServerLabel}' and method '{method}'.");
                await ObserveAsync(method, toolName, attempt, start, McpCallOutcome.TransportFailure, null, transportException.Message, cancellationToken).ConfigureAwait(false);
                throw transportException;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                McpTransportException transportException = new(
                    ServerLabel,
                    method,
                    toolName,
                    $"MCP request timed out for server '{ServerLabel}' and method '{method}'.");
                await ObserveAsync(method, toolName, attempt, start, McpCallOutcome.TransportFailure, null, transportException.Message, cancellationToken).ConfigureAwait(false);
                throw transportException;
            }
        }
    }

    private async Task<HttpRequestMessage> CreateRequestMessageAsync(StreamableHttpMcpRequest request, CancellationToken cancellationToken)
    {
        // Build a JSON-RPC request and combine static headers + resolved auth resolver headers.
        HttpRequestMessage message = new(HttpMethod.Post, ServerUrl)
        {
            Content = JsonContent.Create(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = request.Id ?? Guid.NewGuid().ToString("n"),
                ["method"] = request.Method,
                ["params"] = request.Params?.DeepClone(),
            }, options: SerializerOptions),
        };

        if (Volatile.Read(ref sessionId) is string session)
        {
            message.Headers.Add("Mcp-Session-Id", session);
        }

        foreach (KeyValuePair<string, string> pair in staticHeaders)
        {
            message.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        }

        if (authResolver is not null)
        {
            McpAuthResult auth = await authResolver.ResolveAsync(authContext, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(auth.BearerToken))
            {
                message.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", auth.BearerToken);
            }

            if (auth.Headers is not null)
            {
                foreach (KeyValuePair<string, string> pair in auth.Headers)
                {
                    message.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
                }
            }
        }

        return message;
    }

    internal TimeSpan RetryDelay(int attempt)
    {
        double maximum = Math.Min(options.MaxRetryDelay?.TotalMilliseconds ?? double.MaxValue, uint.MaxValue - 1);
        return TimeSpan.FromMilliseconds(Math.Min(maximum, Math.ScaleB(options.RetryDelay.TotalMilliseconds, attempt - 1)));
    }

    private bool ShouldRetry(Exception exception, int attempt, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || attempt > options.RetryCount)
        {
            return false;
        }

        // Retry policy currently covers transient transport failures and caller-side cancellation-independent timeouts.
        return exception is HttpRequestException or IOException or OperationCanceledException;
    }

    private static bool IsRetryableStatusCode(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout
            || (int)statusCode >= 500;

    private async ValueTask ObserveAsync(
        string method,
        string? toolName,
        int attempt,
        DateTimeOffset start,
        McpCallOutcome outcome,
        HttpStatusCode? statusCode,
        string? detail,
        CancellationToken cancellationToken)
    {
        if (options.Observer is null)
        {
            return;
        }

        try
        {
            await options.Observer.ObserveAsync(
                new McpClientObservation(ServerLabel, method, toolName, attempt, DateTimeOffset.UtcNow - start, outcome, statusCode, detail),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Observability must not break MCP execution.
        }
    }
}
