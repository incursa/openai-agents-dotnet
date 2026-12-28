namespace Incursa.OpenAI.Agents;

/// <summary>Thread-safe source of follow-up messages for a single active run.</summary>
public sealed class AgentRunInputQueue
{
    private readonly List<string> pending = [];
    private CancellationTokenSource? steering;
    private bool active;

    /// <summary>Snapshot of messages not yet taken by the runner.</summary>
    public IReadOnlyList<string> PendingInput
    {
        get
        {
            lock (pending)
            {
                return pending.ToArray();
            }
        }
    }

    /// <summary>Queue a user message for the next turn.</summary>
    public void Enqueue(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        lock (pending)
        {
            pending.Add(text);
        }
    }

    /// <summary>Queue a correction and interrupt a replay-safe model request if one is active.</summary>
    public void Steer(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        lock (pending)
        {
            pending.Add(text);
            steering?.CancelAsync();
        }
    }

    /// <summary>Remove messages for transfer after the run stops.</summary>
    public IReadOnlyList<string> TakePendingInput()
    {
        lock (pending)
        {
            if (active)
            {
                throw new InvalidOperationException("The queue is still active.");
            }

            return Drain();
        }
    }

    internal string[] Drain()
    {
        lock (pending)
        {
            var messages = pending.ToArray();
            pending.Clear();
            return messages;
        }
    }

    internal void Restore(string[] messages)
    {
        lock (pending)
        {
            pending.InsertRange(0, messages);
        }
    }

    internal void SetActive(bool value)
    {
        lock (pending)
        {
            if (active && value)
            {
                throw new InvalidOperationException("The queue already has an active run.");
            }

            active = value;
        }
    }

    internal void SetModelCall(CancellationTokenSource? source)
    {
        lock (pending)
        {
            steering = source;
        }
    }
}
