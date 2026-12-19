# Production code review

These notes reflect the current non-test code. The initial review's load/unload races, blocking waits, error suppression, connection cancellation, failed-initialization cleanup, and shutdown issues have been addressed. Event processing now skips unsupported event types, accepts optional loaded-event metadata, refreshes already-loaded models, retries transient failures, and propagates terminal failures.

Review findings:

1. **Resolved: dynamic model discovery and change notifications.** [LLamaServer.Events.cs](../src/LLamaServerClient/LLamaServer.Events.cs) now reconciles registry membership after SSE subscription, reconnects, reloads, unknown-model lifecycle events, download completion/failure hints, and malformed events. Explicit removals invalidate retained objects and their operations. `ModelsChanged` reports committed additions and removals after publishing a read-only snapshot. Validation covers stale requests, rediscovery, subscriber failures, concurrent reads, and shutdown cleanup.
2. **Resolved: model IDs are encoded in property queries.** [Model.cs](../src/LLamaServerClient/Model.cs) escapes `Id` with `Uri.EscapeDataString` when constructing `props?model=...`, preserving model identity during initial reads and event-driven refreshes. Regression tests cover query delimiters, literal percent sequences, spaces, Unicode, and model paths.
3. **Resolved: explicit model configuration takes precedence over name heuristics.** [LLamaServer.cs](../src/LLamaServerClient/LLamaServer.cs) selects reranking or embedding subclasses from explicit server arguments before falling back to model names. Reranking retains precedence when both flag families are present. Regression tests cover both flag spellings, conflicting names, fallback behavior, and newly discovered models during reconciliation.
4. **Lifecycle event support is incomplete.** [ModelEventJsonConverter.cs](../src/LLamaServerClient/ModelEventJsonConverter.cs) recognizes loading, loaded, and unloaded payloads. Other statuses become `Unknown` during event processing. Downloading is recognized in list snapshots; sleeping has no status enum member, although `Model.IsSleeping` exposes the latest property value.
5. **Loading progress writes to standard output.** [LLamaServer.Events.cs](../src/LLamaServerClient/LLamaServer.Events.cs) prints progress directly. Expose structured progress or optional logging instead.

Unrecognized modality names are skipped, and the decisions modality is supported. Chat completion, embedding, and reranking subclasses currently expose common model properties; inference operations and specialized properties remain unimplemented.

These notes document current behavior and remaining limitations. Protocol reference: [llama-server documentation](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md).
