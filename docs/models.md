# Discover, load, and unload models

Select an installed model from a running server's registry, then manage its
residency. You need `LLamaServer.Client` and a server configured with the models
you want to use. The client does not download or register models. For a local
router preset, see [server startup](server-start.md#start-a-router).

## Discover models

Replace the endpoint below with your server. This complete setup prints exact
IDs, current status, and supported input and output modalities:

<!-- example: models-discover -->
```csharp
using LLamaServerClient;
using LLamaServerClient.Server;

await using LLamaServer server = await LLamaServer.ConnectAsync(
    new Uri("http://localhost:8080/"));
using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
foreach (Model candidate in server.Models)
    Console.WriteLine($"{candidate.Id}: {candidate.Status}; " +
        $"in={candidate.InputModalities}, out={candidate.OutputModalities}");
```

`Models` is a read-only registry snapshot. Membership says that the server knows
the model; it does not say that the model occupies memory. `Loaded` and `Sleeping`
are resident states. `Unloaded` is nonresident; `Downloading` and `Incomplete`
need attention before use. Unknown native statuses appear as `Unknown`.

## Load a model

Append this to [Discover models](#discover-models), replacing `local-chat` with an
exact printed ID. IDs use case-sensitive matching. Choosing an adapter or sending
inference does not automatically load a nonresident model.

<!-- example: models-load setup: models-discover -->
```csharp
Model model = server.Models.Single(candidate => candidate.Id == "local-chat");
if (model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
    await model.LoadAsync(timeout.Token);
Console.WriteLine($"{model.Id}: {model.Capabilities}; context={model.ContextLength}");
```

`LoadAsync` completes when the model is loaded or sleeping with current properties.
It does not explicitly wake a sleeping model; inference may do that on the server.
A single-model managed start already returns ready. Use a bounded cancellation
token for router loading, especially with large models. Canceling the client wait
does not promise that the native host stopped loading.

## Inspect capabilities

Select `ChatCompletionModel`, `EmbeddingModel`, or `RerankerModel` from their
respective namespaces for inference. `InputModalities` reports text, image,
audio, and video support as flags. Chat `Capabilities` and `ReasoningEfforts`
help choose tool and reasoning features; the actual template and native build
must also support the requested operation.

Metadata such as `ContextLength`, `EmbeddingDimensions`, and sampling settings
can be unavailable until loading initializes properties. Recheck after loading
when making decisions that depend on resident configuration.

## Observe changes and loading progress

Append this to [Discover models](#discover-models). Subscribe before taking the
snapshot you intend to display because events are not replayed. Keep your
application running while it needs notifications.

<!-- example: models-events setup: models-discover -->
```csharp
server.ModelsChanged += (_, change) =>
{
    foreach (Model added in change.AddedModels)
        Console.WriteLine($"Added: {added.Id}");
    foreach (Model removed in change.RemovedModels)
        Console.WriteLine($"Removed: {removed.Id}");
};
server.ModelLoadingProgress += (_, progress) =>
    Console.WriteLine($"{progress.ModelId}: {progress.Current ?? progress.Stage} {progress.Value}");
Console.WriteLine($"Registered models: {server.Models.Count}");
```

`ModelsChanged` reports additions and removals after the updated snapshot is
published. Loading and unloading change residency without changing registry
membership, so they do not raise that event. Progress can describe loads started
by other clients and IDs not yet discovered; omitted fields remain null. Handlers
run in the background: return promptly and marshal UI updates yourself.

## Unload a model

Append this independently to [Discover models](#discover-models), using an exact
router ID. Unloading releases residency while keeping the registry entry available
for a future load:

<!-- example: models-unload setup: models-discover -->
```csharp
Model selected = server.Models.Single(candidate => candidate.Id == "local-chat");
await selected.UnloadAsync(timeout.Token);
Console.WriteLine($"{selected.Id}: {selected.Status}");
```

Keep the owning server alive for all model operations and await its disposal.

[README](../README.md) · [Chat](chat.md) · [Embeddings](embeddings.md) · [Reranking](reranking.md)
