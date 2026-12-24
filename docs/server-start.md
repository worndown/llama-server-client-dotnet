# Starting a local llama-server

[README](../README.md) · [Implementation plan](server-start-plan.md) · [Verification record](server-start-verification.md)

`LLamaServer.StartAsync` starts a local executable, waits for a usable SDK connection and transfers the child to the returned server. Install llama-server and obtain a trusted local model yourself. Use a build with router presets and `/models/sse` support. The SDK targets .NET 10. Windows x64 live verification is recorded separately; Linux ownership is implemented but native verification is pending. macOS owned startup is unsupported because socket ownership cannot be established there. External `ConnectAsync` does not need the owned startup socket check.

## Executable, files and settings

The [README examples](../README.md) compile in [ServerUsageExamples.cs](../tests/UnitTests/ServerUsageExamples.cs). `ModelParameters` adds `Model` and optional `Projector`; `RouterParameters` adds `ModelsPreset` and `ModelsMax`. Both inherit `ContextSize`, `Temperature`, `TopP`, `TopK`, `MinP`, `PresencePenalty`, `RepeatPenalty` and `FrequencyPenalty` from `ServerParameters`.

With `Path = null`, startup searches `PATH` for `llama-server.exe` on Windows or `llama-server` on Unix. An explicit directory must contain that executable and never falls back to `PATH`. Search does not implicitly try the current directory, wrappers or shell scripts. Relative paths resolve against the application's working directory captured at the start of the call. The child uses that directory too; paths inside an unchanged preset INI resolve there, rather than against the preset's parent directory. File existence is checked before launch; native code validates GGUF contents, preset syntax and PEM key matching.

| Setting | Default and behavior |
| --- | --- |
| `Host`, `Port` | `127.0.0.1`, `62888`; one local IP literal and a fixed port from 1 to 65535 |
| `ContextSize` | `0` for full context in single-model mode; omitted for a router unless explicitly assigned |
| Sampling settings | Null preserves native defaults or each worker's preset; assigned values override all router workers |
| `ModelsMax` | `1`; `0` permits unlimited resident models |
| `Verbosity` | `3`, from 0 through 5 |
| `StartupTimeout` | Five minutes; positive finite durations up to 4,294,967,294 milliseconds, or `Timeout.InfiniteTimeSpan` with caller cancellation |
| `ApiKey` | Null adds no SDK credential; a supplied key must be a nonempty bearer token |
| TLS settings | Null selects HTTP; both PEM paths select HTTPS |
| `Output`, `OutputBufferCapacity` | No callback, 1024 queued notifications |

For example, a preset can specify `ctx-size = 2048`, `parallel = 1`, `temp = 0.25`, `top-k = 17` and `load-on-startup = false`. Leaving context and sampling unassigned preserves these settings. Assigning `ContextSize = 4096` and `Temperature = 0.7f` overrides those two settings for every worker and retains top-k 17. Explicitly assigning context zero requests the model's full context. Native context is shared across slots; use one slot when comparing effective per-slot `Model.ContextLength`.

`AdditionalProperties` contains trusted native long options without leading dashes. Use `AdditionalProperties = { ["offline"] = true }` in a parameter initializer to prevent downloads. A string is one token, including spaces; leave shell quoting out. Arrays provide grouped or repeated tokens. True emits a switch; false omits it. Names normalize underscores to hyphens, and typed options, known aliases and incompatible role-changing options cannot be supplied again through the dictionary. The SDK validates conflicts before spawning, even when the typed property is unset. Unknown option names, arity and semantics belong to the caller and selected native build. See the [argument rules](server-start-02-command-line.md).

The child loses inherited `LLAMA_`, `LLAMACPP_`, `GGML_` and `MTMD_` settings, including connection variables, `LLAMA_ARG_*`, role markers, cache paths and backend overrides. `HF_TOKEN` and the four `AIP_*` overrides listed in the README are removed too. Windows names match without case sensitivity; Unix names match with case sensitivity. The SDK changes only the child's environment. Reapply desired native options explicitly through typed settings, additional options or presets. Native machine and user `config.ini` files still apply; the SDK does not modify them or the model cache.

## HTTPS and authentication

