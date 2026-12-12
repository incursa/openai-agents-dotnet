# Incursa.OpenAI.Agents

Run an agent with a model or your own turn executor. Incursa maintains this .NET implementation of the [OpenAI Agents SDK for Python](https://github.com/openai/openai-agents-python) independently.

## Install

In a .NET 10 console project, run the following command.

```bash
dotnet add package Incursa.OpenAI.Agents
```

## Run a local turn

Replace Program.cs with this example and execute [`dotnet run`](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-run). The executor echoes the input, so the program prints `Hello` without a network request or API key.

```csharp
using Incursa.OpenAI.Agents;

var agent = new Agent<string> { Name = "Echo" };
var request = AgentRunRequest<string>.FromUserInput(agent, "Hello", "demo");
var result = await new AgentRunner().RunAsync(request, new EchoTurn());
Console.WriteLine(result.FinalOutput?.Text);

sealed class EchoTurn : IAgentTurnExecutor<string>
{
    public ValueTask<AgentTurnResponse<string>> ExecuteTurnAsync(
        AgentTurnRequest<string> request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new AgentTurnResponse<string>
        {
            FinalOutput = new AgentFinalOutput(request.UserInput ?? "")
        });
    }
}
```

For model-backed execution, see the [console sample](https://github.com/incursa/openai-agents-dotnet/blob/main/samples/Incursa.OpenAI.Agents.ConsoleSample/Program.cs) and [`OpenAiResponsesRunner`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/OpenAI/OpenAiResponsesRunner.cs). Live requests require an API key.

## Runtime options

- [`Agent<TContext>`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/Agent.cs) defines tools, handoffs, guardrails and MCP servers.
- [`AgentRunner`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/AgentRunner.cs) defaults to in-memory sessions and allows all approvals. Supply an [approval service](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/IAgentApprovalService.cs) to enforce your policy.
- Use [file-backed sessions](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/FileAgentSessionStore.cs) or a durable store to resume work across processes.
- [`AgentOutputContract`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/AgentOutputContract.cs) specifies a JSON schema for structured results.
- [`OpenAiAudioClient`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/OpenAI/OpenAiAudioClient.cs) supports file transcription and text-to-speech.
