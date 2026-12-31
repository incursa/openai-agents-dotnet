#pragma warning disable OPENAI001

using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Incursa.OpenAI.Agents.Mcp;

namespace Incursa.OpenAI.Agents.Tests;

/// <summary>Responses request, usage and terminal-state conformance.</summary>
public sealed class ResponsesParityTests
{
    /// <summary>Default settings follow the resolved model family.</summary>
    /// <intent>Keep implicit settings compatible with sampling.</intent>
    /// <scenario>LIB-OAI-MAP-002</scenario>
    /// <behavior>Only supported reasoning models receive implicit verbosity and effort.</behavior>
    [Theory]
    [InlineData("gpt-6-luna", false, "low", null)]
    [InlineData("gpt-6-luna", true, "low", "none")]
    [InlineData("gpt-6-astra", false, "low", "low")]
    [InlineData("gpt-5.6-sol-2026-07-01", false, "low", "none")]
    [InlineData("gpt-5.4-pro", false, "low", "medium")]
    [InlineData("gpt-5.2-chat-latest", false, null, null)]
    [InlineData("gpt-4o", true, null, null)]
    public async Task ModelDefaults(string model, bool sample, string? verbosity, string? effort)
    {
        var settings = new Dictionary<string, object?> { ["parallel_tool_calls"] = false };
        if (sample)
        {
            settings.Add("temperature", 0);
        }

        var body = await BodyAsync(new() { Name = "test", Model = model, ModelSettings = settings });
        Assert.Equal(verbosity, body["text"]?["verbosity"]?.ToString());
        Assert.Equal(effort, body["reasoning"]?["effort"]?.ToString());
        Assert.False(body.ContainsKey("parallel_tool_calls"));
    }

    /// <summary>Implicit model and explicit controls have separate precedence.</summary>
    /// <intent>Validate the actual SDK payload.</intent>
    /// <scenario>LIB-OAI-MAP-001</scenario>
    /// <behavior>Explicit effort wins and only enabled tools are sent.</behavior>
    [Fact]
    public async Task ModelSettingsAndToolChoice()
    {
        var agent = new Agent<int>
        {
            Name = "test",
            Tools =
            [
                new AgentTool<int> { Name = "web_search", ExecuteAsync = (_, _) => throw new NotSupportedException() },
                new AgentTool<int> { Name = "hidden", IsEnabledAsync = (_, _) => ValueTask.FromResult(false), ExecuteAsync = (_, _) => throw new NotSupportedException() },
            ],
            ModelSettings = new Dictionary<string, object?>
            {
                ["tool_choice"] = "web_search", ["top_logprobs"] = 0, ["timeout"] = 1,
                ["preserve_raw_usage"] = true, ["max_tokens"] = 25, ["parallel_tool_calls"] = false,
                ["reasoning"] = new { effort = "high" }, ["verbosity"] = "high",
            },
        };
        var body = await BodyAsync(agent);
        Assert.Equal((Environment.GetEnvironmentVariable("OPENAI_DEFAULT_MODEL") ?? "gpt-6-luna").ToLowerInvariant(), body["model"]?.ToString());
        Assert.Equal("high", body["reasoning"]?["effort"]?.ToString());
        Assert.Equal("high", body["text"]?["verbosity"]?.ToString());
        Assert.Equal(25, body["max_output_tokens"]?.GetValue<int>());
        Assert.Equal("message.output_text.logprobs", body["include"]?[0]?.ToString());
        Assert.False(body["parallel_tool_calls"]?.GetValue<bool>());
        Assert.Equal("function", body["tool_choice"]?["type"]?.ToString());
        Assert.Equal("web_search", body["tool_choice"]?["name"]?.ToString());
        Assert.Single(body["tools"]!.AsArray());
        Assert.False(body.ContainsKey("preserve_raw_usage"));
        Assert.False(body.ContainsKey("timeout"));
        Assert.False(body.ContainsKey("previous_response_id"));
    }

