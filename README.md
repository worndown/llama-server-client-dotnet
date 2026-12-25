# LLamaServerClient

A .NET 10 client for llama-server model discovery, metadata, health checks, load/unload operations, chat completions, and native embedding and reranking requests. Chat completion implements `IChatClient`; streaming supports text, reasoning, function calls, usage, and metadata. Function execution belongs to the consuming application or function-invocation middleware.

Install the `LLamaServer.Client` NuGet package in a .NET 10 application:

```powershell
dotnet add package LLamaServer.Client
```

Windows, Linux, and macOS use the same `net10.0` package. Connecting to an existing server, model operations, chat, embeddings, and reranking are supported on all three platforms. Owned startup through either `StartAsync` overload supports Windows and Linux. On macOS, startup fails with an unsupported socket-ownership diagnostic before sending HTTP requests and cleans up its child process.

When working from source, you can also reference [LLamaServerClient.csproj](src/LLamaServerClient/LLamaServerClient.csproj). Public types continue to use `LLamaServerClient` and its subnamespaces. Connect to a running llama-server:

```csharp
using LLamaServerClient;
using LLamaServerClient.Server;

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

**Breaking change:** The environment-based `ConnectAsync()` overload has been removed. Pass a URI as above or a `ConnectionParameters` object. Applications using `LLAMA_SERVER_ENDPOINT` and `LLAMA_SERVER_API_KEY` must read those settings themselves and pass them explicitly. The URI overload retains its `baseUri`, `apiKey`, `httClient`, and `cancellationToken` named arguments. A null API key adds no SDK bearer credential.

To start and own a local llama-server, install a compatible native binary and a trusted local GGUF first. Put the executable on `PATH`, or set `Path` to its directory. The SDK does not download or install either dependency. Both examples below assume an application-supplied `CancellationToken cancellationToken`:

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

`StartAsync(ModelParameters)` returns with one resident model, initialized properties and an established event stream. A chat model can handle a request immediately. The returned server owns the child until disposal. Keep it in the application's scope and use `await using` to wait for shutdown before reusing its port.

The same inherited `Temperature` property applies to every model the router launches. Leaving `ContextSize` and the other sampling settings unassigned preserves each preset's values. Select the desired model by its exact ID and load it when needed:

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

Defaults are IPv4 loopback (`127.0.0.1`), port `62888`, verbosity `3`, a five-minute startup deadline, no API key or TLS, and at most one resident router model. A single-model launch sends context size `0` for full model context; a router omits it unless assigned. Explicit `ContextSize = 0` requests full context for every worker. Sampling properties default to null. `ModelsMax = 0` allows unlimited resident models. Relative executable, model, projector, preset and PEM paths resolve against the working directory captured at startup; paths inside an INI are interpreted by llama-server against that same directory.

Additional native options use long names without dashes: `AdditionalProperties = { ["offline"] = true }` explicitly prevents downloads. Boolean true emits a switch, false omits it, and string values are individual argument tokens, so do not add shell quoting. Use string arrays for grouped values or jagged arrays for repeated options. Names normalize underscores to hyphens. Typed options and their aliases are reserved even when left unset; for example, use `Temperature` instead of an additional `temp` or `temperature`. Conflicting aliases, invalid values and incompatible modes fail before launch. Unknown options require a build that supports them.

Owned launches remove inherited `LLAMA_`, `LLAMACPP_`, `GGML_` and `MTMD_` variables, `HF_TOKEN`, and `AIP_MODE`, `AIP_HTTP_PORT`, `AIP_HEALTH_ROUTE` and `AIP_PREDICT_ROUTE` from the child only. This includes native argument, cache, authentication and backend overrides. Pass desired settings explicitly; the application's environment and unrelated variables remain intact. Native machine and user `config.ini` files still apply.

`StartupTimeout` covers launch, health, discovery, properties and event establishment; it differs from llama-server's HTTP `--timeout`. Startup cancellation completes rollback before throwing. Canceling the startup token after success does not stop the server; pass tokens separately to later operations. An occupied port is rejected without evicting its host, and the SDK verifies the local socket belongs to its child before sending credentials. A wildcard `Host` (`0.0.0.0` or `::`) exposes the native listener beyond loopback even though the SDK connects locally. API keys can be visible in operating-system process listings.

The optional output callback is installed before launch, including failed starts, and runs serially on a background thread without a UI context. Return promptly and marshal UI work yourself. The default queue holds 1024 notifications, drops incoming notifications when full and reports loss counts. `OutputBufferCapacity = null` opts into unbounded memory use. Callback exceptions are isolated, and shutdown waits at most two seconds for the dispatcher. With no callback, output is drained and discarded. Native output may contain sensitive data; restrict any console or file sink. See [starting a local server](docs/server-start.md) for HTTPS startup, safe error capture, disposal and troubleshooting, and the [verification record](docs/server-start-verification.md) for tested builds and platform limitations.

Connection initializes loaded and sleeping model properties and opens `/models/sse` before returning; a single-model server must list exactly one model. Disposal cancels SDK work and releases SDK-owned transport resources without stopping the external server. A supplied `HttpClient` retains its settings and remains caller-owned. Use `await using` to wait for cleanup.

HTTPS uses system certificate trust by default. To connect to a self-signed endpoint, load its public PEM or DER certificate and supply an explicit trust policy. This example assumes application-supplied `apiKey` and `cancellationToken` values:

```csharp
using System.Security.Cryptography.X509Certificates;

