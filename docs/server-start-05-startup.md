# Phase 5 · Implement StartAsync and wait for a usable client

[Plan](server-start-plan.md) · Previous [Server lifetime](server-start-04-lifetime.md) · Next [Live verification](server-start-06-verification.md)

**Outcome** — Both [public overloads](server-start-01-parameters.md) return a fully initialized client connected to the spawned server. A launch that fails, exits, times out or is canceled cleans up before its task completes.

## 1. Orchestrate one startup

Implement the factories in `LLamaServer.Start.cs`. Both public overloads forward their concrete parameter object unchanged to a private `StartCoreAsync(ServerParameters parameters, CancellationToken cancellationToken)`. The shared snapshot builder handles validation, CLI mapping and role selection. Keep the public overloads specific to `ModelParameters` and `RouterParameters` so callers see the required inputs. Inject process creation, HTTP transport and a `TimeProvider` through an internal overload for deterministic tests.

1. Check the argument and caller cancellation. Take the [phase 2 snapshot](server-start-02-command-line.md). Start one overall deadline before launch. Check cancellation again before spawning. Do not launch a child for a pre-canceled call.
2. Check the requested local bind address and port, launch once and immediately start the output pumps and exit observation. Construct the private client following [phase 4](server-start-04-lifetime.md). Never fall back to an existing server on a failed launch.
3. Combine the caller token, overall deadline, early exit and fatal process errors for **startup work only**. Retain their individual causes for exception classification. If an exit wins during a delay, HTTP read or SSE open, cancel and observe the pending operation. A synchronous OS launch cannot be abandoned in the background. If it finishes after cancellation, take ownership and immediately roll back.
4. Await health, run the existing initialization sequence once, then complete the handoff to lifetime monitoring. Dispose startup timers, linked sources and registrations. Use `ConfigureAwait(false)` consistently with the SDK.
5. On any failure, await cleanup before propagating the classified failure. The startup timeout bounds the attempt. Independent cleanup budgets may extend the elapsed time before the task completes.

## 2. Avoid connecting to someone else's server

An occupied port may already serve valid llama.cpp JSON. A bind check before spawning detects the common case. Bind a temporary exclusive socket to the requested local address and port, then release it immediately before launch. Fail on an in-use or nonlocal address. A competitor can still bind after the check.

Reuse the [phase 0 transport factory](server-start-00-https.md) in [RestClient.cs](../src/LLamaServerClient/RestClient.cs). For owned starts, disable proxying and automatic redirects and apply the snapshot's `ServerTrust` to the SDK-owned `SocketsHttpHandler`. Use the same transport for readiness, REST and SSE.

With `TlsServerName` set, the URI host supplies the HTTP host, TLS server name and certificate identity. In `ConnectCallback`, check the requested authority and connect directly to the snapshot's effective local IP and port without resolving the name. Verify the socket owner before returning the stream to the handler for TLS. Never downgrade to HTTP.

For the race after the bind check, verify that the peer belongs to the live child before sending HTTP data, especially a bearer key. Put the verification behind one internal interface. The [HTTP connection callback](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.socketshttphandler.connectcallback?view=net-10.0) is a suitable place to check newly opened TCP streams, including reconnects. Limit it to the configured local endpoint and the retained child. Check both ends of the connection against the child's accepted socket. Allow a short, deadline-bound interval for the child to accept it. Dispose unsuccessful sockets. Pool verified connections normally.

