# LLamaServerClient

A .NET 10 client for llama-server model discovery, metadata, health checks, and load/unload operations. Model subclasses identify chat completion, embedding, and reranking models; inference request APIs are not implemented yet.

Reference [LLamaServerClient.csproj](src/LLamaServerClient/LLamaServerClient.csproj) from your application and connect to a running llama-server:

```csharp
using LLamaServerClient;

await using LLamaServer server = await LLamaServer.ConnectAsync(
    new Uri("http://localhost:8080/"));

foreach (Model model in server.Models)
{
    Console.WriteLine($"{model.Id}: {model.Status}");
}

CheckHealthResult health = await server.CheckHealthAsync();
Console.WriteLine(health.Success ? "Healthy" : health.Message);
```

The parameterless `ConnectAsync()` reads `LLAMA_SERVER_ENDPOINT` and the optional `LLAMA_SERVER_API_KEY`. Explicit connections accept an API key, a caller-owned `HttpClient`, and cancellation. Connection initializes already-loaded model properties and opens `/models/sse` before returning; a single-model server must list exactly one model.

In router mode, select a discovered model and manage its lifetime:

```csharp
Model selectedModel = server.Models.Single(candidate => candidate.Id == "my-model");
await selectedModel.LoadAsync();
await selectedModel.UnloadAsync();
```

Operations on a model run sequentially. Loading waits for loaded status and refreshed properties. Unloading waits for unloaded status or accepts the server's specific "model is not running" error. Pass a cancellation token to bound an operation's wait.

Event processing retries transient failures and reconciles known model states. Terminal failures propagate to model operations; reconnect to resume after one. `CheckHealthAsync` returns failed results for request errors and cancellation. Use `await using` to wait for shutdown and resource cleanup; a supplied `HttpClient` remains owned by the caller.

The model collection reflects discovery at connection time. See [current review notes](docs/code-review.md) for remaining limitations.

Build the library with `dotnet build src/LLamaServerClient/LLamaServerClient.csproj`. Builds produce XML API documentation alongside the assembly.
