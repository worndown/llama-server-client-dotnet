# Prevent missed model completion notifications

## Validation

The proposed approach is valid. Both methods currently register their waiter after HTTP completes, allowing an earlier SSE notification to be lost. An in-memory fake-HTTP probe reproduced this for both load and unload: each reached its target status but waited until cancellation.

Register before sending HTTP, and synchronize registration, status publication, status checks, and cleanup. Use `TaskCompletionSource<ModelStatus>` to preserve completion without blocking a thread or managing a disposable event. The current library builds with zero warnings and errors.

## Implementation

### Shared status coordination

- Retain the existing per-model `SemaphoreSlim` to serialize load and unload operations.
- Add a separate private lock protecting the status backing field and the registered completion source. Make the public `Status` getter read under this lock.
- Replace `statusChangedEvent` with a nullable `TaskCompletionSource<ModelStatus>` created using `RunContinuationsAsynchronously`.
- Route lifecycle status writes through synchronized publication. `SetModelStatus` updates status and calls `TrySetResult` for `Loaded` or `Unloaded` while holding the lock.
- The first terminal publication settles the waiter. Later notifications update current status but cannot overwrite the captured result.
- Keep HTTP requests, property refreshes, and awaits outside the lock. SSE notification handling must never acquire the operation semaphore.

### Load and unload flow

Apply this sequence to both methods:

1. Acquire the semaphore using the caller’s cancellation token.
2. Inside the existing `try/finally`, create and register a fresh completion source under the status lock **before** sending HTTP. Keep a local reference for awaiting and cleanup.
3. Always send the request and validate its response using the existing response-handling paths. An early notification must not bypass response validation.
4. After a successful response, check status under the same lock. If the waiter remains incomplete and current status matches the requested target, complete it. Do not complete from a pre-existing opposite status.
5. Await the completion task with `WaitAsync(cancellationToken).ConfigureAwait(false)`.
6. Validate the captured result: load requires `Loaded`; unload requires `Unloaded`. Otherwise throw `LLamaServerException` with the unexpected status.
7. In `finally`, clear the registration under the lock only if it still references this operation’s completion source, then release the semaphore. Remove event disposal entirely.

Cancellation while acquiring the semaphore must leave the active operation untouched. Cancellation or failure after registration must remove that registration before another operation starts.

### Loaded-property ordering

- Change `UpdateLoadedModel` to validate the incoming loaded status and update metadata without prematurely publishing `Loaded`.
- In `LLamaServer.ProcessModelEvents`, publish `Loading` when beginning loaded-event processing, apply metadata, await `/props` refresh, and then publish `Loaded`.
- Publish enumeration status after applying initial model information.

This prevents the post-response status check from completing load while a loaded-event property refresh is still pending.

Public method signatures and enum values remain unchanged. Unload gains the selected failure behavior for an unexpected `Loaded` completion.

## Tests and acceptance criteria

Add the library reference to `tests/UnitTests/UnitTests.csproj`; existing friend-assembly access supports focused tests with an injected fake `HttpMessageHandler`.

Use explicit task barriers and five-second watchdogs, with no timing sleeps or live-server dependency:

- For both operations, publish completion inside the HTTP handler before returning success; verify successful completion.
- Return HTTP success synchronously without a notification; verify the method promptly returns an incomplete task, then completes after notification.
- Publish a terminal status while HTTP is withheld; verify the operation still waits for response validation. A rejected response must retain its existing error behavior.
- Start in the target status without another notification; verify HTTP is still sent and validated before returning.
- Change an initially matching status to `Loading` during HTTP; verify the operation waits for terminal publication.
- Publish the opposite terminal status; verify `LLamaServerException` after HTTP validation.
- Verify the first terminal result remains stable across duplicate or subsequent notifications.
- Exercise cancellation during HTTP, during completion waiting, and while queued behind another operation. Verify cleanup, harmless late notifications with no waiter, and successful subsequent operations.
- Run bounded concurrent cancellation/notification trials; allow success or cancellation according to ordering, while requiring notification handling to remain exception-free.
- Use a fake SSE stream through the production server pipeline to hold `/props` refresh pending; verify load remains incomplete until properties are applied and `Loaded` is published.

Acceptance requires the library build and expanded unit suite to pass. The current unit suite contains only a passing placeholder and provides no regression coverage.

## Assumptions and boundaries

- Preserve HTTP dispatch even when the target state is already known, as selected.
- Treat the first opposite terminal notification after registration as failure, as selected.
- Notifications provide model-state evidence; the protocol supplies no request correlation identifier.
- This change addresses registration and cleanup races. SSE supervision, reconnect handling, server-lifetime cancellation, and unrelated HTTP error-policy fixes remain separate work. Add no production timeout or public API.
