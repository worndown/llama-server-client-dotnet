# Owned startup verification

[Usage guide](server-start.md) · [Phase 6](server-start-06-verification.md) · [Plan](server-start-plan.md)

Verified on **2026-12-24**. The implementation and Windows x64 verification are complete. The initial cross-platform verification matrix remains incomplete: no Linux runner is available in this environment, and macOS owned startup is unsupported. Do not claim verified Linux support or macOS owned startup from these results.

## Environment and builds

| Component | Observed value |
| --- | --- |
| OS and architecture | Windows 10.0.26300, x64 |
| .NET | SDK 11.0.101; test runtime 10.0.16; projects target net10.0 |
| Process privileges | Ordinary user; current token is not in the elevated Administrators role |
| Primary native build | llama.cpp 1.2.0-dev, b13665, commit `868803eb5`; Clang 22.1.8, Windows x86_64 |
| Primary model | Local Qwen3-1.7B Q8_0 chat GGUF; one slot |
| TLS capability | Verified by real HTTPS startup, discovery, SSE, inference and attached observers in both modes |
| Non-TLS build | Separate CPU-only MSVC build b13368, commit `7b923e60a`; `LLAMA_OPENSSL=OFF`, `LLAMA_BUILD_BORINGSSL=OFF` |
| Non-TLS confirmation | Both modes first served HTTP inference, then rejected a complete PEM pair with the native lack-of-SSL-support diagnostic |
| Optional projector | Separate local Qwen3.5-4B Q4_K_M and matching F16 projector; initialized additional input modality and completed chat inference |

The primary TLS binary differs from the plan's source baseline. The exact baseline was exercised over HTTP and for non-TLS rejection, but no TLS-enabled baseline binary was tested. Native source and installed binaries were left unchanged; the separate build used a temporary output directory. No installed model, user preset, global cache setting or existing endpoint profile was modified.

## Results

| Verification | Passed | Failed | Omitted | Observations |
| --- | ---: | ---: | ---: | --- |
| Solution build | 1 | 0 | 0 | Zero warnings and errors |
| Full unit suite | 2670 | 0 | 2 | Includes deterministic real-process startup tests; two Linux-only signal rows explicitly omitted on Windows |
| Offline `ChatHarness` | 31 | 0 | 0 | No native server or model required |
| Main `ServerStartLive` run | 18 | 0 | 1 | All configured core and non-TLS rows passed; projector deliberately tested separately |
| Separate projector run | 1 | 0 | 0 | Additional modality and inference confirmed |
| Live suite without opt-in settings | 0 | 0 | 19 | Every row explicitly omitted; omissions were not counted as passes |
| Package and XML inspection | 1 | 0 | 0 | Library DLL and XML included; no test executable, test assembly, preset, PEM or GGUF included |

The main native run took 71 seconds. The projector run took 9 seconds. Across the two configured native runs, **19 distinct live rows passed**, with no failed scenario. The main run retained 29 test-launched root identities and 12 router worker identities; the projector run retained one additional root. Every retained root and worker exited, every tested endpoint was released, and no fallback kill was required. The absence of the optional projector in the main run is an explicit omission, with coverage supplied by the separate run.

| Scenario | HTTP | HTTPS | Required evidence |
| --- | --- | --- | --- |
| Single model | Passed | Passed, private CA | Immediate chat request; one resident model; context 4096; temperature 0.7; health; actual startup output |
| Router preset | Passed | Passed, self-signed | Exact fixture ID; max_instances 1; SDK load/unload/reload; context 2048; temperature 0.25; top-k 17 |
| Router overrides and restart | Passed | Passed, private CA | Context 4096; temperature 0.7; preserved top-k 17; resident worker exits; same-port restart |
| Authentication and attached observer | Passed in both modes | Passed in both modes | Authenticated discovery and SSE; anonymous protected discovery rejected with 401; observer inference and disposal leave owner healthy |
| `log-disable` | Passed in both modes | Covered by transport-independent readiness tests offline | Inference and health succeed without reliance on log text or stream |
| Invalid GGUF | Passed | Not a separate native row | Native exit cause preserved; bounded rollback; released endpoint; successful relaunch |
| Untrusted and mismatched certificates | Not applicable | Four rows passed | SecureConnectionError, no HTTP status or plaintext fallback; root exit and successful trusted relaunch in both modes |
| Non-TLS build with PEM pair | HTTP control passed in both modes | Rejection passed in both modes | Confirmed missing TLS capability; complete cleanup |
| Guaranteed slow startup | Two fixture rows passed | Additional TLS cancellation stages covered offline | Cancellation and startup timeout after spawn; rollback, release and native relaunch |
| Occupied port and external client compatibility | Passed | Trusted observer covered in both modes | Test-owned healthy occupant untouched; caller-owned HttpClient remains usable; SDK-owned observer disposal also leaves owner running |
| Matched projector | Passed separately | Not a separate native row | Initialized additional input modality; valid chat response; root exit and port release |

