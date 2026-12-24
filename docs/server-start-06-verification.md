# Phase 6 · Verify real servers and publish usage guidance

[Plan](server-start-plan.md) · Previous [Start and connect](server-start-05-startup.md)

**Outcome** — Both factories work with the supported llama.cpp build on the declared platforms. The release documents how to start, observe and reliably stop a server. Offline coverage remains runnable on a development machine without native dependencies.

Implementation: [live tests](../tests/IntegrationTests/OwnedServerTests.cs), [usage guide](server-start.md) and [actual verification record](server-start-verification.md). The record scopes platform and build claims to observed results and identifies outstanding coverage.

## 1. Add an opt-in live suite

Add `OwnedServerTests.cs` to [IntegrationTests](../tests/IntegrationTests/IntegrationTests.csproj) with `[TestCategory("ServerStartLive")]` and `[DoNotParallelize]`. Keep the existing endpoint-driven suites and profile files unchanged. Follow the [existing integration harness](../tests/IntegrationTests/ChatTestHarness.cs) for explicit omissions, finite deadlines and diagnostic evidence.

| Proposed test setting | Use |
| --- | --- |
| `LLAMA_SERVER_START_MODEL` | Absolute path to a small, trusted local chat GGUF. Setting it opts into both core modes. |
| `LLAMA_SERVER_START_DIR` | Optional directory containing the target llama-server build. Use `PATH` when omitted. |
| `LLAMA_SERVER_START_PROJECTOR` | Optional matching projector for the additional multimodal row. |
| `LLAMA_SERVER_START_NO_TLS_DIR` | Optional separately confirmed non-TLS executable directory for the rejection rows. |

When the required model setting is absent, mark live rows inconclusive with a setup message. When configured, missing files, missing executable, incompatible build, failed startup and timeouts fail the affected rows. Missing optional projector coverage is a separate omission. Never silently count skipped rows as passed.

Use test-owned temporary files, loopback addresses and distinct candidate ports. Never evict an occupant. Capture the spawned process identity in test code through the internal owner seam and retain a handle before disposal. Identify the router worker while it is running and verify its relationship to the test-owned root. Use bounded waits for process exit and socket release. An independent `finally` cleanup may stop only the known fixture or test-launched tree. Record a leak as a failure even when fallback cleanup succeeds.

Generate a fresh INI in a path containing spaces. Substitute the absolute local GGUF path for the placeholder, using a model name unique to the run. Use `--offline` via `AdditionalProperties` to avoid downloads. Exercise the model with one slot for predictable per-slot context checks.

```ini
version = 1

[local-chat]
model = /absolute/path/to/chat.gguf
ctx-size = 2048
parallel = 1
temp = 0.25
top-k = 17
load-on-startup = false
```

The router can discover cache entries too. Select the fixture by its exact ID, leaving unrelated entries untouched. No test should modify installed models, user presets, the global cache configuration or a user's running server.

## 2. Exercise the live matrix

| Scenario | Actions and required observations |
| --- | --- |
| Single model | Start with `ContextSize = 4096`, one slot, `Temperature = 0.7f` and an output callback. Immediately issue one short chat request with no polling, delay or manual load. Assert a valid SDK response independent of wording. Check `BaseUri`, `RouterMode == false`, exactly one resident model, `Model.ContextLength`, `Model.SamplingSettings.Temperature` and successful health. |
| Authenticated endpoint | Use an ephemeral test key. Confirm discovery and SSE succeed through the owner, anonymous protected requests fail, and an authorized `ConnectAsync` observer works. Dispose the observer and verify the owner is still healthy. Keep the key out of logs and attachments. |
| HTTPS in both modes | Use a TLS-enabled build and test-owned temporary PEM files. Exercise a private CA and an explicitly trusted self-signed certificate across the two modes. Verify the HTTPS URI, discovery, SSE, inference and an attached observer. Include an API key and a matching DNS identity on a loopback bind. Remove temporary files after shutdown. |
| TLS failures | Reject an untrusted or mismatched certificate. With a confirmed non-TLS build, supply the PEM pair and verify startup fails. Check cleanup and absence of plaintext fallback in each case. Record missing build coverage explicitly. |
| Router with preset | Leave context and sampling unset. Verify router role and `max_instances = 1` from `/props`. Load the fixture through the SDK, wait for SSE-driven readiness and confirm the preset values of 2048 context tokens, temperature 0.25 and top-k 17. Unload once, then load again. |
| Router overrides and worker cleanup | Start a second run with `ContextSize = 4096` and `Temperature = 0.7f`, leaving `TopK` unset. After load, verify the same effective context and temperature as the single-model run and the preset's top-k of 17. Dispose while the worker is resident. Verify both processes exit, the listening port is released and the same endpoint can be started again. |
| Output and verbosity | Observe actual startup output at normal verbosity. Repeat with `--log-disable` and verify successful startup with no dependency on log text or the choice of stream. Assert exact stream content only against the controlled helper. |
| Failure and cancellation | Use a temporary invalid GGUF to exercise a native error. Use the fixture for a guaranteed slow load and cancellation after spawn. Check bounded failure, original cause, released resources and successful relaunch. Exercise an occupied port with a test-owned healthy control server that remains functional. |
| Optional projector | Start the matched model and projector. Verify the expected additional input modality from initialized model properties. |
| Compatibility | With a separately managed test instance, attach and dispose a client with a caller-owned `HttpClient`. Both the endpoint and the HTTP client remain usable. Repeat with an SDK-owned transport. |

