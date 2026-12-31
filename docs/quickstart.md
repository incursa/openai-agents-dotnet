# Quickstart

`Incursa.OpenAI.Agents` is a .NET runtime-first SDK for building agent-driven workflows.
This guide mirrors the upstream SDK shape while staying pragmatic to .NET hosting patterns.

## Concept

The .NET flavor keeps core orchestration concepts intact:

- Agents carry instructions and tool access.
- Handoffs enable delegation between agents.
- Approvals gate sensitive tool execution.
- Session state can persist across turns.
- MCP exposes external tools through streamable HTTP.

## Before you begin

- .NET SDK from [``global.json``](../global.json)
- OpenAI API key
- A terminal with this repo checked out

You can either pass the key directly through `AddOpenAiResponses(options => options.ApiKey = "...")`
or set it for your shell:

```bash
export OPENAI_API_KEY=sk-...
```

## Quickstart flow

### Build

```bash
dotnet restore
dotnet build
```

### Run the console sample

```bash
dotnet run --project samples/Incursa.OpenAI.Agents.ConsoleSample/Incursa.OpenAI.Agents.ConsoleSample.csproj
```

This sample demonstrates:

- agent and handoff setup
- approvals
- streamable MCP invocation
- file-backed session persistence
- Azure Blob or S3 session persistence are available through separate provider packages for production deployments

### Run the host sample

```bash
dotnet run --project samples/Incursa.OpenAI.Agents.HostSample/Incursa.OpenAI.Agents.HostSample.csproj
```

This sample demonstrates:

- dependency injection setup
- hosted session store
- request resume after reload
- MCP retry and observation hooks

## Minimal direct API example

```csharp
using System.Text.Json.Nodes;
using Incursa.OpenAI.Agents;
using Incursa.OpenAI.Agents.Mcp;

var request = AgentRunRequest<AppContext>.FromUserInput(
    AgentBuilder
        .Create<AppContext>("triage")
        .WithModel("gpt-5.4")
        .WithInstructions("Route mailbox tasks to the specialist.")
        .Build(),
    "Check my inbox for unread messages.",
    new AppContext(new AppUser("user-1", "tenant-1", "mailbox-1", "conn-1")),
    sessionKey: "demo-session");

var runner = new OpenAiResponsesRunner(new SampleResponsesClient());
var result = await runner.RunAsync(request, turn =>
{
    var user = turn.Context.User;
    return new McpAuthContext(
        UserId: user.Id,
        TenantId: user.TenantId,
        MailboxId: user.MailboxId,
        ConnectionId: user.ConnectionId,
        SessionKey: turn.SessionKey,
        AgentName: turn.Agent.Name);
});

Console.WriteLine(result.FinalOutput?.Text);

sealed record AppUser(string Id, string TenantId, string MailboxId, string ConnectionId);
sealed record AppContext(AppUser User);

sealed class SampleResponsesClient : IOpenAiResponsesClient
{
    public Task<OpenAiResponsesResponse> CreateResponseAsync(
        OpenAiResponsesRequest request,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new OpenAiResponsesResponse("resp-1", new JsonObject()));

    public async IAsyncEnumerable<OpenAiResponsesStreamEvent> StreamResponseAsync(
        OpenAiResponsesRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        yield break;
    }
}
```

## Corrections and recovery

Put corrections the model must see on its first request in the [initial input](../src/Incursa.OpenAI.Agents/Core/Conversation.cs). To move all queued messages into that input, call [`TakePendingInput()`](../src/Incursa.OpenAI.Agents/Core/AgentRunInputQueue.cs) before starting the run and append each message once. Reading the pending list leaves those messages queued.

During a run, [`Steer()`](../src/Incursa.OpenAI.Agents/Core/AgentRunInputQueue.cs) can interrupt a replay-safe model request. An interrupted request still counts toward the turn limit once dispatched. A running tool finishes before the correction is applied.

Give each agent a unique name when saving runs. [Session recovery](../src/Incursa.OpenAI.Agents/Core/SessionRecovery.cs) uses the saved destination after a handoff, even if a history filter removed the transfer. It rejects ambiguous destinations.

If a session write fails at the first streamed approval pause, recover the checkpoint with [`AgentRunFailure.GetState<TContext>()`](../src/Incursa.OpenAI.Agents/Core/AgentRunFailure.cs). Pass it to [`AgentRunRequest<TContext>.FromState()`](../src/Incursa.OpenAI.Agents/Core/Conversation.cs) with the same session store and context. Wait for the recovered approval request before submitting a decision.

After a reasoning deadline expires, call [`RenewDeadline()`](../src/Incursa.OpenAI.Agents/Core/Conversation.cs) on the paused state before adding follow-up messages. Keep the fresh update in any model input filter. If several updates look identical and you keep just the newest, return the original item so the runner can identify it.

## Next steps

- Continue with the full DI flow in [Extensions and hosting](extensions.md).
- Review included surface boundaries in [docs/parity/manifest.md](parity/manifest.md).
- Validate changes through existing quality workflows and generated test docs.
