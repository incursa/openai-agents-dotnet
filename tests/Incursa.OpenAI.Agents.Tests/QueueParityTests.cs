namespace Incursa.OpenAI.Agents.Tests;

/// <summary>Live input at turn boundaries and across workers.</summary>
public sealed class QueueParityTests
{
    /// <summary>A synchronous correction can precede model dispatch.</summary>
    /// <intent>Preserve the last remaining turn and avoid charging a skipped call.</intent>
    /// <scenario>LIB-EXEC-RUNNER-001</scenario>
    /// <behavior>Only the corrected request is dispatched.</behavior>
    [Fact]
    public async Task SteerBeforeDispatch()
    {
        var queue = new AgentRunInputQueue();
        var runner = new AgentRunner(new Observer(queue));
        var result = await runner.RunAsync(new AgentRunRequest<int>(new() { Name = "test" }, 0)
        {
            MaxTurns = 1,
            Options = new() { InputQueue = queue },
        }, new Model(null));
        Assert.Equal(1, result.TurnsExecuted);
        Assert.Equal(1, result.Usage.Requests);
        Assert.Equal("corrected", result.FinalOutput?.Text);
    }

    /// <summary>Producers can correct a live request from another queue instance.</summary>
    /// <intent>Signal only the active request and retain settled identifiers.</intent>
    /// <scenario>LIB-EXEC-RUNNER-001</scenario>
    /// <behavior>A correction interrupts the model once and a retried submission stays settled.</behavior>
    [Fact]
    public async Task SharedQueue()
    {
        var store = new Store();
        var producer = new RemoteAgentRunInputQueue(store);
        var consumer = new RemoteAgentRunInputQueue(store, TimeSpan.FromMilliseconds(5));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await producer.EnqueueAsync("initial", "one", limit.Token);
        var result = await new AgentRunner().RunAsync(new AgentRunRequest<int>(new() { Name = "test" }, 0)
        {
            MaxTurns = 2,
            Options = new() { RemoteInputQueue = consumer },
        }, new Model(producer), limit.Token);
        Assert.Equal("corrected", result.FinalOutput?.Text);
        Assert.Equal(2, result.TurnsExecuted);
        await producer.SteerAsync("corrected", "two", limit.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => producer.EnqueueAsync("corrected", "two", limit.Token));
        var snapshot = await producer.InspectAsync(limit.Token);
        Assert.False(snapshot.Owned);
        Assert.Empty(snapshot.Pending);
        Assert.Empty(snapshot.Applying);
    }

    /// <summary>Batch acknowledgements keep the latest receipts in settlement order.</summary>
    /// <intent>Preserve idempotency across repeated evictions and reloads of the same store.</intent>
    /// <scenario>LIB-EXEC-SESSION-001</scenario>
    /// <behavior>Only the two oldest identifiers can be reused after confirming 258 inputs.</behavior>
    [Fact]
    public async Task BatchSettlementRetainsLatestReceipts()
    {
        var store = new Store();
        var queue = new RemoteAgentRunInputQueue(store);
        foreach (var ids in Enumerable.Range(1, 258).Select(i => $"id-{i}").Chunk(64))
        {
            foreach (var id in ids)
            {
                await queue.EnqueueAsync(id, id, default);
            }

            await queue.ConfirmTransferAsync(ids, default);
        }

        var retry = new RemoteAgentRunInputQueue(store);
        foreach (string id in new[] { "id-258", "id-257", "id-3" })
        {
            await retry.EnqueueAsync(id, id, default);
            await Assert.ThrowsAsync<InvalidOperationException>(() => retry.SteerAsync(id, id, default));
        }

        Assert.Empty((await retry.InspectAsync(default)).Pending);
        await retry.EnqueueAsync("first", "id-1", default);
        await retry.EnqueueAsync("second", "id-2", default);
        Assert.Equal(["id-1", "id-2"], (await retry.InspectAsync(default)).Pending.Select(message => message.Id));
    }

    /// <summary>Recovery reconciles the exact in-flight prefix.</summary>
    /// <intent>Do not replay uncertain transfers after a worker stops.</intent>
    /// <scenario>LIB-EXEC-SESSION-001</scenario>
    /// <behavior>A second owner and stale recovery fail while later input remains queued in order.</behavior>
    [Fact]
    public async Task ReconcileInput()
    {
        var queue = new RemoteAgentRunInputQueue(new Store());
        await queue.EnqueueAsync("same", "one", default);
        await queue.EnqueueAsync("same", "two", default);
        var owner = await queue.ClaimAsync(default);
        Assert.Equal(["same", "same"], await queue.ReserveAsync(owner, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.ClaimAsync(default));
        await queue.ReleaseAsync(owner);
        var stale = await queue.InspectAsync(default);
        await queue.EnqueueAsync("later", "three", default);
        var dispositions = new Dictionary<string, bool> { ["one"] = true, ["two"] = false };
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.RecoverAsync(stale.Revision, dispositions, default));
        var current = await queue.InspectAsync(default);
        Assert.Equal(["one", "two"], current.Applying.Select(message => message.Id));
        await queue.RecoverAsync(current.Revision, dispositions, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.ConfirmTransferAsync(["three"], default));
        await queue.ConfirmTransferAsync(["two"], default);
        Assert.Equal("three", Assert.Single((await queue.InspectAsync(default)).Pending).Id);
        await Assert.ThrowsAsync<ArgumentException>(() => queue.EnqueueAsync(new string('é', 32769), null, default));
    }

    private sealed class Store : IAgentRunInputStore
    {
        private string? data;

        public ValueTask<string?> ReadAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult(Volatile.Read(ref data));

        public ValueTask<bool> TryReplaceAsync(string? expected, string replacement, CancellationToken cancellationToken)
            => ValueTask.FromResult(ReferenceEquals(Interlocked.CompareExchange(ref data, replacement, expected), expected));
    }

    private sealed class Observer(AgentRunInputQueue queue) : IAgentRuntimeObserver
    {
        private bool steered;
        public ValueTask ObserveAsync(AgentRuntimeObservation observation, CancellationToken cancellationToken)
        {
            if (!steered && observation.EventName == AgentRuntimeEventNames.TurnStarted)
            {
                steered = true;
                queue.Steer("corrected");
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class Model(RemoteAgentRunInputQueue? sender) : IAgentTurnExecutor<int>
    {
        public async ValueTask<AgentTurnResponse<int>> ExecuteTurnAsync(AgentTurnRequest<int> request, CancellationToken cancellationToken)
        {
            if (request.UserInput == "initial" && sender is not null)
            {
                await sender.SteerAsync("corrected", "two", cancellationToken);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return new() { FinalOutput = new(request.UserInput), Usage = new() { Requests = 1 } };
        }
    }
}
