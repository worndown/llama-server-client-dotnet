# Rerank text and image results

Score candidate documents against a query with an installed reranking model.
Install `LLamaServer.Client` and configure the native worker with `--reranking`
or `--embedding --pooling rank`. For image inputs, also configure a compatible
multimodal reranker, matching projector (`--mmproj`), and rerank template. A chat
or ordinary embedding model is not interchangeable with a reranker.

## Rank documents against a query

Replace the endpoint and `local-rerank` with your server and exact discovered
reranker ID. This complete setup loads the model and scores a small document batch:

<!-- example: reranking-text -->
```csharp
using LLamaServerClient;
using LLamaServerClient.Reranking;
using LLamaServerClient.Server;

await using LLamaServer server = await LLamaServer.ConnectAsync(
    new Uri("http://localhost:8080/"));
using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
RerankerModel model = server.Models.OfType<RerankerModel>()
    .Single(candidate => candidate.Id == "local-rerank");
if (model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
    await model.LoadAsync(timeout.Token);
string[] documents = ["Basil grows well in a sunny pot.", "A bicycle needs inflated tires."];
RerankingResponse response = await model.RerankAsync(
    "How can I grow herbs?", documents, timeout.Token);
foreach (RerankingResult result in response.Results)
    Console.WriteLine($"{result.RelevanceScore}: {documents[result.Index]}");
```

Results arrive in descending score order, preserving ties. `Index` refers to the
original input document order, not the rank position. Keep your document batch
to retrieve text or images because results contain only indices and scores.
Scores are model values, not probabilities, and need not lie between zero and
one. Compare them within the same model and query; do not assume a fixed quality
threshold across models. Finite native failure sentinel scores are preserved.

## Limit returned results

Append this to [Rank documents against a query](#rank-documents-against-a-query):

<!-- example: reranking-limit setup: reranking-text -->
```csharp
RerankingRequest request = new(
    RerankingContent.Text("How can I grow herbs?"),
    documents.Select(RerankingContent.Text)) { TopN = 1 };
RerankingResponse best = await model.RerankAsync(request, timeout.Token);
Console.WriteLine($"Returned: {best.Results.Count}; tokens: {best.Usage.TotalTokens}");
```

Null `TopN` retains the native default of all documents. Zero requests no results;
values above the document count are accepted. The server still scores every
query/document pair, so the limit does not reduce token usage. The client does
not truncate documents. Ensure each formatted pair fits the native model's input
limits; bidirectional encoder rerankers also need an adequate `--ubatch-size`.

## Rerank images

Append this independently to [Rank documents against a query](#rank-documents-against-a-query),
selecting a compatible multimodal reranker in that setup. Replace `flower.png`
and `bicycle.png` with existing supported images. Both the query and documents
can contain images, text, or text plus images:

<!-- example: reranking-images setup: reranking-text -->
```csharp
byte[] flower = await File.ReadAllBytesAsync("flower.png", timeout.Token);
byte[] bicycle = await File.ReadAllBytesAsync("bicycle.png", timeout.Token);
RerankingRequest images = new(
    RerankingContent.Image(flower, "Find a similar flower."),
    [RerankingContent.Text("A flower in a garden."),
     RerankingContent.Image(flower, "A garden flower."),
     RerankingContent.Image(bicycle, "A bicycle.")]) { TopN = 2 };
RerankingResponse ranked = await model.RerankAsync(images, timeout.Token);
foreach (RerankingResult result in ranked.Results)
    Console.WriteLine($"Document {result.Index}: {result.RelevanceScore}");
```

Image payloads must be nonempty. `RerankingContent.FromImages` accepts multiple
images in order with optional text. Each content item puts its text before all
images; arbitrary text/image interleaving is unsupported. Avoid the current
literal media marker in text on either side of an image-bearing pair. Audio and
video reranking are unsupported.

The server handles image decoding, projector compatibility, and pair formatting.
Check model modalities after loading, pass cancellation tokens to bound requests,
and keep the owning server alive through all operations. Disposing an external
connection leaves its host running; disposing a managed server stops its child.

[README](../README.md) · [Models](models.md) · [Embeddings](embeddings.md) · [Troubleshooting](troubleshooting.md)
