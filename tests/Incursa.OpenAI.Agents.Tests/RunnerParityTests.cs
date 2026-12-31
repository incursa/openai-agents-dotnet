using System.Text.Json.Nodes;

namespace Incursa.OpenAI.Agents.Tests;

/// <summary>Regression coverage for resumable turns and guardrails.</summary>
public sealed class RunnerParityTests
{
    /// <summary>Recover the destination even when the transfer history is absent.</summary>
    /// <intent>Use the saved owner across reordered or cyclic graphs.</intent>
    /// <scenario>LIB-EXEC-HANDOFF-001</scenario>
    /// <behavior>Repeated references resolve once and distinct same-name destinations fail closed.</behavior>
    [Fact]
    public void RestoreCompletedHandoff()
    {
        var target = new Agent<int> { Name = "target" };
        List<AgentHandoff<int>> routes = [new() { Name = "send", TargetAgent = target }];
        var root = new Agent<int> { Name = "root", Handoffs = routes };
        routes.Insert(0, new() { Name = "again", TargetAgent = root });
        routes.Add(new() { Name = "other", TargetAgent = target });
        var session = new AgentSession { SessionKey = "route", CurrentAgentName = "target", TurnsExecuted = 1 };
        Assert.Same(target, session.ToRunState(root).CurrentAgent);
        routes.Insert(0, new() { Name = "send", TargetAgent = new() { Name = "target" } });
        Assert.Contains("Ambiguous", Assert.Throws<InvalidOperationException>(() => session.ToRunState(root)).Message);
        session.CurrentAgentName = "root";
        session.PendingHandoff = new(AgentItemTypes.HandoffRequested, "assistant", "target") { Name = "send" };
        Assert.Contains("Ambiguous", Assert.Throws<InvalidOperationException>(() => session.ToRunState(root)).Message);
    }

    /// <summary>Retain exactly one complete tool turn at the model limit.</summary>
    /// <intent>Resume without dispatching an already executed call.</intent>
    /// <scenario>LIB-EXEC-MAXTURNS-001</scenario>
    /// <behavior>Both execution modes persist the pair once and keep it available to the next turn.</behavior>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolAtLimit(bool stream)
    {
        List<string> executed = [];
        var agent = new Agent<int> { Name = "test", Tools = [Tool(executed, false)] };
        var store = new InMemoryAgentSessionStore();
        var runner = new AgentRunner(store);
        var model = new Model((_, _) => new() { ToolCalls = [new("a", "read")] }, (_, _) => Final("done"));
        var request = new AgentRunRequest<int>(agent, 0) { MaxTurns = 1, SessionKey = "limit" };
        if (stream)
        {
            await foreach (var _ in runner.RunStreamingAsync(request, model))
            {
            }
        }
        else
        {
            Assert.Equal(AgentRunStatus.MaxTurnsExceeded, (await runner.RunAsync(request, model)).Status);
        }

        var saved = (await store.LoadAsync("limit"))!;
        Assert.Equal(1, saved.Version);
        Assert.Equal([AgentItemTypes.ToolCall, AgentItemTypes.ToolOutput], saved.Conversation.Select(item => item.ItemType));
        var done = await runner.RunAsync(AgentRunRequest<int>.FromState(saved.ToRunState(agent), 0, null, 2), model);
        Assert.Equal("done", done.FinalOutput?.Text);
        Assert.Equal(["a"], executed);
    }

