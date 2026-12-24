# Starting and owning llama-server from .NET

**Implementation plan** · Target library [LLamaServerClient](../src/LLamaServerClient/LLamaServerClient.csproj) · .NET 10

Give applications a single operation that starts a local llama-server, waits for a usable SDK connection and transfers responsibility for the child to the returned `LLamaServer`. The application keeps that instance for as long as it needs the server. An existing endpoint remains accessible through `ConnectAsync` with its current ownership rules.

**Breaking change** — [Phase 0](server-start-00-https.md) removes the environment-based `ConnectAsync` overload. Applications pass a URI or `ConnectionParameters` explicitly. The phase includes [connection](server-start-00-https.md#connect-to-a-self-signed-endpoint) and [startup](server-start-00-https.md#start-a-server-with-a-self-signed-certificate) examples for HTTPS.

## Caller experience

Both overloads accept a concrete parameter type that inherits `ContextSize` and all seven sampling properties from `ServerParameters`. Callers set these directly in either object initializer. The first example uses an executable on `PATH` and sets the temperature for one model.

```csharp
using LLamaServerClient;

await using LLamaServer server = await LLamaServer.StartAsync(
    new ModelParameters
    {
        Model = "./models/chat.gguf",
        ContextSize = 8192,
        Temperature = 0.7f,
        Output = line => Console.WriteLine($"[{line.Stream}] {line.Text}"),
        AdditionalProperties = { ["n-gpu-layers"] = 32, ["no-webui"] = true }
    },
    cancellationToken);

Model model = server.Models.Single();
Console.WriteLine($"{model.Id} is {model.Status} at {server.BaseUri}");
```

The second example sets the same temperature for every model the router launches. It leaves `ContextSize` and the other sampling settings unspecified so each preset can supply its own values. The application chooses when to load the `local-chat` entry.

```csharp
using LLamaServerClient;

await using LLamaServer router = await LLamaServer.StartAsync(
    new RouterParameters
    {
        Path = "./bin",
        Port = 62889,
        ModelsPreset = "./models/presets.ini",
        ModelsMax = 1,
        Temperature = 0.7f,
        StartupTimeout = TimeSpan.FromMinutes(10)
    },
    cancellationToken);

Model selected = router.Models.Single(m => m.Id == "local-chat");
await selected.LoadAsync(cancellationToken);
```

Both examples assume an application-supplied `CancellationToken cancellationToken`. Canceling it after a successful start has no effect on server ownership. Pass a token separately to individual operations as shown.

## Delivery sequence

Implement the phases in order. Each file specifies what to change, how to test it and what must be true before proceeding. Build the cleanup path before exposing the factories. Release the public types and factories together after phase 6.

| Phase | Deliverable | Evidence required to proceed |
| --- | --- | --- |
| [0. HTTPS and certificate trust](server-start-00-https.md) | Explicit connection settings and a shared transport for system, private CA and self-signed trust | Real loopback TLS handshakes, authentication, streaming and ownership tests without llama-server |
| [1. Public contract and settings](server-start-01-parameters.md) | Two parameter types, shared settings, output contract and validation | Both modes express every requested setting with tested defaults |
| [2. Executable and arguments](server-start-02-command-line.md) | A snapshot that fully determines the executable, argument tokens and client URI | Exact argument vectors, conflict and quoting tests, no process required |
| [3. Child process and output](server-start-03-process.md) | A private process owner, concurrent pipe readers and bounded shutdown | A real test child proves output, exit and cleanup behavior without llama.cpp |
| [4. Server lifetime](server-start-04-lifetime.md) | A single cleanup path for startup failure, disposal and unexpected exit | Ownership, races, cancellation and external connections covered by regression tests |
| [5. Start and connect](server-start-05-startup.md) | Both `StartAsync` overloads, readiness checks and a safe return to the caller | Deterministic startup tests plus end-to-end runs against the test child |
| [6. Live verification and documentation](server-start-06-verification.md) | Opt-in llama-server tests, application examples and release checks | Both modes over HTTP and HTTPS, worker cleanup and explicit URI compatibility verified |

## Lifetime contract

| How the client was obtained | Who stops the process? | What does disposal do? |
| --- | --- | --- |
| Either public `ConnectAsync` overload | The external host | Cancels SDK work and releases owned client resources. A supplied `HttpClient` remains caller-owned. |
| Either successful `StartAsync` overload | The returned `LLamaServer` | Cancels SDK work, stops its own child and cleans up output and transport resources. |
| `StartAsync` fails after spawning | The factory, through the same owner | Completes rollback before the failure reaches the caller. There is no instance for the caller to dispose. |

Preserve the SDK's existing distinction between `Dispose()`, which initiates shutdown, and `DisposeAsync()`, which waits for it. Use `await using` or await disposal during application shutdown, especially before reusing the port or exiting the host. Disposing a model adapter does not end the server lifetime.

## Design decisions

- Share the [certificate trust policy](server-start-00-https.md) across external connections and owned launches. HTTPS authenticates the server. An optional API key authenticates requests independently.
- Use the [shared parameter hierarchy](server-start-01-parameters.md) with two strongly typed `StartAsync` overloads. Define common defaults, validation and CLI mappings once. `ModelParameters` adds only `Model` and `Projector`. `RouterParameters` adds only `ModelsPreset` and `ModelsMax`.
- Keep `AdditionalProperties` separate from typed values so conflicting options can be diagnosed before launch.
- Register one optional output callback in the parameters. An event subscribed after `await StartAsync` misses startup and cannot report a failed launch. The default queue protects the server from a slow consumer. [Phase 3](server-start-03-process.md) describes overflow reporting and how to opt into unbounded buffering.
- Preserve router preset settings when the caller leaves context or sampling unspecified. Explicit `ContextSize = 0` requests the full model context. Phase 1 defines how to tell the two cases apart.
- Confirm single-model readiness through model properties. The supplied llama.cpp revision omits `status` from single-model listings and replays the latest SSE notification. [Phase 5](server-start-05-startup.md) covers both behaviors so a caller can issue a request immediately.
- Reuse the SDK's discovery, model objects, server-sent events (SSE) and shutdown task. Keep process handles private. No automatic download, installation, restart, service registration or changes to llama.cpp are needed.
- Verify the local connection belongs to the child before sending credentials. The main portability risk is access to socket ownership information on each target OS. Validate this early with the test executable in [phase 5](server-start-05-startup.md).
- Scope ownership to normal application disposal and failed starts. A host crash or force-kill can bypass managed cleanup. Applications needing supervision across host crashes should account for that separately.

## Source baseline

The plan follows SDK revision `54e941a` and the supplied llama.cpp checkout at `7b923e60a`. Source paths below are relative to their respective repositories.

- In the SDK, [LLamaServer.cs](../src/LLamaServerClient/LLamaServer.cs) defines initialization and shutdown. [LLamaServer.Events.cs](../src/LLamaServerClient/LLamaServer.Events.cs) owns SSE recovery and reconciliation. [RestClient.cs](../src/LLamaServerClient/RestClient.cs) owns request authentication and HTTP client disposal.
- In llama.cpp, `tools/server/README.md` documents the CLI, health responses and router presets. `common/arg.cpp` implements argument parsing. `tools/server/server.cpp` determines the role and starts listeners. `tools/server/server-http.cpp` controls readiness and authentication. `tools/server/server-models.cpp` applies router arguments and starts workers. Recheck those files when changing the supported build.
