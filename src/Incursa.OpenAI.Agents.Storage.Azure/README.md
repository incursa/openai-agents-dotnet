# Incursa.OpenAI.Agents.Storage.Azure

Persist [agent sessions](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/AgentSession.cs) in Azure Blob Storage across process restarts. This package includes the core runtime as a dependency and supports versioned writes.

## Install

In a .NET 10 console project, run the following command.

```bash
dotnet add package Incursa.OpenAI.Agents.Storage.Azure
```

## Load a session

Set `AZURE_STORAGE_CONNECTION_STRING` in your environment for an account with an existing `agent-sessions` container. The example needs permission to read blobs. Replace Program.cs with this example and execute [`dotnet run`](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-run). It reads the `demo` session and prints `No session` when the key is absent.

```csharp
using Incursa.OpenAI.Agents;
using Incursa.OpenAI.Agents.Storage.Azure;
using Microsoft.Extensions.DependencyInjection;

var connection = Environment.GetEnvironmentVariable("AZURE_STORAGE_CONNECTION_STRING")
    ?? throw new InvalidOperationException("Set AZURE_STORAGE_CONNECTION_STRING.");

var services = new ServiceCollection();
services.AddAzureAgentSessions(options =>
{
    options.ConnectionString = connection;
    options.ContainerName = "agent-sessions";
    options.CreateContainerIfMissing = false;
    options.SessionOptions = new AgentSessionStoreOptions { CleanupExpiredOnLoad = false };
});

using var provider = services.BuildServiceProvider();
var store = provider.GetRequiredService<IAgentSessionStore>();
var session = await store.LoadAsync("demo", CancellationToken.None);
Console.WriteLine(session is null ? "No session" : $"Session version {session.Version}");
```

## Configure storage

- [`AddAzureAgentSessions()`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents.Storage.Azure/AzureAgentSessionServiceCollectionExtensions.cs) registers both the [session store](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/IAgentSessionStore.cs) and its [versioned interface](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/IVersionedAgentSessionStore.cs). Pass the store to [`new AgentRunner(store)`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/AgentRunner.cs) to persist runs.
- For an existing Azure SDK client, set `ContainerClient` instead of a connection string. Container creation is enabled by default. See [storage options](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents.Storage.Azure/AzureAgentSessionStoreOptions.cs) for the object prefix and container settings.
- This example disables cleanup on load to avoid deleting expired sessions. Grant write access before saving sessions and delete access if you enable [expiration cleanup](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/AgentSessionStoreOptions.cs).
