# Initial code review

The main problems are load/unload coordination and SSE lifecycle handling. These are concrete findings in production code; test code was excluded.

1. **[High] Load/unload can miss completion notifications.**  
   [Model.Load.cs:40](../src/LLamaServerClient/Model.Load.cs#L40) and [Model.Unload.cs:30](../src/LLamaServerClient/Model.Unload.cs#L30) create the wait event **after** receiving the HTTP response. SSE can report completion before that point, leaving the operation waiting indefinitely. The temporary harness reproduced this with unload.  
   **Fix:** Register completion before sending the request, and coordinate registration, status checks, and notification under synchronization.

2. **[High] Async operations block threads while awaiting SSE.**  
   Both methods call `ManualResetEventSlim.Wait`. This occupies a thread throughout loading/unloading and can block the calling thread before the method even returns its task when preceding awaits complete synchronously. The harness reproduced that behavior.  
   **Fix:** Await a `TaskCompletionSource` created with `RunContinuationsAsynchronously`.

3. **[High] Notification and cleanup race against each other.**  
   [Model.cs:170](../src/LLamaServerClient/Model.cs#L170) checks `statusChangedEvent` and then reads it again to call `Set`. Meanwhile, an operation's `finally` block can dispose it and assign `null`. Cancellation or closely spaced notifications can therefore produce `ObjectDisposedException` or `NullReferenceException`, terminating SSE processing.  
   **Fix:** Synchronize completion registration and removal. A task-based completion mechanism also removes the disposable-event race.

4. **[High] Unload can report success while the model is loaded.**  
   [Model.Unload.cs:31](../src/LLamaServerClient/Model.Unload.cs#L31) returns after any notification that signals the event. `SetModelStatus` signals for both `Loaded` and `Unloaded`, and unload never checks the resulting status. The harness confirmed a successful return with `Status == Loaded`.  
   **Fix:** Complete unload only on `Unloaded`; explicitly handle competing transitions or failures.

5. **[High] Unload suppresses unrelated server errors.**  
   [Model.Unload.cs:44](../src/LLamaServerClient/Model.Unload.cs#L44) uses `&&`, so **every error with code 400** is ignored, regardless of its message. An HTTP 400 saying `"model is not found"` returned successfully in the harness.  
   **Fix:** Ignore only the intended combination of HTTP 400 and `"model is not running"`; throw for all other errors. The rejection condition needs `||`.

6. **[High] Valid SSE event types are rejected or misinterpreted.**  
   [ModelEventJsonConverter.cs:32](../src/LLamaServerClient/ModelEventJsonConverter.cs#L32) requires every event to have an object `data` containing `status`, while ignoring the event discriminator. Valid `download_progress` events have no status; `model_remove` and `models_reload` can have no data. A `model_memory` event's `"measured"` status is treated as a model lifecycle status and changes the model to `Unknown`.  
   **Fix:** Dispatch by event type first, then deserialize that event's payload. Unsupported event types should be safely skipped.

7. **[High] Valid loaded events can fail deserialization.**  
   [ModelEventDto.cs:53](../src/LLamaServerClient/DTO/ModelEventDto.cs#L53) requires both `Info` and `Memory`. Upstream omits `info` when waking from sleep, and emits `memory` conditionally. The harness confirmed that a valid loaded wakeup event throws `JsonException`.  
   **Fix:** Make these fields optional, preserve existing metadata when absent, and still process the loaded transition.

8. **[High] SSE processing can stop permanently without notifying callers.**  
   [LLamaServer.cs:156](../src/LLamaServerClient/LLamaServer.cs#L156) starts a background task whose outcome is never observed. HTTP errors, malformed events, unknown model IDs, property-refresh failures, or stream termination stop processing without recovery. Load/unload operations can then wait indefinitely. Connection also succeeds before the SSE request is established; the harness confirmed success despite an SSE HTTP 503.  
   **Fix:** Supervise the task, establish stream readiness before exposing operations, propagate terminal failures to pending operations, and reconnect with state reconciliation. Isolate property refreshes so a slow or failing request does not stop all model notifications.

9. **[High] Disposal leaves pending model operations blocked.**  
   [LLamaServer.cs:88](../src/LLamaServerClient/LLamaServer.cs#L88) cancels SSE processing, but model waits use only their caller's token. A pending load/unload with the default token remains blocked after disposal. The harness reproduced this. Disposal also never waits for background processing to finish.  
   **Fix:** Link operations to server lifetime cancellation, cancel pending completions during shutdown, and provide asynchronous disposal that awaits the processing task.

10. **[Medium] Connection ignores its cancellation token.**  
    [LLamaServer.cs:81](../src/LLamaServerClient/LLamaServer.cs#L81) calls `InitializeAsync()` without forwarding the token. Initialization consequently uses default tokens for its requests. A pre-cancelled connection still succeeded and sent HTTP requests in the harness.  
    **Fix:** Pass the token through initialization, property discovery, model enumeration, and stream establishment.

11. **[Medium] Failed initialization does not dispose the constructed client.**  
    [LLamaServer.cs:80](../src/LLamaServerClient/LLamaServer.cs#L80) constructs an instance and awaits initialization without cleanup on failure. If discovery fails, callers never receive the instance and cannot dispose its owned HTTP client or cancellation source.  
    **Fix:** Dispose the instance in a `catch` block before rethrowing.

12. **[Medium] Already-loaded models lack their effective properties.**  
    [LLamaServer.cs:281](../src/LLamaServerClient/LLamaServer.cs#L281) populates models from enumeration but never refreshes their properties. Property refresh occurs only on a subsequent loaded event. Already-loaded router models can therefore retain `SamplingSettings == null`, zero slots, and default capabilities indefinitely.  
    **Fix:** Refresh properties for models enumerated as loaded before completing initialization.

13. **[Medium] The model registry is never reconciled after connection.**  
    [LLamaServer.cs:182](../src/LLamaServerClient/LLamaServer.cs#L182) directly indexes a dictionary populated only once. Models added by another client are absent, removed models remain exposed, and notifications for newly added models can throw `KeyNotFoundException`.  
    **Fix:** Reconcile the registry on list-reload and removal events; use guarded lookup and refresh when an unfamiliar ID arrives.

14. **[Medium] Supported lifecycle states become `Unknown`.**  
    [ModelEventJsonConverter.cs:38](../src/LLamaServerClient/ModelEventJsonConverter.cs#L38) recognizes only loading, loaded, and unloaded. Downloading becomes `Unknown` despite an existing `ModelStatus.Downloading` member. Sleeping is also unrepresented.  
    **Fix:** Map supported lifecycle states explicitly and add sleeping semantics, keeping unfamiliar states distinguishable.

15. **[Medium] Model IDs are inserted into queries without encoding.**  
    [Model.cs:185](../src/LLamaServerClient/Model.cs#L185) interpolates `Id` directly into `props?model=...`. An ID such as `alpha&beta#gamma` becomes additional query syntax and a fragment instead of one model parameter; the harness confirmed this.  
    **Fix:** Encode the parameter value with `Uri.EscapeDataString`, or use a query-building API.

16. **[Medium] Name heuristics override explicit model configuration.**  
    [LLamaServer.cs:318](../src/LLamaServerClient/LLamaServer.cs#L318) applies name-based classification after inspecting server arguments. A model with `--reranking` and `"embed"` in its alias becomes an `EmbeddingModel`; the harness reproduced it.  
    **Fix:** Give explicit configuration precedence and apply name heuristics only when authoritative information is unavailable.

17. **[Medium] A documented modality can prevent connection entirely.**  
    [Model.cs:276](../src/LLamaServerClient/Model.cs#L276) throws for unfamiliar modality strings. Current upstream documents `"decisions"` as an output modality, which the client rejects during enumeration. One such model prevents connecting to the whole server.  
    **Fix:** Preserve or tolerate unrecognized modalities, and add explicit support for known values as needed.

18. **[Low] Library progress handling writes directly to standard output.**  
    [LLamaServer.cs:183](../src/LLamaServerClient/LLamaServer.cs#L183) prints progress unconditionally. This contaminates applications' stdout and gives consumers no structured way to receive progress.  
    **Fix:** Expose a progress callback/event or `IProgress<T>`; make logging optional.

Validation: the production library builds with **zero warnings and errors**. Temporary fake-HTTP reproductions confirmed the behaviors noted above; protocol cases were checked against current [upstream documentation](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md#using-multiple-models) and source. No repository source files were changed during the review.