    /// <summary>Usage aggregates through a complete tool loop.</summary>
    /// <intent>Keep normalized totals and independent raw reports.</intent>
    /// <scenario>LIB-OAI-MAP-001</scenario>
    /// <behavior>Missing totals derive from input and output while zero remains explicit.</behavior>
    [Fact]
    public async Task UsageAcrossTurns()
    {
        var first = JsonNode.Parse("""
            {"id":"a","usage":{"input_tokens":6,"output_tokens":4,"input_tokens_details":{"cached_tokens":1,"cache_write_tokens":3,"cache_write_tokens_details":{"ttl_30m_tokens":2,"ttl_12h_tokens":1}},"output_tokens_details":{"reasoning_tokens":2}},
             "output":[{"type":"function_call","call_id":"c","name":"lookup","arguments":"{}"}]}
            """)!.AsObject();
        var second = Message("done");
        second["usage"] = JsonNode.Parse("""{"input_tokens":2,"output_tokens":3,"total_tokens":0}""");
        var client = new Client(first, second);
        Agent<int> agent = new()
        {
            Name = "test",
            ModelSettings = new Dictionary<string, object?> { ["preserve_raw_usage"] = true },
            Tools = [new AgentTool<int> { Name = "lookup", ExecuteAsync = (_, _) => ValueTask.FromResult(new AgentToolResult("ok")) }],
        };
        var result = await new OpenAiResponsesRunner(client).RunAsync(new AgentRunRequest<int>(agent, 0));
        var usage = result.Usage;
        Assert.Equal(2, usage.Requests);
        Assert.Equal(10, usage.TotalTokens);
        Assert.Equal(8, usage.InputTokens);
        Assert.Equal(7, usage.OutputTokens);
        Assert.Equal(1, usage.CachedTokens);
        Assert.Equal(2, usage.ReasoningTokens);
        Assert.Equal(3, usage.CacheWriteTokens);
        Assert.Equal(2, usage.CacheWriteTokens30Minutes);
        Assert.Equal(1, usage.CacheWriteTokens12Hours);
        Assert.False(usage.RawUsage[0].ContainsKey("total_tokens"));
        usage.RawUsage[0]["input_tokens"] = 99;
        Assert.Equal(6, result.State!.Usage.RawUsage[0]["input_tokens"]?.GetValue<int>());
        Assert.Equal(6, first["usage"]?["input_tokens"]?.GetValue<int>());
        Assert.Null(usage.Add(AgentUsage.FromResponse(JsonNode.Parse("""{"input_tokens_details":{"cache_write_tokens":1}}""")!.AsObject(), false)).CacheWriteTokens30Minutes);
    }

    /// <summary>Terminal failure rejects partial tool calls in both modes.</summary>
    /// <intent>Prevent side effects on unsuccessful model output.</intent>
    /// <scenario>LIB-OAI-STREAM-001</scenario>
    /// <behavior>The terminal event is drained, the failure retains usage and tools never execute.</behavior>
    [Theory]
    [InlineData("failed")]
    [InlineData("incomplete")]
    [InlineData("cancelled")]
    public async Task TerminalModelFailure(string status)
    {
        JsonObject raw = JsonNode.Parse("""
            {"id":"r","usage":{"input_tokens":2,"output_tokens":1},"output":[{"type":"function_call","name":"op","call_id":"c","arguments":"{}"}]}
            """)!.AsObject();
        raw["status"] = status;
        var client = new Client(raw) { Frames = [Frame("response." + status, raw)] };
        var runner = new OpenAiResponsesRunner(client);
        int executed = 0;
        var agent = new Agent<int>
        {
            Name = "test",
            Tools = [new AgentTool<int> { Name = "op", ExecuteAsync = (_, _) => { executed++; return ValueTask.FromResult(new AgentToolResult()); } }],
        };
        var request = new AgentRunRequest<int>(agent, 0);
        var error = await Assert.ThrowsAsync<OpenAiResponseException>(() => runner.RunAsync(request));
        Assert.Equal(3, error.Usage.TotalTokens);
        var events = new List<AgentStreamEvent>();
        var streamed = await Assert.ThrowsAsync<OpenAiResponseException>(async () =>
        {
            await foreach (var item in runner.RunStreamingAsync(request))
            {
                events.Add(item);
            }
        });
        Assert.Equal(3, streamed.Usage.TotalTokens);
        Assert.Equal(1, streamed.Usage.Requests);
        Assert.Equal("response." + status, Assert.Single(events).Data?["type"]?.ToString());
        Assert.Equal(0, executed);
    }

    /// <summary>An unterminated stream cannot become an answer.</summary>
    /// <intent>Reject missing terminal events.</intent>
    /// <scenario>LIB-OAI-STREAM-001</scenario>
    /// <behavior>EOF raises a model error even after a completed item.</behavior>
    [Fact]
    public async Task MissingCompletion()
    {
        var client = new Client { Frames = [Frame("response.created", Message("progress"))] };
        var error = await Assert.ThrowsAsync<OpenAiResponseException>(async () =>
        {
            await foreach (var _ in new OpenAiResponsesRunner(client).RunStreamingAsync(new AgentRunRequest<int>(new() { Name = "test" }, 0)))
            {
            }
        });
        Assert.Contains("response.completed", error.Message);
    }

