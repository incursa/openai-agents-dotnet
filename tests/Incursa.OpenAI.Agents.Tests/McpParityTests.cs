using System.Net;
using System.Text.Json.Nodes;
using Incursa.OpenAI.Agents.Extensions;
using Incursa.OpenAI.Agents.Mcp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Incursa.OpenAI.Agents.Tests;

/// <summary>Conformance tests for discovery, transport and logging.</summary>
public sealed class McpParityTests
{
    /// <summary>Network errors affect only the failing request.</summary>
    /// <intent>Keep the shared session and discovery cache through retries and terminal failures.</intent>
    /// <scenario>LIB-MCP-RETRY-001</scenario>
    /// <behavior>The next call reuses its session without exposing transport details.</behavior>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task SharedSessionAfterNetworkFailure(int retries)
    {
        int calls = 0;
        var client = Create((request, _) =>
        {
            if (++calls == 1)
            {
                var listing = Result("""{"tools":[{"name":"read"}]}""");
                listing.Headers.Add("Mcp-Session-Id", "existing");
                return listing;
            }

            Assert.Equal("existing", Assert.Single(request.Headers.GetValues("Mcp-Session-Id")));
            return calls switch
            {
                2 => throw new IOException("private request"),
                3 when retries == 1 => throw new HttpRequestException("private request"),
                _ => Result("""{"content":[{"text":"ok"}]}"""),
            };
        }, new() { RetryCount = retries, RetryDelay = TimeSpan.Zero, RenewExpiredSession = true });
        Assert.Single(await client.ListToolsAsync());
        var error = await Assert.ThrowsAsync<McpTransportException>(() => client.CallToolAsync("read"));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Single(await client.ListToolsAsync());
        Assert.Equal("ok", (await client.CallToolAsync("read")).Text);
        Assert.Equal(3 + retries, calls);
    }

    /// <summary>Tool listings are paginated and cached before dynamic filtering.</summary>
    /// <intent>Protect nested schema and annotation values against caller mutation.</intent>
    /// <scenario>LIB-MCP-CACHE-001</scenario>
    /// <behavior>Filtering is rechecked and invalidation refreshes the whole listing.</behavior>
    [Fact]
    public async Task DiscoveryCache()
    {
        int pages = 0;
        bool allow = true;
        var client = Create((_, body) =>
        {
            pages++;
            return body["params"]?["cursor"]?.ToString() == "second"
                ? Result("""{"tools":[{"name":"b"}]}""")
                : Result("""{"tools":[{"name":"a","annotations":{"readOnlyHint":true},"inputSchema":{"type":"object"}}],"nextCursor":"second"}""");
        }, filter: new(null, null, (_, tool, _) => ValueTask.FromResult(allow || tool.Name == "a")));
        var first = await client.ListToolsAsync();
        Assert.Equal(["a", "b"], first.Select(tool => tool.Name));
        first[0].InputSchema!["type"] = "null";
        first[0].Annotations!["readOnlyHint"] = false;
        allow = false;
        var copy = Assert.Single(await client.ListToolsAsync());
        Assert.True(copy.Annotations!["readOnlyHint"]!.GetValue<bool>());
        Assert.Equal("object", copy.InputSchema!["type"]!.ToString());
        Assert.Equal(2, pages);
        client.InvalidateToolsCache();
        await client.ListToolsAsync();
        Assert.Equal(4, pages);
    }

    /// <summary>Pagination loops and excessive pages fail closed.</summary>
    /// <intent>Bound listing work without publishing incomplete results.</intent>
    /// <scenario>LIB-MCP-CACHE-001</scenario>
    /// <behavior>No partial listing is cached and the page token stays out of diagnostics.</behavior>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(null, 2)]
    public async Task BoundedPagination(int? limit, int expected)
    {
        int calls = 0;
        var client = Create((_, _) =>
        {
            calls++;
            return Result("""{"nextCursor":"sensitive","tools":[]}""");
        }, new() { MaxListPages = limit });
        var failure = await Assert.ThrowsAsync<McpServerException>(() => client.ListToolsAsync());
        Assert.DoesNotContain("sensitive", failure.Message);
        await Assert.ThrowsAsync<McpServerException>(() => client.ListToolsAsync());
        Assert.Equal(2 * expected, calls);
    }

