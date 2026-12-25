# Start a local server

Start and own llama-server from a Windows or Linux application. Install a native
binary and local GGUF first; see [getting started](getting-started.md). Use a
native build supporting the options and model you choose. Set `Path` to the
executable directory, or omit it to search `PATH`.

## Start one model

Replace the executable directory and GGUF path with your local files. This
complete example configures a small context and disables native downloads:

<!-- example: server-start-model -->
```csharp
using LLamaServerClient.Server;

await using LLamaServer server = await LLamaServer.StartAsync(
    new ModelParameters
    {
        Path = "./bin",
        Model = "./models/chat.gguf",
        ContextSize = 4096,
        Temperature = 0.7f,
        StartupTimeout = TimeSpan.FromMinutes(10),
        AdditionalProperties = { ["offline"] = true, ["n-gpu-layers"] = 32 }
    });
Console.WriteLine($"Ready at {server.BaseUri}: {server.Models.Single().Id}");
```

A single-model start returns ready for inference. To launch a multimodal model,
also set `Projector` to its matching local projector GGUF. Model and projector
compatibility remains the native server's responsibility.

## Start a router

Save this as `./models/presets.ini`. Replace the GGUF path with an installed chat
model. Paths inside the INI resolve against the application's working directory,
as do the executable, preset, model, projector, and certificate paths supplied
to the library.

```ini
version = 1

[local-chat]
model = ./models/chat.gguf
ctx-size = 4096
load-on-startup = false
```

Discovery returns registered models without making them resident. Select the
matching preset ID and explicitly load it:

<!-- example: server-start-router -->
```csharp
using LLamaServerClient;
using LLamaServerClient.Server;

await using LLamaServer router = await LLamaServer.StartAsync(
    new RouterParameters
    {
        Path = "./bin",
        Port = 62889,
        ModelsPreset = "./models/presets.ini",
        ModelsMax = 1,
        AdditionalProperties = { ["offline"] = true }
    });
using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
Model model = router.Models.Single(m => m.Id == "local-chat");
await model.LoadAsync(timeout.Token);
Console.WriteLine($"{model.Id}: {model.Status}");
```

## Configure common options

| Setting | Default and effect |
|---|---|
| `Host`, `Port` | `127.0.0.1`, `62888`; choose an available fixed port. |
| `ContextSize` | Single model: `0` for full context. Router: omitted unless assigned. |
| Sampling options | Null preserves native defaults or each preset's values. |
| `ModelsMax` | Router: `1`; `0` permits unlimited resident models. |
| `StartupTimeout` | Five minutes for launch and initialization. |
| `Verbosity` | `3`. |
| `ApiKey`, TLS | No key; HTTP unless both PEM file paths are assigned. |

Router sampling settings and an explicitly assigned context size override every
worker's preset. Use typed properties for supported options. Additional options
use long names without leading dashes: true emits a switch, false omits it,
and strings are individual argument values without shell quoting. Conflicting
aliases fail before launch. Inherited native configuration environment variables
are removed from the child; supply desired options explicitly. Native `config.ini`
files can still apply.

For HTTPS, set `SslKeyFile` and `SslCertFile`; optionally set `TlsServerName` to
the certificate's DNS identity. See [HTTPS trust](connecting.md#trust-a-private-certificate)
for the same `ServerTrust` policy used by launch settings.

## Capture output and shut down

This complete example uses the same local GGUF placeholder:

<!-- example: server-start-output -->
```csharp
using LLamaServerClient.Server;

await using LLamaServer server = await LLamaServer.StartAsync(
    new ModelParameters
    {
        Model = "./models/chat.gguf",
        Output = line => Console.WriteLine($"[{line.Stream}] {line.Text}")
    });
Console.WriteLine("Server ready; leaving this scope stops it.");
```

Callbacks run on a background thread; return promptly and marshal UI access
yourself. Output can be dropped if the consumer falls behind. Without a callback,
output is discarded. Startup failures and cancellation finish process cleanup
before throwing. `await using` waits for shutdown; there is no automatic restart.
macOS managed startup is unsupported. Connections work on Windows, Linux, and
macOS; native feature compatibility depends on your build and model.

[README](../README.md) · [Connecting](connecting.md) · [Models](models.md) · [Troubleshooting](troubleshooting.md)