Exercise `await using`, synchronous disposal followed by awaited disposal, and repeated start/stop cycles. Include Windows and Linux in the initial verification matrix and run macOS checks before claiming macOS support. Test the socket ownership check as an ordinary user. Record any platform restrictions or elevated permission requirements explicitly.

## 3. Run verification in order

Run these commands from the repository root **after implementation**. Include deterministic process-fixture tests in the unit project so the normal offline command executes them.

```powershell
dotnet build llama-server-client.slnx
dotnet test tests/UnitTests/UnitTests.csproj --no-restore
dotnet test tests/IntegrationTests/IntegrationTests.csproj --no-restore --filter "TestCategory=ChatHarness"
```

Then configure the local model and optional executable directory and run the live tier separately.

```powershell
dotnet test tests/IntegrationTests/IntegrationTests.csproj --no-restore --filter "TestCategory=ServerStartLive" --logger "trx;LogFileName=server-start-live.trx"
```

Record the OS and architecture, SDK and llama.cpp build, verified [TLS capability](server-start-00-https.md#5-verification), passed/failed/omitted counts by mode, timeouts and evidence of root and worker exit. Keep process arguments, authorization headers, PEM contents, user file contents and raw console output out of committed results.

## 4. Update the public documentation

- Include the [phase 0 HTTPS examples](server-start-00-https.md), the OpenSSL build prerequisite, certificate name matching and the migration from environment-based `ConnectAsync`. Explain the separate roles of server certificates and API keys.
- Extend the [README](../README.md) next to the existing `ConnectAsync` example with the [two usage examples](server-start-plan.md). Compile both in tests. Show how the same inherited setting applies to one model or every router worker, and how to leave other preset values intact. Explain binary installation, `PATH` and directory resolution, relative presets, port ownership, default values, extension flags and alias conflicts.
- Document [which inherited settings the child loses](server-start-02-command-line.md#4-isolate-inherited-settings), including cache and backend overrides. Show how to request offline mode explicitly and explain that native configuration files still apply.
- Document `StartupTimeout`, cancellation during startup, credential visibility, network exposure of wildcard binds, expected exceptions and the output callback's thread, buffering and sensitivity. Show how to capture startup errors without enabling SDK log dumps.
- Explain the different lifetimes of an attached client and an owner. Show `await using` around the application scope and awaited disposal at host shutdown. State when shutdown is graceful, when a forced stop is needed, the limits on abrupt host exit and the handling of unexpected child exit. Include troubleshooting for port conflicts, model load delays, incompatible builds and missing permissions.
- Generate XML documentation for the factories, parameter types and output API. Check that test binaries, presets, keys and GGUF files are excluded from the package.

## Success criteria

- [x] Solution build, full unit suite and offline `ChatHarness` pass without a native server or external model. Existing endpoint-based tests remain usable without new settings.
- [ ] Live HTTP and HTTPS single-model and router rows pass on every platform advertised for owned startup. Evidence includes successful model use, effective preset precedence, authenticated discovery, worker exit and a successful restart on the same port.
- [x] Failure, cancellation and disposal runs leave no owned process or lingering listener. An attached client's disposal never stops the control server. No credential appears in SDK diagnostics or stored results.
- [x] All connection and startup examples compile against the public API. XML documentation and the test setup agree with the defaults and semantics in phases 0–5. Publish a verification record with actual results and clearly identified omissions before declaring implementation complete.

Windows x64 HTTP and HTTPS verification passed. The live platform criterion remains open for the initial Linux matrix; see the [verification record](server-start-verification.md#release-checks-and-omissions) for exact build coverage and omissions.