using X509Certificate2 certificate =
    X509CertificateLoader.LoadCertificateFromFile("server.pem");

await using LLamaServer server = await LLamaServer.ConnectAsync(
    new ConnectionParameters
    {
        BaseUri = new Uri("https://localhost:62888/"),
        ServerTrust = ServerCertificateTrust.FromSelfSignedCertificate(certificate),
        ApiKey = apiKey
    },
    cancellationToken);
```

For a private CA, load its public root certificate and use `ServerCertificateTrust.FromCertificateAuthority`. Trust factories copy only the public certificate, so the original can be disposed immediately. Both policies retain certificate validity, server authentication usage, and hostname or IP validation; self-signed trust also requires an exact certificate match. Trust is scoped to the connection and does not change system trust stores. TLS and API-key authentication are independent; certificate failures preserve the transport exception and HTTP 401 retains its status code.

`ServerTrust` requires HTTPS and cannot be combined with a supplied `HttpClient`. For a proxy requiring mutual TLS, supply a client with the required certificate and validation settings. SDK-created HTTPS transports disable redirects, and all discovery, health, inference, and event requests share the same transport and trust policy.

In router mode, select a discovered model and manage its lifetime:

```csharp
Model selectedModel = server.Models.Single(candidate => candidate.Id == "my-model");
await selectedModel.LoadAsync();
await selectedModel.UnloadAsync();
```

Operations on a model run sequentially. Loading accepts `Loaded` or `Sleeping` with properties initialized for the current residency; it does not explicitly wake sleeping models. Loaded transitions require a property refresh, whose `is_sleeping` value determines the final resident status. Unloading accepts `Unloaded` or `Incomplete`, or the server's specific "model is not running" error. An incomplete download fails a pending load with `InvalidOperationException`. All operations still send and validate their HTTP response, including when a terminal status arrives early. Pass a cancellation token to bound an operation's wait.

Select a discovered `ChatCompletionModel` and use it as an `IChatClient` for POST `/v1/chat/completions`. Reuse loaded or sleeping models; load an installed nonresident model explicitly:

```csharp
using Microsoft.Extensions.AI;

ChatCompletionModel chatModel = server.Models.OfType<ChatCompletionModel>()
    .Single(candidate => candidate.Id == "Qwen4-35B-A3B");