    /// <summary>Session expiration does not replay an ambiguous tool request.</summary>
    /// <intent>Preserve call safety during renewal and honor configured retry ceilings.</intent>
    /// <scenario>LIB-MCP-RETRY-001</scenario>
    /// <behavior>Expired headers and cached tools are dropped on the next request.</behavior>
    [Fact]
    public async Task ExpiredSession()
    {
        var configured = new OpenAiResponsesOptions
        {
            McpRenewExpiredSession = true,
            McpRetryDelay = TimeSpan.FromSeconds(1),
            McpMaxRetryDelay = TimeSpan.FromSeconds(3),
            McpMaxListPages = 4,
        }.ToMcpClientOptions(null);
        Assert.Equal(4, configured.MaxListPages);
        int calls = 0;
        var client = Create((request, _) =>
        {
            calls++;
            if (calls == 2)
            {
                Assert.Equal("session", request.Headers.GetValues("Mcp-Session-Id").Single());
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("secret") };
            }

            Assert.False(request.Headers.Contains("Mcp-Session-Id"));
            var result = Result("""{"tools":[]}""");
            result.Headers.Add("Mcp-Session-Id", "session");
            return result;
        }, configured);
        Assert.Equal(TimeSpan.FromSeconds(2), client.RetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(3), client.RetryDelay(5));
        Assert.Empty(await client.ListToolsAsync());
        Assert.Empty(await client.ListToolsAsync());
        var failure = await Assert.ThrowsAsync<McpServerException>(() => client.CallToolAsync("op"));
        Assert.DoesNotContain("secret", failure.Message);
        Assert.Empty(await client.ListToolsAsync());
        Assert.Equal(3, calls);
    }

    /// <summary>Metadata merges without overwriting call-specific values.</summary>
    /// <intent>Preserve protocol types in mixed tool returns.</intent>
    /// <scenario>LIB-MCP-META-001</scenario>
    /// <behavior>Non-text results remain JSON and error content is retained.</behavior>
    [Fact]
    public async Task MetadataAndContent()
    {
        var client = Create((_, body) =>
        {
            JsonNode meta = body["params"]!["arguments"]!["_meta"]!;
            Assert.Equal("invocation", meta["name"]!.ToString());
            Assert.Equal(2, meta["version"]!.GetValue<int>());
            return Result("""{"isError":true,"structuredContent":false,"content":[{"type":"text","text":"error"},{"type":"resource","value":0}]}""");
        }, metadata: new Metadata());
        var result = await client.CallToolAsync("op", JsonNode.Parse("""{"_meta":{"name":"invocation"}}"""));
        Assert.True(result.IsError);
        Assert.False(result.StructuredContent?.GetValue<bool>());
        Assert.Contains("error", result.Text);
        Assert.Equal(0, JsonNode.Parse(result.Text!.Split(Environment.NewLine)[1])!["value"]!.GetValue<int>());
    }

    /// <summary>Default logging omits arbitrary detail and exceptions.</summary>
    /// <intent>Avoid logging confidential model and transport failures.</intent>
    /// <scenario>LIB-EXT-OBS-001</scenario>
    /// <behavior>Events remain identifiable without exposing payloads.</behavior>
    [Fact]
    public async Task RedactedLogging()
    {
        var runtime = new Logger<LoggingAgentRuntimeObservationSink>();
        var sink = new LoggingAgentRuntimeObservationSink(runtime, Options.Create(new AgentRuntimeOptions { EnableLoggingObserver = true }));
        await sink.ObserveAsync(new AgentRuntimeObservation(AgentRuntimeEventNames.RunFailed, "session", "agent")
        {
            Detail = "secret",
            Exception = new InvalidOperationException("secret"),
        }, default);
        Assert.Contains(AgentRuntimeEventNames.RunFailed, runtime.Message);
        Assert.DoesNotContain("secret", runtime.Message);
        var mcp = new Logger<LoggingMcpObservationSink>();
        var mcpSink = new LoggingMcpObservationSink(mcp, Options.Create(new OpenAiResponsesOptions()));
        await mcpSink.ObserveAsync(new McpClientObservation("server", "tools/list", null, 1, TimeSpan.Zero,
            McpCallOutcome.ServerFailure, null, "secret"), default);
        Assert.Contains("tools/list", mcp.Message);
        Assert.DoesNotContain("secret", mcp.Message);
    }

    /// <summary>Discovery applies per-agent policies to each proxy.</summary>
    /// <intent>Bind approvals to the discovered recipient and preserve structured false values.</intent>
    /// <scenario>LIB-OAI-MCP-001</scenario>
    /// <behavior>Policy, annotations and guardrails survive discovery and a changed endpoint has a different recipient.</behavior>
    [Fact]
    public async Task ProxyPolicy()
    {
        using var http = new HttpClient(new Handler((_, body) => body["method"]!.ToString() == "tools/list"
            ? Result("""{"tools":[{"name":"op","annotations":{"readOnlyHint":false},"inputSchema":{"type":"object"}}]}""")
            : Result("""{"structuredContent":false,"content":[{"type":"text","text":"fallback"}]}""")))
        {
            BaseAddress = new Uri("https://example.test/"),
        };
        http.DefaultRequestHeaders.Authorization = new("Bearer", "test");
        var executor = new OpenAiResponsesTurnExecutor<int>(new OpenAiResponsesClient(http), http);
        var guard = new Guard();
        async Task<IAgentTool<int>> DiscoverAsync(string endpoint)
        {
            var agent = new Agent<int>
            {
                Name = "test",
                StreamableMcpServers = [new("server", new Uri(endpoint)) { UseStructuredContent = true }],
                McpApprovalRequired = (_, tool) => tool.Annotations?["readOnlyHint"]?.GetValue<bool>() == false,
                McpInputGuardrails = new Dictionary<string, IReadOnlyList<IToolInputGuardrail<int>>> { ["server"] = [guard] },
            };
            var expanded = await executor.AugmentWithRuntimeMcpToolsAsync(new(agent, 0, "key", 1, [], null, null, null), default);
            return Assert.Single(expanded.Tools);
        }

        var tool = await DiscoverAsync("https://example.test/first");
        var other = await DiscoverAsync("https://example.test/second");
        Assert.True(tool.RequiresApproval);
        Assert.Same(guard, Assert.Single(tool.InputGuardrails));
        Assert.NotEqual(tool.Metadata["tool_origin"], other.Metadata["tool_origin"]);
        var result = await tool.ExecuteAsync(new(new() { Name = "test" }, 0, "key", "call", tool.Name, new JsonObject(), []), default);
        Assert.Null(result.Text);
        Assert.False(result.StructuredValue?.GetValue<bool>());
    }

    private sealed class Guard : IToolInputGuardrail<int>
    {
        public ValueTask<GuardrailResult> EvaluateAsync(ToolInputGuardrailContext<int> context, CancellationToken cancellationToken)
            => ValueTask.FromResult(GuardrailResult.Allow());
    }

    private sealed class Logger<T> : ILogger<T>
    {
        public string? Message { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Message = formatter(state, exception) + exception;
    }

    private static HttpResponseMessage Result(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent("{\"result\":" + json + "}") };

    private static StreamableHttpMcpClient Create(Func<HttpRequestMessage, JsonNode, HttpResponseMessage> handler,
        McpClientOptions? options = null, McpToolFilter? filter = null, IMcpToolMetadataResolver? metadata = null)
        => new(new HttpClient(new Handler(handler)), "test", new Uri("https://example.test/mcp"), null, null, null, metadata, filter, true, options);

    private sealed class Handler(Func<HttpRequestMessage, JsonNode, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!);
    }

    private sealed class Metadata : IMcpToolMetadataResolver
    {
        public ValueTask<JsonObject?> ResolveAsync(McpToolMetadataContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult<JsonObject?>(new JsonObject { ["name"] = "default", ["version"] = 2 });
    }
}
