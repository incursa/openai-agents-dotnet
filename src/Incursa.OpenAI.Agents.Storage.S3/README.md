# Incursa.OpenAI.Agents.Storage.S3

Persist [agent sessions](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/AgentSession.cs) in Amazon S3 across process restarts. This package includes the core runtime as a dependency and supports versioned writes.

## Install

In a .NET 10 console project, run the following command.

```bash
dotnet add package Incursa.OpenAI.Agents.Storage.S3
```

## Load a session

Set `AGENT_SESSION_BUCKET` to an existing bucket. Configure the AWS SDK region and a credential source that can read objects and list that bucket so missing keys return a not-found response. Replace Program.cs with this example and execute [`dotnet run`](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-run). It reads the `demo` session and prints `No session` when the key is absent.

```csharp
using Incursa.OpenAI.Agents;
using Incursa.OpenAI.Agents.Storage.S3;
using Microsoft.Extensions.DependencyInjection;

var bucket = Environment.GetEnvironmentVariable("AGENT_SESSION_BUCKET")
    ?? throw new InvalidOperationException("Set AGENT_SESSION_BUCKET.");

var services = new ServiceCollection();
services.AddS3AgentSessions(options =>
{
    options.BucketName = bucket;
    options.SessionOptions = new AgentSessionStoreOptions { CleanupExpiredOnLoad = false };
});

using var provider = services.BuildServiceProvider();
var store = provider.GetRequiredService<IAgentSessionStore>();
var session = await store.LoadAsync("demo", CancellationToken.None);
Console.WriteLine(session is null ? "No session" : $"Session version {session.Version}");
```

## Configure storage

- [`AddS3AgentSessions()`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents.Storage.S3/S3AgentSessionServiceCollectionExtensions.cs) registers both the [session store](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/IAgentSessionStore.cs) and its [versioned interface](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/IVersionedAgentSessionStore.cs). Pass the store to [`new AgentRunner(store)`](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/AgentRunner.cs) to persist runs.
- Set `Client` to supply an existing S3 client. Bucket creation is disabled by default. See [storage options](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents.Storage.S3/S3AgentSessionStoreOptions.cs) for the object prefix and bucket settings.
- This example disables cleanup on load to avoid deleting expired sessions. Grant write access before saving sessions and delete access if you enable [expiration cleanup](https://github.com/incursa/openai-agents-dotnet/blob/main/src/Incursa.OpenAI.Agents/Core/AgentSessionStoreOptions.cs).
