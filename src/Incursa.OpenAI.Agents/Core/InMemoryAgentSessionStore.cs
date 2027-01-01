using System.Collections.Concurrent;

namespace Incursa.OpenAI.Agents;

/// <summary>In-memory <see cref="IAgentSessionStore"/> implementation.</summary>
public sealed class InMemoryAgentSessionStore : IVersionedAgentSessionStore
{
    private readonly ConcurrentDictionary<string, AgentSession> sessions = new(StringComparer.Ordinal);
    private readonly AgentSessionStoreOptions options;

    /// <summary>Creates an in-memory store with default options.</summary>
    public InMemoryAgentSessionStore()
        : this(null)
    {
    }

    /// <summary>Creates an in-memory store with custom options.</summary>
    /// <param name="options">Store options.</param>
    public InMemoryAgentSessionStore(AgentSessionStoreOptions? options)
    {
        this.options = options ?? new AgentSessionStoreOptions();
    }

    /// <summary>Loads a session without specifying cancellation.</summary>
    /// <param name="sessionKey">Session key.</param>
    public ValueTask<AgentSession?> LoadAsync(string sessionKey)
        => LoadAsync(sessionKey, CancellationToken.None);

    /// <summary>Loads a session.</summary>
    /// <param name="sessionKey">Session key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<AgentSession?> LoadAsync(string sessionKey, CancellationToken cancellationToken)
    {
        if (sessions.TryGetValue(sessionKey, out AgentSession? session))
        {
            if (IsExpired(session, DateTimeOffset.UtcNow))
            {
                if (options.CleanupExpiredOnLoad)
                {
                    sessions.TryRemove(new KeyValuePair<string, AgentSession>(sessionKey, session));
                }

                return ValueTask.FromResult<AgentSession?>(null);
            }

            return ValueTask.FromResult<AgentSession?>(session.Clone());
        }

        return ValueTask.FromResult<AgentSession?>(null);
    }

    /// <summary>Saves a session without specifying cancellation.</summary>
    /// <param name="session">Session to save.</param>
    public ValueTask SaveAsync(AgentSession session)
        => SaveAsync(session, CancellationToken.None);

    /// <summary>Saves a session.</summary>
    /// <param name="session">Session to save.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask SaveAsync(AgentSession session, CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        cancellationToken.ThrowIfCancellationRequested();
        AgentSession saved = sessions.AddOrUpdate(
            session.SessionKey,
            _ => PrepareForSave(session, null, options, now),
            (_, existing) =>
            {
                if (options.CleanupExpiredOnSave && IsExpired(existing, now))
                {
                    if (session.Version != 0)
                    {
                        throw new AgentSessionVersionMismatchException(session.SessionKey, session.Version, 0);
                    }

                    // Begin a new lifetime without reusing the old writer's version.
                    AgentSession replacement = PrepareForSave(session, null, options, now);
                    replacement.Version = existing.Version + 1;
                    return replacement;
                }

                if (existing.Version != session.Version)
                {
                    throw new AgentSessionVersionMismatchException(session.SessionKey, session.Version, existing.Version);
                }

                return PrepareForSave(session, existing, options, now);
            });
        ApplySavedState(session, saved.Clone());
        return ValueTask.CompletedTask;
    }

    /// <summary>Removes expired sessions without specifying cancellation.</summary>
    public ValueTask<int> CleanupExpiredSessionsAsync()
        => CleanupExpiredSessionsAsync(CancellationToken.None);

    /// <summary>Removes expired sessions.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<int> CleanupExpiredSessionsAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var removed = 0;
        foreach (var pair in sessions)
        {
            if (!IsExpired(pair.Value, now))
            {
                continue;
            }

            if (sessions.TryRemove(pair))
            {
                removed++;
            }
        }

        return ValueTask.FromResult(removed);
    }

    internal static AgentSession PrepareForSave(AgentSession source, AgentSession? existing, AgentSessionStoreOptions options, DateTimeOffset now)
    {
        AgentSession clone = TrimSession(source, options);
        clone.CreatedUtc = existing?.CreatedUtc != default ? existing!.CreatedUtc : (source.CreatedUtc == default ? now : source.CreatedUtc);
        clone.UpdatedUtc = now;
        clone.Version = (existing?.Version ?? 0) + 1;
        clone.ExpiresUtc = CalculateExpiry(clone, options, now);
        return clone;
    }

    internal static AgentSession TrimSession(AgentSession session, AgentSessionStoreOptions options)
        => session.Compact(options);

    internal static void ApplySavedState(AgentSession target, AgentSession saved)
    {
        target.Conversation = saved.Conversation.ToList();
        target.CurrentAgentName = saved.CurrentAgentName;
        target.LastResponseId = saved.LastResponseId;
        target.TurnsExecuted = saved.TurnsExecuted;
        target.PendingApprovals = saved.PendingApprovals.Select(item => item with { Arguments = item.Arguments?.DeepClone() }).ToList();
        target.CreatedUtc = saved.CreatedUtc;
        target.UpdatedUtc = saved.UpdatedUtc;
        target.ExpiresUtc = saved.ExpiresUtc;
        target.TrimmedItemCount = saved.TrimmedItemCount;
        target.Version = saved.Version;
    }

    internal static DateTimeOffset? CalculateExpiry(AgentSession session, AgentSessionStoreOptions options, DateTimeOffset now)
    {
        DateTimeOffset? absolute = null;
        if (options.AbsoluteLifetime is TimeSpan absoluteLifetime)
        {
            absolute = session.CreatedUtc + absoluteLifetime;
        }

        DateTimeOffset? sliding = null;
        if (options.SlidingExpiration is TimeSpan slidingExpiration)
        {
            sliding = now + slidingExpiration;
        }

        return absolute switch
        {
            null => sliding,
            _ when sliding is null => absolute,
            _ => absolute < sliding ? absolute : sliding,
        };
    }

    internal static bool IsExpired(AgentSession session, DateTimeOffset now)
    {
        if (session.ExpiresUtc is not null && session.ExpiresUtc <= now)
        {
            return true;
        }

        return false;
    }
}
