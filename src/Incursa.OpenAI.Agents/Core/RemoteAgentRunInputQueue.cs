using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Incursa.OpenAI.Agents;

/// <summary>Atomic storage scoped to one authorized run. Keep the record until all producers have stopped.</summary>
public interface IAgentRunInputStore
{
    /// <summary>Read a consistent opaque snapshot. Only a missing record returns null.</summary>
    ValueTask<string?> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Atomically replace an exact snapshot or create a missing record when expected is null.</summary>
    ValueTask<bool> TryReplaceAsync(string? expected, string replacement, CancellationToken cancellationToken);
}

/// <summary>One outstanding message, identified independently of its contents.</summary>
public sealed record AgentInputMessage(string Id, string Text, bool Steer);

/// <summary>Consistent snapshot for reconciling input after a worker stops.</summary>
public sealed record AgentInputRecovery(Guid Revision, bool Owned, IReadOnlyList<AgentInputMessage> Pending, IReadOnlyList<AgentInputMessage> Applying);

/// <summary>Ordered, single-consumer input shared across workers using an application-owned atomic store.</summary>
public sealed class RemoteAgentRunInputQueue
{
    private readonly IAgentRunInputStore store;
    private readonly TimeSpan pollInterval;

    /// <summary>Bind to a run-scoped store with bounded storage timeouts.</summary>
    public RemoteAgentRunInputQueue(IAgentRunInputStore store, TimeSpan? pollInterval = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(250);
        if (this.pollInterval < TimeSpan.FromMilliseconds(1) || this.pollInterval.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(pollInterval));
        }
    }

    /// <summary>Add a follow-up. Repeated submissions with the same identifier and contents are idempotent.</summary>
    public Task<string> EnqueueAsync(string text, string? messageId, CancellationToken cancellationToken)
        => AddAsync(text, messageId, false, cancellationToken);

    /// <summary>Queue a correction and signal only the replay-safe request active at submission.</summary>
    public Task<string> SteerAsync(string text, string? messageId, CancellationToken cancellationToken)
        => AddAsync(text, messageId, true, cancellationToken);

    /// <summary>Read outstanding messages without changing ownership.</summary>
    public async Task<AgentInputRecovery> InspectAsync(CancellationToken cancellationToken)
    {
        var state = Parse(await store.ReadAsync(cancellationToken).ConfigureAwait(false));
        return new(state.Revision, state.Owner.HasValue, state.Messages.Skip(state.Applying).ToArray(), state.Messages.Take(state.Applying).ToArray());
    }

    /// <summary>Confirm durable transfer of an ordered prefix while the queue is idle.</summary>
    public Task ConfirmTransferAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
        => UpdateAsync(state =>
        {
            state.RequireIdle();
            if (!ids.SequenceEqual(state.Messages.Take(ids.Count).Select(message => message.Id)))
            {
                throw new InvalidOperationException("Pending input has changed.");
            }

            state.Settle(ids);
            return true;
        }, cancellationToken);

    /// <summary>After stopping the worker, mark each applying message as transferred (true) or safe to retry (false).</summary>
    public Task RecoverAsync(Guid revision, IReadOnlyDictionary<string, bool> transferred, CancellationToken cancellationToken)
        => UpdateAsync(state =>
        {
            if (revision != state.Revision || !state.Messages.Take(state.Applying).Select(message => message.Id)
                .ToHashSet(StringComparer.Ordinal).SetEquals(transferred.Keys))
            {
                throw new InvalidOperationException("Recovery requires a current snapshot and a decision for every applying message.");
            }

            state.Settle(transferred.Where(pair => pair.Value).Select(pair => pair.Key));
            state.Release();
            return true;
        }, cancellationToken);

    internal Task<Guid> ClaimAsync(CancellationToken token)
        => UpdateAsync(state =>
        {
            state.RequireIdle();
            var owner = Guid.NewGuid();
            state.Owner = owner;
            return owner;
        }, token);

    internal Task<string[]> ReserveAsync(Guid owner, CancellationToken token)
        => UpdateAsync(state =>
        {
            state.CheckOwner(owner);
            state.Applying = state.Messages.Count;
            return state.Messages.Select(message => message.Text).ToArray();
        }, token);

    internal Task AcceptAsync(Guid owner, CancellationToken token)
        => UpdateAsync(state =>
        {
            state.CheckOwner(owner);
            state.Settle(state.Messages.Take(state.Applying).Select(message => message.Id));
            return true;
        }, token);

    internal Task ReleaseAsync(Guid owner)
        => UpdateAsync(state =>
        {
            state.CheckOwner(owner);
            state.Release();
            return true;
        }, CancellationToken.None);

    internal Task BeginRequestAsync(Guid owner, CancellationToken token)
        => UpdateAsync(state =>
        {
            state.CheckOwner(owner);
            state.Request = Guid.NewGuid();
            state.Interrupt = false;
            return true;
        }, token);

    internal async Task WatchAsync(Guid owner, CancellationTokenSource steering, CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(pollInterval, token).ConfigureAwait(false);
                var state = Parse(await store.ReadAsync(token).ConfigureAwait(false));
                state.CheckOwner(owner);
                if (state.Interrupt)
                {
                    await steering.CancelAsync().ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The model finished or the caller cancelled.
        }
        catch
        {
            await steering.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private Task<string> AddAsync(string text, string? id, bool steer, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(text);
        id ??= Guid.NewGuid().ToString("N");
        if (Encoding.UTF8.GetByteCount(id) is 0 or > 128 || Encoding.UTF8.GetByteCount(text) > 65536)
        {
            throw new ArgumentException("Input exceeds the message identifier or text limits.");
        }

        var message = new AgentInputMessage(id, text, steer);
        Guid? target = null;
        bool first = true;
        return UpdateAsync(state =>
        {
            if (first)
            {
                target = steer ? state.Request : null;
                first = false;
            }

            var prior = state.Messages.FirstOrDefault(item => item.Id == id);
            string? digest = prior is null ? state.Receipts.GetValueOrDefault(id) : Digest(prior);
            if (digest is not null)
            {
                if (digest != Digest(message))
                {
                    throw new InvalidOperationException("The message identifier was already used for different input.");
                }

                return id;
            }

            if (state.Messages.Count >= 64 || state.Messages.Sum(item => Encoding.UTF8.GetByteCount(item.Text)) + Encoding.UTF8.GetByteCount(text) > 65536)
            {
                throw new InvalidOperationException("Live input is limited to 64 messages and 64 KiB.");
            }

            state.Messages.Add(message);
            state.Interrupt |= target.HasValue && target == state.Request;
            return id;
        }, token);
    }

    private static string Digest(AgentInputMessage message)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(message)));

    private static State Parse(string? value)
        => value is null ? new State() : JsonSerializer.Deserialize<State>(value) ?? throw new InvalidOperationException("Invalid queue snapshot.");

    private async Task<T> UpdateAsync<T>(Func<State, T> update, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string? before = await store.ReadAsync(token).ConfigureAwait(false);
            var state = Parse(before);
            T result = update(state);
            state.Revision = Guid.NewGuid();
            if (await store.TryReplaceAsync(before, JsonSerializer.Serialize(state), token).ConfigureAwait(false))
            {
                return result;
            }
        }
    }

    private sealed class State
    {
        public Guid Revision { get; set; }
        public Guid? Owner { get; set; }
        public Guid? Request { get; set; }
        public bool Interrupt { get; set; }
        public int Applying { get; set; }
        public List<AgentInputMessage> Messages { get; init; } = [];
        public Dictionary<string, string> Receipts { get; init; } = new(StringComparer.Ordinal);

        internal void CheckOwner(Guid owner)
        {
            if (Owner != owner)
            {
                throw new InvalidOperationException("The worker no longer owns this queue.");
            }
        }

        internal void RequireIdle()
        {
            if (Owner.HasValue || Applying > 0)
            {
                throw new InvalidOperationException("The queue is active or has unresolved input.");
            }
        }

        internal void Release()
        {
            Request = null;
            Owner = null;
            Interrupt = false;
        }

        internal void Settle(IEnumerable<string> ids)
        {
            var settled = ids.ToHashSet(StringComparer.Ordinal);
            foreach (var message in Messages.Where(item => settled.Contains(item.Id)))
            {
                Receipts.Add(message.Id, Digest(message));
                if (Receipts.Count > 256)
                {
                    Receipts.Remove(Receipts.Keys.First());
                }
            }

            Messages.RemoveAll(message => settled.Contains(message.Id));
            Applying = 0;
        }
    }
}
