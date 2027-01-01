# Agent Execution Specification

## Scope
This specification covers runtime execution behavior in `Incursa.OpenAI.Agents`:

- runner and turn execution contracts
- run request/options/result/state models
- approvals and approval resumption
- input/output/tool guardrails
- in-memory and file-backed session stores
- session recovery helpers and runtime observability

## Requirements
- `LIB-EXEC-API-001`: Public execution types are tracked by the public API baselines for `Incursa.OpenAI.Agents`.
- `LIB-EXEC-RUNNER-001`: Completed runs persist final output items into the conversation and result stream.
- `LIB-EXEC-TOOLS-001`: Tool calls execute in-order and append tool outputs back into the run items.
- `LIB-EXEC-HANDOFF-001`: Handoffs switch the active agent and emit handoff occurrence items.
- `LIB-EXEC-MAXTURNS-001`: The runner stops with `MaxTurnsExceeded` when configured turn limits are exhausted.
- `LIB-EXEC-STREAM-001`: Streaming runs emit user input, generated run items, and final output items as they become available.
- `LIB-EXEC-APPROVAL-001`: Approval-required tool calls pause execution without invoking the tool until an approval response is supplied, and pending approvals preserve tool-origin metadata across persistence and resumption.
- `LIB-EXEC-APPROVAL-002`: Rejected approvals use the configured tool error formatter when producing rejection items.
- `LIB-EXEC-GUARDRAIL-001`: Guardrail tripwires stop execution and surface the guardrail message on the result.
- `LIB-EXEC-OBS-001`: Runtime execution emits lifecycle observations for run start, turn start, turn completion, and successful completion events.
- `LIB-EXEC-SESSION-001`: Session stores preserve conversation state, response IDs, and versioning semantics across loads and saves.
- `LIB-EXEC-SESSION-002`: File-backed session persistence uses atomic replacement semantics and can clean up expired sessions.

## Execution and recovery

The [runner](../../src/Incursa.OpenAI.Agents/Core/AgentRunner.cs) checks new input before model execution. Each input guardrail receives its own snapshot of the message data. The [input queue](../../src/Incursa.OpenAI.Agents/Core/AgentRunInputQueue.cs) accepts follow-ups between turns and can interrupt a replay-safe model request. A queue belongs to one active run at a time.

When a stream stops or the turn limit is reached, the runner saves completed tool calls with their outputs and respects any handoff history filter. Interrupted calls without results stay out of replay. [Tool output conversion](../../src/Incursa.OpenAI.Agents/Core/AgentToolResult.cs) escapes isolated UTF-16 surrogates in replay and storage, preserving valid pairs and the original run item.

[Session recovery](../../src/Incursa.OpenAI.Agents/Core/SessionRecovery.cs) resolves the saved agent by unique name across reachable handoffs. It rejects missing or ambiguous owners and checks deferred destinations before resuming tool approvals. Only pending hosted MCP approvals require their original server bindings.

The first streamed approval pause publishes decisions after the session write succeeds. If the write fails, [failure diagnostics](../../src/Incursa.OpenAI.Agents/Core/AgentRunFailure.cs) preserve the unconfirmed batch. Recovery checks for the saved predecessor or the complete batch before exposing pending calls. An ambiguous partial write stops recovery.

The [shared queue](../../src/Incursa.OpenAI.Agents/Core/RemoteAgentRunInputQueue.cs) uses a run-scoped store with atomic conditional writes. Retrying a message identifier with the same content and operation is idempotent while outstanding and for the last 256 settled identifiers. Up to 64 outstanding messages may contain a combined 64 KiB of UTF-8 text. After a worker stops, inspect the queue and reconcile every in-flight message against the saved session before releasing ownership. Unread messages stay in the queue across approval pauses.

The receipt window advances in settlement order, including when a batch crosses the retention limit. Reloading a queue preserves that order.

With [cleanup on save](../../src/Incursa.OpenAI.Agents/Core/AgentSessionStoreOptions.cs) enabled, a new conversation can replace an expired entry in the [in-memory store](../../src/Incursa.OpenAI.Agents/Core/InMemoryAgentSessionStore.cs) even when cleanup on load is disabled. The replacement starts a fresh lifetime and advances the stored version so the expired writer cannot overwrite it.

[Approval processing](../../src/Incursa.OpenAI.Agents/Core/AgentRunner.Helpers.cs) binds decisions to the call identifier, arguments and recipient. A partial decision leaves unresolved calls pending. A [pending approval](../../src/Incursa.OpenAI.Agents/Core/AgentSessionPendingApproval.cs) marked as started without a committed result blocks another invocation. Check the external outcome before deciding how to recover. The runner saves completed decisions before continuing a deferred handoff. When enabled, destination guardrails inspect the filtered input sent to the next model. Output guardrails require local Responses history. Blocked output and the associated guardrail metadata are removed from replay. A configured message can replace the blocked output.

[Session snapshots](../../src/Incursa.OpenAI.Agents/Core/AgentSession.cs) isolate mutable payloads and defer trimming while work is pending. A trimmed window discards orphaned outputs and invalidates the previous response identifier. [Responses compaction](../../src/Incursa.OpenAI.Agents/OpenAI/OpenAiResponsesCompaction.cs) uses an authenticated HTTP client and replaces the retained snapshot subject to the session version and rollback budget. Automatic compaction runs after successful persistence with full history and no custom model input filter.

Manual and automatic compaction recheck expiry and the full visible input after the provider responds. If the input changed, the store keeps its current history. Reported usage includes discarded replacements and failures while processing the response.

The runner refreshes history before its first resumed write. When a peer appends to the same history, the runner keeps both turns and discards any new inline summary that missed the peer's input. A changed approval claim, replaced history or explicit version conflict prevents the merge.
