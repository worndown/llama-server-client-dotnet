# Use tools, JSON, reasoning, and media

Use these features with a chat model and native template that support them.
Install `LLamaServer.Client` and the additional middleware package below. The
library supplies chat adapters; function execution belongs to your application
or invocation middleware. Each continuation on this page uses the complete setup
in [Select a model](#select-a-model).

```powershell
dotnet add package Microsoft.Extensions.AI --version 11.1.0
```

<!-- package: Microsoft.Extensions.AI@11.1.0 -->

## Select a model

Replace the endpoint and `local-chat` with a configured model's exact ID. Choose
models separately when your tools, reasoning, and media need different support.

<!-- example: advanced-chat-model -->
```csharp
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Server;
using Microsoft.Extensions.AI;

await using LLamaServer server = await LLamaServer.ConnectAsync(
    new Uri("http://localhost:8080/"));
using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
ChatCompletionModel model = server.Models.OfType<ChatCompletionModel>()
    .Single(candidate => candidate.Id == "local-chat");
if (model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
    await model.LoadAsync(timeout.Token);
Console.WriteLine($"{model.Id}: {model.Capabilities}; {model.InputModalities}");
```

Inspect advertised capabilities and the model publisher's requirements. Capability
metadata helps select features but does not guarantee every combination works
with the installed template. Keep the server alive through the whole workflow;
disposing an adapter or middleware pipeline does not stop the server.

## Invoke a function tool

Requires a tool-aware model and template supporting tool definitions, calls, and
tool-result history. Append this to [Select a model](#select-a-model). Invocation
middleware executes the small local function and sends its result back to the
model. Only expose functions your application intends to run.

<!-- example: advanced-chat-tools setup: advanced-chat-model -->
```csharp
using IChatClient client = new ChatClientBuilder(model)
    .UseFunctionInvocation(configure: invocation => invocation.MaximumIterationsPerRequest = 3)
    .Build();
AIFunction add = AIFunctionFactory.Create((int a, int b) => a + b,
    name: "AddNumbers", description: "Add two integers.");
ChatResponse answer = await client.GetResponseAsync(
    [new(ChatRole.User, "Use AddNumbers to add 17 and 25.")],
    new ChatOptions { Tools = [add] }, timeout.Token);
Console.WriteLine(answer.Text);
```

The iteration limit bounds tool loops. Models can choose whether to call a tool;
tool selection and parallel-call options still depend on template compliance.
Without middleware, inspect `FunctionCallContent`, execute the function yourself,
and return a matching `FunctionResultContent` in a tool message. Preserve call IDs
and assistant messages. Check `FunctionCallContent.Exception` before using
model-generated arguments, and handle failures in your application.

## Request structured JSON

Requires a native build and model/template compatible with JSON grammar constraints.
Append this independently to [Select a model](#select-a-model). The schema permits
one color field; the example parses the result before reading it.

<!-- example: advanced-chat-json setup: advanced-chat-model -->
```csharp
ChatOptions jsonOptions = new()
{
    ResponseFormat = ChatResponseFormat.ForJsonSchema(
        JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"color":{"type":"string","enum":["red"]}},
         "required":["color"],"additionalProperties":false}
        """), "Color", "The requested color.")
};
ChatResponse jsonResponse = await model.GetResponseAsync(
    [new(ChatRole.User, "Return a JSON object whose color is red.")], jsonOptions, timeout.Token);
using JsonDocument json = JsonDocument.Parse(jsonResponse.Text);
Console.WriteLine(json.RootElement.GetProperty("color").GetString());
```

For JSON without a schema, use `ChatResponseFormat.Json`. The server interprets
the schema. Combining active tools and JSON constraints can produce HTTP 400;
the client preserves that status. Allow enough output tokens for complete JSON
and validate the response against your application's expectations.

## Read reasoning content

Requires a reasoning model and template supporting the chosen effort and separate
reasoning output. Append this independently to [Select a model](#select-a-model).
Choose an effort advertised in `model.ReasoningEfforts`; this example uses `Low`.

<!-- example: advanced-chat-reasoning setup: advanced-chat-model -->
```csharp
ChatResponse reasoned = await model.GetResponseAsync(
    [new(ChatRole.User, "Calculate 17 times 19 and give a brief final answer.")],
    new ChatOptions
    {
        MaxOutputTokens = 512,
        Reasoning = new() { Effort = ReasoningEffort.Low, Output = ReasoningOutput.Full }
    }, timeout.Token);
foreach (TextReasoningContent reasoning in reasoned.Messages
    .SelectMany(message => message.Contents).OfType<TextReasoningContent>())
    Console.WriteLine(reasoning.Text);
Console.WriteLine(reasoned.Text);
```

`Full` requests separate reasoning in native `deepseek` format. `None` suppresses
semantic reasoning content but does not prevent reasoning generation. An effort
of `None` likewise does not guarantee zero reasoning tokens. Unset options preserve
server defaults; ordinary text is not parsed for thought tags. Retain returned
messages when sending reasoning history, and budget for reasoning tokens.

## Send an image

Requires image input support and a matching projector and media-aware template.
Append this independently to [Select a model](#select-a-model). Replace `image.png`
with an existing PNG file; its bytes must be nonempty.

<!-- example: advanced-chat-image setup: advanced-chat-model -->
```csharp
byte[] image = await File.ReadAllBytesAsync("image.png", timeout.Token);
ChatMessage message = new(ChatRole.User,
    [new TextContent("Describe this image briefly."), new DataContent(image, "image/png")]);
ChatResponse imageResponse = await model.GetResponseAsync(
    [message], new ChatOptions { MaxOutputTokens = 128 }, timeout.Token);
Console.WriteLine(imageResponse.Text);
```

Text and media order is preserved. `UriContent` can reference an image instead;
the server loads HTTP(S), data, and file references under its media access rules.
Use a reachable URI and a matching MIME type.

## Send audio or video

Check `InputModalities` for each media type and use a compatible native build,
projector, and template. Audio uses `DataContent(audioBytes, "audio/wav")` and
video uses `DataContent(videoBytes, "video/mp4")` in the same message pattern.
Audio and video bytes are sent as base64 payloads, while image bytes use image
data URIs. These inputs request text, reasoning, or tool-call responses; media
output is unsupported. A vision model does not necessarily accept audio.
Media tokens consume input context. Large images or video can require a larger
native context setting than a short text conversation.

[README](../README.md) · [Chat](chat.md) · [AI middleware](microsoft-extensions-ai.md) · [Troubleshooting](troubleshooting.md)
