# LLamaServerClient

A .NET 10 client for llama-server model discovery, metadata, health checks, load/unload operations, and native embedding requests. Model subclasses identify chat completion, embedding, and reranking models; chat completion and reranking request APIs are not implemented yet.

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

Select an `EmbeddingModel` and explicitly load it before using the native POST `/embedding` endpoint:

```csharp
EmbeddingModel embeddingModel = server.Models.OfType<EmbeddingModel>()
    .Single(candidate => candidate.Id == "my-embedding-model");
using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
await embeddingModel.LoadAsync(timeout.Token);

EmbeddingResponse single = await embeddingModel.EmbedAsync("The quick brown fox", timeout.Token);
EmbeddingResponse batch = await embeddingModel.EmbedAsync(
    new[] { "The quick brown fox", "A quiet morning" }, timeout.Token);
```

Each input produces one result. `Results` is a read-only snapshot ordered by zero-based input `Index`; `Vectors` preserves the server's nested output. Pooled output contains one vector per result. With server pooling disabled, a result retains every per-token vector, and the client does not pool, truncate, or normalize it:

```csharp
foreach (EmbeddingResult result in batch.Results)
{
    foreach (ReadOnlyMemory<float> vector in result.Vectors)
    {
        Console.WriteLine($"Input {result.Index}: [{string.Join(", ", vector.ToArray())}]");
    }
}
```

Use `EmbeddingRequest` to combine text, media-only inputs, and ordered text/media parts in a batch. Media factories accept bytes and copy them; the server decodes the payloads. This example requires an embedding model with image input support:

```csharp
byte[] firstImage = await File.ReadAllBytesAsync("first.png", timeout.Token);
byte[] secondImage = await File.ReadAllBytesAsync("second.png", timeout.Token);
EmbeddingRequest request = new([
    EmbeddingContent.Text("The quick brown fox"),
    EmbeddingContent.FromParts(
        EmbeddingPart.Text("Compare these images: "),
        EmbeddingPart.Image(firstImage),
        EmbeddingPart.Text(" and "),
        EmbeddingPart.Image(secondImage)),
    EmbeddingContent.FromParts(EmbeddingPart.Image(secondImage))
]) { Normalization = -1 };

EmbeddingResponse mixed = await embeddingModel.EmbedAsync(request, timeout.Token);
```

`EmbeddingPart.Audio(bytes)` and `EmbeddingPart.Video(bytes)` use the same ordered composition for models that support those inputs. Text-only parts concatenate without inserting separators, and all supplied text and whitespace are preserved. Media inputs require a nonempty current `MediaMarker`; multimodal text must not contain that literal marker. The client uses the model's current `InputModalities` and marker when the request runs, and unsupported inputs fail before HTTP. Files, streams, URLs, and pre-encoded base64 are not input types; read media bytes before creating a part.

`Normalization` maps to the server's `embd_normalize` option. Omit it to keep the server's configured default, normally L2 normalization; `-1` disables normalization and `2` requests L2 normalization. Values below `-1` are rejected; `0`, `1`, and integers greater than `2` are also accepted and passed unchanged. Pooling remains a server setting.

Embedding requests share the model's semaphore with load/unload operations. `Loaded` and `Sleeping` models require properties initialized for their current residency; embedding does not load a model automatically. A sleeping model may wake through server inference, and status continues to follow server events. Cancellation, model removal, terminal event failures, and shutdown interrupt active and queued requests. Malformed responses, missing or duplicate indices, empty vectors, nonfinite values, and inconsistent dimensions throw `JsonException`.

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

`Models` is a read-only membership snapshot kept synchronized through SSE notifications and reconciliation after subscription and reconnects. Reload events, unknown-model lifecycle events, download completion or failure hints, and malformed events trigger discovery automatically. Retained models keep their instances; removed instances become `Unknown` and their active, queued, and future model operations fail with `InvalidOperationException`. Rediscovery of a removed ID creates a new instance. Newly discovered loaded models report `Loading` until their properties are refreshed.

`ModelsChanged` reports only additions and removals, after publishing the updated snapshot. Its payload collections are read-only. Subscribe before reading `Models`, as shown above, because notifications are not replayed. Initial enumeration, metadata changes, load/unload transitions, unchanged snapshots, and disposal do not raise the event. Handlers run sequentially on the background event-processing task; return promptly and marshal UI work yourself. Each subscriber's exception is traced without stopping processing or other subscribers.

Event processing retries transient failures and reconciles model states and registry membership. Terminal failures propagate to model operations; reconnect to resume after one. `CheckHealthAsync` returns failed results for request errors and cancellation. Use `await using` to wait for shutdown and resource cleanup; a supplied `HttpClient` remains owned by the caller. See the [embedding implementation plan](docs/embedding-implementation-plan.md) for the native embedding contract and validation coverage.

Build the library with `dotnet build src/LLamaServerClient/LLamaServerClient.csproj`. Builds produce XML API documentation alongside the assembly.

Run the unit suite with `dotnet test tests/UnitTests/UnitTests.csproj`. Embedding integration smoke tests use a running server and explicitly configured, already installed models; they do not download or register models. Set `LLAMA_SERVER_ENDPOINT` and the optional `LLAMA_SERVER_API_KEY`, then configure the cases to run:

| Environment variable | Smoke coverage |
|---|---|
| `LLAMA_SERVER_EMBEDDING_MODEL` | Exact discovered model ID for single text and a text batch. |
| `LLAMA_SERVER_UNPOOLED_EMBEDDING_MODEL` | Exact discovered model ID configured with pooling disabled (`--pooling none`), preserving multiple per-token vectors. |
| `LLAMA_SERVER_MULTIMODAL_EMBEDDING_MODEL` | Exact discovered model ID supporting the supplied media and text. |
| `LLAMA_SERVER_EMBEDDING_IMAGE` | Path to an image file for mixed text/image and media-only inputs. |
| `LLAMA_SERVER_EMBEDDING_AUDIO` | Path to an audio file for mixed text/audio and media-only inputs. |
| `LLAMA_SERVER_EMBEDDING_VIDEO` | Path to a video file for mixed text/video and media-only inputs. |

Run `dotnet test tests/IntegrationTests/IntegrationTests.csproj --filter TestCategory=EmbeddingSmoke`. Cases with missing configuration are inconclusive; configured cases fail if the model is unavailable, still downloading, or incompatible. Tests explicitly load the selected models and leave their residency under server control.
