using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Transport;
using Microsoft.Extensions.AI;

namespace UnitTests;

[TestClass]
[TestCategory("ChatNonstreaming")]
public sealed partial class ChatNonstreamingTests
{
    private const string TextResponse = """
                                        {"id":"chat-123","model":"server-model","created":1735689600,
                                         "choices":[{"index":0,"message":{"role":"assistant","content":"Hello, café 🌍!"},"finish_reason":"stop"}]}
                                        """;

    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task TextExchangeSendsExactAuthenticatedNonstreamingPayloadAndReturnsChatValues()
    {
        using Context context = new("folder/model with spaces&model=other#fragment");
        ChatResponse response = await context.Model.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "  Hello\n") { AuthorName = "user" }],
            new ChatOptions { Instructions = "Be brief", Temperature = 0.25f, MaxOutputTokens = 12 }).WaitAsync(Watchdog);

        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>($$"""
                                                                                       {"model":{{JsonSerializer.Serialize(context.Model.Id)}},"stream":false,"temperature":0.25,"max_completion_tokens":12,
                                                                                        "messages":[{"role":"system","content":"Be brief"},{"role":"user","name":"user","content":"  Hello\n"}]}
                                                                                       """), context.Payload));
        Assert.AreEqual(1, context.RequestCount);
        Assert.AreEqual("chat-123", response.ResponseId);
        Assert.AreEqual("server-model", response.ModelId);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1735689600), response.CreatedAt);
        Assert.AreEqual(ChatFinishReason.Stop, response.FinishReason);
        Assert.AreEqual("Hello, café 🌍!", response.Text);
        Assert.HasCount(1, response.Messages);
        ChatMessage message = response.Messages[0];
        Assert.AreEqual(ChatRole.Assistant, message.Role);
        Assert.AreEqual(response.ResponseId, message.MessageId);
        Assert.AreEqual(response.CreatedAt, message.CreatedAt);
        Assert.IsNull(message.AuthorName);
        Assert.HasCount(1, message.Contents);
        Assert.IsInstanceOfType<TextContent>(message.Contents[0]);
        Assert.IsNull(response.Usage);
    }

    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n")]
    public async Task JsonTextPreservesUnicodeEscapesAndWhitespace(string lineEnding)
    {
        using Context context = new();
        string literal = "café 🌍 \"cedar\" \\ path\n  spaced\t終わり".Replace("\n", lineEnding, StringComparison.Ordinal);
        string content = """{"value":"café 🌍 \"cedar\" \\ path\n  spaced\t終わり"}""";
        if (lineEnding == "\r\n")
        {
            content = content.Replace("\\n", "\\r\\n", StringComparison.Ordinal);
        }

        context.Respond = (_, _) => Task.FromResult(Json(ChangeResponse("choices.0.message.content", JsonSerializer.Serialize(content))));

        ChatResponse response = await context.Model.GetResponseAsync(
            [new ChatMessage(ChatRole.User, literal)], new ChatOptions { ResponseFormat = ChatResponseFormat.Json }).WaitAsync(Watchdog);

        Assert.AreEqual(literal, context.Payload.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.AreEqual("json_object", context.Payload.GetProperty("response_format").GetProperty("type").GetString());
        Assert.AreEqual(content, response.Text);
        using JsonDocument json = JsonDocument.Parse(response.Text);
        Assert.AreEqual(literal, json.RootElement.GetProperty("value").GetString());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("null")]
    [DataRow("\"\"")]
    public async Task MissingNullAndEmptyTextStillReturnOneAssistantMessage(string? content)
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json(ChangeResponse("choices.0.message.content", content)));

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "")]).WaitAsync(Watchdog);

        Assert.HasCount(1, response.Messages);
        Assert.AreEqual(ChatRole.Assistant, response.Messages[0].Role);
        Assert.AreEqual("chat-123", response.Messages[0].MessageId);
        Assert.AreEqual("", response.Text);
        Assert.IsTrue(response.Messages[0].Contents.All(item => item is TextContent));
        if (content == "\"\"")
        {
            Assert.HasCount(1, response.Messages[0].Contents);
            Assert.IsInstanceOfType<TextContent>(response.Messages[0].Contents[0]);
        }
    }

    [TestMethod]
    [DataRow("stop")]
    [DataRow("length")]
    [DataRow("content_filter")]
    [DataRow("tool_calls")]
    [DataRow("future_reason")]
    [DataRow("MiXeD reason ")]
    public async Task FinishReasonsRetainTheirOriginalValue(string reason)
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json(ChangeResponse("choices.0.finish_reason", JsonSerializer.Serialize(reason))));

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog);

        Assert.AreEqual(reason, response.FinishReason?.Value);
    }

    [TestMethod]
    [DataRow(-62135596800L)]
    [DataRow(-1L)]
    [DataRow(0L)]
    [DataRow(253402300799L)]
    public async Task ValidUnixTimestampBoundariesAreAccepted(long seconds)
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json(ChangeResponse("created", JsonSerializer.Serialize(seconds))));

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog);

        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(seconds), response.CreatedAt);
        Assert.AreEqual(response.CreatedAt, response.Messages[0].CreatedAt);
    }

    [TestMethod]
    public async Task MetadataAndRawJsonRemainUsableAfterDisposalAndLaterRequests()
    {
        using Context context = new();
        const string body = """
                            {"id":"metadata-id","model":"model-alias","created":1735689600,"object":"chat.completion",
                             "system_fingerprint":"fingerprint","timings":{"prompt_n":10,"nested":[{"value":2}]},"future":{"array":[null,true,3]},
                             "usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12,"prompt_tokens_details":{"cached_tokens":7},"future":99},
                             "choices":[{"index":0,"finish_reason":"future_finish","logprobs":{"content":[{"token":"answer","logprob":-0.5}]},"choice_extra":[1,2],
                                         "message":{"role":"CuStOm","content":"answer","name":"café 🌍","created":1735689601,"message_extra":{"value":[4]},
                                                    "reasoning_content":"","tool_calls":[],"audio":null}}]}
                            """;
        context.Respond = (_, _) => Task.FromResult(Json(body));
        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog);
        context.Respond = (_, _) => Task.FromResult(Json(TextResponse));
        await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
        context.Dispose();

        ChatMessage message = response.Messages[0];
        Assert.AreEqual("CuStOm", message.Role.Value);
        Assert.AreEqual("café 🌍", message.AuthorName);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1735689601), message.CreatedAt);
        using JsonDocument expected = JsonDocument.Parse(body);
        Assert.IsTrue(JsonElement.DeepEquals(expected.RootElement, (JsonElement)response.RawRepresentation!));
        Assert.IsTrue(JsonElement.DeepEquals(expected.RootElement.GetProperty("choices")[0].GetProperty("message"), (JsonElement)message.RawRepresentation!));
        Assert.AreEqual(2, ((JsonElement)response.AdditionalProperties!["timings"]!).GetProperty("nested")[0].GetProperty("value").GetInt32());
        Assert.AreEqual("fingerprint", ((JsonElement)response.AdditionalProperties["system_fingerprint"]!).GetString());
        Assert.AreEqual(JsonValueKind.Null, ((JsonElement)response.AdditionalProperties["future"]!).GetProperty("array")[0].ValueKind);
        Assert.AreEqual(-0.5, ((JsonElement)message.AdditionalProperties!["logprobs"]!).GetProperty("content")[0].GetProperty("logprob").GetDouble());
        Assert.AreEqual(2, ((JsonElement)message.AdditionalProperties["choice_extra"]!)[1].GetInt32());
        Assert.AreEqual(4, ((JsonElement)message.AdditionalProperties["message_extra"]!).GetProperty("value")[0].GetInt32());
        Assert.AreEqual("", ((JsonElement)message.AdditionalProperties["reasoning_content"]!).GetString());
        Assert.AreEqual(0, ((JsonElement)message.AdditionalProperties["tool_calls"]!).GetArrayLength());
        Assert.AreEqual(JsonValueKind.Null, ((JsonElement)message.AdditionalProperties["audio"]!).ValueKind);
        Assert.IsFalse(response.AdditionalProperties.ContainsKey("logprobs"));
        Assert.IsFalse(message.AdditionalProperties.ContainsKey("timings"));
        Assert.IsFalse(response.AdditionalProperties.ContainsKey("id"));
        Assert.IsFalse(message.AdditionalProperties.ContainsKey("content"));
        Assert.AreEqual(7L, response.Usage!.CachedInputTokenCount);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("{\"prompt_tokens\":0}")]
    [DataRow("{\"completion_tokens\":2147483648}")]
    [DataRow("{\"total_tokens\":9223372036854775807}")]
    [DataRow("{\"prompt_tokens_details\":null}")]
    [DataRow("{\"prompt_tokens_details\":{}}")]
    [DataRow("{\"prompt_tokens_details\":{\"cached_tokens\":9223372036854775807}}")]
    [DataRow("{\"prompt_tokens\":10,\"completion_tokens\":2,\"total_tokens\":12,\"prompt_tokens_details\":{\"cached_tokens\":0},\"completion_tokens_details\":{\"reasoning_tokens\":1}}")]
    public async Task OptionalUsageMapsOnlyReportedNonnegative64BitCounts(string? usage)
    {
        using Context context = new();
        JsonObject body = JsonNode.Parse(ChangeResponse("usage", usage))!.AsObject();
        body["timings"] = JsonNode.Parse("""{"prompt_n":50,"predicted_n":60}""");
        context.Respond = (_, _) => Task.FromResult(Json(body.ToJsonString()));

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog);

        if (usage is null or "null")
        {
            Assert.IsNull(response.Usage);
            return;
        }

        JsonNode expected = JsonNode.Parse(usage)!;
        Assert.IsNotNull(response.Usage);
        Assert.AreEqual(expected["prompt_tokens"]?.GetValue<long>(), response.Usage.InputTokenCount);
        Assert.AreEqual(expected["completion_tokens"]?.GetValue<long>(), response.Usage.OutputTokenCount);
        Assert.AreEqual(expected["total_tokens"]?.GetValue<long>(), response.Usage.TotalTokenCount);
        Assert.AreEqual(expected["prompt_tokens_details"]?["cached_tokens"]?.GetValue<long>(), response.Usage.CachedInputTokenCount);
        Assert.IsNull(response.Usage.ReasoningTokenCount);
    }

    [TestMethod]
    [DataRow("audio", "{\"data\":\"AQ==\"}")]
    [DataRow("images", "[{\"url\":\"image.png\"}]")]
    [DataRow("video", "{\"url\":\"video.mp4\"}")]
    [DataRow("function_call", "{\"name\":\"tool\",\"arguments\":\"{}\"}")]
    public async Task UnsupportedSemanticContentFailsExplicitlyAndRetainsOwnedWireJson(string field, string value)
    {
        using Context context = new();
        string body = ChangeResponse($"choices.0.message.{field}", value);
        context.Respond = (_, _) => Task.FromResult(Json(body));

        NotSupportedException error = await Assert.ThrowsExactlyAsync<NotSupportedException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog));

        context.Respond = (_, _) => Task.FromResult(Json(TextResponse));
        await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
        using JsonDocument expected = JsonDocument.Parse(body);
        Assert.IsTrue(JsonElement.DeepEquals(expected.RootElement, (JsonElement)error.Data["RawRepresentation"]!));
        Assert.AreEqual(2, context.RequestCount);
    }

    private static string ChangeResponse(string path, string? value)
    {
        JsonNode root = JsonNode.Parse(TextResponse)!;
        string[] parts = path.Split('.');
        JsonNode parent = root;
        foreach (string part in parts[..^1])
        {
            parent = (parent is JsonArray array ? array[int.Parse(part)] : parent[part])!;
        }

        if (value is null)
        {
            parent.AsObject().Remove(parts[^1]);
        }
        else
        {
            parent[parts[^1]] = JsonNode.Parse(value);
        }

        return root.ToJsonString();
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body) };

    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Context : IDisposable
    {
        private readonly RestClient client;
        private readonly CancellationTokenSource lifetime = new(Watchdog);
        private bool disposed;
        private int requestCount;

        public Context(string id = "test-model")
        {
            this.HttpClient = new HttpClient(new TestHttpMessageHandler(async (request, token) =>
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
                Assert.AreEqual("test-key", request.Headers.Authorization?.Parameter);
                Assert.AreEqual("", request.RequestUri!.Query);
                Assert.AreEqual("", request.RequestUri.Fragment);
                Assert.IsTrue(request.RequestUri.AbsolutePath is "/api/v1/chat/completions" or "/api/models/load" or "/api/models/unload");
                Assert.AreEqual("application/json", request.Content!.Headers.ContentType?.MediaType);
                this.Payload = JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync(token));
                Interlocked.Increment(ref this.requestCount);
                return await this.Respond(request.RequestUri.AbsolutePath, token);
            }));
            this.client = new RestClient(new Uri("http://localhost/api/"), "test-key", this.HttpClient);
            this.Model = new ChatCompletionModel(id, this.client, this.lifetime.Token);
            this.Model.InitializeModelProperties(new ModelPropsDto());
        }

        public ChatCompletionModel Model { get; }
        public HttpClient HttpClient { get; }
        public JsonElement Payload { get; private set; }
        public int RequestCount => Volatile.Read(ref this.requestCount);
        public CancellationToken LifetimeToken => this.lifetime.Token;

        public Func<string, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }
            = (path, _) => Task.FromResult(Json(path == "/api/v1/chat/completions" ? TextResponse : "{\"success\":true}"));

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            this.disposed = true;
            this.lifetime.Cancel();
            this.lifetime.Dispose();
            this.client.Dispose();
            this.HttpClient.Dispose();
        }

        public void CancelLifetime() => this.lifetime.Cancel();
    }
}