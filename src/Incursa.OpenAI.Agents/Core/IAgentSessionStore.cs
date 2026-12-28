namespace Incursa.OpenAI.Agents;

/// <summary>Stores and retrieves session state for agent runs.</summary>
public interface IAgentSessionStore
{
    /// <summary>Loads a session by key.</summary>
    /// <param name="sessionKey">Session key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask<AgentSession?> LoadAsync(string sessionKey, CancellationToken cancellationToken);

    /// <summary>Saves a session.</summary>
    /// <param name="session">Session to save.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask SaveAsync(AgentSession session, CancellationToken cancellationToken);
}

/// <summary>Session store that accepts the caller's run context on each operation.</summary>
public interface IContextualAgentSessionStore<TContext> : IAgentSessionStore
{
    /// <summary>Load the history in the supplied run context.</summary>
    ValueTask<AgentSession?> LoadAsync(string sessionKey, TContext context, CancellationToken cancellationToken);

    /// <summary>Persist the checkpoint in the supplied run context.</summary>
    ValueTask SaveAsync(AgentSession session, TContext context, CancellationToken cancellationToken);
}
