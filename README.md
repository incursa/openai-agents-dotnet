# Incursa.OpenAI.Agents

[![CI](https://github.com/incursa/openai-agents-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/incursa/openai-agents-dotnet/actions/workflows/ci.yml)
[![Quality](https://github.com/incursa/openai-agents-dotnet/actions/workflows/library-fast-quality.yml/badge.svg)](https://github.com/incursa/openai-agents-dotnet/actions/workflows/library-fast-quality.yml)
[![Docs](https://github.com/incursa/openai-agents-dotnet/actions/workflows/testdocs.yml/badge.svg)](https://github.com/incursa/openai-agents-dotnet/actions/workflows/testdocs.yml)
[![NuGet Core](https://img.shields.io/nuget/v/Incursa.OpenAI.Agents.svg)](https://www.nuget.org/packages/Incursa.OpenAI.Agents/)
[![NuGet Extensions](https://img.shields.io/nuget/v/Incursa.OpenAI.Agents.Extensions.svg)](https://www.nuget.org/packages/Incursa.OpenAI.Agents.Extensions/)
[![License](https://img.shields.io/github/license/incursa/openai-agents-dotnet)](LICENSE)

`Incursa.OpenAI.Agents` is a .NET implementation of server-side orchestration patterns inspired by the OpenAI Agents SDK.

Upstream source of truth: [openai/openai-agents-python](https://github.com/openai/openai-agents-python).

## Scope and positioning

- Includes: server-side agent orchestration, handoffs, approvals, guardrails, sessions, and MCP-driven tool execution using OpenAI Responses.
- Includes: both direct runner usage and host-oriented Dependency Injection wiring.
- Includes: standalone OpenAI audio APIs for file transcription and text-to-speech.
- Excludes: realtime voice, browser/computer-use tools, tracing/eval/exporter suite, and multi-provider model abstractions.

## 10-minute mini guide

1. Restore and build the repository.

```bash
dotnet restore
dotnet build
```

2. Configure credentials for local execution.

```bash
export OPENAI_API_KEY=sk-... # Linux/macOS
# OR
$Env:OPENAI_API_KEY = "sk-..." # PowerShell
```

3. Run the hosted sample (recommended for DI/observability patterns).

```bash
dotnet run --project samples/Incursa.OpenAI.Agents.HostSample/Incursa.OpenAI.Agents.HostSample.csproj
```

4. Run the [blocking tests](scripts/quality/run-blocking-tests.ps1).

```bash
pwsh -File scripts/quality/run-blocking-tests.ps1
```

## Repository at a glance

- Core runtime: [``src/Incursa.OpenAI.Agents``](src/Incursa.OpenAI.Agents)
- DI/hosting layer: [``src/Incursa.OpenAI.Agents.Extensions``](src/Incursa.OpenAI.Agents.Extensions)
- Console sample: [``samples/Incursa.OpenAI.Agents.ConsoleSample``](samples/Incursa.OpenAI.Agents.ConsoleSample)
- Hosted sample: [``samples/Incursa.OpenAI.Agents.HostSample``](samples/Incursa.OpenAI.Agents.HostSample)
- Tests: [``tests/Incursa.OpenAI.Agents.Tests``](tests/Incursa.OpenAI.Agents.Tests)
- Docs: [``docs/``](docs/)

## Requirements

- .NET SDK `10.0.200+` (managed by [``global.json``](global.json))
- OpenAI API key (for live calls)
- Network access to OpenAI-compatible endpoint (default: responses API)
- MCP target services reachable from host runtime when MCP tools are enabled

## Installation

If consuming published packages:

```bash
dotnet add package Incursa.OpenAI.Agents
dotnet add package Incursa.OpenAI.Agents.Extensions
dotnet add package Incursa.OpenAI.Agents.Storage.Azure
dotnet add package Incursa.OpenAI.Agents.Storage.S3
```

If working in this repository:

```bash
dotnet restore
dotnet build
```

Or pass the key directly in configuration:

```csharp
services.AddOpenAiResponses(options =>
{
    options.ApiKey = "sk-...";
});
```

## Configuration

### Environment variables

- `OPENAI_API_KEY` (production calls)

Linux/macOS:

```bash
export OPENAI_API_KEY=sk-...
```

Windows PowerShell:

```powershell
$Env:OPENAI_API_KEY = "sk-..."
```

## Development quickstart

### 1) Validate baseline

```bash
dotnet restore
dotnet build
dotnet test
```

## NuGet release flow

[CI](.github/workflows/ci.yml) builds and tests each push. On the default branch it builds and packs comparison artifacts at the highest reachable stable release version. That keeps assembly version differences from masking API changes. The [release workflow](.github/workflows/automatic-release.yml) runs after CI and on a schedule. With automatic requests enabled, it compares eligible changes with the published packages and requests qualification for the tested revision.

Forks and pull requests run read-only builds, tests and [offline release checks](scripts/release/test-release-workflows.py). Only protected main in this public repository can supply comparison artifacts or start a release. An automatic request requires successful push CI from this repository at the current revision. The planner can also reconcile an existing publication on a schedule or through manual dispatch. Signing and tagging require a first attempt. Start a new dispatch for recovery after checking the previous result.

The [version policy](scripts/release/ReleasePolicy.ps1) compares each library's shipped and unshipped API entries together against the same tagged release. Moving an entry between files leaves the API unchanged. Additions require at least a minor increment and removals require a major increment. Other changes require at least a patch. Fetch the full history and tags before running the [local preview](scripts/release/Invoke-ReleaseVersioning.ps1).

```powershell
./scripts/release/Invoke-ReleaseVersioning.ps1 -CalculateOnly
```

The preview accepts a hypothetical version or increment. It cannot change the [qualification minimum](scripts/release/validate-public-api-versioning.ps1), modify files, commit, tag or push. Legacy callers that specify all three no-write switches still get a preview. Other write requests fail.

The [qualification workflow](.github/workflows/publish-nuget-packages.yml) accepts dispatches from the planner or an operator. Use a stable three-part version without a prefix and leave both signing options off for a manual check. Qualification rebuilds the coordinated libraries at the requested version, verifies [package contents and build outputs](scripts/release/verify-package-inputs.ps1), checks [isolated consumer examples](scripts/release/test-package-readmes.ps1) and rehearses the [signing handoff](scripts/release/test-nuget-handoff.py).

Signing requires the first attempt on the protected default branch, signed-only enforcement and exactly one signing option. The [batch guard](.github/signing/producer_batch_guard.py) checks the attested archive against the [ownership record](.github/signing/producer-profile.json). A sign-only request cannot be promoted. For publication, the central service collects an eligible candidate after successful qualification. One review covers signing and publication to NuGet.org. Each library must be signed and verified before its package is signed. Publication requires independent verification of the signed result. The release workflow records the tag and GitHub release after checking the published packages against their source revision.

### 2) Run samples

Minimal direct pattern:

```bash
dotnet run --project samples/Incursa.OpenAI.Agents.ConsoleSample/Incursa.OpenAI.Agents.ConsoleSample.csproj
```

Hosted DI pattern (recommended for services):

```bash
dotnet run --project samples/Incursa.OpenAI.Agents.HostSample/Incursa.OpenAI.Agents.HostSample.csproj
```

## Example usage

```csharp
using System.Collections.Generic;
using System.Threading;
using Incursa.OpenAI.Agents;
using Incursa.OpenAI.Agents.Extensions;
using Incursa.OpenAI.Agents.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var services = new ServiceCollection();
services.AddLogging(builder => builder.AddConsole());
services.AddIncursaAgents();
services.AddFileAgentSessions("sessions");
services.AddOpenAiResponses(options =>
{
    options.ApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    options.EnableMcpLoggingObserver = true;
});
services.AddSingleton<IUserScopedMcpAuthResolver, DemoAuthResolver>();

using var provider = services.BuildServiceProvider();
var runner = provider.GetRequiredService<OpenAiResponsesRunner>();

var specialist = AgentBuilder
    .Create<AppContext>("mail specialist")
    .WithModel("gpt-5.4")
    .WithInstructions("Handle mailbox tasks and use available MCP tools.")
    .WithStreamableMcpServer(new StreamableHttpMcpServerDefinition("mail", new Uri("https://mail.example.test/mcp")))
    .Build();

var triage = AgentBuilder
    .Create<AppContext>("triage")
    .WithModel("gpt-5.4")
    .WithInstructions("Route mailbox tasks to the specialist agent.")
    .AddHandoff("mail", specialist, "Delegate mailbox work.")
    .Build();

var request = AgentRunRequest<AppContext>.FromUserInput(
    triage,
    "Check my inbox for unread messages.",
    new AppContext(new AppUser("user-1", "tenant-1", "mailbox-1", "conn-1")),
    "session-123");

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

record AppUser(string Id, string TenantId, string MailboxId, string ConnectionId);
record AppContext(AppUser User);

sealed class DemoAuthResolver : IUserScopedMcpAuthResolver
{
    public ValueTask<McpAuthResult> ResolveAsync(McpAuthContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new McpAuthResult(
            $"demo-token-for-{context.UserId}",
            new Dictionary<string, string>
            {
                ["X-Tenant-Id"] = context.TenantId ?? string.Empty,
                ["X-Mailbox-Id"] = context.MailboxId ?? string.Empty,
                ["X-Connection-Id"] = context.ConnectionId ?? string.Empty,
            }));
}
```

## Quality and operations

- **Quality lanes**: `dotnet test`, plus scripted quality workflows in [``scripts/quality/``](scripts/quality/).
- [CI](.github/workflows/ci.yml) runs the [quality evidence script](scripts/quality/run-quality-evidence.ps1) for advisory tests, package coverage, mutation testing, and fuzz corpus checks.
- **Benchmarks**: [``benchmarks/README.md``](benchmarks/README.md).
- **Fuzz harnesses**: [``fuzz/README.md``](fuzz/README.md), [``fuzz/corpus/README.md``](fuzz/corpus/README.md), [``scripts/quality/run-fuzz-corpus.ps1``](scripts/quality/run-fuzz-corpus.ps1).
- **Scope parity tracking**: [``docs/parity/manifest.md``](docs/parity/manifest.md).
- **Maintenance checklist**: [``docs/parity/maintenance-checklist.md``](docs/parity/maintenance-checklist.md).
- **Upstream sync workflow**: [``tools/upstream-sync/README.md``](tools/upstream-sync/README.md).
- **Repository boundaries and quality contracts**: [``docs/quality/repo-scope-boundary.md``](docs/quality/repo-scope-boundary.md), [``docs/30-contracts/test-gate.contract.yaml``](docs/30-contracts/test-gate.contract.yaml).

### Direct verification commands

Run the [traceability check](scripts/quality/validate-library-traceability.ps1), [blocking tests](scripts/quality/run-blocking-tests.ps1), and [quality checks](scripts/quality/run-quality-evidence.ps1) from the repository root.

```bash
pwsh -File scripts/quality/validate-library-traceability.ps1
pwsh -File scripts/quality/run-blocking-tests.ps1
pwsh -File scripts/quality/run-quality-evidence.ps1
```

## Documentation

- [Product scope](docs/10-product/README.md)
- [Quickstart](docs/quickstart.md)
- [Extensions and hosting](docs/extensions.md)
- [Parity manifest](docs/parity/manifest.md)
- [Upstream maintenance checklist](docs/parity/maintenance-checklist.md)
- [Testing documentation](docs/testing/README.md)
- [Quality contracts](docs/30-contracts/README.md)

## Contributing

When changing behavior mirrored from upstream:

1. Review the equivalent Python SDK change.
2. Update the .NET implementation and relevant tests.
3. Update docs/examples if behavior or API changed.
4. Run the [quality checks](scripts/quality/README.md) before opening a pull request.
5. When editing Markdown, link repo-local references with relative links and keep code-styled labels inside the link text; use absolute URLs only for package-facing or external docs.

## License

See [``LICENSE``](LICENSE) in the repository root.
