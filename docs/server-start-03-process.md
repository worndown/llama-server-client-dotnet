# Phase 3 · Launch, observe and stop one child process

[Plan](server-start-plan.md) · Previous [Executable and arguments](server-start-02-command-line.md) · Next [Server lifetime](server-start-04-lifetime.md)

**Outcome** — An internal component can launch either command from phase 2, capture console output immediately, report exit independently of pipe completion and release its resources exactly once. It has no model discovery or HTTP responsibilities.

## 1. Encapsulate the OS process

Add `OwnedServerProcess` under `src/LLamaServerClient`. Keep the real `System.Diagnostics.Process` private. Provide a small internal seam for lifecycle tests with an exit task carrying the exit code, a liveness check, a signal for fatal pipe errors and an idempotent asynchronous stop operation. Use the project's existing `InternalsVisibleTo` grants. Avoid public process interfaces or new hosting dependencies.

1. Prepare `ProcessStartInfo` from the snapshot with `UseShellExecute = false`, `CreateNoWindow = true`, `RedirectStandardOutput = true` and `RedirectStandardError = true`. Apply the [child environment filter](server-start-02-command-line.md#4-isolate-inherited-settings) before `Process.Start`. Set UTF-8 for both readers. Redirect and close stdin so the child cannot consume the application's input.
2. Immediately after a successful start, assume cleanup responsibility, begin **both** asynchronous readers and observe exit. A failure during any of these steps must stop the child and release any resources already acquired. Handle an immediate exit, including exit code zero.
3. Use an independent exit signal, such as `WaitForExitAsync` with explicitly managed stream reads. Keep pipe reader tasks separate. A descendant can keep a pipe open after the main process exits. Startup must see the exit promptly.
4. Classify an unexpected read error as an owner failure. Signal it to startup or the live server, then clean up. Ordinary EOF can close one stream while the other continues. Report no failure for expected reader cancellation during cleanup.

## 2. Deliver useful output throughout startup and operation

Follow the .NET guidance on [redirected process streams](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.processstartinfo.redirectstandarderror?view=net-10.0). Waiting for exit or reading one pipe to completion before draining the other risks a blocked child.

- Drain stdout and stderr concurrently even with no observer. When `Output` is null, discard data promptly. Never echo child output to the host console automatically.
- Decode incrementally, preserving per-stream order, blank lines, split UTF-8 characters and a final unterminated line. Handle CR, LF and CRLF, including a delimiter split across reads. Emit text without the delimiter. Bound a single fragment to 16,384 UTF-16 code units, preserving character boundaries. Set `IsPartial` on fragments continued in a later record. Set it to false for the last fragment.
- With an observer, use a single background dispatcher fed by both pumps. Callbacks run serially, outside locks, without a captured UI context. Cross-stream ordering reflects arrivals at the dispatcher. A consumer needing UI access can marshal there itself. Isolate callback exceptions and count them without including the exception text in traces.
- Use a bounded channel with nonblocking writes, initially 1,024 records. On overflow discard the incoming notification, count losses and issue a rate-limited warning with a final count. Applications that need to absorb larger bursts without dropping records can set `OutputBufferCapacity = null` for unbounded buffering. Document the memory cost and the shutdown deadline below. A slow or failing consumer must never stall the process, readiness checks or shutdown.
- During normal cleanup, finish the readers, complete the queue and drain pending callbacks. Bound the dispatch wait to two seconds. If a callback is still blocked, prevent further dispatch, release queued references and trace the interruption. A delegate already running can finish later. Observe its eventual completion. Never hold the process handle waiting for arbitrary application code.
- Treat requested output as sensitive raw application data. For example, `tools/server/server-http.cpp` can log the PEM paths and part of the API key at trace level. Restrict SDK-generated diagnostics to safe metadata such as stage, executable name, child ID and exit code. Never copy raw lines into exceptions, implicit traces or test artifacts. A user wanting a diagnostic tail can retain the last few notifications in the callback.

## 3. Stop deterministically

Give `StopAsync` one shared completion task. Stop only the process started by this owner. Never select a target by executable name, endpoint, port or a rediscovered PID. Keep reading output while stopping.

1. Mark shutdown intentional before requesting termination. If already exited, record its exit and continue cleanup. Treat a race with natural exit as success only after confirming exit.
2. During normal disposal, give the server up to five seconds to shut down gracefully when a signal can safely target the owned root. For example, on Linux send `SIGTERM` through a [process file descriptor](https://man7.org/linux/man-pages/man2/pidfd_send_signal.2.html) acquired and verified at launch. The signal handlers in `tools/server/server.cpp` let the router unload its workers. Do not broadcast console signals or rely on closing stdin. In this revision the stdin protocol in `tools/server/server-common.cpp` is for router-managed workers.
3. If the grace period expires, a safe signal is unavailable (including a hidden Windows console), or startup is being rolled back, request `Process.Kill(entireProcessTree: true)` on the live owned root. Await confirmed root exit with a fresh internal deadline of ten seconds. Surface a real termination error or timeout with the stage and child ID. Try to stop the root even if tree termination reports partial failure. Preserve the partial failure for the caller.
4. Use a separate two-second drain budget for pipes after exit or stop failure. If pipes remain open, cancel and close the SDK read ends, observe outstanding reads and report incomplete cleanup. Dispose process handles, readers, registrations and timers in `finally`. Keep cleanup independent of a canceled startup token.

As described in the [Process.Kill documentation](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.process.kill?view=net-10.0), waiting for the root alone cannot establish that all workers exited. Verify worker exit separately in tests, including an actual loaded router in phase 6. If the root has already exited, never try to kill a process by reusing its numeric ID.

## 4. Add a real child for offline tests

Create a test-only .NET 10 console project under `tests/ServerProcessFixture` and include it in [the solution](../llama-server-client.slnx). Build it as a dependency of the test project and stage the apphost and runtime files in test output. Use a temporary executable directory under the platform's expected llama-server name. Keep the helper out of the SDK package.

Give the fixture deterministic modes for echoing nonsecret arguments, writing bursts on both streams, emitting a partial line, exiting with a chosen code, waiting for a signal and spawning a worker that holds a pipe. Communicate test milestones through a private per-test channel or temporary files. Bound every wait. Retain handles to fixture processes so failed tests can clean up in `finally`. Phase 5 will extend this helper with a minimal HTTP and HTTPS server.

## Success criteria

- [ ] Real-child tests verify the executable and argument round trip, including spaces and Unicode. A missing or unlaunchable binary leaves no process, stream or active timer.
- [ ] Seed the launch environment with test markers before filtering. In both modes the fixture confirms that a native setting and the SDK connection variables are absent and an unrelated marker survives. Report presence only. Leave the test runner's environment unchanged.
- [ ] Simultaneous writes larger than pipe capacity finish with no subscriber. With a consuming callback, both streams deliver startup, runtime and final records in order. Full-capture tests compare every record, including partial lines and split Unicode.
- [ ] A throwing callback, a blocked callback and a saturated queue are exercised separately. The child still makes progress. Overflow is observable, the default buffer stays bounded and SDK traces contain no test credential.
- [ ] Tests exercise graceful exit where supported, ignored signals with forced fallback, early exit with inherited pipes, stop during output, concurrent stops, partial setup failure and a router-like child with a worker. The root and ordinary worker actually exit. Unrelated control processes stay alive.
- [ ] A simulated stop denial or hung reader completes within the internal budgets and reports the failure. The shared stop task always reaches a terminal state. All tests run without llama-server, a GGUF or a network download.