    /// <summary>A cancelled stream keeps the result of a finished sibling.</summary>
    /// <intent>Exclude the interrupted invocation from replay.</intent>
    /// <scenario>LIB-EXEC-STREAM-001</scenario>
    /// <behavior>Disposal waits for the completed call and its output to be saved together.</behavior>
    [Fact]
    public async Task CancelDuringSecondTool()
    {
        var store = new InMemoryAgentSessionStore();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var agent = new Agent<int>
        {
            Name = "test",
            Tools = [Tool([], false), new AgentTool<int>
            {
                Name = "stop",
                ExecuteAsync = (_, token) =>
                {
                    stop.Cancel();
                    throw new OperationCanceledException(token);
                },
            }],
        };
        var request = AgentRunRequest<int>.FromUserInput(agent, "start", 0, "cancel");
        var model = new Model((_, _) => new() { ResponseId = "partial", ToolCalls = [new("a", "read"), new("b", "stop")] });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in new AgentRunner(store).RunStreamingAsync(request, model, stop.Token))
            {
            }
        });
        var saved = (await store.LoadAsync("cancel"))!;
        Assert.Null(saved.LastResponseId);
        Assert.Equal([null, "a", "a"], saved.Conversation.Select(item => item.ToolCallId));
        Assert.Equal("ok", saved.Conversation.Last().Text);
    }

    /// <summary>Cancellation during a handoff respects the destination history filter.</summary>
    /// <intent>Do not restore discarded tool results from earlier run items.</intent>
    /// <scenario>LIB-EXEC-STREAM-001</scenario>
    /// <behavior>Only the filtered pair survives and the interrupted transfer stays out of replay.</behavior>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelAfterHandoffFilter(bool keep)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var target = new Agent<int> { Name = "target" };
        var agent = new Agent<int>
        {
            Name = "source",
            Tools = [Tool([], false)],
            Handoffs = [new AgentHandoff<int>
            {
                Name = "send",
                TargetAgent = target,
                HistoryTransformerAsync = (ctx, _) =>
                {
                    stop.Cancel();
                    return ValueTask.FromResult<IReadOnlyList<AgentConversationItem>>(ctx.Conversation
                        .Where(item => keep || item.ToolCallId != "a")
                        .Select(item => item.ItemType == AgentItemTypes.ToolOutput ? item with { Text = "filtered" } : item).ToArray());
                },
            }],
        };
        var store = new InMemoryAgentSessionStore();
        var request = AgentRunRequest<int>.FromUserInput(agent, "start", 0, "filter");
        var model = new Model((_, _) => new()
        {
            ToolCalls = [new("a", "read")],
            Handoffs = [new("send", target) { CallId = "handoff" }],
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in new AgentRunner(store).RunStreamingAsync(request, model, stop.Token))
            {
            }
        });
        var saved = (await store.LoadAsync("filter"))!;
        Assert.Null(saved.PendingHandoff);
        Assert.Equal(keep ? 3 : 1, saved.Conversation.Count);
        Assert.Equal(keep ? "filtered" : "start", saved.Conversation.Last().Text);
    }

    /// <summary>Tool output retains the original result while replay stays UTF-8 safe.</summary>
    /// <intent>Preserve valid pairs and escape isolated high and low surrogates.</intent>
    /// <scenario>LIB-EXEC-TOOLS-001</scenario>
    /// <behavior>Text and structured filenames survive storage and request serialization.</behavior>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolOutputEncoding(bool structured)
    {
        const string raw = "a\ud800-\udc80-\U0001f642";
        const string safe = "a\\ud800-\\udc80-\U0001f642";
        var parts = new JsonArray(new JsonObject { ["text"] = raw, ["filename"] = raw });
        var result = structured ? AgentToolResult.FromStructured(parts) : AgentToolResult.FromText(raw);
        var store = new InMemoryAgentSessionStore();
        var agent = new Agent<int>
        {
            Name = "test",
            Tools = [new AgentTool<int> { Name = "read", ExecuteAsync = (_, _) => ValueTask.FromResult(result) }],
        };
        var model = new Model((_, _) => new() { ToolCalls = [new("a", "read")] }, (_, _) => Final("done"));
        var run = await new AgentRunner(store).RunAsync(new AgentRunRequest<int>(agent, 0), model);
        var original = Assert.Single(run.Items, item => item.ItemType == AgentItemTypes.ToolOutput);
        Assert.Equal(raw, original.Text ?? original.Data![0]!["text"]!.GetValue<string>());
        var saved = (await store.LoadAsync(run.SessionKey))!;
        var output = Assert.Single(saved.Conversation, item => item.ItemType == AgentItemTypes.ToolOutput);
        Assert.Equal(safe, output.Text ?? output.Data![0]!["filename"]!.GetValue<string>());
        var wire = OpenAiSdkSerialization.ToJsonObject(OpenAiResponsesRequestMapper.MapInput(saved.Conversation, ReasoningItemIdPolicy.Preserve)[1]);
        var text = wire["output"]!.GetValue<string>();
        Assert.Equal(safe, structured ? JsonNode.Parse(text)![0]!["text"]!.GetValue<string>() : text);
    }

    /// <summary>Partial approvals retain unresolved siblings and deferred handoffs.</summary>
    /// <intent>Keep completed tool effects out of subsequent approval batches.</intent>
    /// <scenario>LIB-EXEC-APPROVAL-001</scenario>
    /// <behavior>Out-of-order decisions, staged input and guardrail reports survive session recovery.</behavior>
    [Fact]
    public async Task ResumePartialBatch()
    {
        List<string> executed = [];
        var destination = new Agent<int> { Name = "target" };
        Agent<int> agent = new()
        {
            Name = "source",
            Tools = [Tool(executed, true), Tool(executed, false)],
            Handoffs = [new AgentHandoff<int>
            {
                Name = "switch",
                TargetAgent = destination,
                HistoryTransformerAsync = (ctx, _) => ValueTask.FromResult(ctx.Conversation),
            }],
            InputGuardrails = [new InputCheck(_ => GuardrailResult.Allow())],
        };
        var model = new Model((_, _) => new AgentTurnResponse<int>
        {
            ToolCalls = [new("a", "write", new JsonObject { ["count"] = 1 }), new("b", "write"), new("c", "read")],
            Handoffs = [new("switch", destination)],
            Usage = new AgentUsage { Requests = 1 },
        }, (request, _) =>
        {
            Assert.Equal("target", request.Agent.Name);
            Assert.Equal("follow up", request.Conversation.Last().Text);
            Assert.Single(request.Conversation, item => item.ToolCallId == "b" && item.ItemType == AgentItemTypes.ToolOutput);
            return Final("done");
        });
        var store = new InMemoryAgentSessionStore();
        var runner = new AgentRunner(store, new RequireApproval());
        var first = await runner.RunAsync(AgentRunRequest<int>.FromUserInput(agent, "start", 0, "batch"), model);
        Assert.Equal(2, first.State!.PendingApprovals.Count);
        Assert.Equal(["c"], executed);
        first.ApprovalRequest!.Arguments!["count"] = 10;
        Assert.Equal(1, first.State.PendingApprovals[0].Arguments!["count"]!.GetValue<int>());
        var partial = await runner.RunAsync(AgentRunRequest<int>.ResumeApproved(first.State.AddInput("follow up"), 0, "b"), model);
        Assert.Equal("a", Assert.Single(partial.State!.PendingApprovals).ToolCallId);
        Assert.Equal(["c", "b"], executed);
        Assert.Single(partial.State.PendingInput);
        Assert.Single(partial.GuardrailResults);
        var saved = await store.LoadAsync("batch");
        var completed = await runner.RunAsync(saved!.ResumeRejected(agent, 0, "a"), model);
        Assert.Equal(AgentRunStatus.Completed, completed.Status);
        Assert.Equal(2, completed.TurnsExecuted);
        Assert.Equal(1, completed.Usage.Requests);
        Assert.Equal(["c", "b"], executed);
        Assert.Single(completed.Items, item => item.ItemType == AgentItemTypes.HandoffOccurred);
        Assert.Single(completed.Items, item => item.ItemType == AgentItemTypes.ApprovalRejected);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(AgentRunRequest<int>.ResumeApproved(first.State, 0, "a"), model));
    }

    /// <summary>Approval decisions bind to exact arguments.</summary>
    /// <intent>Prevent a modified interruption or duplicate call from running.</intent>
    /// <scenario>LIB-EXEC-APPROVAL-001</scenario>
    /// <behavior>Invalid call identity fails before any tool side effect.</behavior>
    [Fact]
    public async Task RejectsChangedInvocation()
    {
        List<string> executed = [];
        var agent = new Agent<int> { Name = "owner", Tools = [Tool(executed, true)] };
        var runner = new AgentRunner(new RequireApproval());
        var model = new Model((_, _) => new() { ToolCalls = [new("a", "write", new JsonObject { ["id"] = 1 })] });
        var result = await runner.RunAsync(new AgentRunRequest<int>(agent, 0), model);
        result.State!.PendingApprovals[0].Arguments!["id"] = 2;
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(AgentRunRequest<int>.ResumeApproved(result.State, 0, "a"), model));
        var duplicate = new Model((_, _) => new() { ToolCalls = [new("a", "write"), new("a", "write", new JsonObject())] });
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(new AgentRunRequest<int>(agent, 0), duplicate));
        Assert.Empty(executed);
    }

    /// <summary>A destination guardrail sees filtered input before the destination model call.</summary>
    /// <intent>Run only the destination guardrails on transfer.</intent>
    /// <scenario>LIB-EXEC-GUARDRAIL-001</scenario>
    /// <behavior>Rejection stops the next model call and retains completed checks.</behavior>
    [Fact]
    public async Task GuardedHandoff()
    {
        var target = new Agent<int>
        {
            Name = "target",
            InputGuardrails = [new InputCheck(ctx =>
            {
                Assert.Equal("filtered", Assert.Single(ctx.Conversation).Text);
                return GuardrailResult.Tripwire("blocked");
            })],
        };
        var source = new Agent<int> { Name = "source", Handoffs = [new AgentHandoff<int> { Name = "transfer", TargetAgent = target }] };
        int checks = 0;
        var options = new AgentRunOptions<int>
        {
            RunHandoffInputGuardrails = true,
            InputGuardrailInputFormat = InputGuardrailInputFormat.InputItems,
            InputGuardrails = [new InputCheck(ctx =>
            {
                Assert.IsAssignableFrom<IReadOnlyList<AgentConversationItem>>(ctx.Input);
                checks++;
                return GuardrailResult.Allow();
            })],
            ModelInputFilterAsync = (_, _) => ValueTask.FromResult<IReadOnlyList<AgentConversationItem>>(
                [new AgentConversationItem(AgentItemTypes.UserInput, "user", "target") { Text = "filtered" }]),
        };
        var model = new Model((_, _) => new() { Handoffs = [new("transfer", target)] });
        var result = await new AgentRunner().RunAsync(AgentRunRequest<int>.FromUserInput(source, "raw", 0, null, 3, options), model);
        Assert.Equal(AgentRunStatus.GuardrailTriggered, result.Status);
        Assert.Equal(1, checks);
        Assert.Equal(2, result.GuardrailResults.Count);
        Assert.Equal(1, result.TurnsExecuted);
    }

    /// <summary>Guardrail rejection withholds generated content from replay.</summary>
    /// <intent>Preserve already committed tool history without retaining a blocked answer.</intent>
    /// <scenario>LIB-EXEC-GUARDRAIL-001</scenario>
    /// <behavior>Session and state contain no blocked message, data or response identifier.</behavior>
    [Fact]
    public async Task BlockedOutputIsNotReplayed()
    {
        var store = new InMemoryAgentSessionStore();
        var agent = new Agent<int> { Name = "test", Tools = [Tool([], false)], OutputGuardrails = [new BlockOutput()] };
        var model = new Model((_, _) => new() { ToolCalls = [new("a", "read")], ResponseId = "prior" },
            (_, _) => Final("secret") with
            {
                Items = [new AgentRunItem(AgentItemTypes.MessageOutput, "assistant", "test") { Text = "secret" }],
                ResponseId = "bad",
            });
        var result = await new AgentRunner(store).RunAsync(new AgentRunRequest<int>(agent, 0)
        {
            Options = new() { OutputGuardrailBlockedMessage = "withheld" },
        }, model);
        Assert.Null(result.FinalOutput);
        Assert.Equal("prior", result.ResponseId);
        Assert.DoesNotContain(result.State!.Conversation, item => item.Text == "secret");
        var saved = await store.LoadAsync(result.SessionKey);
        Assert.Contains(saved!.Conversation, item => item.Text == "withheld");
        Assert.Contains(saved.Conversation, item => item.ItemType == AgentItemTypes.ToolOutput);
        Assert.DoesNotContain(saved.Conversation, item => item.Text == "secret");
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(saved));
        Assert.Null(Assert.Single(result.GuardrailResults).Metadata);
    }

    /// <summary>Tool error formatting is safe by default.</summary>
    /// <intent>Keep raw exceptions out of the history, including formatter failures.</intent>
    /// <scenario>LIB-EXEC-TOOLS-001</scenario>
    /// <behavior>Custom messages take precedence and failed formatters fall back to a generic message.</behavior>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FormatsToolException(bool fail)
    {
        Agent<int> agent = new()
        {
            Name = "test",
            Tools = [new AgentTool<int> { Name = "broken", ExecuteAsync = (_, _) => throw new InvalidOperationException("sensitive") }],
        };
        AgentToolErrorContext? captured = null;
        var options = new AgentRunOptions<int>
        {
            ToolErrorFormatter = ctx =>
            {
                captured = ctx;
                return fail ? throw new Exception("formatter issue") : "offline";
            },
            MaxTurnsHandlerAsync = (_, _) => ValueTask.FromResult<AgentFinalOutput?>(new("fallback")),
        };
        var store = new InMemoryAgentSessionStore();
        var result = await new AgentRunner(store).RunAsync(AgentRunRequest<int>.FromUserInput(agent, "hello", 0, null, 1, options),
            new Model((_, _) => new() { ToolCalls = [new("a", "broken")] }));
        Assert.Equal("sensitive", captured?.Error?.Message);
        Assert.Equal("tool_exception", captured?.Kind);
        Assert.Equal(fail ? "An error occurred while running the tool." : "offline", Assert.Single(result.Items, item => item.ItemType == AgentItemTypes.ToolOutput).Text);
        Assert.Equal("fallback", (await store.LoadAsync(result.SessionKey))!.Conversation.Last().Text);
    }

    /// <summary>Steering interrupts safe calls and preserves queued input.</summary>
    /// <intent>Distinguish ordinary follow-ups from corrections.</intent>
    /// <scenario>LIB-EXEC-RUNNER-001</scenario>
    /// <behavior>Corrections consume a turn and follow-ups beyond the budget remain available.</behavior>
    [Fact]
    public async Task SteeringAndFollowUps()
    {
        var queue = new AgentRunInputQueue();
        queue.Enqueue("before");
        var model = new Model((request, token) =>
        {
            Assert.Equal("before", request.Conversation.Last().Text);
            queue.Steer("correction");
            token.ThrowIfCancellationRequested();
            return Final("discard");
        }, (request, _) =>
        {
            Assert.Equal("correction", request.UserInput);
            queue.Enqueue("again");
            return Final("accepted");
        }, (request, _) =>
        {
            Assert.Equal("again", request.UserInput);
            queue.Enqueue("later");
            return Final("done");
        });
        var result = await new AgentRunner().RunAsync(new AgentRunRequest<int>(new() { Name = "test" }, 0)
        {
            MaxTurns = 3,
            Options = new() { InputQueue = queue },
        }, model);
        Assert.Equal(3, result.TurnsExecuted);
        Assert.DoesNotContain(result.Items, item => item.Text == "discard");
        Assert.Equal(["later"], queue.TakePendingInput());
        Assert.Empty(queue.PendingInput);
    }

    /// <summary>Session windows defer unfinished calls and isolate mutable values.</summary>
    /// <intent>Prevent loss of calls and orphaned outputs in bounded histories.</intent>
    /// <scenario>LIB-EXEC-SESSION-001</scenario>
    /// <behavior>Only completed histories trim and trimmed windows omit orphaned tool outputs.</behavior>
    [Fact]
    public async Task SessionCompaction()
    {
        var store = new InMemoryAgentSessionStore(new AgentSessionStoreOptions { MaxConversationItems = 1 });
        var session = new AgentSession
        {
            SessionKey = "window",
            LastResponseId = "previous",
            Conversation =
            [
                new(AgentItemTypes.UserInput, "user", "agent"),
                new(AgentItemTypes.ToolCall, "assistant", "agent") { ToolCallId = "c", Data = new JsonObject { ["x"] = 1 } },
            ],
        };
        await store.SaveAsync(session);
        session.Conversation.Last().Data!["x"] = 5;
        var loaded = (await store.LoadAsync("window"))!;
        Assert.Equal(2, loaded.Conversation.Count);
        Assert.Equal(1, loaded.Conversation.Last().Data!["x"]!.GetValue<int>());
        loaded.Conversation.Add(new(AgentItemTypes.ToolOutput, "tool", "agent") { ToolCallId = "c" });
        await store.SaveAsync(loaded);
        Assert.Empty(loaded.Conversation);
        Assert.Null(loaded.LastResponseId);
        Assert.Equal(3, loaded.TrimmedItemCount);
        loaded.Conversation.Add(new(AgentItemTypes.UserInput, "user", "agent"));
        Assert.Empty(loaded.Compact(new() { MaxConversationItems = 0 }).Conversation);
        loaded.PendingApprovals.Add(new("tool", "c"));
        Assert.Single(loaded.Compact(new() { MaxConversationItems = 0 }).Conversation);
    }

    /// <summary>Identical replays use the committed tool result.</summary>
    /// <intent>Protect tools against repeated side effects.</intent>
    /// <scenario>LIB-EXEC-TOOLS-001</scenario>
    /// <behavior>Equivalent JSON values execute once across siblings and later turns.</behavior>
    [Fact]
    public async Task ExactReplay()
    {
        List<string> executed = [];
        var agent = new Agent<int> { Name = "test", Tools = [Tool(executed, false)] };
        var call = new AgentToolCall<int>("a", "read", JsonNode.Parse("""{"x":1}"""));
        var model = new Model((_, _) => new() { ToolCalls = [call, call] },
            (_, _) => new() { ToolCalls = [call with { Arguments = JsonNode.Parse("""{ "x" : 1 }""") }] },
            (_, _) => Final("ok"));
        var result = await new AgentRunner().RunAsync(new AgentRunRequest<int>(agent, 0), model);
        Assert.Single(executed);
        Assert.Single(result.Items, item => item.ItemType == AgentItemTypes.ToolCall);
    }

    /// <summary>Failed batches preserve successful sibling receipts.</summary>
    /// <intent>Keep tool progress when another tool propagates a failure.</intent>
    /// <scenario>LIB-EXEC-TOOLS-001</scenario>
    /// <behavior>Only the finished call and its output persist.</behavior>
    [Fact]
    public async Task FailedSibling()
    {
        var store = new InMemoryAgentSessionStore();
        var agent = new Agent<int>
        {
            Name = "test",
            Tools = [Tool([], false), new AgentTool<int> { Name = "bad", PropagateExceptions = true, ExecuteAsync = (_, _) => throw new FormatException() }],
        };
        await Assert.ThrowsAsync<FormatException>(() => new AgentRunner(store).RunAsync(new AgentRunRequest<int>(agent, 0) { SessionKey = "siblings" },
            new Model((_, _) => new() { ToolCalls = [new("a", "read"), new("b", "bad")] })));
        var saved = (await store.LoadAsync("siblings"))!;
        Assert.Equal([AgentItemTypes.ToolCall, AgentItemTypes.ToolOutput], saved.Conversation.Select(item => item.ItemType));
        Assert.All(saved.Conversation, item => Assert.Equal("a", item.ToolCallId));
    }

    /// <summary>Streamed failures keep their original exception and checks.</summary>
    /// <intent>Expose the failing stage without wrapping callback errors.</intent>
    /// <scenario>LIB-EXEC-STREAM-001</scenario>
    /// <behavior>The exception reports the stage and preceding successful guardrail.</behavior>
    [Fact]
    public async Task FailureDiagnostics()
    {
        var error = new FormatException();
        Agent<int> agent = new() { Name = "test", InputGuardrails = [new InputCheck(_ => GuardrailResult.Allow()), new InputCheck(_ => throw error)] };
        var caught = await Assert.ThrowsAsync<FormatException>(async () =>
        {
            await foreach (var _ in new AgentRunner().RunStreamingAsync(AgentRunRequest<int>.FromUserInput(agent, "hello", 0), new Model()))
            {
            }
        });
        Assert.Same(error, caught);
        Assert.Equal("input_guardrail", AgentRunFailure.GetStage(caught));
        Assert.Single(AgentRunFailure.GetGuardrailResults(caught));
    }

    /// <summary>Retry policy distinguishes stateful requests from ordinary retries.</summary>
    /// <intent>Require explicit approval for replaying potentially completed provider work.</intent>
    /// <scenario>LIB-EXEC-RUNNER-001</scenario>
    /// <behavior>Attempts share a turn, preserve usage and obey replay policy.</behavior>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ModelRetries(bool stateful, bool approve)
    {
        var model = new Model((_, _) => throw new TimeoutException(), (_, _) => Final("ok") with { Usage = new() { Requests = 1 } });
        var request = new AgentRunRequest<int>(new() { Name = "agent" }, 0)
        {
            Options = new()
            {
                MaxModelRetries = 1,
                PreviousResponseId = stateful ? "previous" : null,
                ModelRetryPolicy = (error, attempt, unsafeReplay) =>
                {
                    Assert.IsType<TimeoutException>(error);
                    Assert.Equal(1, attempt);
                    Assert.Equal(stateful, unsafeReplay);
                    return new() { Retry = true, ApproveUnsafeReplay = approve };
                },
            },
        };
        if (stateful && !approve)
        {
            var failure = await Assert.ThrowsAsync<TimeoutException>(() => new AgentRunner().RunAsync(request, model));
            Assert.Equal(1, AgentRunFailure.GetUsage(failure)?.Requests);
            return;
        }

        var result = await new AgentRunner().RunAsync(request, model);
        Assert.Equal(1, result.TurnsExecuted);
        Assert.Equal(2, result.Usage.Requests);
    }

    /// <summary>Invalid final answers can be replaced safely.</summary>
    /// <intent>Apply recovery to parse errors and structural errors before publishing output.</intent>
    /// <scenario>LIB-EXEC-RUNNER-001</scenario>
    /// <behavior>Only the recovery answer is retained.</behavior>
    [Theory]
    [InlineData("not JSON")]
    [InlineData("{}")]
    public async Task InvalidOutputRecovery(string text)
    {
        var agent = new Agent<int>
        {
            Name = "agent",
            OutputContract = new AgentOutputContract(JsonNode.Parse("""{"type":"object","required":["value"]}""")!),
        };
        var request = new AgentRunRequest<int>(agent, 0)
        {
            Options = new() { InvalidOutputHandlerAsync = (_, _) => ValueTask.FromResult(new AgentFinalOutput("""{"value":"fallback"}""")) },
        };
        var result = await new AgentRunner().RunAsync(request, new Model((_, _) => Final(text) with
        {
            Items = [new AgentRunItem(AgentItemTypes.MessageOutput, "assistant", "agent") { Text = text }],
        }));
        Assert.Equal("fallback", Assert.Single(result.Items).Data?["value"]?.ToString());
        var invalid = request with { Options = new() { InvalidOutputHandlerAsync = (_, _) => ValueTask.FromResult(new AgentFinalOutput("bad")) } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AgentRunner().RunAsync(invalid, new Model((_, _) => new())));
    }

    /// <summary>Uncertain approved calls cannot run twice.</summary>
    /// <intent>Identify pending invocations whose external outcome needs reconciliation.</intent>
    /// <scenario>LIB-EXEC-APPROVAL-001</scenario>
    /// <behavior>A propagated exception leaves the started marker in state and in the store.</behavior>
    [Fact]
    public async Task AmbiguousInvocation()
    {
        int executions = 0;
        var store = new InMemoryAgentSessionStore();
        var runner = new AgentRunner(store, new RequireApproval());
        var agent = new Agent<int>
        {
            Name = "test",
            Tools = [new AgentTool<int>
            {
                Name = "write",
                RequiresApproval = true,
                PropagateExceptions = true,
                ExecuteAsync = (_, _) => { executions++; throw new IOException(); },
            }],
        };
        var model = new Model((_, _) => new() { ToolCalls = [new("a", "write")] });
        var pause = await runner.RunAsync(new AgentRunRequest<int>(agent, 0), model);
        var approval = AgentRunRequest<int>.ResumeApproved(pause.State!, 0, "a");
        var failure = await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(approval, model));
        var interrupted = AgentRunFailure.GetState<int>(failure)!;
        Assert.True(Assert.Single(interrupted.PendingApprovals).InvocationStarted);
        var saved = (await store.LoadAsync(pause.SessionKey))!.ToRunState(agent);
        Assert.True(Assert.Single(saved.PendingApprovals).InvocationStarted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(approval, model));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(AgentRunRequest<int>.ResumeApproved(saved, 0, "a"), model));
        Assert.Equal(1, executions);
    }

    /// <summary>Each guardrail receives independent message data.</summary>
    /// <intent>Keep mutations local to a single evaluation.</intent>
    /// <scenario>LIB-EXEC-GUARDRAIL-001</scenario>
    /// <behavior>The next check, model, saved history and caller retain the original value.</behavior>
    [Fact]
    public async Task IsolatedGuardrailInput()
    {
        var input = new AgentConversationItem(AgentItemTypes.UserInput, "user", "test")
        {
            Data = JsonNode.Parse("""{"parts":["original"]}"""),
        };
        var agent = new Agent<int>
        {
            Name = "test",
            InputGuardrails =
            [
                new InputCheck(ctx =>
                {
                    var items = Assert.IsAssignableFrom<IReadOnlyList<AgentConversationItem>>(ctx.Input);
                    items[0].Data!["parts"]![0] = "changed";
                    return GuardrailResult.Allow();
                }),
                new InputCheck(ctx =>
                {
                    Assert.Equal("original", ctx.Conversation[0].Data!["parts"]![0]!.ToString());
                    return GuardrailResult.Allow();
                }),
            ],
        };
        var store = new InMemoryAgentSessionStore();
        var result = await new AgentRunner(store).RunAsync(new AgentRunRequest<int>(agent, 0) { InputItems = [input] },
            new Model((request, _) =>
            {
                Assert.Equal("original", request.Conversation[0].Data!["parts"]![0]!.ToString());
                return Final("done");
            }));
        Assert.Equal("original", (await store.LoadAsync(result.SessionKey))!.Conversation[0].Data!["parts"]![0]!.ToString());
        Assert.Equal("original", input.Data!["parts"]![0]!.ToString());
    }

    /// <summary>Recover the first streamed approval write.</summary>
    /// <intent>Reconcile a lost acknowledgement before making a decision available.</intent>
    /// <scenario>LIB-EXEC-APPROVAL-001</scenario>
    /// <behavior>Complete saves and missing writes recover once. Partial writes stop before dispatch.</behavior>
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("partial")]
    [InlineData("cancel")]
    public async Task RecoverStreamedPause(string failure)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var store = new PauseStore(failure, stop);
        var runner = new AgentRunner(store, new RequireApproval());
        List<string> executed = [];
        var agent = new Agent<int> { Name = "test", Tools = [Tool(executed, true), Tool(executed, false)] };
        var model = new Model((_, _) => new() { ToolCalls = [new("a", "read"), new("b", "write")] }, (_, _) => Final("done"));
        var error = await Record.ExceptionAsync(async () =>
        {
            await foreach (var evt in runner.RunStreamingAsync(AgentRunRequest<int>.FromUserInput(agent, "start", 0), model, stop.Token))
            {
                Assert.NotEqual(AgentItemTypes.ApprovalRequired, evt.Item?.ItemType);
            }
        });

        Assert.IsAssignableFrom(failure == "cancel" ? typeof(OperationCanceledException) : typeof(IOException), error);
        var failed = Assert.IsType<AgentRunState<int>>(AgentRunFailure.GetState<int>(error!));
        Assert.Empty(failed.PendingApprovals);
        var retry = AgentRunRequest<int>.FromState(failed, 0);
        if (failure == "partial")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(retry, model));
            Assert.Equal(["a"], executed);
            return;
        }

        var pause = await runner.RunAsync(retry, model);
        Assert.Equal("b", pause.ApprovalRequest!.ToolCallId);
        Assert.Equal(["a"], executed);
        var done = await runner.RunAsync(AgentRunRequest<int>.ResumeApproved(pause.State!, 0, "b"), model);
        Assert.Equal(["a", "b"], executed);
        Assert.Equal("done", done.FinalOutput?.Text);
        Assert.Equal(["a", "b"], done.Conversation.Where(item => item.ItemType == AgentItemTypes.ToolOutput).Select(item => item.ToolCallId));
    }

    private sealed class PauseStore(string failure, CancellationTokenSource stop) : IAgentSessionStore
    {
        private readonly InMemoryAgentSessionStore inner = new();
        private bool failed;

        public ValueTask<AgentSession?> LoadAsync(string sessionKey, CancellationToken cancellationToken)
            => inner.LoadAsync(sessionKey, cancellationToken);

        public async ValueTask SaveAsync(AgentSession session, CancellationToken cancellationToken)
        {
            if (!failed && session.RequiresApproval())
            {
                failed = true;
                if (failure == "cancel")
                {
                    stop.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (failure == "partial")
                {
                    var partial = session.Clone();
                    partial.Conversation = partial.Conversation.Take(2).ToList();
                    partial.PendingApprovals.Clear();
                    await inner.SaveAsync(partial, cancellationToken);
                }
                else if (failure == "after")
                {
                    await inner.SaveAsync(session, cancellationToken);
                }

                throw new IOException();
            }

            await inner.SaveAsync(session, cancellationToken);
        }
    }

    /// <summary>Concurrent appends invalidate only newly generated compaction markers.</summary>
    /// <intent>Retain the competing turn and both answers in order.</intent>
    /// <scenario>LIB-EXEC-SESSION-001</scenario>
    /// <behavior>The run reports its generated marker while storage keeps only covered summaries.</behavior>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task OverlappingCompaction(bool overlap, bool pause)
    {
        var store = new InMemoryAgentSessionStore();
        var agent = new Agent<int> { Name = "test", Tools = [Tool([], true)] };
        var request = AgentRunRequest<int>.FromUserInput(agent, "first", 0, "shared");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new AgentRunner(store, new RequireApproval());
        var run = runner.RunAsync(request, new PausedModel(entered, release, pause));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (overlap)
        {
            await runner.RunAsync(request with { UserInput = "peer" }, new Model((_, _) => Final("reply")));
        }

        release.SetResult();
        var result = await run;
        if (pause)
        {
            var saved = (await store.LoadAsync("shared"))!;
            result = await runner.RunAsync(saved.ResumeApproved(agent, 0, "write"), new PausedModel(entered, release, false));
        }

        Assert.Single(result.Items, item => item.ItemType == "compaction");
        var session = (await store.LoadAsync("shared"))!;
        var texts = session.Conversation.Where(item => item.ToolCallId is null).Select(item => item.Text);
        Assert.Equal(overlap ? ["first", "peer", "reply", "last"] : new[] { "first", null, "last" }, texts);
        Assert.Equal(overlap ? null : "response", session.LastResponseId);
    }

    private sealed class PausedModel(TaskCompletionSource entered, TaskCompletionSource release, bool pause) : IAgentTurnExecutor<int>
    {
        public async ValueTask<AgentTurnResponse<int>> ExecuteTurnAsync(AgentTurnRequest<int> request, CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            if (pause)
            {
                return new() { ToolCalls = [new("write", "write")] };
            }

            return Final("last") with
            {
                Items = [new AgentRunItem("compaction", "system", "test") { Data = new JsonObject { ["encrypted_content"] = "opaque" } }],
                ResponseId = "response",
            };
        }
    }

    /// <summary>Refresh an approval's saved history before claiming the call.</summary>
    /// <intent>Preserve appends made after the run paused and during the first resume read.</intent>
    /// <scenario>LIB-EXEC-SESSION-001</scenario>
    /// <behavior>Reordered argument properties match once and the new input survives the decision.</behavior>
    [Fact]
    public async Task RefreshResumedHistory()
    {
        var store = new VisibleHistory();
        var runner = new AgentRunner(store, new RequireApproval());
        var agent = new Agent<int> { Name = "test", Tools = [Tool([], true)] };
        var model = new Model((_, _) => new()
        {
            ResponseId = "old",
            ToolCalls = [new("a", "write", JsonNode.Parse("""{"one":1,"two":2}"""))],
        }, (request, _) =>
        {
            Assert.Null(request.PreviousResponseId);
            Assert.Single(request.Conversation, item => item.Text == "peer");
            return Final("ok");
        });
        var pause = await runner.RunAsync(new AgentRunRequest<int>(agent, 0) { SessionKey = "ttl" }, model);
        store.Session.Conversation[1] = store.Session.Conversation[1] with { Data = JsonNode.Parse("""{"two":2,"one":1}""") };
        store.AfterRead = () => store.Session.Conversation.Add(new(AgentItemTypes.UserInput, "user", "test") { Text = "peer" });
        await runner.RunAsync(AgentRunRequest<int>.ResumeApproved(pause.State!, 0, "a"), model);
        Assert.Single(store.Session.Conversation, item => item.Text == "peer");
        Assert.Single(store.Session.Conversation, item => item.ItemType == AgentItemTypes.ToolCall);
    }

    /// <summary>Contextual persistence failures expose an updated checkpoint.</summary>
    /// <intent>Recover a completed approved call without repeating the side effect.</intent>
    /// <scenario>LIB-EXEC-APPROVAL-001</scenario>
    /// <behavior>Recovery keeps unresolved approvals, caller context and the committed result.</behavior>
    [Fact]
    public async Task ContextualSessionRecovery()
    {
        List<string> executed = [];
        var store = new FailingStore();
        var runner = new AgentRunner(store, new RequireApproval());
        var agent = new Agent<int> { Name = "test", Tools = [Tool(executed, true)] };
        var model = new Model((_, _) => new() { ToolCalls = [new("a", "write"), new("b", "write")] }, (_, _) => Final("ok"));
        var first = await runner.RunAsync(new AgentRunRequest<int>(agent, 42), model);
        store.Fail = true;
        var failure = await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(AgentRunRequest<int>.ResumeApproved(first.State!, 42, "a"), model));
        var state = AgentRunFailure.GetState<int>(failure)!;
        Assert.Equal("b", Assert.Single(state.PendingApprovals).ToolCallId);
        var result = await runner.RunAsync(AgentRunRequest<int>.ResumeApproved(state, 42, "b"), model);
        Assert.Equal(["a", "b"], executed);
        Assert.Equal("ok", result.FinalOutput?.Text);
    }

    /// <summary>Early stream disposal cancels and waits for the producer.</summary>
    /// <intent>Prevent hidden model work after enumeration stops.</intent>
    /// <scenario>LIB-EXEC-STREAM-001</scenario>
    /// <behavior>The executor finishes its cleanup before disposal returns.</behavior>
    [Fact]
    public async Task DisposeStream()
    {
        var model = new WaitingModel();
        await foreach (var _ in new AgentRunner().RunStreamingAsync(new AgentRunRequest<int>(new() { Name = "test" }, 0), model))
        {
            break;
        }

        Assert.True(model.Stopped);
    }

    private sealed class WaitingModel : IStreamingAgentTurnExecutor<int>
    {
        public bool Stopped { get; private set; }
        public ValueTask<AgentTurnResponse<int>> ExecuteTurnAsync(AgentTurnRequest<int> request, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public async ValueTask<AgentTurnResponse<int>> ExecuteStreamingTurnAsync(AgentTurnRequest<int> request, Func<AgentStreamEvent, ValueTask> emitAsync, CancellationToken cancellationToken)
        {
            try
            {
                await emitAsync(new AgentStreamEvent(AgentStreamEventTypes.RawModelEvent, request.Agent.Name));
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return Final("unused");
            }
            finally
            {
                Stopped = true;
            }
        }
    }

    private sealed class FailingStore : IContextualAgentSessionStore<int>
    {
        private readonly InMemoryAgentSessionStore inner = new();
        public bool Fail { get; set; }

        public ValueTask<AgentSession?> LoadAsync(string sessionKey, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask SaveAsync(AgentSession session, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<AgentSession?> LoadAsync(string sessionKey, int context, CancellationToken cancellationToken)
        {
            Assert.Equal(42, context);
            return inner.LoadAsync(sessionKey, cancellationToken);
        }

        public ValueTask SaveAsync(AgentSession session, int context, CancellationToken cancellationToken)
        {
            Assert.Equal(42, context);
            if (Fail && session.Conversation.Any(item => item.ItemType == AgentItemTypes.ToolOutput))
            {
                Fail = false;
                throw new IOException();
            }

            return inner.SaveAsync(session, cancellationToken);
        }
    }

    /// <summary>Expiration can change the visible history during the provider request.</summary>
    /// <intent>Recheck the selected items even if the version is unchanged.</intent>
    /// <scenario>LIB-EXEC-SESSION-001</scenario>
    /// <behavior>Manual and automatic compaction retain the surviving history and report billed usage.</behavior>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiryDuringCompaction(bool automatic)
    {
        var store = new VisibleHistory();
        using var client = new HttpClient(new CompactHandler { OnRequest = () => store.Session.Conversation.RemoveAt(0) })
        {
            BaseAddress = new Uri("https://example.test/"),
        };
        var compact = new OpenAiResponsesCompaction(client) { Threshold = 1 };
        AgentUsage usage;
        if (automatic)
        {
            var request = new AgentRunRequest<int>(new() { Name = "test" }, 0) { SessionKey = "ttl", Options = new() { Compaction = compact } };
            var result = await new AgentRunner(store).RunAsync(request, new Model((_, _) => Final("visible")));
            Assert.Equal("visible", Assert.Single(result.State!.Conversation).Text);
            usage = result.Usage;
        }
        else
        {
            store.Session.Conversation.Add(new(AgentItemTypes.FinalOutput, "assistant", "test") { Text = "visible" });
            usage = await compact.CompactAsync(store, "ttl", default);
        }

        Assert.Equal(5, usage.TotalTokens);
        Assert.Equal("visible", Assert.Single(store.Session.Conversation).Text);
        Assert.Equal(automatic ? 2 : 1, store.Session.Version);
    }

    /// <summary>A peer may append while automatic compaction is running.</summary>
    /// <intent>Keep a discarded replacement out of the returned checkpoint.</intent>
    /// <scenario>LIB-EXEC-SESSION-001</scenario>
    /// <behavior>Resume sees the peer's input without reusing an uncovered response ID.</behavior>
    [Fact]
    public async Task ConcurrentCompactionAppend()
    {
        var store = new VisibleHistory();
        using var client = new HttpClient(new CompactHandler
        {
            OnRequest = () =>
            {
                store.Session.Conversation.Add(new(AgentItemTypes.UserInput, "user", "test") { Text = "peer" });
                store.Session.Version++;
            },
        }) { BaseAddress = new Uri("https://example.test/") };
        var request = new AgentRunRequest<int>(new() { Name = "test" }, 0)
        {
            SessionKey = "ttl",
            Options = new() { Compaction = new OpenAiResponsesCompaction(client) { Threshold = 1 } },
        };
        var result = await new AgentRunner(store).RunAsync(request, new Model((_, _) => Final("reply") with { ResponseId = "stale" }));
        Assert.Null(result.State!.LastResponseId);
        Assert.Equal("peer", result.State.Conversation.Last().Text);
        Assert.Equal(5, result.Usage.TotalTokens);
        Assert.Equal(3, store.Session.Version);
        await new AgentRunner(store).RunAsync(AgentRunRequest<int>.FromState(result.State, 0), new Model((turn, _) =>
        {
            Assert.Null(turn.PreviousResponseId);
            Assert.Equal("peer", turn.Conversation.Last().Text);
            return Final("done");
        }));
    }

    private sealed class VisibleHistory : IAgentSessionStore
    {
        public AgentSession Session { get; private set; } = new()
        {
            SessionKey = "ttl",
            Version = 1,
            Conversation = [new(AgentItemTypes.UserInput, "user", "test") { Text = "expires" }],
        };

        public Action? AfterRead { get; set; }

        public ValueTask<AgentSession?> LoadAsync(string sessionKey, CancellationToken cancellationToken)
        {
            var snapshot = Session.Clone();
            AfterRead?.Invoke();
            AfterRead = null;
            return ValueTask.FromResult<AgentSession?>(snapshot);
        }

        public ValueTask SaveAsync(AgentSession session, CancellationToken cancellationToken)
        {
            session.Version++;
            Session = session.Clone();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Repeated compaction keeps the prior marker in the request.</summary>
    /// <intent>Account for a billed response even when its output cannot be processed.</intent>
    /// <scenario>LIB-EXEC-SESSION-001</scenario>
    /// <behavior>Failed replacement preserves the latest answer and reports usage once.</behavior>
    [Fact]
    public async Task RepeatedCompactionFailure()
    {
        var store = new InMemoryAgentSessionStore();
        var handler = new CompactHandler { FailSecond = true };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        var compact = new OpenAiResponsesCompaction(client) { Threshold = 1 };
        var runner = new AgentRunner(store);
        var request = new AgentRunRequest<int>(new() { Name = "test" }, 0) { SessionKey = "repeat", Options = new() { Compaction = compact } };
        await runner.RunAsync(request, new Model((_, _) => Final("first")));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(request,
            new Model((_, _) => Final("second") with { Usage = new AgentUsage { TotalTokens = 7, Requests = 1 } })));
        Assert.Equal(2, handler.Count);
        Assert.Equal(12, AgentRunFailure.GetUsage(error)!.TotalTokens);
        Assert.Equal(2, AgentRunFailure.GetUsage(error)!.Requests);
        Assert.Equal("second", (await store.LoadAsync("repeat"))!.Conversation.Last().Text);
    }

    /// <summary>Automatic compaction works on retained items and records usage.</summary>
    /// <intent>Protect bounded storage and account for billed compact requests.</intent>
    /// <scenario>LIB-EXEC-SESSION-001</scenario>
    /// <behavior>The saved response chain is reset and encrypted output remains replayable.</behavior>
    [Fact]
    public async Task ResponsesCompaction()
    {
        var store = new InMemoryAgentSessionStore(new AgentSessionStoreOptions { MaxConversationItems = 1 });
        var handler = new CompactHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        var compact = new OpenAiResponsesCompaction(client) { Threshold = 1 };
        var runner = new AgentRunner(store);
        var request = AgentRunRequest<int>.FromUserInput(new() { Name = "test" }, "old", 0, "compact", 3, new() { Compaction = compact });
        var result = await runner.RunAsync(request, new Model((_, _) => Final("new") with { ResponseId = "stale" }));
        Assert.Equal(5, result.Usage.TotalTokens);
        Assert.Equal(1, result.Usage.Requests);
        Assert.Null(result.ResponseId);
        var session = (await store.LoadAsync("compact"))!;
        var summary = Assert.Single(session.Conversation);
        Assert.Equal("opaque", summary.Data?["encrypted_content"]?.ToString());
        Assert.Null(summary.Data?["created_by"]);
        var replay = OpenAiSdkSerialization.ToJsonObject(Assert.Single(OpenAiResponsesRequestMapper.MapInput(session.Conversation, ReasoningItemIdPolicy.Preserve)));
        Assert.Equal("compaction", replay["type"]?.ToString());
        Assert.Equal("opaque", replay["encrypted_content"]?.ToString());
        Assert.Null(session.LastResponseId);
        session.Conversation.Add(new(AgentItemTypes.ToolCall, "assistant", "test") { ToolCallId = "unfinished" });
        await store.SaveAsync(session);
        Assert.Equal(0, (await compact.CompactAsync(store, "compact", default)).Requests);
        Assert.Equal(1, handler.Count);
    }

    /// <summary>Handoff callback failures can return control to the current agent.</summary>
    /// <intent>Keep recovery opt-in and preserve the handoff call id.</intent>
    /// <scenario>LIB-EXEC-HANDOFF-001</scenario>
    /// <behavior>The model receives the formatted failure with no agent switch.</behavior>
    [Fact]
    public async Task RecoverHandoff()
    {
        var target = new Agent<int> { Name = "target" };
        var agent = new Agent<int>
        {
            Name = "test",
            Handoffs = [new AgentHandoff<int>
            {
                Name = "send",
                TargetAgent = target,
                OnHandoffAsync = (_, _) => throw new InvalidOperationException("private"),
                FailureErrorFormatter = _ => "unavailable",
            }],
        };
        var model = new Model((_, _) => new() { Handoffs = [new("send", target) { CallId = "h" }] }, (_, _) => Final("done"));
        var result = await new AgentRunner().RunAsync(new AgentRunRequest<int>(agent, 0), model);
        Assert.Same(agent, result.FinalAgent);
        var output = Assert.Single(result.Items, item => item.ItemType == AgentItemTypes.ToolOutput);
        Assert.Equal("unavailable", output.Text);
        Assert.Equal("h", output.ToolCallId);
    }

    private sealed class CompactHandler : HttpMessageHandler
    {
        public int Count { get; private set; }
        public Action? OnRequest { get; init; }
        public bool FailSecond { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            OnRequest?.Invoke();
            if (FailSecond && Count == 2)
            {
                Assert.Equal("opaque", body["input"]![0]!["encrypted_content"]!.ToString());
                Assert.Equal(2, body["input"]!.AsArray().Count);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"output":[],"usage":{"total_tokens":5}}"""),
                };
            }

            Assert.Equal(OnRequest is null ? 1 : 2, body["input"]!.AsArray().Count);
            Assert.DoesNotContain("old", body.ToJsonString());
            Assert.Equal("gpt-6-luna", body["model"]?.ToString());
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"output":[{"type":"compaction","encrypted_content":"opaque","created_by":"internal"}],"usage":{"input_tokens":3,"output_tokens":2}}
                    """),
            };
        }
    }

    private static AgentTool<int> Tool(List<string> executed, bool approval) => new()
    {
        Name = approval ? "write" : "read",
        RequiresApproval = approval,
        ExecuteAsync = (ctx, _) =>
        {
            executed.Add(ctx.ToolCallId);
            return ValueTask.FromResult(new AgentToolResult("ok"));
        },
    };

    private static AgentTurnResponse<int> Final(string text) => new() { FinalOutput = new(text) };

    private sealed class Model(params Func<AgentTurnRequest<int>, CancellationToken, AgentTurnResponse<int>>[] turns) : IAgentTurnExecutor<int>
    {
        private readonly Queue<Func<AgentTurnRequest<int>, CancellationToken, AgentTurnResponse<int>>> steps = new(turns);
        public ValueTask<AgentTurnResponse<int>> ExecuteTurnAsync(AgentTurnRequest<int> request, CancellationToken cancellationToken)
            => ValueTask.FromResult(steps.Dequeue()(request, cancellationToken));
    }

    private sealed class RequireApproval : IAgentApprovalService
    {
        public ValueTask<ApprovalDecision> EvaluateAsync<TContext>(AgentApprovalContext<TContext> context, CancellationToken cancellationToken)
            => ValueTask.FromResult(ApprovalDecision.Require("review"));
    }

    private sealed class InputCheck(Func<GuardrailContext<int>, GuardrailResult> check) : IInputGuardrail<int>
    {
        public ValueTask<GuardrailResult> EvaluateAsync(GuardrailContext<int> context, CancellationToken cancellationToken)
            => ValueTask.FromResult(check(context));
    }

    private sealed class BlockOutput : IOutputGuardrail<int>
    {
        public ValueTask<GuardrailResult> EvaluateAsync(OutputGuardrailContext<int> context, CancellationToken cancellationToken)
            => ValueTask.FromResult(GuardrailResult.Tripwire("blocked", new Dictionary<string, object?> { ["rejected"] = "secret" }));
    }
}