Both `await using` and synchronous disposal followed by awaited disposal were exercised. Router override tests started twice on the same endpoint. Representative retained identity evidence from the final main run:

| Transport | Port | First root / worker | Restart root / worker | Final observation |
| --- | ---: | --- | --- | --- |
| HTTP | 52211 | 28420 / 31496 | 37956 / 35760 | Both roots and workers exited; port released after each run |
| HTTPS | 52225 | 32616 / 14208 | 5544 / 11844 | Both roots and workers exited; port released after each run |

The tests verify worker parent relationships while resident and retain process handles before disposal. Independent final cleanup may terminate only these known test-launched trees. A leaked process fails the row even if fallback cleanup succeeds. Normal Windows shutdown used forced tree termination. Graceful Linux signaling has not been verified here.

## Release checks and omissions

The README's HTTP connection, single-model startup, router startup, HTTPS connection, HTTPS startup and awaited host-shutdown examples compile in [ServerUsageExamples.cs](../tests/UnitTests/ServerUsageExamples.cs). Generated XML contains both public factories, all three parameter types and the output API. A local package inspection found only the library and XML under `lib/net10.0`, plus NuGet metadata; native and test assets are excluded. NuGet's existing missing-package-readme advisory remains; it does not affect the library or XML contents.

Live verification exposed a status-less single-model listing compatibility issue in `ConnectAsync`. The connection now reads model properties to establish residency when status is absent, and single-model SSE snapshots and replayed loaded notifications preserve that readiness. Explicit nonresident statuses and router behavior remain covered by the full unit suite. Four additional connection regression rows and the HTTP/HTTPS observer rows passed after the fix.

SDK trace, startup exceptions and native output were checked in memory for the ephemeral test key. Raw native output was never attached. Stored test results contain platform/build metadata, response counts and process-exit evidence; no process argument vector, authorization header, PEM contents or user file contents were retained. Test-owned temporary presets and certificates were removed after shutdown. Local TRX files and packages are ignored by Git and are not part of the release changes.

| Platform or build | Status and limitation |
| --- | --- |
| Windows x64, primary build | Verified over HTTP and HTTPS as an ordinary user; no elevation required |
| Windows x64, exact baseline | HTTP inference and non-TLS rejection verified; TLS-enabled baseline coverage omitted |
| Linux | Omitted: no Linux runner or WSL installation available. Socket ownership, native HTTP/HTTPS and worker cleanup need ordinary-user verification before advertising verified support |
| macOS | Owned startup unsupported by the current socket ownership implementation; no macOS support claim |
| Other architectures and native builds | Omitted; no claims inferred from Windows x64 results |

The build, offline coverage, Windows live matrix, cleanup, compatibility, example compilation and documentation checks pass. The broader initial Windows/Linux release-verification requirement remains open until a Linux run supplies the same evidence.

## Reproduce

Run from the repository root:

```powershell
dotnet build llama-server-client.slnx
dotnet test tests/UnitTests/UnitTests.csproj --no-restore
dotnet test tests/IntegrationTests/IntegrationTests.csproj --no-restore --filter "TestCategory=ChatHarness"

# Supply trusted local files and a verified TLS-enabled binary directory.
$env:LLAMA_SERVER_START_MODEL = 'D:\Models\chat.gguf'
$env:LLAMA_SERVER_START_DIR = 'C:\llama'
$env:LLAMA_SERVER_START_NO_TLS_DIR = 'D:\Builds\llama-no-tls\bin\Release'
dotnet test tests/IntegrationTests/IntegrationTests.csproj --no-restore --filter "TestCategory=ServerStartLive" --logger "trx;LogFileName=server-start-live.trx"
```

For a model with a matched projector, set `LLAMA_SERVER_START_PROJECTOR` and run the same suite, or select `FullyQualifiedName~OptionalMatchedProjectorInitializesAdditionalInputModalities` for the separate row. Use local paths appropriate to the machine; no model or private certificate is distributed with this repository. Keep existing endpoint variables and profile files unchanged.
