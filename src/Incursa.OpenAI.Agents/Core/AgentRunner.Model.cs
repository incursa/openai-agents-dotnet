namespace Incursa.OpenAI.Agents;

public sealed partial class AgentRunner
{
    private static async ValueTask<AgentTurnResponse<TContext>> ExecuteModelAsync<TContext>(
        IAgentTurnExecutor<TContext> executor,
        AgentTurnRequest<TContext> request,
        Func<AgentStreamEvent, ValueTask>? emitAsync,
        CancellationToken cancellationToken)
    {
        var options = request.Options;
        var usage = new AgentUsage();
        bool exposed = false;
        bool unsafeReplay = request.Agent.HostedMcpTools.Count > 0 || request.Agent.HostedTools.Count > 0
            || request.PreviousResponseId is not null || request.Agent.ModelSettings.ContainsKey("conversation")
            || request.Conversation.Any(item => item.ItemType == "mcp_approval_response");

        ValueTask ForwardAsync(AgentStreamEvent evt)
        {
            exposed = true;
            return emitAsync!(evt);
        }

        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var response = emitAsync is not null && executor is IStreamingAgentTurnExecutor<TContext> streaming
                    ? await streaming.ExecuteStreamingTurnAsync(request, ForwardAsync, cancellationToken).ConfigureAwait(false)
                    : await executor.ExecuteTurnAsync(request, cancellationToken).ConfigureAwait(false);
                return attempt == 1 ? response : response with { Usage = usage.Add(response.Usage) };
            }
            catch (Exception error) when (error is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                usage = usage.Add(AgentRunFailure.GetUsage(error) ?? new AgentUsage { Requests = 1 });
                var policy = options?.ModelRetryPolicy;
                var decision = !exposed && policy is not null && attempt <= options!.MaxModelRetries
                    ? policy(error, attempt, unsafeReplay) : null;
                if (decision is not { Retry: true } || (unsafeReplay && !decision.ApproveUnsafeReplay))
                {
                    if (error is OpenAiResponseException terminal)
                    {
                        terminal.Usage = usage;
                    }

                    error.Data[nameof(AgentUsage)] = usage;
                    throw;
                }

                ArgumentOutOfRangeException.ThrowIfLessThan(decision.Delay, TimeSpan.Zero);
                await Task.Delay(decision.Delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