| Platform | Candidate source for the child socket check |
| --- | --- |
| Windows | [TCP owner PID tables](https://learn.microsoft.com/en-us/windows/win32/api/iphlpapi/nf-iphlpapi-getextendedtcptable) for IPv4 and IPv6 |
| Linux | Match the child's [socket descriptors](https://man7.org/linux/man-pages/man5/proc_pid_fd.5.html) to [TCP endpoint records](https://docs.kernel.org/networking/proc_net_tcp.html) in its network namespace |
| macOS | The child's socket descriptors and [socket information structures](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/proc_info.h) |

Prototype this check against the fixture before coupling it to the HTTP path. Test normal user permissions, IPv4-mapped IPv6 and wildcard listeners. Fail with a specific diagnostic if another owner is detected or ownership cannot be established on a platform. Never terminate the unrelated listener. Record supported environments in phase 6. Do not use a log line as proof of readiness, since low verbosity and `--log-disable` can suppress it.

## 3. Poll health with a narrow retry policy

Use an internal throwing probe for `GET health` based on `StatusResponseDto`. The public `CheckHealthAsync` intentionally converts exceptions and cancellation into failed results, which loses information needed here. Keep its public behavior unchanged. The standard `/health` endpoint is public in this build. Avoid sending a key there when unnecessary. Authenticate prefixed routes as needed and always supply the configured key for protected discovery and SSE requests.

| Observation | Startup action |
| --- | --- |
| No listener yet, connection refused or reset while the live child is binding | Retry with a cancellable delay |
| HTTP 503 with llama.cpp loading error, code 503 and type `unavailable_error` | Continue waiting for the model |
| An individual probe deadline expires while the overall budget remains | Dispose that response and retry |
| HTTP 200 with `{"status":"ok"}` and no error | Proceed to discovery |
| Authentication failure, redirect, TLS or ownership failure, unrelated HTTP error, malformed JSON or a different success payload | Fail promptly and roll back |
| Child exit or fatal process failure at any stage | Interrupt startup immediately and roll back |

Use a two-second probe deadline capped by the remaining budget. Start retry delays at 50 ms, doubling to a 500 ms maximum. Never overlap probes. Apply the token through headers, body reads and delays. Use [ManualTimeProvider](../tests/UnitTests/ManualTimeProvider.cs) in tests. Keep startup timing independent of [SSE recovery](../src/LLamaServerClient/SseTiming.cs). Avoid retrying the entire factory, treating arbitrary HTTP failures as transient, or using a fixed startup sleep.

## 4. Fully initialize before publishing

Reuse [InitializeAsync](../src/LLamaServerClient/LLamaServer.cs) on the private instance. Pass an optional expected role for owned starts and check it immediately after `ReadServerPropsAsync`. Retain the external connection rules for absent or legacy role values.

1. Read `/props` for `RouterMode` and `BuildInfo`. A router must report `role = "router"`. Accept the existing single-model representation, which can omit `role`. Fail a mode mismatch.
2. Enumerate `/models` with existing validation and classification. Single-model mode requires exactly one model. A router may list zero, one or many, including cache entries. Never load every router model as part of startup.
3. Initialize properties for loaded or sleeping residents using the existing escaped `props?model=...` request. Apply the single-model rule below when the listing omits `status`. Open `/models/sse` and start the existing event supervisor, including its post-subscription reconciliation. The caller need not wait for the first event or for every preset model to become resident.
4. Apply the final checks and publication boundary from phase 4. A successful health response alone cannot complete `StartAsync`. Never restart initialization on a partially populated registry.

### Single-model readiness on the supplied build

In llama.cpp `tools/server/server-context.cpp`, `get_res_model_info` returns a single-model entry without the router's `status` object. The SDK's [ModelDto](../src/LLamaServerClient/DTO/ModelDto.cs) defaults the missing status to an empty value. [Model.ConvertStatus](../src/LLamaServerClient/Model.cs) maps that to `Unknown`, so an unchanged initialization loop would skip property loading. Separately, `server_run_instance` in `tools/server/server.cpp` enables replay of the last `status_change` event. A replayed `loaded` can trigger a second refresh just as the first inference starts.

Handle this as a narrow compatibility case for an **owned single-model** server.

- Preserve whether `status` was supplied during deserialization, for example with an internal presence flag set by the property setter. Keep validation of explicit nulls and malformed values. Never apply a global `Loaded` default to the DTO.
- After successful health and exactly one valid entry, treat an omitted status as a reason to read model properties. Use `InitializeModelProperties` to derive `Loaded` or `Sleeping` from `is_sleeping`. Require current initialized properties and a resident status before returning this mode. Fail a contradictory explicit nonresident snapshot with a clear startup error. Preserve router and external connection behavior.
- Apply the same distinction in `ApplyListedModel` in [LLamaServer.Events.cs](../src/LLamaServerClient/LLamaServer.Events.cs). Keep initialized residency on the initial subscription snapshot. After a disconnect, refresh properties for a status-less listing so the model recovers. Retain the existing checks against superseded snapshots and refreshes.
- For a replayed `loaded` event on an already loaded, initialized single model with no intervening residency change, update metadata and refresh in place. Avoid temporarily clearing readiness for that duplicate. Preserve the normal `Loading` transition after a genuine state change. Cover both event-before-snapshot and snapshot-before-event order.
- The missing object also omits `status.args`. When explicitly starting with `embedding`, `embeddings`, `rerank` or `reranking`, carry only the resulting model kind into `GetModelType` ahead of filename heuristics. Keep secrets and unrelated launch arguments out of model metadata.

## 5. Make failures actionable

At the failure boundary give caller cancellation precedence, then the overall deadline, then a previously observed unexpected child failure. Capture the reason **before** stopping the child so rollback cannot turn a parsing error into an early-exit error. Otherwise propagate the underlying failure.

| Cause | Observable result |
| --- | --- |
| Invalid settings, path or executable | Argument, filesystem or OS launch exception with safe context |
| Port conflict, wrong peer, role or residency mismatch, or premature exit | `InvalidOperationException` naming the stage and endpoint, plus exit code when known |
| Caller cancellation | `OperationCanceledException` carrying the caller's token |
| Overall deadline | `TimeoutException` naming the last stage and elapsed budget |
| HTTP, JSON, I/O or native client timeout during initialization | Preserve the existing exception type and HTTP status where available |

Include no secret arguments or raw process lines. Distinguish a failed key check from a model still loading. Dispose all partial clients and observe losing tasks even when cancellation and exit race.

## Success criteria

- [x] Controlled tests using [TestHttpMessageHandler](../tests/UnitTests/TestHttpMessageHandler.cs), [ControlledEventStream](../tests/UnitTests/ControlledEventStream.cs) and fake time assert exact request order, retry delays, overall timeout, role and bearer handling. Blocking each discovery stage in turn proves the factory cannot complete early.
- [x] Extend the process fixture with loopback HTTP and HTTPS listeners implementing health, props, models, per-model properties and an open SSE response. Run both public factories through this fixture. Cover 503 to 200, authenticated requests, IPv6 where available, prefixed paths, redirects and silent output.
- [x] Test DNS and IP certificate identities, private CA and self-signed trust, and an HTTPS reconnect. Verify the socket still reaches the owned IP when the DNS name cannot resolve. A certificate error stops startup and releases the child without sending a bearer key or attempting HTTP.
- [x] Return a real-shaped single-model listing without `status`. Withhold SSE events and assert immediate inference works. Replay `loaded` while delaying the refresh, then simulate a reconnect and verify readiness recovers. Also cover sleeping, explicit nonresident and malformed entries, and explicit embedding and reranking modes with neutral filenames.
- [x] Cover pre-cancellation and cancellation or exit during binding, probe body, backoff, discovery, property reads, SSE open and final handoff. Every unsuccessful case leaves no live fixture, pending HTTP work, open reader or startup timer. Cancellation after success leaves the server usable.
- [x] A pre-existing healthy server, a competitor winning the bind race and a later replacement on the same port receive no SDK credentials. None is adopted or stopped. Concurrent starts on distinct ports remain independent.
- [x] Bad health payloads, 401/403, malformed discovery, a mismatched role, an invalid single-model count and a failed SSE handshake fail once with the expected cause. Existing `ConnectAsync` and `CheckHealthAsync` tests still pass.

## Verification evidence

The offline startup coverage is in [ServerStartupTests](../tests/UnitTests/ServerStartupTests.cs), with separate files for [readiness](../tests/UnitTests/ServerStartupTests.Readiness.cs), [interruption](../tests/UnitTests/ServerStartupTests.Interruption.cs), [events](../tests/UnitTests/ServerStartupTests.Events.cs), [public factory runs](../tests/UnitTests/ServerStartupTests.Fixture.cs) and [unrelated listeners](../tests/UnitTests/ServerStartupTests.Ownership.cs). [ServerSocketOwnershipTests](../tests/UnitTests/ServerSocketOwnershipTests.cs) verifies accepted sockets before any HTTP bytes and checks Linux endpoint records independently of the host OS. The [process fixture](../tests/ServerProcessFixture/FixtureHttpServer.cs) uses real loopback TCP and TLS connections without llama.cpp or a model.

Verified on Windows x64, OS version 10.0.26300, using .NET SDK 11.0.101 and the .NET 10 target. The socket checks ran as an ordinary user without administrator elevation. All 128 startup and ownership rows passed, including IPv6, IPv4-mapped IPv6 and wildcard listeners. The initial subscription also preserves properties-derived modalities when a status-less listing omits architecture, so replay and reconciliation cannot disable immediate text inference.

The solution build passed with zero warnings and errors. The full unit suite passed 2,666 rows, with two Linux-only signal rows skipped on Windows, for 2,668 total. All 31 offline `ChatHarness` rows passed. Failed launches and successful disposal runs confirmed child exit; the final process check found no live test fixture.

Owned socket verification is implemented for Windows TCP owner PID tables and Linux child descriptors matched to TCP records in the child's network namespace. Linux process execution has not been verified in this environment; no Linux runtime or WSL installation is available. Other platforms, including macOS, fail with a specific ownership diagnostic before HTTP or TLS data is sent. Cross-platform and native llama.cpp release verification remains in [phase 6](server-start-06-verification.md).

Run the offline startup coverage from the repository root:

```powershell
dotnet test tests/UnitTests/UnitTests.csproj --no-restore --filter "FullyQualifiedName~ServerStartupTests|FullyQualifiedName~ServerSocketOwnershipTests"
```
