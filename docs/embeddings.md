# Generate text and multimodal embeddings

Create vectors for search or comparison with an installed embedding model.
Install `LLamaServer.Client` and configure the native worker in embedding mode
(`--embedding` or `--embeddings`). Choose a pooling mode appropriate to your
application. Multimodal inputs also need matching model, projector, and native
media support; a text embedding model cannot embed images just because the
client accepts image parts.

## Embed text and batches

Replace the endpoint and `local-embed` with an exact discovered embedding model ID.
This complete setup explicitly loads a nonresident model and embeds one text:

<!-- example: embeddings-text -->
```csharp
using LLamaServerClient;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Extensions;
using LLamaServerClient.Server;
using Microsoft.Extensions.AI;

await using LLamaServer server = await LLamaServer.ConnectAsync(
    new Uri("http://localhost:8080/"));
using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
EmbeddingModel model = server.Models.OfType<EmbeddingModel>()
    .Single(candidate => candidate.Id == "local-embed");
if (model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
    await model.LoadAsync(timeout.Token);
EmbeddingResponse response = await model.EmbedAsync("A sunny garden.", timeout.Token);
foreach (EmbeddingResult result in response.Results)
    foreach (ReadOnlyMemory<float> vector in result.Vectors)
        Console.WriteLine($"Input {result.Index}: {vector.Length} dimensions");
```

Append this to [Embed text and batches](#embed-text-and-batches) for multiple inputs:

<!-- example: embeddings-batch setup: embeddings-text -->
```csharp
EmbeddingResponse batch = await model.EmbedAsync(
    new[] { "A sunny garden.", "A rainy afternoon." }, timeout.Token);
Console.WriteLine($"Results: {batch.Results.Count}");
```

Each nonempty text produces one `Results` entry with its original zero-based
index. Results follow input order. `Vectors` contains one vector for pooled
output and every returned per-token vector for unpooled output. The native API
preserves these vectors without adding pooling, truncation, or local normalization.

## Compose multimodal input

Append this independently to [Embed text and batches](#embed-text-and-batches),
selecting a multimodal embedding model in that setup. Replace `image.png` with
an existing image supported by that model and its projector.

<!-- example: embeddings-image setup: embeddings-text -->
```csharp
byte[] image = await File.ReadAllBytesAsync("image.png", timeout.Token);
EmbeddingContent content = EmbeddingContent.FromParts(
    EmbeddingPart.Text("A flower in this garden: "),
    EmbeddingPart.Image(image),
    EmbeddingPart.Text(" beside a stone path."));
EmbeddingResponse multimodal = await model.EmbedAsync(
    new EmbeddingRequest([content]), timeout.Token);
Console.WriteLine(multimodal.Results.Single().Vectors.Count);
```

Parts retain their order. Text-only parts concatenate without inserted separators.
Media-only content and multiple media parts are also supported by the native API
when the model accepts every used modality. Use `EmbeddingPart.Audio` or `Video`
with compatible models. Media bytes must be nonempty; avoid the model's literal
media marker in multimodal text. The server decodes the supplied bytes.

## Control normalization

Append this independently to [Embed text and batches](#embed-text-and-batches):

<!-- example: embeddings-normalization setup: embeddings-text -->
```csharp
EmbeddingRequest request = new([EmbeddingContent.Text("A sunny garden.")])
    { Normalization = 2 };
EmbeddingResponse normalized = await model.EmbedAsync(request, timeout.Token);
Console.WriteLine(normalized.Results.Single().Vectors.Single().Length);
```

`Normalization = 2` requests server L2 normalization; `-1` disables it. Null retains
the server default. Pooling is a server setting, independent of normalization;
the single-vector read above requires pooled output.

## Use the standard text interface

Append this independently to [Embed text and batches](#embed-text-and-batches).
The model must return exactly one pooled vector per input:

<!-- example: embeddings-interface setup: embeddings-text -->
```csharp
IEmbeddingGenerator<string, Embedding<float>> generator = model;
GeneratedEmbeddings<Embedding<float>> vectors = await generator.GenerateAsync(
    ["A sunny garden.", "A rainy afternoon."], cancellationToken: timeout.Token);
Console.WriteLine(vectors[0].Vector.Length);
```

For a model trained for Matryoshka prefix reduction, append this independently
to [Embed text and batches](#embed-text-and-batches). Choose a positive count
no larger than native dimensions; `256` is an example for a suitable model:

<!-- example: embeddings-dimensions setup: embeddings-text -->
```csharp
IEmbeddingGenerator<string, Embedding<float>> reducedGenerator = model;
GeneratedEmbeddings<Embedding<float>> reduced = await reducedGenerator.GenerateAsync(
    ["A sunny garden."], new EmbeddingGenerationOptions { Dimensions = 256 }, timeout.Token);
Console.WriteLine(reduced[0].Vector.Length);
```

The adapter takes that prefix and L2-normalizes it locally; suitability is not detected. Standard
options also expose the `Normalization` extension property. The interface accepts
text only. Keep the server alive, bound operations with tokens, and await disposal.

[README](../README.md) · [Models](models.md) · [AI interfaces](microsoft-extensions-ai.md) · [Reranking](reranking.md)