    /// <summary>Cancelled delivery of a function result cannot be retried against server history.</summary>
    /// <intent>Use the final mapped input to distinguish a sent output from one removed by a filter.</intent>
    /// <scenario>LIB-OAI-STREAM-001</scenario>
    /// <behavior>Only a dispatched output on a stateful request makes the saved run terminal.</behavior>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task CancelFunctionOutput(bool stateful, bool filtered)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var store = new InMemoryAgentSessionStore();
        var session = new AgentSession
        {
            SessionKey = "delivery",
            LastResponseId = stateful ? "previous" : null,
            Conversation =
            [
                new(AgentItemTypes.ToolCall, "assistant", "test") { Name = "lookup", ToolCallId = "a" },
                new(AgentItemTypes.ToolOutput, "tool", "test") { Text = "ok", ToolCallId = "a" },
            ],
        };
        await store.SaveAsync(session);
        var client = new Client(Message("ok"))
        {
            Frames = [Frame("response.completed", Message("answer"))],
            AfterStream = stop.Cancel,
        };
        var runner = new OpenAiResponsesRunner(client, store, null, null, null, null, null, null);
        var agent = new Agent<int> { Name = "test" };
        var request = AgentRunRequest<int>.FromState(session.ToRunState(agent), 0, null, null, new()
        {
            ModelInputFilterAsync = filtered ? (_, _) => ValueTask.FromResult<IReadOnlyList<AgentConversationItem>>([]) : null,
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in runner.RunStreamingAsync(request, stop.Token))
            {
            }
        });

        var state = (await store.LoadAsync("delivery"))!.ToRunState(agent);
        if (stateful && !filtered)
        {
            Assert.Throws<InvalidOperationException>(() => state.AddInput("again"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(request));
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(AgentRunRequest<int>.FromState(state, 0)));
            Assert.Empty(client.Requests);
        }
        else
        {
            Assert.Equal("ok", (await runner.RunAsync(AgentRunRequest<int>.FromState(state, 0))).FinalOutput?.Text);
        }
    }

    /// <summary>Reasoning ID omission also applies to raw compacted items on resume.</summary>
    /// <intent>Keep the original session reusable with either policy.</intent>
    /// <scenario>LIB-OAI-REASONING-001</scenario>
    /// <behavior>Replay omits the ID and retains encrypted content without changing storage.</behavior>
    [Fact]
    public async Task ResumeCompactedReasoning()
    {
        var store = new InMemoryAgentSessionStore();
        var session = new AgentSession { SessionKey = "history" };
        var reasoning = JsonNode.Parse("""{"type":"reasoning","id":"rs_history","summary":[],"encrypted_content":"opaque"}""");
        session.Conversation.Add(new("compacted_input", "assistant", "test") { Data = reasoning });
        await store.SaveAsync(session);
        var client = new Client(Message("done"));
        var runner = new OpenAiResponsesRunner(client, store, null, null, null, null, null, null);
        var state = session.ToRunState(new Agent<int> { Name = "test" });
        await runner.RunAsync(AgentRunRequest<int>.FromState(state, 0, null, null, new() { ReasoningItemIdPolicy = ReasoningItemIdPolicy.Omit }));
        var sent = client.Requests.Single()["input"]![0]!;
        Assert.False(sent.AsObject().ContainsKey("id"));
        Assert.Equal("opaque", sent["encrypted_content"]?.ToString());
        Assert.Equal("rs_history", (await store.LoadAsync("history"))!.Conversation[0].Data?["id"]?.ToString());
    }

    /// <summary>Handoff filtering detaches messages from removed reasoning.</summary>
    /// <intent>Preserve repeated replies and unrelated identifiers.</intent>
    /// <scenario>LIB-OAI-HANDOFF-001</scenario>
    /// <behavior>Only the first linked reply loses its identifier in model input.</behavior>
    [Fact]
    public async Task FilterCompactedReplies()
    {
        var message = JsonNode.Parse("""{"type":"message","role":"assistant","id":"msg","content":[{"type":"output_text","text":"reply","annotations":[]}]}""")!;
        var agent = new Agent<int> { Name = "target" };
        var request = new AgentTurnRequest<int>(agent, 0, "session", 2,
        [
            new("compacted_input", "assistant", "test") { Data = JsonNode.Parse("""{"type":"reasoning","id":"rs","summary":[]}""") },
            new("compacted_input", "assistant", "test") { Data = message },
            new("compacted_input", "assistant", "test") { Data = message },
            new(AgentItemTypes.HandoffOccurred, "system", "target"),
        ], null, null, new() { HandoffHistoryMode = AgentHandoffHistoryMode.NormalizeModelInputAfterHandoff });
        var plan = await new OpenAiResponsesRequestMapper().CreateAsync(request);
        var input = OpenAiSdkSerialization.ToJsonObject(plan.Options)["input"]!.AsArray();
        Assert.Equal(3, input.Count);
        Assert.Null(input[0]!["id"]);
        Assert.Equal("reply", input[0]!["content"]![0]!["text"]?.ToString());
        Assert.Equal("msg", input[1]!["id"]?.ToString());
        Assert.Equal("msg", message["id"]?.ToString());
    }

    /// <summary>Hosted approvals resume on the same server.</summary>
    /// <intent>Keep server decisions separate from local functions.</intent>
    /// <scenario>LIB-OAI-MCP-001</scenario>
    /// <behavior>The response carries only the decision and original call identity.</behavior>
    [Fact]
    public async Task HostedApprovalRoundTrip()
    {
        var first = JsonNode.Parse("""
            {"id":"a","output":[{"type":"mcp_approval_request","server_label":"mail","id":"apr_1","name":"send","arguments":"{}"}]}
            """)!.AsObject();
        var client = new Client(first, Message("done"));
        var store = new InMemoryAgentSessionStore();
        var runner = new OpenAiResponsesRunner(client, store, null, null, null, null, null, null);
        var agent = new Agent<int>
        {
            Name = "test",
            HostedMcpTools = [new HostedMcpToolDefinition("mail") { ServerUrl = new Uri("https://example.test/mail"), Authorization = "private" }],
        };
        var result = await runner.RunAsync(new AgentRunRequest<int>(agent, 0));
        Assert.True(result.RequiresApproval);
        Assert.DoesNotContain("private", System.Text.Json.JsonSerializer.Serialize(result.ApprovalRequest));
        var missing = agent.CloneWith(null, []);
        var saved = (await store.LoadAsync(result.SessionKey))!;
        Assert.Throws<InvalidOperationException>(() => saved.ToRunState(missing));
        var changed = result.State! with { CurrentAgent = missing };
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(AgentRunRequest<int>.FromState(changed, 0)));
        var resumed = await runner.RunAsync(AgentRunRequest<int>.ResumeApproved(saved.ToRunState(agent), 0, "apr_1"));
        Assert.Empty((await store.LoadAsync(result.SessionKey))!.ToRunState(missing).PendingApprovals);
        Assert.Equal("done", resumed.FinalOutput?.Text);
        JsonNode response = client.Requests[1]["input"]!.AsArray().Last()!;
        Assert.Equal("mcp_approval_response", response["type"]?.ToString());
        Assert.Equal("apr_1", response["approval_request_id"]?.ToString());
        Assert.True(response["approve"]?.GetValue<bool>());
    }

    /// <summary>An empty pause still expires the preceding renewal.</summary>
    /// <intent>Require an unambiguous fresh update after filtering, before session admission.</intent>
    /// <scenario>LIB-OAI-REASONING-001</scenario>
    /// <behavior>Dropping or copying just one identical update fails without consuming a turn.</behavior>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilteredRenewal(bool stream)
    {
        var pause = JsonNode.Parse("""
            {"id":"pause","status":"incomplete","incomplete_details":{"reason":"reasoning_deadline_exceeded"},"output":[]}
            """)!.AsObject();
        var client = new Client(pause, pause, Message("done"));
        var store = new InMemoryAgentSessionStore();
        var runner = new OpenAiResponsesRunner(client, store, null, null, null, null, null, null);
        var agent = PersistentAgent();
        var first = await runner.RunAsync(AgentRunRequest<int>.FromUserInput(agent, "start", 0, "expire", 3));
        var second = await runner.RunAsync(AgentRunRequest<int>.FromState(first.State!.RenewDeadline(), 0));
        var saved = (await store.LoadAsync("expire"))!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(AgentRunRequest<int>.FromState(second.State!, 0)));
        var renewed = saved.ToRunState(agent).RenewDeadline();
        AgentRunRequest<int> Filter(Func<IReadOnlyList<AgentConversationItem>, AgentConversationItem> select)
            => AgentRunRequest<int>.FromState(renewed, 0, null, null, new()
            {
                ModelInputFilterAsync = (ctx, _) => ValueTask.FromResult<IReadOnlyList<AgentConversationItem>>([select(ctx.Conversation)]),
            });

        async Task RejectAsync(AgentRunRequest<int> request)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                if (stream)
                {
                    await foreach (var _ in runner.RunStreamingAsync(request))
                    {
                    }
                }
                else
                {
                    await runner.RunAsync(request);
                }
            });
            Assert.Contains("renewal", error.Message);
        }

        await RejectAsync(Filter(items => items[^2]));
        await RejectAsync(Filter(items => items[^1] with { Data = items[^1].Data?.DeepClone() }));
        Assert.Equal(saved.Version, (await store.LoadAsync("expire"))!.Version);
        Assert.Equal(2, client.Requests.Count);
        var result = await runner.RunAsync(Filter(items => items[^1]));
        Assert.Equal("done", result.FinalOutput?.Text);
        Assert.Equal(3, result.TurnsExecuted);
        Assert.Equal("configuration_update", Assert.Single(client.Requests.Last()["input"]!.AsArray())!["type"]!.ToString());
    }

    /// <summary>Retry a failed renewal write on another worker.</summary>
    /// <intent>Reconcile rejection and lost acknowledgement without renewing twice.</intent>
    /// <scenario>LIB-OAI-REASONING-001</scenario>
    /// <behavior>Exactly one update reaches the model and the persisted history.</behavior>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoverRenewalWrite(bool committed)
    {
        var pause = JsonNode.Parse("""
            {"id":"pause","status":"incomplete","incomplete_details":{"reason":"reasoning_deadline_exceeded"},"output":[]}
            """)!.AsObject();
        var client = new Client(pause, Message("done"));
        var store = new RenewalStore(committed);
        var agent = PersistentAgent();
        var runner = new OpenAiResponsesRunner(client, store, null, null, null, null, null, null);
        var first = await runner.RunAsync(new AgentRunRequest<int>(agent, 0) { MaxTurns = 2 });
        var failure = await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(AgentRunRequest<int>.FromState(first.State!.RenewDeadline(), 0)));
        Assert.Single(client.Requests);
        var retry = committed ? (await store.LoadAsync(first.SessionKey))!.ToRunState(agent) : AgentRunFailure.GetState<int>(failure)!;
        var result = await runner.RunAsync(AgentRunRequest<int>.FromState(retry, 0));
        Assert.Equal("done", result.FinalOutput?.Text);
        Assert.Single(client.Requests.Last()["input"]!.AsArray());
        Assert.Single((await store.LoadAsync(first.SessionKey))!.Conversation, item => item.ItemType == "configuration_update");
    }

    private sealed class RenewalStore(bool commit) : IAgentSessionStore
    {
        private readonly InMemoryAgentSessionStore inner = new();
        private bool failed;

        public async ValueTask<AgentSession?> LoadAsync(string sessionKey, CancellationToken cancellationToken)
        {
            var session = await inner.LoadAsync(sessionKey, cancellationToken);
            return System.Text.Json.JsonSerializer.Deserialize<AgentSession>(System.Text.Json.JsonSerializer.Serialize(session));
        }

        public async ValueTask SaveAsync(AgentSession session, CancellationToken cancellationToken)
        {
            bool fail = !failed && session.Conversation.Any(item => item.ItemType == "configuration_update");
            if (!fail || commit)
            {
                await inner.SaveAsync(session, cancellationToken);
            }

            if (fail)
            {
                failed = true;
                throw new IOException();
            }
        }
    }

    /// <summary>Steering a dispatched renewal spends a turn and preserves its update.</summary>
    /// <intent>Repeat filter validation before the corrected request.</intent>
    /// <scenario>LIB-OAI-REASONING-001</scenario>
    /// <behavior>The correction remains queued when its filter removes the renewal.</behavior>
    [Fact]
    public async Task SteeredRenewal()
    {
        var queue = new AgentRunInputQueue();
        var pause = JsonNode.Parse("""
            {"id":"pause","status":"incomplete","incomplete_details":{"reason":"reasoning_deadline_exceeded"},"output":[]}
            """)!.AsObject();
        var client = new Client(pause, Message("done")) { SteerOnSecondRequest = queue };
        var store = new InMemoryAgentSessionStore();
        var runner = new OpenAiResponsesRunner(client, store, null, null, null, null, null, null);
        var agent = PersistentAgent();
        var first = await runner.RunAsync(new AgentRunRequest<int>(agent, 0) { MaxTurns = 3 });
        var request = AgentRunRequest<int>.FromState(first.State!.RenewDeadline(), 0, null, null, new()
        {
            InputQueue = queue,
            ModelInputFilterAsync = (ctx, _) => ValueTask.FromResult<IReadOnlyList<AgentConversationItem>>([ctx.Conversation.Last()]),
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(request));
        Assert.Contains("renewal", error.Message);
        Assert.Equal("correction", Assert.Single(queue.PendingInput));
        var saved = (await store.LoadAsync(first.SessionKey))!;
        Assert.Equal(2, saved.TurnsExecuted);
        var retry = AgentRunRequest<int>.FromState(saved.ToRunState(agent), 0, null, null, new() { InputQueue = queue });
        var done = await runner.RunAsync(retry);
        Assert.Equal("done", done.FinalOutput?.Text);
        Assert.Equal(3, done.TurnsExecuted);
        Assert.Equal(2, client.Requests.Last()["input"]!.AsArray().Count);
        Assert.Empty(queue.PendingInput);
    }

    /// <summary>Withheld tool results close a renewed run.</summary>
    /// <intent>Prevent a second invocation after a cancelled output check.</intent>
    /// <scenario>LIB-OAI-REASONING-001</scenario>
    /// <behavior>The saved session cannot dispatch more work or expose the result.</behavior>
    [Fact]
    public async Task UnpublishedRenewedTool()
    {
        var pause = JsonNode.Parse("""
            {"id":"pause","status":"incomplete","incomplete_details":{"reason":"reasoning_deadline_exceeded"},"output":[]}
            """)!.AsObject();
        var work = JsonNode.Parse("""
            {"id":"work","output":[{"type":"function_call","name":"read","arguments":"{}","call_id":"a"}]}
            """)!.AsObject();
        var client = new Client(pause, work);
        var store = new InMemoryAgentSessionStore();
        var runner = new OpenAiResponsesRunner(client, store, null, null, null, null, null, null);
        var agent = PersistentAgent(new AgentTool<int>
        {
            Name = "read",
            ExecuteAsync = (_, _) => ValueTask.FromResult(new AgentToolResult("withheld")),
            OutputGuardrails = [new CancelOutput()],
        });
        var first = await runner.RunAsync(new AgentRunRequest<int>(agent, 0) { MaxTurns = 3 });
        var request = AgentRunRequest<int>.FromState(first.State!.RenewDeadline(), 0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(request));
        var saved = (await store.LoadAsync(first.SessionKey))!;
        Assert.DoesNotContain("withheld", System.Text.Json.JsonSerializer.Serialize(saved));
        var retry = AgentRunRequest<int>.FromState(saved.ToRunState(agent), 0);
        Assert.Contains("unrecoverable", (await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(retry))).Message);
        Assert.Equal(2, client.Requests.Count);
    }

    private sealed class CancelOutput : IToolOutputGuardrail<int>
    {
        public ValueTask<GuardrailResult> EvaluateAsync(ToolOutputGuardrailContext<int> context, CancellationToken cancellationToken)
            => throw new OperationCanceledException();
    }

    private static Agent<int> PersistentAgent(params AgentTool<int>[] tools) => new()
    {
        Name = "test",
        Tools = tools,
        ModelSettings = new Dictionary<string, object?> { ["reasoning"] = new { experimental = new { persistent = new { deadline = "24h" } } } },
    };

    /// <summary>Passive deadlines pause and renew without resetting the turn limit.</summary>
    /// <intent>Verify clock and encrypted replay data on the wire.</intent>
    /// <scenario>LIB-OAI-REASONING-001</scenario>
    /// <behavior>Renewal precedes follow-up input and preserves the original budget.</behavior>
    [Fact]
    public async Task DeadlineRenewal()
    {
        var pause = JsonNode.Parse("""
            {"id":"r","status":"incomplete","incomplete_details":{"reason":"reasoning_deadline_exceeded"},
             "output":[{"type":"reasoning_deadline","id":"rd","deadline":"2026-12-15T00:00:00Z","reason":"activated"},
                       {"type":"reasoning","id":"rs","encrypted_content":"opaque","summary":[]}]}
            """)!.AsObject();
        var agent = PersistentAgent();
        var client = new Client(pause, Message("done"));
        var runner = new OpenAiResponsesRunner(client);
        var result = await runner.RunAsync(new AgentRunRequest<int>(agent, 0) { MaxTurns = 2 });
        Assert.Equal(AgentRunStatus.Checkpoint, result.Status);
        Assert.Equal("reasoning_deadline_exceeded", result.CheckpointReason);
        Assert.Null(result.FinalOutput);
        Assert.Equal("clock", client.Requests[0]["tools"]?[0]?["type"]?.ToString());
        Assert.Equal("reasoning.encrypted_content", client.Requests[0]["include"]?[0]?.ToString());
        Assert.Equal("24h", client.Requests[0]["reasoning"]?["experimental"]?["persistent"]?["deadline"]?.ToString());
        var state = result.State!.RenewDeadline().AddInput("continue");
        var resumed = await runner.RunAsync(AgentRunRequest<int>.FromState(state, 0));
        Assert.Equal("done", resumed.FinalOutput?.Text);
        Assert.False(resumed.State!.HasRemainingTurns);
        Assert.Throws<InvalidOperationException>(() => resumed.State.AddInput("more"));
        JsonArray input = client.Requests[1]["input"]!.AsArray();
        Assert.Equal("activated", input[0]?["reason"]?.ToString());
        Assert.Equal("opaque", input[1]?["encrypted_content"]?.ToString());
        Assert.Equal("configuration_update", input[2]?["type"]?.ToString());
        Assert.Equal("24h", input[2]?["reasoning"]?["experimental"]?["persistent"]?["deadline"]?.ToString());
        Assert.Equal("user", input[3]?["role"]?.ToString());
        pause["output"]!.AsArray().Add(new JsonObject { ["type"] = "function_call" });
        await Assert.ThrowsAsync<OpenAiResponseException>(() => new OpenAiResponsesRunner(new Client(pause)).RunAsync(new AgentRunRequest<int>(agent, 0)));
    }

    /// <summary>Program-owned calls retain their caller across replay.</summary>
    /// <intent>Only dispatch authorized functions under active parent programs.</intent>
    /// <scenario>LIB-OAI-MAP-001</scenario>
    /// <behavior>Structured outputs are validated and the program relationship survives the next request.</behavior>
    [Fact]
    public async Task ProgrammaticCaller()
    {
        var first = JsonNode.Parse("""
            {"id":"r","output":[{"type":"program","call_id":"p","id":"program_id","code":"lookup()","fingerprint":"f"},
                {"type":"function_call","call_id":"c","name":"lookup","arguments":"{}","caller":{"type":"program","caller_id":"p"}}]}
            """)!.AsObject();
        var client = new Client(first, Message("done"));
        int invoked = 0;
        var agent = AgentBuilder.Create<int>("test")
            .WithHostedTool(new JsonObject { ["type"] = "programmatic_tool_calling" })
            .WithTool(new AgentTool<int>
            {
                Name = "lookup",
                AllowedCallers = ["programmatic"],
                OutputSchema = JsonNode.Parse("""
                    {"type":["object"],"additionalProperties":false,"properties":{"valid":{"type":"boolean"}},"required":["valid"]}
                    """)!.AsObject(),
                ExecuteAsync = (_, _) =>
                {
                    invoked++;
                    return ValueTask.FromResult(AgentToolResult.FromStructured(new JsonObject { ["valid"] = false }));
                },
            }).Build();
        var request = new AgentRunRequest<int>(agent, 0);
        var result = await new OpenAiResponsesRunner(client).RunAsync(request);
        Assert.Equal("done", result.FinalOutput?.Text);
        Assert.Equal("programmatic", client.Requests[0]["tools"]?[1]?["allowed_callers"]?[0]?.ToString());
        Assert.Equal("boolean", client.Requests[0]["tools"]?[1]?["output_schema"]?["properties"]?["valid"]?["type"]?.ToString());
        var input = client.Requests[1]["input"]!.AsArray();
        Assert.Equal("program_id", input[0]?["id"]?.ToString());
        Assert.Equal("p", input[1]?["caller"]?["caller_id"]?.ToString());
        Assert.Equal("p", input[2]?["caller"]?["caller_id"]?.ToString());
        Assert.Equal("""{"valid":false}""", input[2]?["output"]?.ToString());
        first["output"]![1]!["caller"]!["caller_id"] = "other";
        await Assert.ThrowsAsync<InvalidOperationException>(() => new OpenAiResponsesRunner(new Client(first)).RunAsync(request));
        first["output"]![1]!.AsObject().Remove("caller");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new OpenAiResponsesRunner(new Client(first)).RunAsync(request));
        Assert.Equal(1, invoked);
    }

    /// <summary>Hosted tools keep API-specific search and image settings.</summary>
    /// <intent>Verify new settings survive typed SDK serialization.</intent>
    /// <scenario>LIB-OAI-MAP-001</scenario>
    /// <behavior>Web image retrieval and high image quality settings stay intact.</behavior>
    [Fact]
    public async Task HostedOptions()
    {
        var agent = new Agent<int>
        {
            Name = "test",
            HostedTools =
            [
                JsonNode.Parse("""{"type":"web_search","search_content_types":["text","image"],"image_settings":{"max_results":2,"caption":true}}""")!.AsObject(),
                JsonNode.Parse("""{"type":"image_generation","quality":"xhigh","action":"edit","size":"1024x1024"}""")!.AsObject(),
            ],
        };
        var tools = (await BodyAsync(agent))["tools"]!.AsArray();
        Assert.Equal("image", tools[0]?["search_content_types"]?[1]?.ToString());
        Assert.True(tools[0]?["image_settings"]?["caption"]?.GetValue<bool>());
        Assert.Equal("xhigh", tools[1]?["quality"]?.ToString());
        Assert.Equal("edit", tools[1]?["action"]?.ToString());
    }

    /// <summary>Model calls have a cooperative timeout independent of caller cancellation.</summary>
    /// <intent>Stop stalled client requests and retain model accounting.</intent>
    /// <scenario>LIB-OAI-MAP-002</scenario>
    /// <behavior>Timeout ends the model attempt without cancelling the caller token.</behavior>
    [Fact]
    public async Task ModelCallTimeout()
    {
        var client = new Client { Stall = true };
        var request = new AgentRunRequest<int>(new Agent<int>
        {
            Name = "test",
            ModelSettings = new Dictionary<string, object?> { ["timeout"] = 0.05 },
        }, 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var failure = await Assert.ThrowsAsync<TimeoutException>(() => new OpenAiResponsesRunner(client).RunAsync(request, deadline.Token));
        Assert.False(deadline.IsCancellationRequested);
        Assert.Equal(1, AgentRunFailure.GetUsage(failure)?.Requests);
    }

    /// <summary>Malformed calls cannot reach the tool or approval service.</summary>
    /// <intent>Prevent dispatch and accidental disclosure of invalid arguments.</intent>
    /// <scenario>LIB-OAI-STREAM-001</scenario>
    /// <behavior>Incomplete calls and invalid argument objects produce a redacted error.</behavior>
    [Theory]
    [InlineData("in_progress", "{}")]
    [InlineData("completed", "[1]")]
    [InlineData("completed", "{sensitive")]
    public async Task InvalidCall(string status, string arguments)
    {
        var response = JsonNode.Parse("""
            {"id":"response","output":[{"type":"function_call","name":"op","call_id":"c"}]}
            """)!.AsObject();
        response["output"]![0]!["arguments"] = arguments;
        response["output"]![0]!["status"] = status;
        var runner = new OpenAiResponsesRunner(new Client(response));
        var error = await Assert.ThrowsAsync<OpenAiResponseException>(() => runner.RunAsync(new AgentRunRequest<int>(new() { Name = "test" }, 0)));
        Assert.DoesNotContain("sensitive", error.ToString());
    }

    /// <summary>Progress messages are separate from the answer.</summary>
    /// <intent>Preserve commentary in local replay.</intent>
    /// <scenario>LIB-OAI-MAP-001</scenario>
    /// <behavior>The last phase supplies the answer and each message keeps its own text.</behavior>
    [Fact]
    public async Task MessagePhases()
    {
        var response = Message("working");
        var output = response["output"]!.AsArray();
        output[0]!["phase"] = "commentary";
        output.Add(Message("done")["output"]![0]!.DeepClone());
        output[1]!["phase"] = "final_answer";
        var runner = new OpenAiResponsesRunner(new Client(response));
        var result = await runner.RunAsync(new AgentRunRequest<int>(new() { Name = "test" }, 0));
        Assert.Equal("done", result.FinalOutput?.Text);
        Assert.Equal(["working", "done"], result.Items.Where(item => item.ItemType == AgentItemTypes.MessageOutput).Select(item => item.Text));
    }

    /// <summary>Completed calls carry their streamed arguments through dispatch.</summary>
    /// <intent>Recover missing final arguments only for the same function call.</intent>
    /// <scenario>LIB-OAI-STREAM-001</scenario>
    /// <behavior>The turn and emitted event agree on arguments and terminal usage.</behavior>
    [Fact]
    public async Task StreamedArguments()
    {
        var call = JsonNode.Parse("""{"type":"function_call","call_id":"c","name":"lookup","arguments":""}""")!.AsObject();
        var response = new JsonObject
        {
            ["id"] = "r",
            ["usage"] = new JsonObject { ["input_tokens"] = 5, ["output_tokens"] = 2 },
            ["output"] = new JsonArray(call.DeepClone()),
        };
        var client = new Client
        {
            Frames =
            [
                new("response.output_item.added", new JsonObject { ["item"] = call.DeepClone() }),
                new("response.function_call_arguments.delta", new JsonObject { ["delta"] = """{"x":1}""" }),
                new("response.output_item.done", new JsonObject { ["item"] = call.DeepClone() }),
                Frame("response.completed", response),
            ],
        };
        var executor = new OpenAiResponsesTurnExecutor<int>(client);
        var events = new List<AgentStreamEvent>();
        var turn = await executor.ExecuteStreamingTurnAsync(new(new() { Name = "test" }, 0, "key", 1, [], null, null, null),
            item => { events.Add(item); return ValueTask.CompletedTask; }, default);
        Assert.Equal(1, Assert.Single(turn.ToolCalls).Arguments?["x"]?.GetValue<int>());
        Assert.Equal(1, Assert.Single(events, item => item.Item is not null).Item?.Data?["x"]?.GetValue<int>());
        Assert.Equal(7, events.Last().Usage?.TotalTokens);
    }

    /// <summary>Output guardrails require locally replaceable history.</summary>
    /// <intent>Prevent rejected output from entering a remote response chain.</intent>
    /// <scenario>LIB-EXEC-GUARDRAIL-001</scenario>
    /// <behavior>Server-managed continuation fails before a model or tool is invoked.</behavior>
    [Fact]
    public async Task GuardedHistory()
    {
        var client = new Client(Message("unexpected"));
        var agent = new Agent<int> { Name = "test", OutputGuardrails = [new OutputCheck()] };
        var request = new AgentRunRequest<int>(agent, 0) { Options = new() { PreviousResponseId = "old" } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new OpenAiResponsesRunner(client).RunAsync(request));
        Assert.Empty(client.Requests);
    }

    private sealed class OutputCheck : IOutputGuardrail<int>
    {
        public ValueTask<GuardrailResult> EvaluateAsync(OutputGuardrailContext<int> context, CancellationToken cancellationToken)
            => ValueTask.FromResult(GuardrailResult.Allow());
    }

    private static async Task<JsonObject> BodyAsync(Agent<int> agent)
    {
        var plan = await new OpenAiResponsesRequestMapper().CreateAsync(new AgentTurnRequest<int>(agent, 0, "key", 1, [], null, "__fake_id__", null));
        return OpenAiSdkSerialization.ToJsonObject(plan.Options);
    }

    private static JsonObject Message(string text) => new()
    {
        ["id"] = "response",
        ["output"] = new JsonArray(new JsonObject
        {
            ["type"] = "message",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text }),
        }),
    };

    private static OpenAiResponsesStreamEvent Frame(string type, JsonObject response)
        => new(type, new JsonObject { ["type"] = type, ["response"] = response.DeepClone() });

    private sealed class Client(params JsonObject[] responses) : IOpenAiResponsesClient
    {
        private readonly Queue<JsonObject> turns = new(responses);
        public AgentRunInputQueue? SteerOnSecondRequest { get; init; }
        public bool Stall { get; init; }
        public Action? AfterStream { get; init; }
        public List<JsonObject> Requests { get; } = [];
        public IReadOnlyList<OpenAiResponsesStreamEvent> Frames { get; init; } = [];

        public Task<OpenAiResponsesResponse> CreateResponseAsync(OpenAiResponsesRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(OpenAiSdkSerialization.ToJsonObject(request.Options!));
            if (Requests.Count == 2 && SteerOnSecondRequest is not null)
            {
                SteerOnSecondRequest.Steer("correction");
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (Stall)
            {
                return WaitAsync(cancellationToken);
            }

            var response = turns.Dequeue();
            return Task.FromResult(new OpenAiResponsesResponse(response["id"]!.ToString(), response));
        }

        private static async Task<OpenAiResponsesResponse> WaitAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }

        public async IAsyncEnumerable<OpenAiResponsesStreamEvent> StreamResponseAsync(OpenAiResponsesRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var frame in Frames)
            {
                await Task.Yield();
                yield return frame;
            }

            AfterStream?.Invoke();
        }
    }
}
