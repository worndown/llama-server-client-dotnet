# Phase 4 · Integrate ownership with LLamaServer disposal

[Plan](server-start-plan.md) · Previous [Child process and output](server-start-03-process.md) · Next [Start and connect](server-start-05-startup.md)

**Outcome** — Each successfully spawned process has exactly one cleanup owner at every point. Failed initialization, caller disposal and unexpected exit all converge on the SDK's existing shutdown task. Connecting to a remote or externally managed endpoint never grants process ownership.

## 1. Model the handoff

Extend the private construction path in [LLamaServer.cs](../src/LLamaServerClient/LLamaServer.cs) with an optional, readonly process owner. Keep the current public and internal `ConnectAsync` paths free of process behavior. Use an internal test seam so disposal tests can inject a controlled owner and transport.

| State | Responsible component | Transition |
| --- | --- | --- |
| Validating or resolving | Factory | Errors return directly. No child exists. |
| Spawned, no client yet | Factory holds the process owner | Inside a guarded scope construct the client with the owner. On constructor failure await the owner's stop. |
| Private client initializing | `LLamaServer` holds the owner | Transfer cleanup responsibility as soon as construction succeeds. On failure call `CleanupFailedInitializationAsync`. |
| Ready and published | Caller holds `LLamaServer` | Disposal, fatal pipe failure or observed child exit initiates shutdown. |
| Shutting down or complete | Shared `shutdownTask` | Every further disposal observes the same work and final outcome. |

Use a local guard with a clear transfer point and a `finally` for the pre-construction case. Do not attach an owner to an already returned `ConnectAsync` result. Once the private server exists, it owns the process even while health or discovery is pending. The startup token governs the factory only. The existing `lifetimeToken` governs the returned server.

## 2. Keep one shutdown sequence

Preserve `BeginShutdown`, `lifetimeLock`, `shutdownTask` and the current nonblocking cancellation pattern. Under the lock, record the first shutdown reason, publish the shared task and mark the lifetime canceled. Run asynchronous cleanup outside the lock. Never perform process I/O, wait for a task or call a user handler while holding it.

1. Cancel pending model operations as today. Begin the owner's stop on the background shutdown path once lifetime cancellation is visible. Stopping the child must still run if canceling model operations throws.
2. Join cancellation callbacks, `EventProcessingTask`, the process stop and the exit observer. Start independent work before awaiting it so a stalled SSE reader cannot prevent the child from being stopped. Keep process output draining through exit. Preserve the existing SSE cleanup behavior for clients without an owner.
3. Release `RestClient` and the lifetime token source in protected cleanup blocks even if a preceding task faults. Follow the [phase 0 transport ownership rules](server-start-00-https.md). [RestClient](../src/LLamaServerClient/RestClient.cs) disposes SDK-created clients, handlers and certificate objects on rollback and normal shutdown. Caller-supplied clients and original certificates remain caller-owned.
4. Preserve the original exception when only one cleanup operation fails. For independent failures retain all causes and surface them through the shared task. Keep `Dispose()` nonblocking and observe failures through `ObserveShutdownAsync`. `DisposeAsync()` waits for cleanup and exposes those failures to the caller.
5. During failed startup, await rollback with its own stop budget. Retain the initiating exception, including a caller's cancellation token. Use safe tracing for secondary cleanup failures, including the child ID if stop was unsuccessful. Avoid printing entire start settings or native output.

## 3. Handle unexpected exits without a race at return

During initialization the factory races startup work against the owner's exit and pipe failure signals. Avoid concurrently tearing down client state while `InitializeAsync` is still assigning `EventProcessingTask`. Cancel the in-flight work, observe completion and then roll back.

At publication, check caller cancellation, deadline, process liveness and failure signals one last time. Install the lifetime observer using the **same retained completion signals** the factory watched. This must cover an exit between the final check and installation. Define the successful transition under `lifetimeLock` as the boundary between startup failure and a runtime exit. Check for an existing shutdown there. Never leave a gap by subscribing to a fresh event after return.

After publication, unexpected exit, including code zero, or an unrecoverable pipe failure initiates `BeginShutdown` once. Trace the stage and safe exit information. The observer schedules shutdown and returns without awaiting the shutdown task that joins it. On intentional shutdown, cancel the observer's wait or let it observe the intentional state. Prevent a stop failure from leaving the observer waiting forever.

Use existing [model operation](../src/LLamaServerClient/Model.Operations.cs) semantics for runtime shutdown. Interrupt active and queued work, preserve caller cancellation and already recorded terminal failures, and reject subsequent model work as disposed. `CheckHealthAsync` keeps returning a failed result. Stop SSE recovery so the old client cannot reconnect to a replacement process on the same port. A transient SSE disconnection while the owned process is alive still uses normal recovery. A terminal SSE error alone does not transfer or revoke process ownership. The caller must still dispose the instance.

## Success criteria

Extend [SseRecoveryTests.Disposal.cs](../tests/UnitTests/SseRecoveryTests.Disposal.cs) or add adjacent `OwnedServerLifetimeTests`. Coordinate races with controlled completions and the existing `ControlledEventStream`.

- [ ] Inject failures before and after ownership transfer, during initialization and after opening SSE. Exactly one stop occurs for each spawned process. The original startup exception survives a simultaneous cleanup failure.
- [ ] Mix concurrent `Dispose()` and `DisposeAsync()` calls while delaying process exit, stream cleanup and cancellation callbacks independently. Synchronous disposal returns promptly. Async callers share the same task, which stays pending until required cleanup completes.
- [ ] A process-stop fault still releases transport resources. A cancellation or SSE cleanup fault still stops the process. A callback initiating synchronous disposal deadlocks neither the dispatcher nor the shutdown task.
- [ ] Unexpected exit before publication fails startup. Exit after publication interrupts queued and active model operations, stops retries and makes health fail. A later disposal remains safe. No caller cancellation registered for startup remains active after success.
- [ ] Disposing a model adapter leaves the owned server usable. Disposing a second client attached through `ConnectAsync` leaves the process and its owner usable. Disposing the owner stops it.
- [ ] Run existing connection, health, SSE recovery, model lifecycle, chat, embedding and reranking tests. External clients never invoke the launcher or stop logic, and their supplied `HttpClient` remains usable.
