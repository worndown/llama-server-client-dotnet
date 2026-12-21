using System.Text.Json;
using LLamaServerClient;
using Microsoft.Extensions.AI;

namespace IntegrationTests;

[TestClass]
[TestCategory("ChatSmoke")]
[DoNotParallelize]
public sealed class ChatCompletionModelTests
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConfiguredModelReturnsTextAndAggregatesStreaming(bool streaming)
    {
        using CancellationTokenSource timeout = new(RequestTimeout);
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        ChatCompletionModel model = await LoadModelAsync(server, timeout.Token);

        ChatResponse response = await InferAsync(model, [new(ChatRole.User, "What is 2 + 2? Reply with the number only.")],
            Options(), streaming, timeout.Token);

        AssertResponse(response, model.Id, ChatFinishReason.Stop);
        StringAssert.Contains(response.Text, "4");
        Assert.IsFalse(response.Messages[0].Contents.OfType<FunctionCallContent>().Any());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConfiguredModelReturnsActualReasoningAndText(bool streaming)
    {
        using CancellationTokenSource timeout = new(RequestTimeout);
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        ChatCompletionModel model = await LoadModelAsync(server, timeout.Token);
        ChatOptions options = new()
        {
            MaxOutputTokens = 384, Temperature = 0,
            Reasoning = new() { Effort = ReasoningEffort.Low, Output = ReasoningOutput.Full },
            AdditionalProperties = new() { ["reasoning_budget_tokens"] = 128 }
        };

        ChatResponse response = await InferAsync(model,
            [new(ChatRole.User, "Calculate 17 times 19. Think through the multiplication, then give a brief final answer.")],
            options, streaming, timeout.Token);

        AssertResponse(response, model.Id, ChatFinishReason.Stop);
        Assert.IsTrue(response.Messages[0].Contents.OfType<TextReasoningContent>().Any(content => !string.IsNullOrWhiteSpace(content.Text)),
            "The reasoning case must return actual separate reasoning, not just ordinary text.");
        StringAssert.Contains(response.Text, "323");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConfiguredModelCallsFunctionAndConsumesMatchingResult(bool streaming)
    {
        using CancellationTokenSource timeout = new(RequestTimeout);
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        ChatCompletionModel model = await LoadModelAsync(server, timeout.Token);
        AIFunctionDeclaration function = AIFunctionFactory.CreateDeclaration("AddNumbers", "Add two integers.",
            JsonSerializer.Deserialize<JsonElement>("""
                {"type":"object","properties":{"a":{"type":"integer"},"b":{"type":"integer"}},
                 "required":["a","b"],"additionalProperties":false}
                """));
        ChatOptions options = Options();
        options.Tools = [function];
        options.ToolMode = ChatToolMode.RequireSpecific("AddNumbers");
        options.AllowMultipleToolCalls = false;
        List<ChatMessage> messages = [new(ChatRole.User, "Use AddNumbers to add a=17 and b=25. Report the sum returned by the tool.")];

        ChatResponse first = await InferAsync(model, messages, options, streaming, timeout.Token);

        AssertResponse(first, model.Id, ChatFinishReason.ToolCalls);
        FunctionCallContent call = first.Messages[0].Contents.OfType<FunctionCallContent>().Single();
        Assert.IsFalse(string.IsNullOrWhiteSpace(call.CallId));
        Assert.AreEqual("AddNumbers", call.Name);
        Assert.IsNull(call.Exception);
        Assert.IsNotNull(call.Arguments);
        JsonElement arguments = JsonSerializer.SerializeToElement(call.Arguments);
        Assert.AreEqual(2, arguments.EnumerateObject().Count());
        Assert.AreEqual(17, arguments.GetProperty("a").GetInt32());
        Assert.AreEqual(25, arguments.GetProperty("b").GetInt32());
        JsonElement raw = (JsonElement)call.RawRepresentation!;
        Assert.AreEqual(call.CallId, raw.GetProperty("id").GetString());
        using JsonDocument rawArguments = JsonDocument.Parse(raw.GetProperty("function").GetProperty("arguments").GetString()!);
        Assert.IsTrue(JsonElement.DeepEquals(arguments, rawArguments.RootElement));

        int sum = arguments.GetProperty("a").GetInt32() + arguments.GetProperty("b").GetInt32();
        FunctionResultContent result = new(call.CallId, new { sum });
        Assert.AreEqual(call.CallId, result.CallId);
        Assert.AreEqual(42, JsonSerializer.SerializeToElement(result.Result).GetProperty("sum").GetInt32());
        messages.AddRange(first.Messages);
        messages.Add(new(ChatRole.Tool, [result]));
        options.ToolMode = ChatToolMode.None;

        ChatResponse final = await InferAsync(model, messages, options, streaming, timeout.Token);

        AssertResponse(final, model.Id, ChatFinishReason.Stop);
        StringAssert.Contains(final.Text, "42");
        Assert.IsFalse(final.Messages[0].Contents.OfType<FunctionCallContent>().Any());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ConfiguredModelReturnsJsonWithAndWithoutSchema(bool streaming, bool schema)
    {
        using CancellationTokenSource timeout = new(RequestTimeout);
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        ChatCompletionModel model = await LoadModelAsync(server, timeout.Token);
        ChatOptions options = Options();
        options.ResponseFormat = schema
            ? ChatResponseFormat.ForJsonSchema(JsonSerializer.Deserialize<JsonElement>("""
                {"type":"object","properties":{"color":{"type":"string","enum":["red"]},"count":{"type":"integer","enum":[2]}},
                 "required":["color","count"],"additionalProperties":false}
                """), "ColorCount", "A color and its count.")
            : ChatResponseFormat.Json;

        ChatResponse response = await InferAsync(model,
            [new(ChatRole.User, "Return a JSON object with color set to red and count set to 2. No other properties or commentary.")],
            options, streaming, timeout.Token);

        AssertResponse(response, model.Id, ChatFinishReason.Stop);
        using JsonDocument document = JsonDocument.Parse(response.Text);
        JsonElement value = document.RootElement;
        Assert.AreEqual(JsonValueKind.Object, value.ValueKind);
        Assert.AreEqual(2, value.EnumerateObject().Count());
        Assert.AreEqual("red", value.GetProperty("color").GetString());
        Assert.AreEqual(2, value.GetProperty("count").GetInt32());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConfiguredVisionModelDescribesImage(bool streaming)
    {
        using CancellationTokenSource timeout = new(RequestTimeout);
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        ChatCompletionModel model = await LoadModelAsync(server, timeout.Token);
        Assert.IsTrue(model.InputModalities.HasFlag(ModelModalities.Image), $"Model '{model.Id}' must support image input.");
        string? configured = Environment.GetEnvironmentVariable("LLAMA_SERVER_CHAT_IMAGE");
        bool fixture = string.IsNullOrWhiteSpace(configured);
        string path = fixture ? Path.Combine(AppContext.BaseDirectory, "Fixtures", "red.png") : configured!;
        byte[] bytes = await File.ReadAllBytesAsync(path, timeout.Token);
        ChatMessage message = new(ChatRole.User,
            [new TextContent("Briefly describe the image and name its main color."), new DataContent(bytes, MediaType(path, ModelModalities.Image))]);

        ChatResponse response = await InferAsync(model, [message], Options(), streaming, timeout.Token);

        AssertResponse(response, model.Id, ChatFinishReason.Stop);
        Assert.IsFalse(string.IsNullOrWhiteSpace(response.Text));
        if (fixture) { StringAssert.Contains(response.Text.ToLowerInvariant(), "red"); }
    }

    [TestMethod]
    [DataRow(ModelModalities.Audio, "LLAMA_SERVER_CHAT_AUDIO", false)]
    [DataRow(ModelModalities.Audio, "LLAMA_SERVER_CHAT_AUDIO", true)]
    [DataRow(ModelModalities.Video, "LLAMA_SERVER_CHAT_VIDEO", false)]
    [DataRow(ModelModalities.Video, "LLAMA_SERVER_CHAT_VIDEO", true)]
    public async Task ConfiguredCompatibleModelDescribesOptionalMedia(ModelModalities modality, string variable, bool streaming)
    {
        string path = RequireConfiguration(variable);
        using CancellationTokenSource timeout = new(RequestTimeout);
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        ChatCompletionModel model = await LoadModelAsync(server, timeout.Token);
        Assert.IsTrue(model.InputModalities.HasFlag(modality), $"Model '{model.Id}' must support {modality} input; configured incompatible cases fail.");
        byte[] bytes = await File.ReadAllBytesAsync(path, timeout.Token);
        ChatMessage message = new(ChatRole.User,
            [new TextContent($"Briefly describe the supplied {modality.ToString().ToLowerInvariant()}."), new DataContent(bytes, MediaType(path, modality))]);

        ChatResponse response = await InferAsync(model, [message], Options(), streaming, timeout.Token);

        AssertResponse(response, model.Id, ChatFinishReason.Stop);
        Assert.IsFalse(string.IsNullOrWhiteSpace(response.Text));
    }

    private static ChatOptions Options()
        => new()
        {
            MaxOutputTokens = 128, Temperature = 0,
            AdditionalProperties = new() { ["reasoning_budget_tokens"] = 0 }
        };

    private static string RequireConfiguration(string variable)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value))
        {
            Assert.Inconclusive($"Set {variable} to enable this chat smoke test.");
        }

        return value;
    }

    private static Task<LLamaServer> ConnectAsync(CancellationToken cancellationToken)
        => LLamaServer.ConnectAsync(new Uri(RequireConfiguration("LLAMA_SERVER_ENDPOINT")),
            Environment.GetEnvironmentVariable("LLAMA_SERVER_API_KEY"), cancellationToken: cancellationToken);

    private static async Task<ChatCompletionModel> LoadModelAsync(LLamaServer server, CancellationToken cancellationToken)
    {
        string? configured = Environment.GetEnvironmentVariable("LLAMA_SERVER_CHAT_MODEL");
        string modelId = string.IsNullOrWhiteSpace(configured) ? "Qwen4-35B-A3B" : configured;
        Model? selected = server.Models.SingleOrDefault(model => model.Id == modelId);
        Assert.IsNotNull(selected, $"Install and configure model '{modelId}' on the server before running this test.");
        Assert.IsInstanceOfType<ChatCompletionModel>(selected, $"Model '{modelId}' must be classified for chat completion.");
        Assert.IsTrue(selected.Status is ModelStatus.Loaded or ModelStatus.Sleeping or ModelStatus.Unloaded or ModelStatus.Loading,
            $"Model '{modelId}' must be available without downloading before running this test.");
        ChatCompletionModel model = (ChatCompletionModel)selected;
        if (model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
        {
            await model.LoadAsync(cancellationToken);
        }

        Assert.IsTrue(model.InputModalities.HasFlag(ModelModalities.Text));
        Assert.IsTrue(model.OutputModalities.HasFlag(ModelModalities.Text));
        return model;
    }

    private static async Task<ChatResponse> InferAsync(IChatClient client, IEnumerable<ChatMessage> messages,
        ChatOptions options, bool streaming, CancellationToken cancellationToken)
    {
        if (!streaming) { return await client.GetResponseAsync(messages, options, cancellationToken); }

        List<ChatResponseUpdate> updates = [];
        await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            updates.Add(update);
        }

        ChatResponse response = updates.ToChatResponse();
        Assert.IsTrue(updates.Count > 0);
        Assert.IsTrue(updates.All(update => update.ResponseId == response.ResponseId && update.ModelId == response.ModelId));
        Assert.IsTrue(updates.Where(update => update.MessageId is not null).All(update => update.MessageId == response.ResponseId));
        Assert.AreEqual(1, updates.Count(update => update.FinishReason is not null));
        Assert.AreEqual(1, updates.Count(update => update.Contents.OfType<UsageContent>().Any()));
        Assert.AreEqual(string.Concat(updates.SelectMany(update => update.Contents).OfType<TextContent>().Select(content => content.Text)), response.Text);
        Assert.AreEqual(string.Concat(updates.SelectMany(update => update.Contents).OfType<TextReasoningContent>().Select(content => content.Text)),
            string.Concat(response.Messages.SelectMany(message => message.Contents).OfType<TextReasoningContent>().Select(content => content.Text)));
        Assert.AreEqual(updates.SelectMany(update => update.Contents).OfType<FunctionCallContent>().Count(),
            response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().Count());
        UsageDetails usage = updates.SelectMany(update => update.Contents).OfType<UsageContent>().Single().Details;
        Assert.IsNotNull(response.Usage);
        Assert.AreEqual(usage.InputTokenCount, response.Usage.InputTokenCount);
        Assert.AreEqual(usage.OutputTokenCount, response.Usage.OutputTokenCount);
        Assert.AreEqual(usage.TotalTokenCount, response.Usage.TotalTokenCount);
        return response;
    }

    private static void AssertResponse(ChatResponse response, string modelId, ChatFinishReason finishReason)
    {
        Assert.AreEqual(modelId, response.ModelId);
        Assert.IsFalse(string.IsNullOrWhiteSpace(response.ResponseId));
        Assert.IsNotNull(response.CreatedAt);
        Assert.AreEqual(finishReason, response.FinishReason);
        Assert.HasCount(1, response.Messages);
        Assert.AreEqual(ChatRole.Assistant, response.Messages[0].Role);
        Assert.AreEqual(response.ResponseId, response.Messages[0].MessageId);
        Assert.IsNotNull(response.Usage);
        Assert.IsTrue(response.Usage.InputTokenCount is > 0);
        Assert.IsTrue(response.Usage.OutputTokenCount is >= 0);
        Assert.IsTrue(response.Usage.TotalTokenCount is > 0);
        Assert.IsTrue(response.Usage.CachedInputTokenCount is null or >= 0);
        Assert.IsTrue(response.Usage.ReasoningTokenCount is null or >= 0);
        Assert.IsTrue(response.Usage.TotalTokenCount >= response.Usage.InputTokenCount);
        Assert.IsTrue(response.Usage.TotalTokenCount >= response.Usage.OutputTokenCount);
        if (response.AdditionalProperties?.TryGetValue("timings", out object? timings) == true)
        {
            AssertFiniteNonnegative((JsonElement)timings!);
        }
    }

    private static void AssertFiniteNonnegative(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            Assert.IsTrue(value.TryGetDouble(out double number) && double.IsFinite(number) && number >= 0);
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in value.EnumerateObject()) { AssertFiniteNonnegative(property.Value); }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray()) { AssertFiniteNonnegative(item); }
        }
    }

    private static string MediaType(string path, ModelModalities modality)
        => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif",
            ".wav" => "audio/wav", ".mp3" => "audio/mpeg", ".m4a" => "audio/mp4", ".flac" => "audio/flac", ".ogg" => "audio/ogg",
            ".mp4" => "video/mp4", ".webm" => "video/webm", ".mov" => "video/quicktime", ".avi" => "video/x-msvideo",
            _ => throw new AssertFailedException($"Use a supported {modality} file extension for the smoke input.")
        };
}
