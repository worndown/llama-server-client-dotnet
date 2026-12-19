# LLamaServerClient

A .NET 10 client for llama-server model discovery, metadata, health checks, and load/unload operations. Model subclasses identify chat completion, embedding, and reranking models; inference request APIs are not implemented yet.

Reference [LLamaServerClient.csproj](src/LLamaServerClient/LLamaServerClient.csproj) from your application and connect to a running llama-server:

```csharp
using LLamaServerClient;

await using LLamaServer server = await LLamaServer.ConnectAsync(
    new Uri("http://localhost:8080/"));

server.ModelsChanged += (_, change) =>
{
    foreach (Model added in change.AddedModels)
        Console.WriteLine($"Added: {added.Id}");
    foreach (Model removed in change.RemovedModels)
        Console.WriteLine($"Removed: {removed.Id}");
};

foreach (Model model in server.Models)
{
    Console.WriteLine($"{model.Id}: {model.Status}");
}

CheckHealthResult health = await server.CheckHealthAsync();
Console.WriteLine(health.Success ? "Healthy" : health.Message);
```

The parameterless `ConnectAsync()` reads `LLAMA_SERVER_ENDPOINT` and the optional `LLAMA_SERVER_API_KEY`. Explicit connections accept an API key, a caller-owned `HttpClient`, and cancellation. Connection initializes loaded and sleeping model properties and opens `/models/sse` before returning; a single-model server must list exactly one model.

In router mode, select a discovered model and manage its lifetime:

```csharp
Model selectedModel = server.Models.Single(candidate => candidate.Id == "my-model");
await selectedModel.LoadAsync();
await selectedModel.UnloadAsync();
```

Operations on a model run sequentially. Loading accepts `Loaded` or `Sleeping` with properties initialized for the current residency; it does not explicitly wake sleeping models. Loaded transitions require a property refresh, whose `is_sleeping` value determines the final resident status. Unloading accepts `Unloaded` or `Incomplete`, or the server's specific "model is not running" error. An incomplete download fails a pending load with `InvalidOperationException`. All operations still send and validate their HTTP response, including when a terminal status arrives early. Pass a cancellation token to bound an operation's wait.

Lifecycle events and model snapshots recognize `Loaded`, `Loading`, `Unloaded`, `Sleeping`, `Downloading`, and `Incomplete` without regard to case; unfamiliar statuses become `Unknown`. Sleeping status is published immediately and `IsSleeping` reflects it, while any needed property initialization continues. Sleeping models retain their metadata and settings. Loading, downloading, unloading, incomplete, and unknown transitions invalidate property readiness, and superseded refreshes cannot update the model or complete a load.

Subscribe to `ModelLoadingProgress` to handle loading progress directly:

```csharp
server.ModelLoadingProgress += (_, update) =>
{
    Console.WriteLine($"{update.ModelId}: {update.Current ?? update.Stage}, value={update.Value}");
};
```

Each immutable update contains the exact server `ModelId`, nullable `Stage`, `Current`, and `Value`, and a nullable read-only snapshot of `Stages`. Omitted fields remain null and values are preserved without rounding or clamping. Both `model_status` and `status_change` loading events are supported. Progress is observable for loading initiated by any client, including before a model is discovered. Missing or null progress still updates the model's loading status without raising this event.

Handlers run sequentially on the background event-processing task, outside locks and after updating a known model's status. Return promptly; each subscriber's exception is traced without stopping other subscribers or event processing. Notifications are live only, with no retained state, replay, throttling, or synthetic completion update. Discovery does not repeat buffered progress, and progress reaching `1.0` does not complete `LoadAsync`; a resident status and initialized properties are still required. The library does not write loading progress to standard output.

To forward updates to `IProgress<ModelLoadingProgressEventArgs>`, subscribe with an adapter:

```csharp
IProgress<ModelLoadingProgressEventArgs> progress =
    new Progress<ModelLoadingProgressEventArgs>(update =>
        Console.WriteLine($"{update.ModelId}: {update.Current ?? update.Stage}, value={update.Value}"));

EventHandler<ModelLoadingProgressEventArgs> forwardProgress = (_, update) => progress.Report(update);
server.ModelLoadingProgress += forwardProgress;
try
{
    await selectedModel.LoadAsync();
}
finally
{
    server.ModelLoadingProgress -= forwardProgress;
}
```

`Progress<T>` captures the synchronization context when it is constructed. UI callers should construct it on the UI thread and use its callback to update the UI. Handle exceptions inside that callback yourself: posted callbacks execute outside the server's subscriber exception handling. Other `IProgress<T>` implementations control their own dispatch behavior.

`Models` is a read-only membership snapshot kept synchronized through SSE notifications and reconciliation after subscription and reconnects. Reload events, unknown-model lifecycle events, download completion or failure hints, and malformed events trigger discovery automatically. Retained models keep their instances; removed instances become `Unknown` and their active, queued, and future load/unload operations fail with `InvalidOperationException`. Rediscovery of a removed ID creates a new instance. Newly discovered loaded models report `Loading` until their properties are refreshed.

`ModelsChanged` reports only additions and removals, after publishing the updated snapshot. Its payload collections are read-only. Subscribe before reading `Models`, as shown above, because notifications are not replayed. Initial enumeration, metadata changes, load/unload transitions, unchanged snapshots, and disposal do not raise the event. Handlers run sequentially on the background event-processing task; return promptly and marshal UI work yourself. Each subscriber's exception is traced without stopping processing or other subscribers.

Event processing retries transient failures and reconciles model states and registry membership. Terminal failures propagate to model operations; reconnect to resume after one. `CheckHealthAsync` returns failed results for request errors and cancellation. Use `await using` to wait for shutdown and resource cleanup; a supplied `HttpClient` remains owned by the caller. See [current review notes](docs/code-review.md) for remaining limitations.

Build the library with `dotnet build src/LLamaServerClient/LLamaServerClient.csproj`. Builds produce XML API documentation alongside the assembly.
