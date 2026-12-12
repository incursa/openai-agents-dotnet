# Incursa.OpenAI.Agents.Extensions

Use .NET dependency injection to register the [agent runtime](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/README.md), HTTP clients and logging. The runtime is included as a dependency.

## Install

In a .NET 10 console project, run the following command.

```bash
dotnet add package Incursa.OpenAI.Agents.Extensions
```

## Resolve a runner

Replace Program.cs with this example and execute [`dotnet run`](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-run). It resolves a runner and prints [`InMemoryAgentSessionStore`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/InMemoryAgentSessionStore.cs) without calling a model.

```csharp
using Incursa.OpenAI.Agents;
using Incursa.OpenAI.Agents.Extensions;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddLogging();
services.AddIncursaAgents();

using var provider = services.BuildServiceProvider();
var runner = provider.GetRequiredService<AgentRunner>();
var sessions = provider.GetRequiredService<IAgentSessionStore>();
Console.WriteLine(sessions.GetType().Name);
```

## Configure your host

- Register [`AddOpenAiResponses()` or `AddOpenAiAudio()`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents.Extensions/ServiceCollectionExtensions.cs) before building the provider for live API calls.
- The default approval service allows every request. The [host sample](https://github.com/incursa/openai-agents-dotnet/blob/main/samples/Incursa.OpenAI.Agents.HostSample/Program.cs) shows how to register your own policy and load configuration.
- Use [`AgentOutputContractFactory.ForJsonSchema`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents.Extensions/AgentOutputContractFactory.cs) to create a structured output schema from a CLR type.
- For persistence, use [`AddFileAgentSessions()`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents.Extensions/ServiceCollectionExtensions.cs) or install a separate [Azure Blob](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents.Storage.Azure/README.md) or [S3](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents.Storage.S3/README.md) adapter.
