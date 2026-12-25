# Start llama-server and send a message

Run a local chat model from a .NET 10 console application. You need an installed
llama-server binary and a compatible local chat GGUF before starting. The library
does not install binaries or download models. Obtain these separately from
[llama.cpp](https://github.com/ggml-org/llama.cpp) and your model's publisher;
choose a model that fits your available memory and supports chat.

## Install the client

Create a console project and install the package:

```powershell
dotnet new console --framework net10.0
dotnet add package LLamaServer.Client
```

The examples use types from `LLamaServerClient` and its task-specific namespaces.
`LLamaServer` and launch settings belong to `LLamaServerClient.Server`;
`ChatCompletionModel` belongs to `LLamaServerClient.Chat`. The package includes
the `Microsoft.Extensions.AI` abstractions used for messages and responses.

## Start and send a message

Put llama-server on `PATH`, or assign `ModelParameters.Path` to its executable
directory. Replace `./models/chat.gguf` below with your installed model's path.
Relative paths resolve against the application's working directory, so run the
program from a directory where that path is valid. Managed startup supports
Windows and Linux.

Replace `Program.cs` with this complete example, then run `dotnet run`:

<!-- example: getting-started-chat -->
```csharp
using LLamaServerClient.Chat;
using LLamaServerClient.Server;
using Microsoft.Extensions.AI;

await using LLamaServer server = await LLamaServer.StartAsync(
    new ModelParameters
    {
        Model = "./models/chat.gguf",
        ContextSize = 4096,
        AdditionalProperties = { ["offline"] = true }
    });

ChatCompletionModel model = server.Models.OfType<ChatCompletionModel>().Single();
using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(120));
ChatResponse response = await model.GetResponseAsync(
    [new(ChatRole.User, "Explain a rainbow in one sentence.")],
    cancellationToken: timeout.Token);
Console.WriteLine(response.Text);
```

`StartAsync(ModelParameters)` returns with the single model resident and ready
for inference. Selecting its adapter does not create another model or process.
The request token bounds this chat operation; pass a separate startup token to
`StartAsync` if you also need to cancel launch. Startup has its own five-minute
default deadline.

Keep the server alive while using its models. `await using` waits for cleanup
and stops the process this application started. Let it finish before reusing
the port. Canceling a startup token after startup succeeds does not stop the
server. Response wording depends on the model; a successful request returns
response messages and may also include usage and finish information.

## Choose the next task

For an already running server, including one on macOS, use
[connecting](connecting.md). Connection disposal releases client resources while
the external host keeps running. For multiple registered models, see
[start a router](server-start.md#start-a-router) and [load a model](models.md#load-a-model);
router discovery does not load models automatically.

Continue with [chat and streaming](chat.md), [standard AI interfaces](microsoft-extensions-ai.md),
or [troubleshooting](troubleshooting.md) if startup or inference fails.

[README](../README.md) · [Server startup](server-start.md) · [Models](models.md)
