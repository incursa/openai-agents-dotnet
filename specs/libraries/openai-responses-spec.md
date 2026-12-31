# OpenAI Responses Specification

## Scope
This specification covers the OpenAI Responses surface in `Incursa.OpenAI.Agents`:

- request/response mapping
- structured-output schema generation
- OpenAI Responses client
- turn executor and runner behavior
- streaming event helpers and streamed tool-call reconstruction

## Requirements
- `LIB-OAI-API-001`: Public OpenAI Responses types are tracked by the public API baselines for `Incursa.OpenAI.Agents`.
- `LIB-OAI-MAP-001`: Request mapping includes model selection, previous-response continuation, tools, handoffs, hosted MCP tools, and structured-output contracts.
- `LIB-OAI-MAP-002`: Request mapping applies custom model-setting patches to the outgoing Responses payload while preserving explicit top-level transport fields, and handoff normalization stays disabled when a previous response id is already pinned for the turn.
- `LIB-OAI-MCP-001`: Local streamable MCP servers are resolved into OpenAI tool payloads before turn execution.
- `LIB-OAI-HANDOFF-001`: Handoff normalization options remove pre-handoff tool-call items from model input when configured.
- `LIB-OAI-FILTER-001`: Run-level model input filters are applied during request mapping.
- `LIB-OAI-REASONING-001`: Reasoning item ID policy can omit reasoning IDs from mapped input.
- `LIB-OAI-STREAM-001`: Streaming execution reconstructs completed function-call arguments for emitted tool-call run items and final tool-call results.

## Model and stream behavior

[Model defaults](../../src/Incursa.OpenAI.Agents/OpenAI/OpenAiModelDefaults.cs) resolve the agent model, then the environment override, then the built-in default. Explicit reasoning and verbosity settings take precedence over model-family defaults. [Usage](../../src/Incursa.OpenAI.Agents/Core/AgentUsage.cs) derives missing totals from input and output, retains reported cache lifetimes and optionally preserves raw reports.

The [turn executor](../../src/Incursa.OpenAI.Agents/OpenAI/OpenAiResponsesTurnExecutor.cs) rejects unsuccessful responses and unterminated streams before dispatch. [Retry decisions](../../src/Incursa.OpenAI.Agents/Core/ModelRetryDecision.cs) require explicit permission for requests that may repeat provider-side work. [Failure diagnostics](../../src/Incursa.OpenAI.Agents/Core/AgentRunFailure.cs) expose usage and completed checks on the original exception.

[Persistent reasoning](../../src/Incursa.OpenAI.Agents/OpenAI/OpenAiPersistentReasoning.cs) uses local history, the hosted clock and a 24-hour deadline. A passive deadline checkpoint requires explicit renewal and remaining turns. [Programmatic calls](../../src/Incursa.OpenAI.Agents/OpenAI/OpenAiResponsesResponseMapper.cs) must reference an active program and a function that permits that caller.

Each expiry requires a fresh update, including consecutive pauses with empty output. The [runner](../../src/Incursa.OpenAI.Agents/Core/AgentRunner.cs) checks the new input with guardrails and verifies that the filtered request retains the renewal before saving it. A retry can reuse that admitted update until the model accepts it. A completed tool invocation whose output was withheld prevents replay of the renewed run.

If a stream is cancelled after dispatching a function result to server history and before saving the turn, the [runner](../../src/Incursa.OpenAI.Agents/Core/AgentRunner.cs) marks the checkpoint unrecoverable. This prevents replay of a result the server may already have accepted.

[Input mapping](../../src/Incursa.OpenAI.Agents/OpenAI/OpenAiResponsesMapping.cs) applies the reasoning ID policy to compacted history on resume. When handoff normalization removes reasoning, the following reply keeps its content and loses the linked ID. These changes leave stored items intact.