Use a TLS-enabled llama-server build. OpenSSL source builds require OpenSSL 3 headers and libraries, not only the CLI; the supported source can also build BoringSSL. The presence of SSL command-line flags does not prove TLS capability. Verify a real handshake for the chosen build, as described in the [Windows prerequisites](server-start-prerequisites.md).

The server certificate authenticates the server. An API key independently authenticates requests. Both PEM paths are required to select HTTPS, and providing the certificate file does not configure client trust. System trust is the default; use a private CA or an explicitly trusted self-signed public certificate for a local endpoint. This example assumes application-supplied `apiKey` and `cancellationToken`:

```csharp
using LLamaServerClient;
using System.Security.Cryptography.X509Certificates;

using X509Certificate2 certificate =
    X509CertificateLoader.LoadCertificateFromFile("./certificates/server.pem");

await using LLamaServer server = await LLamaServer.StartAsync(
    new ModelParameters
    {
        Model = "./models/chat.gguf",
        SslKeyFile = "./certificates/server-key.pem",
        SslCertFile = "./certificates/server.pem",
        TlsServerName = "localhost",
        ServerTrust = ServerCertificateTrust.FromSelfSignedCertificate(certificate),
        ApiKey = apiKey
    },
    cancellationToken);
```

Use `ServerCertificateTrust.FromCertificateAuthority` with the public CA root for private CA trust. Trust factories copy public certificate data, so the loaded certificate can be disposed after creating the policy. Both trust policies enforce validity, server authentication usage and matching DNS or IP Subject Alternative Names; self-signed trust also requires the exact leaf certificate. `TlsServerName` changes the HTTPS URI identity while the SDK connects directly to the local bind address, without resolving that name to choose a destination. With no name, the certificate must match the effective connection IP. All requests and SSE reconnects share the policy. Trust failures propagate and stop the child without plaintext fallback or changes to system trust stores.

