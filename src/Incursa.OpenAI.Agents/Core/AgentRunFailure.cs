namespace Incursa.OpenAI.Agents;

/// <summary>Read diagnostics without replacing the exception raised by a callback or model.</summary>
public static class AgentRunFailure
{
    /// <summary>Returns model, input_guardrail or output_guardrail for a failed stream stage.</summary>
    public static string? GetStage(Exception error) => error.Data[nameof(AgentRunFailure)] as string;

    /// <summary>Returns the completed checks available when a run failed.</summary>
    public static IReadOnlyList<GuardrailResult> GetGuardrailResults(Exception error)
        => error.Data[nameof(GuardrailResult)] as IReadOnlyList<GuardrailResult> ?? [];

    /// <summary>Returns a checkpoint after a session write failed, when available.</summary>
    public static AgentRunState<TContext>? GetState<TContext>(Exception error)
        => error.Data[nameof(AgentRunState<TContext>)] as AgentRunState<TContext>;

    /// <summary>Returns usage reported before the failure.</summary>
    public static AgentUsage? GetUsage(Exception error)
        => error is OpenAiResponseException response ? response.Usage : error.Data[nameof(AgentUsage)] as AgentUsage;
}