using CancellationTokenSource chatTimeout = new(TimeSpan.FromSeconds(120));
if (chatModel.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
{
    await chatModel.LoadAsync(chatTimeout.Token);
}

IChatClient chatClient = chatModel;
ChatOptions chatOptions = new() { MaxOutputTokens = 128 };
ChatResponse answer = await chatClient.GetResponseAsync(
    [new(ChatRole.User, "What is 2 + 2?")], chatOptions, chatTimeout.Token);
Console.WriteLine(answer.Text);

await foreach (ChatResponseUpdate update in chatClient.GetStreamingResponseAsync(
    [new(ChatRole.User, "Describe a quiet morning in one sentence.")], chatOptions, chatTimeout.Token))
{
    Console.Write(update.Text);
}

ChatResponse aggregated = await chatClient.GetStreamingResponseAsync(
    [new(ChatRole.User, "What is 3 + 3?")], chatOptions, chatTimeout.Token).ToChatResponseAsync();
Console.WriteLine($"{aggregated.Text}: {aggregated.FinishReason}, {aggregated.Usage?.TotalTokenCount} tokens");
```

The model ID is bound to the selected instance; `ChatOptions.ModelId` may match it but cannot route to another model. Messages and options are snapshotted without modifying caller inputs, and messages are enumerated once. Roles and author names are preserved; nonempty `Instructions` are prepended as a system message. Text-only contents concatenate without inserted separators. Responses expose IDs, creation time, finish reason, usage, and independently owned wire JSON in `RawRepresentation`; additional properties retain native timings, fingerprint, log probabilities, and unfamiliar fields. Unavailable usage details remain null.

Declare function tools with an input JSON schema. The adapter returns complete `FunctionCallContent` values and accepts matching `FunctionResultContent` messages; the application executes the functions:

```csharp
using System.Text.Json;

AIFunctionDeclaration addNumbers = AIFunctionFactory.CreateDeclaration(
    "AddNumbers", "Add two integers.", JsonSerializer.Deserialize<JsonElement>("""
    {"type":"object","properties":{"a":{"type":"integer"},"b":{"type":"integer"}},
     "required":["a","b"],"additionalProperties":false}
    """));
ChatOptions toolOptions = new()
{
    MaxOutputTokens = 128,
    Tools = [addNumbers],
    ToolMode = ChatToolMode.RequireSpecific("AddNumbers"),
    AllowMultipleToolCalls = false
};
List<ChatMessage> conversation = [new(ChatRole.User, "Use AddNumbers to add 17 and 25.")];
ChatResponse toolResponse = await chatClient.GetResponseAsync(conversation, toolOptions, chatTimeout.Token);
FunctionCallContent call = toolResponse.Messages.SelectMany(message => message.Contents)
    .OfType<FunctionCallContent>().Single();
if (call.Exception is not null) { throw call.Exception; }
JsonElement arguments = JsonSerializer.SerializeToElement(call.Arguments);
int sum = arguments.GetProperty("a").GetInt32() + arguments.GetProperty("b").GetInt32();
conversation.AddRange(toolResponse.Messages);
conversation.Add(new(ChatRole.Tool, [new FunctionResultContent(call.CallId, new { sum })]));
toolOptions.ToolMode = ChatToolMode.None;
ChatResponse finalAnswer = await chatClient.GetResponseAsync(conversation, toolOptions, chatTimeout.Token);
Console.WriteLine(finalAnswer.Text);
```

The same conversation works with streaming and `ToChatResponseAsync`. Partial tool arguments remain in raw updates; each complete call is emitted once with the finish update, ordered by tool index. Malformed model-generated arguments populate `FunctionCallContent.Exception` and retain their original string in raw JSON. Tool-result strings are sent unchanged, other values are serialized as JSON, and null becomes an empty string. Function execution can also use `ChatClientBuilder.UseFunctionInvocation` from the consumer's `Microsoft.Extensions.AI` package; the library depends only on `Microsoft.Extensions.AI.Abstractions` version `11.1.0`. Set middleware iteration limits to bound tool loops. `Auto`, `None`, `RequireAny`, and `RequireSpecific` tool modes are supported; parallel-call settings depend on model compliance.

Request separate reasoning and inspect it independently of the final text:

```csharp
ChatOptions reasoningOptions = new()
{
    MaxOutputTokens = 512,
    Reasoning = new() { Effort = ReasoningEffort.Low, Output = ReasoningOutput.Full }
};
ChatResponse reasoned = await chatClient.GetResponseAsync(
    [new(ChatRole.User, "Calculate 17 times 19 and give a brief final answer.")], reasoningOptions, chatTimeout.Token);
foreach (TextReasoningContent reasoning in reasoned.Messages.SelectMany(message => message.Contents)
    .OfType<TextReasoningContent>())
{
    Console.WriteLine(reasoning.Text);
}
Console.WriteLine(reasoned.Text);
```

`ReasoningOutput.Full` requests native `deepseek` reasoning format. `None` requests separate reasoning and suppresses semantic reasoning content while keeping raw JSON; it does not prevent generation. Efforts map to `none`, `low`, `medium`, `high`, and `xhigh`; template support is decided by the server. In particular, `ReasoningEffort.None` does not guarantee zero Qwen reasoning tokens. Unspecified reasoning settings preserve server defaults, and ordinary text is returned without parsing thought tags. Assistant `TextReasoningContent` is preserved when sent back as history.

Use schema-free JSON with `ChatResponseFormat.Json`, or supply a schema, name, and description:

```csharp
ChatOptions jsonOptions = new()
{
    MaxOutputTokens = 128,
    ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"color":{"type":"string","enum":["red"]}},
         "required":["color"],"additionalProperties":false}
        """), "Color", "The requested color.")
};
ChatResponse jsonAnswer = await chatClient.GetResponseAsync(
    [new(ChatRole.User, "Return a JSON object whose color is red.")], jsonOptions, chatTimeout.Token);
using JsonDocument json = JsonDocument.Parse(jsonAnswer.Text);
Console.WriteLine(json.RootElement.GetProperty("color").GetString());

jsonOptions.ResponseFormat = ChatResponseFormat.Json;
```

Schemas are passed through without rewriting. The server controls grammar and template compatibility; active tools combined with JSON constraints can return HTTP 400, which the client preserves.

For models whose current `InputModalities` support the input, compose ordered text and media using `DataContent` or `UriContent`:

```csharp
byte[] image = await File.ReadAllBytesAsync("image.png", chatTimeout.Token);
ChatMessage imageMessage = new(ChatRole.User,
    [new TextContent("Describe this image briefly."), new DataContent(image, "image/png")]);
ChatResponse imageAnswer = await chatClient.GetResponseAsync([imageMessage], chatOptions, chatTimeout.Token);
Console.WriteLine(imageAnswer.Text);

ChatMessage imageReference = new(ChatRole.User,
    [new TextContent("Describe this image."), new UriContent(new Uri("https://example.com/image.png"), "image/png")]);
```

Image, audio, and video MIME types map to `image_url`, `input_audio`, and `input_video`. Embedded bytes must be nonempty and are sent as image data URIs or audio/video base64. For example, use `new DataContent(audioBytes, "audio/wav")` or `new DataContent(videoBytes, "video/mp4")` with compatible models. HTTP(S), data, and `file://` references are sent unchanged; the server loads and decodes them under its media-path rules. Media and text ordering is preserved. Qwen4-35B-A3B supports text/image/video input, and does not support audio; audio requires a different compatible selected model. The chat API returns text, reasoning, and function calls, with media output unsupported.

Typed sampling options map to native fields: `Temperature`, `TopP`, `TopK`, frequency/presence penalties, `Seed`, stop sequences, and `MaxOutputTokens` (`max_completion_tokens`). The `MinP` extension property provides typed access to `min_p`. Supply other llama.cpp-specific options through `AdditionalProperties`:

```csharp
ChatOptions nativeOptions = new()
{
    MaxOutputTokens = 128,
    AdditionalProperties = new()
    {
        ["reasoning_budget_tokens"] = 0,
        ["stream_options"] = new Dictionary<string, object?> { ["include_usage"] = true }
    }
};
nativeOptions.MinP = 0.05f;
```

The `MinP` extension property (available with `using LLamaServerClient;`) stores a `float` in `AdditionalProperties["min_p"]` and accepts only finite values from `0` through `1`, inclusive. Setting null removes the key, preserving any raw-factory value or the server default. The getter returns null for a missing key or null value, throws `ArgumentException` for incompatible stored types (including `double`), and throws `ArgumentOutOfRangeException` for nonfinite or out-of-range values. Both chat request modes snapshot the stored value. Native dictionary and raw JSON values continue to be forwarded without invoking the extension getter.

The zero reasoning budget above bounds text/tool/schema/media smoke requests; actual reasoning requests should allow reasoning. Native options are copied, then nonnull typed options take precedence, including removal of conflicting token-limit aliases. A `RawRepresentationFactory` may return a `System.Text.Json.Nodes.JsonObject`, which is cloned as the initial payload; additional properties override it and typed options override both. Other nonnull raw representations are unsupported. The adapter controls messages, model routing, and streaming mode and rejects conflicting overrides. Streaming requests usage by default; explicitly setting `stream_options.include_usage=false` disables it.

Only one completion is supported (`n` and `n_cmpl` must be 1). Hosted tools, conversation/continuation identifiers, background responses, reasoning summaries, opaque protected reasoning, unsupported content types, and tool results mixed with unrelated content are rejected. Structural response or chunk errors throw `JsonException`; model argument errors stay on the function call. HTTP errors preserve status and server details; in-band SSE errors contain server details with no HTTP status. Streams read finish, optional usage, and `[DONE]`; premature EOF throws `IOException`, and streams are never replayed automatically.

Chat shares the model semaphore with load/unload and other inference. Loaded and sleeping models need current initialized properties; chat does not load, unload, or explicitly wake models. Sleeping inference may wake through server behavior, and status follows server events. Cancellation, model removal, terminal event failures, and server shutdown interrupt active and queued requests; caller cancellation takes precedence. Streaming begins lazily and holds the gate until enumeration completes or is disposed. `await foreach` disposes it when breaking early; dispose manually created enumerators too. `ChatCompletionModel.Dispose()` is a no-op, including when a middleware pipeline disposes it. `LLamaServer` owns transport lifetime; dispose it with `await using`, and retain ownership of any supplied `HttpClient`. `GetService` returns the adapter itself or `ChatClientMetadata` with provider `llamacpp`, endpoint, and model ID; keyed or unknown services return null. See the [chat completion master plan](docs/chat-completion-master-plan.md) for the full contract and phase verification records.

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

`EmbeddingModel` also implements `IEmbeddingGenerator<string, Embedding<float>>` from `Microsoft.Extensions.AI`. Configure server pooling to return exactly one vector per input; per-token output throws `NotSupportedException` identifying the input. Explicitly load the model before generation. The interface accepts text only and preserves text, whitespace, and input order:

```csharp
await embeddingModel.LoadAsync(timeout.Token);
IEmbeddingGenerator<string, Embedding<float>> generator = embeddingModel;
GeneratedEmbeddings<Embedding<float>> full = await generator.GenerateAsync(
    new[] { "The quick brown fox", "A quiet morning" }, cancellationToken: timeout.Token);
ReadOnlyMemory<float> single = await generator.GenerateVectorAsync("The quick brown fox",
    cancellationToken: timeout.Token);
```

For a model suitable for Matryoshka prefix reduction, set `EmbeddingGenerationOptions.Dimensions` to an integer strictly greater than zero and strictly less than `embeddingModel.EmbeddingDimensions`. Native default dimensions must be known and positive when the request acquires the model's semaphore. Reduction copies the requested prefix and applies local L2 normalization using double-precision accumulation and division. For example, `[3, 4, 12]` reduced to two dimensions becomes `[0.6, 0.8]`:

```csharp
// Select a model suitable for prefix reduction with native dimensions greater than one.
EmbeddingGenerationOptions options = new()
{
    Dimensions = embeddingModel.EmbeddingDimensions / 2,
    ModelId = embeddingModel.Id
};
options.Normalization = -1;
GeneratedEmbeddings<Embedding<float>> reduced = await generator.GenerateAsync(
    new[] { "The quick brown fox", "A quiet morning" }, options, timeout.Token);
```

Reduced vectors always receive local L2 normalization, including when `embd_normalize = -1` disables server normalization. The native option is forwarded unchanged; null omits it. With `Dimensions` unset, full server values are preserved. Reduction requires each full vector to match the captured native dimension count; a mismatch or zero-norm prefix (even with a nonzero discarded suffix) throws `JsonException` and rejects the entire operation. The client does not detect whether a model supports meaningful Matryoshka reduction or change model/server configuration.

The `Normalization` extension property (available with `using LLamaServerClient;`) provides typed access to `AdditionalProperties["embd_normalize"]`. Its setter accepts null or integers at least `-1`, creates the dictionary when needed, and removes the key when set to null. The getter returns null for a missing key or null value and validates values supplied directly through the dictionary: incompatible types throw `ArgumentException`, and integers below `-1` throw `ArgumentOutOfRangeException`.

Inputs and supported options are snapshotted before asynchronous work. `ModelId` may be null or match the model ID ordinally. Only `AdditionalProperties["embd_normalize"]` is supported, as null or `Int32` with the native bounds described above. Other additional properties and nonnull `RawRepresentationFactory` are rejected, and the factory is never invoked. Each result has the selected `ModelId`; unavailable timestamps and usage remain unset. `GetService` exposes the generator and `EmbeddingGeneratorMetadata` with provider `llamacpp`, the base URI, model ID, and native default dimensions (null when unknown). Disposing a generator or an `EmbeddingGeneratorBuilder` pipeline leaves transport ownership with `LLamaServer`; repeated disposal has no effect. `EmbedAsync` continues to preserve multimodal and per-token results.

Select a `RerankerModel` and explicitly load it when it is not already resident before using the native POST `/reranking` endpoint. Text convenience methods accept one document or a batch and use the server's default result limit:

```csharp
RerankerModel rerankerModel = server.Models.OfType<RerankerModel>()
    .Single(candidate => candidate.Id == "my-reranker-model");
using CancellationTokenSource rerankingTimeout = new(TimeSpan.FromSeconds(60));
if (rerankerModel.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
{
    await rerankerModel.LoadAsync(rerankingTimeout.Token);
}

string[] documents = [
    "Machine learning is a subset of artificial intelligence.",
    "A python is a large snake.",
    "The lake is quiet."
];
RerankingResponse single = await rerankerModel.RerankAsync(
    "What is machine learning?", documents[0], rerankingTimeout.Token);
RerankingResponse batch = await rerankerModel.RerankAsync(
    "What is machine learning?", documents, rerankingTimeout.Token);

foreach (RerankingResult result in batch.Results)
{
    Console.WriteLine($"{result.RelevanceScore}: {documents[result.Index]}");
}
```

Use `RerankingRequest.TopN` to limit returned results. Null keeps the server default of all documents; zero returns no results, and values exceeding the document count return all documents. Results retain descending server score order and the server's order for ties. `Index` maps to the zero-based position in the original document collection, including when results are truncated. Scores are finite model values preserved without normalization or a `[0, 1]` restriction, including finite failure sentinel values because the response has no separate failure flag. `Model` contains the server's model identity. `Usage.PromptTokens` and `Usage.TotalTokens` preserve the server's separate counts across every scored query/document pair, including pairs omitted by `TopN` and requests with `TopN = 0`.

For a reranker with image input support, queries and documents can contain text, images, or both. Image factories copy the supplied bytes, and collections retain their input order. This request includes multiple query images and mixed document inputs:

```csharp
byte[] redImage = await File.ReadAllBytesAsync("red.png", rerankingTimeout.Token);
byte[] blueImage = await File.ReadAllBytesAsync("blue.png", rerankingTimeout.Token);
RerankingRequest request = new(
    RerankingContent.FromImages([redImage, blueImage], "Red and blue squares."), [
        RerankingContent.Text("Two colored squares."),
        RerankingContent.Image(redImage),
        RerankingContent.Image(blueImage, "A blue square."),
        RerankingContent.FromImages([redImage, blueImage], "Red followed by blue.")
    ]) { TopN = 2 };

RerankingResponse mixed = await rerankerModel.RerankAsync(request, rerankingTimeout.Token);
foreach (RerankingResult result in mixed.Results)
{
    RerankingContent document = request.Documents[result.Index];
    Console.WriteLine($"Document {result.Index}: {result.RelevanceScore}, {document.Images.Count} images");
}
```

Reranking uses Jina format with `documents` for both text and image inputs. Text and whitespace are preserved exactly; text-only content must be nonempty, while image content may omit text or use empty text. All text precedes the images in each content item; text/image interleaving is unsupported. Images are bytes only, and the server decodes them and inserts media markers. The client checks current text/image support and requires a nonempty current `MediaMarker` for images. Text on either side of an image-bearing query/document pair must not contain that literal marker. TEI, URLs, data-URI factories, audio, video, and streaming are not supported by this API.

Start the selected server model with `--reranking`, or `--embedding --pooling rank`. Multimodal reranking also requires its compatible `--mmproj` projector and a model with a rerank template. Projector availability, template compatibility, image decoding, tokenization, and input-size errors are reported by the server. Bidirectional encoder rerankers must fit the entire formatted query/document prompt within `--ubatch-size`; increase it when a pair is too large. Causal decoder rerankers can split prompts across batches, subject to their context and other server limits. The client does not truncate inputs or build model prompts.

Reranking shares the model's semaphore with load/unload and other requests. `Loaded` and `Sleeping` models require properties initialized for their current residency; reranking does not load a model automatically or change status. Sleeping requests may complete through server inference without waiting for a wake event. Caller cancellation takes precedence over terminal event failures; cancellation, model removal, and shutdown interrupt active and queued requests. Unsuccessful HTTP responses retain status codes and server details, transport and terminal event failures propagate, and native `HttpClient` timeouts remain cancellation exceptions. Malformed envelopes, invalid result counts or indices, nonfinite scores, and scores out of descending order throw `JsonException`.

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

Event processing retries transient failures and reconciles model states and registry membership. Terminal failures propagate to model operations; reconnect to resume after one. `CheckHealthAsync` returns failed results for request errors and cancellation. Use `await using` to wait for shutdown and resource cleanup; a supplied `HttpClient` remains owned by the caller. See the [reranking implementation plan](docs/reranking-implementation-plan.md) for the native reranking contract, validation coverage, and verification outcomes.

Building from source requires a stable .NET 10 SDK. The root [global.json](global.json) requires SDK `10.0.100` or later within `10.0`, selects the latest installed feature band and patch, and excludes prerelease SDKs. Install a compatible .NET 10 SDK even if a newer major SDK is already installed.

Build the library with `dotnet build src/LLamaServerClient/LLamaServerClient.csproj`. Builds produce XML API documentation alongside the assembly.

Build the NuGet package from the repository root with:

```powershell
dotnet pack src/LLamaServerClient/LLamaServerClient.csproj --configuration Release --output artifacts/packages
```

The default version is `1.0.0`. This produces `LLamaServer.Client.1.0.0.nupkg` and `LLamaServer.Client.1.0.0.snupkg` in `artifacts/packages`. The package includes the library, XML API documentation, and the repository's GPL v3 license; the symbol package contains debugging symbols. Packing builds locally and does not publish the package.

Pull requests run Release builds and unit tests on `ubuntu-latest`, `windows-latest`, and `macos-latest` using .NET SDK `10.0.x`. CI and release build jobs use the committed `global.json` to select the SDK and build with `ContinuousIntegrationBuild=true`. Only `tests/UnitTests/UnitTests.csproj` is selected; integration tests are outside these workflows. Linux also packs the library to validate packaging. Test jobs run independently, have 20-minute timeouts, upload TRX results even on failure, and superseded pull-request runs are canceled. Dependency caching is disabled initially.

Both GitHub workflows use `--filter "TestCategory!=ServerProcessFixture"` on every platform to exclude tests that run the fixture executable: process tests, real owned-startup tests (including the macOS-only cases), bind-race and replacement ownership tests, and real socket verification. Mocked startup, pre-launch validation, connection, protocol, and parsing tests remain enabled. The fixture is still built and staged because mocked startup and pre-launch validation tests resolve its executable path without running it. An unfiltered local unit-test run includes fixture tests; use `--filter "TestCategory=ServerProcessFixture"` to select only those tests. Existing platform guards and Windows wildcard opt-in rules still apply to local runs.

Pushing a tag such as `v1.2.3` runs [publish.yml](.github/workflows/publish.yml). Tags must match `vMAJOR.MINOR.PATCH`, with no leading zeroes, prerelease suffix, or build metadata, and point to a commit in the default branch's history (currently `master`). Validation runs before the same three-platform unit-test matrix. Linux builds and packs the library with these properties applied consistently:

| MSBuild property | Value for `v1.2.3` |
|---|---|
| `Version` (and derived `PackageVersion`) | `1.2.3` |
| `AssemblyVersion` | `1.2.3.0` |
| `FileVersion` | `1.2.3.0` |
| `InformationalVersion` (DLL product version) | `1.2.3.0` |
| `IncludeSourceRevisionInInformationalVersion` | `false` |

The workflow verifies the DLL inside the package has the expected assembly, file, and product versions and checks package metadata, XML documentation, license, and symbols before uploading artifacts. Publishing waits for all three platforms to pass. Invalid tags, commits outside the default branch, test failures, and packaging or verification failures block publication. To reproduce release packaging locally, supply all the version properties when packing (or when building first and packing with `--no-build`):

```powershell
dotnet pack src/LLamaServerClient/LLamaServerClient.csproj --configuration Release --output artifacts/packages `
    -p:ContinuousIntegrationBuild=true -p:Version=1.2.3 `
    -p:AssemblyVersion=1.2.3.0 -p:FileVersion=1.2.3.0 `
    -p:InformationalVersion=1.2.3.0 -p:IncludeSourceRevisionInInformationalVersion=false
pwsh -File .github/scripts/verify-release-packages.ps1 -PackageDirectory artifacts/packages -Version 1.2.3
```

Before the first publication, configure [NuGet trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) on the publishing account with GitHub owner `worndown`, repository `llama-server-client-dotnet`, workflow filename `publish.yml`, and the environment field left empty. Scope the policy to `LLamaServer.Client` and allow both initial publication and subsequent versions. In GitHub repository **Settings → Secrets and variables → Actions → Variables**, add `NUGET_USER` with that account's NuGet username. The publishing job uses `NuGet/login@v1` to obtain a short-lived key through OIDC; only that job has `id-token: write`. All jobs have `contents: read`, and official actions are pinned to immutable commit SHAs.

Merge the release commit into `master`, then create and push a fresh version tag from that commit:

```powershell
git switch master
git pull --ff-only
git tag v1.2.3
git push origin v1.2.3
```

Watch the **Publish NuGet** workflow and confirm both the package and symbols reach NuGet.org. For a transient failure, use GitHub Actions **Re-run failed jobs** on the same tagged run. Both pushes use explicit package paths and `--skip-duplicate`, so retrying an already published package is safe and can complete a missing symbol upload. NuGet package versions are immutable: a content change requires a new version and tag. Do not move or recreate an existing release tag.

Require the CI checks `Unit tests (ubuntu-latest)`, `Unit tests (windows-latest)`, and `Unit tests (macos-latest)` on `master`, and use a GitHub tag ruleset to prevent updating or deleting `v*` release tags. These workflows do not create GitHub Releases or release notes and have no additional triggers.

Run SDK acceptance checks with:

```powershell
dotnet build src/LLamaServerClient/LLamaServerClient.csproj
dotnet test tests/UnitTests/UnitTests.csproj
dotnet build tests/IntegrationTests/IntegrationTests.csproj
dotnet test tests/IntegrationTests/IntegrationTests.csproj --no-restore --filter "TestCategory=ChatHarness"
```

Startup and socket-ownership tests share a stable fixture executable in each test project's output: `ServerProcessFixture/launcher/llama-server.exe` on Windows, or `ServerProcessFixture/launcher/llama-server` on Unix, alongside its dependencies. Models, presets, certificates, PID files and control files remain in unique temporary directories. Fixture disposal removes its data and owned processes and leaves the staged executable intact. Process tests retain private executable copies, including cases that delete or corrupt the executable; Unicode arguments and path-validation coverage remain enabled.

Real-process test methods run serially; mocked startup tests remain parallel, and the concurrent-public-start test still starts two children together. Ordinary fixture startup has a thirty-second budget and waits have sixty-second watchdogs. Mocked tests retain their ten-second budgets, and explicit short timeout and shutdown assertions keep their own limits. Binding cancellation and ownership races use `hold-bind` / `entered-bind` files instead of a fixed delay. Startup-stage waits propagate the original startup failure or cancellation, attach fixture context to its `Data` and captured test output, and reject startup that succeeds without reaching the held stage. Watchdog errors identify the requested file or predicate, port, startup-task status, available PID and observed `entered-*` markers. Disposal observes startup and confirms child exit before deleting data, retrying transient filesystem locks for up to five seconds; exhausted retries report the filesystem error.

The five wildcard-listener cases (`0.0.0.0` and `::`) have category `WildcardNetworkBinding`. An unfiltered Windows unit run skips these cases unless `LLAMA_SERVER_TEST_WILDCARD_BIND=1`; loopback, API-prefix, HTTPS, process, cancellation and concurrent-start cases run normally. Linux runs wildcard cases without opt-in, subject to the existing IPv6 availability checks. To run only wildcard coverage on Linux, use `dotnet test tests/UnitTests/UnitTests.csproj --filter "TestCategory=WildcardNetworkBinding"`.

For a dedicated Windows wildcard run, build the solution first with `dotnet build llama-server-client.slnx`. From the repository root in an elevated PowerShell session, create an inbound TCP rule scoped to the exact staged unit-test executable and loopback remote addresses, then remove the rule after the run. Repeat with the actual output path if using another build configuration or directory. Ordinary Windows runs require no firewall setup.

```powershell
$launcher = (Resolve-Path 'tests/UnitTests/bin/Debug/net10.0/ServerProcessFixture/launcher/llama-server.exe').Path
$rule = New-NetFirewallRule -Name ('LLamaServerClient-Wildcard-' + [guid]::NewGuid()) `
    -DisplayName 'LLamaServerClient wildcard fixture' -Direction Inbound -Action Allow `
    -Program $launcher -Protocol TCP -RemoteAddress 127.0.0.1,::1 -Profile Any
$previousWildcardOptIn = $env:LLAMA_SERVER_TEST_WILDCARD_BIND
try {
    $env:LLAMA_SERVER_TEST_WILDCARD_BIND = '1'
    dotnet test tests/UnitTests/UnitTests.csproj --no-build --filter "TestCategory=WildcardNetworkBinding"
}
finally {
    $env:LLAMA_SERVER_TEST_WILDCARD_BIND = $previousWildcardOptIn
    Remove-NetFirewallRule -Name $rule.Name
}
```

Chat integration tests provide a representative `ChatSmoke` tier and an opt-in `ChatSmokeExtended` matrix, with streaming and nonstreaming scenarios for each configured model profile:

```powershell
dotnet test tests/IntegrationTests/IntegrationTests.csproj --filter "TestCategory=ChatSmoke"
dotnet test tests/IntegrationTests/IntegrationTests.csproj --filter "TestCategory=ChatSmokeExtended"
```

Set `LLAMA_SERVER_ENDPOINT` and optionally `LLAMA_SERVER_API_KEY`. `LLAMA_SERVER_CHAT_PROFILES` points to a JSON file containing exact model IDs, required features and optional native options. Without profiles, `LLAMA_SERVER_CHAT_MODEL` defaults to `Qwen4-35B-A3B`. Server metadata selects applicable scenarios and validates declared prerequisites. Missing endpoint or inapplicable undeclared scenarios are explicitly inconclusive; invalid configuration, unavailable models and missing fixtures fail.

Chat tests leave the output token limit to the server and retain request/workflow timeouts. When the model advertises reasoning-effort support, tests select its lowest recognized supported level; reasoning-specific scenarios exclude `none` to exercise reasoning. Explicit native profile options override these defaults. Failure diagnostics include the advertised and selected reasoning efforts.

SDK conformance is verified by deterministic unit and offline harness tests. Repeated same-function calls, distinct parallel functions, reversed results, call-ID association, middleware invocation and exact final-response preservation are tested with controlled HTTP/SSE responses in both inference modes. Live chat tiers compare SDK inputs and outputs with actual wire requests and responses; they do not assert model answer accuracy, phrasing, recognition or tool-use decisions.

The live tiers cover conversations, test-owned tool histories, structured-output request options, reasoning preservation, supplied image/audio/video inputs, extracted document text, cancellation, disposal and recovery. `LLAMA_SERVER_CHAT_IMAGE` and `LLAMA_SERVER_CHAT_AUDIO` override smoke fixture paths; audio retains the existing `LLAMA_SERVER_TEST_AUDIO` alias. `VideoInput` always uses the supplied `Fixtures/video.mp4`, ignoring video path overrides. Tests may load installed models and leave residency under server control. See [chat integration coverage](docs/chat-integration-tests.md) for profile examples, fixtures, URI configuration, commands, acceptance and diagnostic/usage limitations.

Embedding integration smoke tests also use a running server and explicitly configured, already installed models; they do not download or register models. Set `LLAMA_SERVER_ENDPOINT` and the optional `LLAMA_SERVER_API_KEY`, then configure the cases to run:

| Environment variable | Smoke coverage |
|---|---|
| `LLAMA_SERVER_EMBEDDING_MODEL` | Exact discovered pooled model ID for native text plus interface full and reduced single/batch output. |
| `LLAMA_SERVER_UNPOOLED_EMBEDDING_MODEL` | Exact discovered model ID configured with pooling disabled (`--pooling none`), preserving multiple per-token vectors. |
| `LLAMA_SERVER_MULTIMODAL_EMBEDDING_MODEL` | Exact discovered model ID supporting the supplied media and text. |
| `LLAMA_SERVER_EMBEDDING_IMAGE` | Path to an image file for mixed text/image and media-only inputs. |
| `LLAMA_SERVER_EMBEDDING_AUDIO` | Path to an audio file for mixed text/audio and media-only inputs. |
| `LLAMA_SERVER_EMBEDDING_VIDEO` | Path to a video file for mixed text/video and media-only inputs. |

Run `dotnet test tests/IntegrationTests/IntegrationTests.csproj --filter TestCategory=EmbeddingSmoke`. Cases with missing configuration are inconclusive; configured cases fail if the model is unavailable, still downloading, or incompatible. Tests explicitly load the selected models and leave their residency under server control.

Reranking smoke tests use the same endpoint and optional API key, with already installed models:

| Environment variable | Smoke coverage |
|---|---|
| `LLAMA_SERVER_RERANKING_MODEL` | Optional exact discovered text-reranker ID for single and batch text, default `TopN`, truncation, limits exceeding document count, and zero. |
| `LLAMA_SERVER_MULTIMODAL_RERANKING_MODEL` | Exact discovered multimodal reranker ID for the same text cases, images in the query, documents, and both sides, mixed documents, and multiple images with `TopN` boundaries. |

Run `dotnet test tests/IntegrationTests/IntegrationTests.csproj --filter TestCategory=RerankingSmoke`. Tests run without parallelism and use checked-in red and blue 64x64 PNG fixtures copied to the test output. Missing model or endpoint configuration makes a case inconclusive; configured unavailable or incompatible models fail. Tests explicitly load nonresident selected models, reuse loaded or sleeping models, leave residency under server control, and perform no model downloads or registrations. Assertions check result counts, unique original indices, descending finite scores, and usage without assuming fixed scores or ranking quality.