The [HTTPS connection example](server-start-00-https.md#connect-to-a-self-signed-endpoint) applies to external endpoints. `ServerTrust` cannot be combined with a caller-owned `HttpClient`; configure that client's TLS policy yourself. Migration from the removed environment-based `ConnectAsync()` requires reading application settings and passing the URI and optional key explicitly. Neither factory reads endpoint or key settings from the environment.

Keep PEM private keys and API keys out of source control and diagnostic attachments. Native command-line arguments can expose an API key to process listings. Binding a wildcard IP exposes the listener to other machines; the SDK's local connection does not limit that exposure. Default loopback binding avoids remote exposure.

## Startup and output

Single-model startup confirms health, the requested role, exactly one model, resident properties and SSE establishment before returning. Router startup discovers models and establishes SSE; presets need not be loaded. Select the intended entry by exact ID, since the router may also discover cache entries. `Model.LoadAsync` waits for SSE-driven resident properties. Cancellation after a successful factory return has no effect on ownership; bound later operations with their own tokens.

The startup deadline covers launch and all initialization stages. Native loading can need more than five minutes for large models; set a larger `StartupTimeout` or rely on a caller token with an infinite deadline. Cleanup completes before a failed factory returns, and its bounded waits can extend the startup deadline. Native HTTP `--timeout` is unrelated.

Capture startup output by setting `Output` before calling the factory; subscribing after it returns would miss launch errors. The callback receives exact stdout or stderr text without line delimiters, including blank lines; long lines arrive as fragments with `IsPartial`. Ordering is preserved within each stream, without a combined stdout/stderr order. Callbacks run serially in the background without a UI context, and exceptions are isolated. Return promptly and marshal UI work yourself. The default queue drops incoming notifications when its 1024 slots fill and reports loss counts through `System.Diagnostics.Trace`. Null capacity opts into unbounded buffering. Shutdown waits two seconds for the dispatcher; an already-running callback can finish later. Readiness never depends on native log wording or stream choice, including with `log-disable`.

For error capture without SDK wire dumps, use the README's output callback with an application-owned sink that redacts sensitive values and limits retention. Catch the factory exception and record its type and safe metadata such as `HttpRequestException.StatusCode`, the startup stage and endpoint. Avoid attaching raw exception bodies, process arguments, authorization headers or native output without reviewing them. The SDK drains output even with no callback and does not echo it automatically.

| Failure | Meaning and next step |
| --- | --- |
| `ArgumentException` | Invalid settings or conflicts; correct them before retrying |
| `IOException`, `FileNotFoundException` | Missing files, inaccessible paths or failed response streams; check paths and permissions |
| `Win32Exception` | The OS could not launch the executable; check execute permission and native dependencies |
| `InvalidOperationException` | Occupied port, unverifiable socket ownership, wrong role, invalid readiness or child exit; examine safe metadata and restricted native output |
| `HttpRequestException` | Authentication, TLS or protocol failure; HTTP errors retain status codes |
| `JsonException` | Malformed or incompatible response; verify the native build |
| `TimeoutException` | Startup budget expired; check model load progress, resource limits and stage before increasing the budget |
| `OperationCanceledException` | Startup token canceled; rollback is already complete |

An occupied endpoint is rejected without terminating its host. Port reservation cannot eliminate all races, so the SDK verifies the connected socket belongs to its child before sending credentials. Windows uses TCP ownership information; Linux uses `/proc` socket information. Run as an ordinary user. Restricted process/socket visibility, execute permissions or container policies can prevent ownership verification; startup fails with a diagnostic rather than sending credentials to an unverified endpoint. Do not grant elevation as a routine workaround.

## Disposal and host shutdown

| Acquisition | Ownership and disposal |
| --- | --- |
| `ConnectAsync` | The external host owns the process; client disposal cancels SDK work and releases SDK-owned resources |
| Successful `StartAsync` | The returned server owns its child; disposal also stops that child and cleans up its pipes |
| Failed `StartAsync` after spawn | The factory completes rollback through the same owner before throwing |

Keep the owner around for the application scope using `await using`, as in the README. Disposing a model adapter does not stop the server. `Dispose()` initiates shutdown; `DisposeAsync()` waits for the shared shutdown task. During host shutdown, await disposal even if synchronous disposal has already been requested:

```csharp
server.Dispose();
await server.DisposeAsync();
```

Normal cleanup attempts a graceful termination signal on Linux when a retained process descriptor is available, waits up to five seconds, then force-stops the owned tree if needed and waits up to ten seconds for root exit. Windows uses forced tree termination, and failed starts use immediate tree termination. A router must stop its workers on graceful exit; forced tree termination covers resident workers while the root is alive. Pipe drain and output dispatch each have a two-second budget. Await cleanup before reusing the port; cleanup failures propagate through awaited disposal.

Unexpected child exit or pipe failure cancels SDK work and initiates the same cleanup path. There is no automatic restart. Establish a new owner after diagnosing the cause. Host crashes and force-kills can bypass managed disposal; applications needing supervision across abrupt host exit must provide it separately.

## Running verification

Run the offline solution build, full unit suite and `ChatHarness` filter first, using the [Phase 6 commands](server-start-06-verification.md#3-run-verification-in-order). Native tests are opt-in and never require changes to existing endpoint profiles:

```powershell
$env:LLAMA_SERVER_START_MODEL = 'D:\Models\chat.gguf'
$env:LLAMA_SERVER_START_DIR = 'C:\llama'
dotnet test tests/IntegrationTests/IntegrationTests.csproj --no-restore --filter "TestCategory=ServerStartLive" --logger "trx;LogFileName=server-start-live.trx"
```

Choose a small trusted chat model with at least 4096 context tokens. Omit `LLAMA_SERVER_START_DIR` to use `PATH`. Missing required settings mark rows inconclusive; configured missing files, incompatible builds and timeouts fail. `LLAMA_SERVER_START_PROJECTOR` opts into a matched projector row, and `LLAMA_SERVER_START_NO_TLS_DIR` selects a separately confirmed non-TLS build for rejection rows. Each optional omission is reported separately and never counted as a pass.

Tests create fresh presets and certificates in temporary paths containing spaces, use offline mode and distinct candidate loopback ports, retain root and worker identities before shutdown, and assert bounded exit and port release. Fallback cleanup touches only test-launched trees and still records a leak as failure. Stored diagnostics contain build, platform, counts and cleanup evidence; native output, user files, credentials and PEM contents are withheld. See the [actual verification record](server-start-verification.md) before claiming platform or build support.
