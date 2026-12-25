# Integrate with Microsoft.Extensions.AI

Use standard interfaces when your application already depends on the Microsoft
AI abstractions. `ChatCompletionModel` implements `IChatClient`; a pooled text
`EmbeddingModel` implements `IEmbeddingGenerator<string, Embedding<float>>`.
Install `LLamaServer.Client`. Its dependency supplies the abstractions; the
middleware and dependency injection examples also require these packages:

```powershell
dotnet add package Microsoft.Extensions.AI --version 11.1.0
dotnet add package Microsoft.Extensions.DependencyInjection --version 10.0.0
```

<!-- package: Microsoft.Extensions.AI@11.1.0 -->
<!-- package: Microsoft.Extensions.DependencyInjection@10.0.0 -->

## Use the standard interfaces

Replace the endpoint and exact model IDs with installed models. Configure the
embedding worker with native embedding mode and pooling that returns one vector
per text input. If using a router, allow both workers to remain resident or manage
their loading as your application switches tasks.

<!-- example: ai-interfaces -->
```csharp
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Server;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

await using LLamaServer server = await LLamaServer.ConnectAsync(
    new Uri("http://localhost:8080/"));
using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
ChatCompletionModel chatModel = server.Models.OfType<ChatCompletionModel>()
    .Single(model => model.Id == "local-chat");
EmbeddingModel embeddingModel = server.Models.OfType<EmbeddingModel>()
    .Single(model => model.Id == "local-embed");
if (chatModel.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
    await chatModel.LoadAsync(timeout.Token);
if (embeddingModel.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
    await embeddingModel.LoadAsync(timeout.Token);
IChatClient chatClient = chatModel;
IEmbeddingGenerator<string, Embedding<float>> generator = embeddingModel;
Console.WriteLine($"Adapters ready: {chatModel.Id}, {embeddingModel.Id}");
```

Assigning an interface does not launch, load, or own a model. Both adapters keep
the selected model ID. An option's `ModelId` may match that ID but cannot route
to another model. Load nonresident models explicitly and keep the server alive
through every request. Interface embeddings accept text; use native
[multimodal embeddings](embeddings.md#compose-multimodal-input) for media.

## Build a middleware pipeline

Append this to [Use the standard interfaces](#use-the-standard-interfaces).
`ChatClientBuilder` comes from the additional `Microsoft.Extensions.AI` package.
Invocation middleware needs a tool-aware model and template when tools are supplied.

<!-- example: ai-pipeline setup: ai-interfaces -->
```csharp
using IChatClient pipeline = new ChatClientBuilder(chatClient)
    .UseFunctionInvocation(configure: invocation => invocation.MaximumIterationsPerRequest = 3)
    .Build();
ChatResponse answer = await pipeline.GetResponseAsync(
    [new(ChatRole.User, "Suggest a short title for a gardening guide.")],
    new ChatOptions { MaxOutputTokens = 128 }, timeout.Token);
Console.WriteLine(answer.Text);
```

Middleware wraps the initialized adapter. Add only middleware your application
needs, and bound function invocation loops. See [function tools](advanced-chat.md#invoke-a-function-tool)
for a callable function example. Cancellation tokens belong to each request;
disposing a pipeline does not stop the owning server.

## Register initialized adapters

Append this independently to [Use the standard interfaces](#use-the-standard-interfaces).
The `ServiceCollection` example needs the additional dependency injection package.
It registers the already initialized adapters as instances:

<!-- example: ai-di setup: ai-interfaces -->
```csharp
ServiceCollection services = new();
services.AddSingleton<IChatClient>(chatClient);
services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(generator);
using ServiceProvider provider = services.BuildServiceProvider();
IChatClient resolved = provider.GetRequiredService<IChatClient>();
ChatResponse answer = await resolved.GetResponseAsync(
    [new(ChatRole.User, "Name one easy herb to grow.")],
    new ChatOptions { MaxOutputTokens = 128 }, timeout.Token);
Console.WriteLine(answer.Text);
```

The surrounding application retains server ownership and awaits disposal after
the provider and consumers finish. In a hosted application, initialize the server
and adapters during asynchronous startup, then await server disposal during
shutdown. Avoid blocking on asynchronous connection or loading in service factories.
With `StartAsync`, server disposal also stops the child; with `ConnectAsync`, the
external process continues running.

[README](../README.md) · [Chat](chat.md) · [Embeddings](embeddings.md) · [Connecting](connecting.md)
