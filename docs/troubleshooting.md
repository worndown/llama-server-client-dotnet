# Diagnose startup and request failures

Use these checks when startup, connection, loading, or inference fails. You need
the endpoint or managed launch settings and the exact model ID you selected.
Confirm the same native binary and model work with their required mode and
template. Start with a small text request before adding tools or media, and use
bounded cancellation tokens so a stalled operation does not block your application.

## Bound an operation

Replace the endpoint and `local-chat` with your running server and exact model ID.
This complete example bounds connection and loading, then inspects health. A health
failure is returned as a result rather than thrown, including cancellation:

<!-- example: troubleshooting-health -->
```csharp
using LLamaServerClient;
using LLamaServerClient.Server;

using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(120));
try
{
    await using LLamaServer server = await LLamaServer.ConnectAsync(
        new Uri("http://localhost:8080/"), cancellationToken: timeout.Token);
    Model model = server.Models.Single(candidate => candidate.Id == "local-chat");
    await model.LoadAsync(timeout.Token);
    CheckHealthResult health = await server.CheckHealthAsync(timeout.Token);
    Console.WriteLine(health.Success ? "Healthy" : $"{health.Code}: {health.Message}");
}
catch (HttpRequestException error)
{
    Console.WriteLine($"HTTP status: {error.StatusCode}; {error.Message}");
}
catch (OperationCanceledException) when (timeout.IsCancellationRequested)
{
    Console.WriteLine("The operation exceeded its deadline.");
}
```

`HttpRequestException.StatusCode` preserves unsuccessful HTTP responses. A null
status can indicate a transport failure; inspect the exception and inner exception
for the cause. `CheckHealthAsync` returns `Success`, optional `Code`, and `Message`;
healthy transport alone does not prove a selected model can serve your requested
feature. Do not treat a failed or canceled probe as a successful health check.

## Choose the next action

| Symptom | Action |
|---|---|
| Executable or GGUF missing | Check `Path`, installed files, working directory, and execute permissions. The client installs neither dependency. |
| Startup port occupied | Choose an available `Port` or connect to the existing host. Startup does not evict it. |
| Startup timeout or child exit | Capture `Output`, inspect native model/backend errors, reduce resource demand, and increase `StartupTimeout` only for an expected long load. |
| Managed startup on macOS | Host llama-server separately and use `ConnectAsync`; managed startup supports Windows/Linux. |
| Connection refused or wrong endpoint | Confirm the host is running and include its port and API prefix in the base URI. |
| HTTP 401 | Supply the application's correct API key; TLS trust does not authenticate requests. |
| HTTPS validation failure | Check certificate validity and hostname; configure an explicit private certificate policy in [connecting](connecting.md). |
| Model ID not found | Enumerate `Models`, use an exact ID, and confirm the native host has registered it. |
| Model not resident | Call `LoadAsync` before inference; discovery does not load router models. |
| Model downloading or incomplete | Finish native installation before loading; inspect server download errors. |
| Unsupported media | Check loaded `InputModalities`, matching projector, MIME type, and nonempty bytes. |
| Interface embedding returns multiple vectors | Configure native pooling; use `EmbedAsync` if you need per-token output. |
| HTTP 400 for tools or JSON | Check template support and requested combination; try each feature separately. |
| Input exceeds context | Shorten history or media, or increase the native worker's context within model and memory limits. |
| Cancellation | Check the caller token and custom `HttpClient.Timeout`; canceling a wait may leave native work in progress. |
| Terminal connection failure | Dispose the failed client and create a new connection after correcting the cause. |

## Recover and dispose

Pass tokens separately to startup, loading, and inference. A startup token canceled
after success does not stop a managed server. Failed startup completes cleanup
before throwing; a managed child that exits unexpectedly is not automatically
restarted. Await disposal before launching another owner on the same port.

Keep diagnostics focused on the native build, model ID, request feature, status,
and useful exception details. Choose output sinks appropriate for data your
application processes. Background output and event callbacks should return promptly;
marshal UI changes to the application's UI context.

[README](../README.md) · [Startup](server-start.md) · [Models](models.md) · [Contributing](contributing.md)
