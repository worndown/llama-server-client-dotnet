# Send messages and stream responses

Use a discovered chat model to send messages, retain history, and control
generation. Install `LLamaServer.Client` and configure a running server with a
chat GGUF and a compatible chat template. For managed startup, begin with
[getting started](getting-started.md); this guide connects to an existing host.

## Send a message

Replace the endpoint and `local-chat` with your server and exact discovered ID.
This complete setup loads a nonresident model and sends the first message:

<!-- example: chat-message -->
```csharp
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Extensions;
using LLamaServerClient.Server;
using Microsoft.Extensions.AI;

await using LLamaServer server = await LLamaServer.ConnectAsync(
    new Uri("http://localhost:8080/"));
using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
ChatCompletionModel model = server.Models.OfType<ChatCompletionModel>()
    .Single(candidate => candidate.Id == "local-chat");
if (model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
    await model.LoadAsync(timeout.Token);
List<ChatMessage> history = [new(ChatRole.User, "Suggest a name for a small bakery.")];
ChatOptions options = new() { MaxOutputTokens = 128 };
ChatResponse response = await model.GetResponseAsync(history, options, timeout.Token);
Console.WriteLine(response.Text);
```

The selected model fixes the request's model ID. `ChatOptions.ModelId` can match
it but cannot route the adapter to another model. Loaded and sleeping models can
serve requests with their current properties; inference may wake a sleeping model.
The client does not automatically load an unloaded model.

## Retain conversation history

Append this to [Send a message](#send-a-message). Store returned assistant messages,
then add the next user message. The server does not retain conversation history
on your behalf.

<!-- example: chat-history setup: chat-message -->
```csharp
history.AddRange(response.Messages);
history.Add(new(ChatRole.User, "Give that bakery a short slogan."));
ChatResponse followUp = await model.GetResponseAsync(history, options, timeout.Token);
history.AddRange(followUp.Messages);
Console.WriteLine(followUp.Text);
```

Preserving `Messages` keeps reasoning and tool calls when present, as well as
ordinary text. The adapter does not modify your input history. Manage its size
within the model's effective context limit; output tokens also consume context.
Use system messages or `ChatOptions.Instructions` for instructions that should
apply to the request.

## Stream a response

Append this independently to [Send a message](#send-a-message). Updates arrive as
the model generates content:

<!-- example: chat-stream setup: chat-message -->
```csharp
await foreach (ChatResponseUpdate update in model.GetStreamingResponseAsync(
    [new(ChatRole.User, "Describe a quiet morning in one sentence.")],
    options, timeout.Token))
{
    Console.Write(update.Text);
}
Console.WriteLine();
```

`Text` is convenient for displaying text; inspect `Contents` for reasoning,
function calls, or usage. To collect a stream into a response for history, use
`ToChatResponseAsync` on the update sequence. Breaking out of `await foreach`
disposes its enumerator and releases the request. Pass a token to bound generation.

## Configure generation

Append this independently to [Send a message](#send-a-message). The `MinP`
extension property requires `LLamaServerClient.Extensions`, imported in the setup:

<!-- example: chat-options setup: chat-message -->
```csharp
ChatOptions tuned = new() { MaxOutputTokens = 128, Temperature = 0.7f };
tuned.MinP = 0.05f;
ChatResponse tunedResponse = await model.GetResponseAsync(
    [new(ChatRole.User, "Name three common garden flowers.")], tuned, timeout.Token);
Console.WriteLine(tunedResponse.Text);
```

Other standard options include `TopP`, `TopK`, penalties, seed, and stop sequences.
Unset values retain native defaults. Use `AdditionalProperties` for native options
supported by your build. Typed values override corresponding native values.

## Inspect usage

Append this independently to [Send a message](#send-a-message):

<!-- example: chat-usage setup: chat-message -->
```csharp
Console.WriteLine($"Finish: {response.FinishReason}");
Console.WriteLine($"Input: {response.Usage?.InputTokenCount}; " +
    $"output: {response.Usage?.OutputTokenCount}; total: {response.Usage?.TotalTokenCount}");
```

Missing usage remains null. A token limit can end generation before the answer
is complete. Keep the owning server alive and await disposal after all requests.

[README](../README.md) · [Advanced chat](advanced-chat.md) · [AI interfaces](microsoft-extensions-ai.md) · [Troubleshooting](troubleshooting.md)
