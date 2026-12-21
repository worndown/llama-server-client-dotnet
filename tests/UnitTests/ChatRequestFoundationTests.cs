using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.DTO;
using Microsoft.Extensions.AI;

namespace UnitTests;

[TestClass]
[TestCategory("ChatRequestFoundation")]
public sealed partial class ChatRequestFoundationTests
{
    [TestMethod]
    public void TextPayloadPreservesRolesNamesInstructionsAndContentExactly()
    {
        using PayloadContext context = new("folder/model with spaces");
        context.Model.InitializeModelProperties(new ModelPropsDto { ModelAlias = "different-alias" });
        ChatMessage[] messages = [
            new(ChatRole.System, "existing instructions"),
            new(ChatRole.User, [new TextContent(" first "), new TextContent(""), new TextContent("\tsecond\n")]) { AuthorName = "café 🌍" },
            new(ChatRole.Assistant, "answer") { AuthorName = "" },
            new(ChatRole.Tool, "tool text"),
            new(new ChatRole("CuStOm"), "a\0b"),
            new(ChatRole.User, ""),
            new(ChatRole.Assistant, [])
        ];

        JsonObject payload = context.Build(messages, new ChatOptions { Instructions = "  additional\r\n" });

        AssertPayload("""
            {
              "model": "folder/model with spaces",
              "stream": false,
              "messages": [
                { "role": "system", "content": "  additional\r\n" },
                { "role": "system", "content": "existing instructions" },
                { "role": "user", "name": "café 🌍", "content": " first \tsecond\n" },
                { "role": "assistant", "content": "answer" },
                { "role": "tool", "content": "tool text" },
                { "role": "CuStOm", "content": "a\u0000b" },
                { "role": "user", "content": "" },
                { "role": "assistant", "content": "" }
              ]
            }
            """, payload);
        Assert.AreEqual(0, context.Requests);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    public void UnsetOptionsAndEmptyInstructionsPreserveServerDefaults(string? instructions)
    {
        using PayloadContext context = new();

        JsonObject payload = context.Build([new(ChatRole.User, "text")], new ChatOptions { Instructions = instructions });

        AssertPayload("""
            { "model": "test-model", "stream": false, "messages": [{ "role": "user", "content": "text" }] }
            """, payload);
        Assert.IsTrue(JsonNode.DeepEquals(payload, context.Build([new(ChatRole.User, "text")])));
    }

    [TestMethod]
    public void WhitespaceInstructionsArePreservedAsASystemMessage()
    {
        using PayloadContext context = new();

        JsonObject payload = context.Build([new(ChatRole.User, "")], new ChatOptions { Instructions = " \t" });

        AssertPayload("""
            {
              "model": "test-model", "stream": false,
              "messages": [{ "role": "system", "content": " \t" }, { "role": "user", "content": "" }]
            }
            """, payload);
    }

    [TestMethod]
    public void CoreOptionsAreMappedExactly()
    {
        using PayloadContext context = new();
        ChatOptions options = new()
        {
            ModelId = context.Model.Id, Temperature = 0.25f, TopP = 0.75f, TopK = 37,
            FrequencyPenalty = -0.5f, PresencePenalty = 0.5f, Seed = long.MaxValue,
            MaxOutputTokens = 123, StopSequences = ["stop", "\n", ""]
        };

        JsonObject payload = context.Build([new(ChatRole.User, "text")], options);

        AssertPayload("""
            {
              "model": "test-model", "stream": false, "messages": [{ "role": "user", "content": "text" }],
              "temperature": 0.25, "top_p": 0.75, "top_k": 37,
              "frequency_penalty": -0.5, "presence_penalty": 0.5,
              "seed": 9223372036854775807, "max_completion_tokens": 123, "stop": ["stop", "\n", ""]
            }
            """, payload);
    }

    [TestMethod]
    public void ExplicitZeroOptionsAndEmptyStopsAreNotOmitted()
    {
        using PayloadContext context = new();
        ChatOptions options = new()
        {
            Temperature = 0, TopP = 0, TopK = 0, FrequencyPenalty = 0, PresencePenalty = 0,
            Seed = 0, MaxOutputTokens = 0, StopSequences = []
        };

        JsonObject payload = context.Build([new(ChatRole.User, "")], options);

        AssertPayload("""
            {
              "model": "test-model", "stream": false, "messages": [{ "role": "user", "content": "" }],
              "temperature": 0, "top_p": 0, "top_k": 0, "frequency_penalty": 0,
              "presence_penalty": 0, "seed": 0, "max_completion_tokens": 0, "stop": []
            }
            """, payload);
    }

    [TestMethod]
    public void SnapshotEnumeratesSourceOnceAndRetainsIndependentMessagesAndOptions()
    {
        using PayloadContext context = new();
        TextContent text = new("original");
        List<AIContent> contents = [text, new TextContent(" text")];
        ChatMessage message = new(new ChatRole("CuStOm"), contents) { AuthorName = "author" };
        List<ChatMessage> source = [message];
        List<string> stops = ["stop"];
        JsonObject raw = JsonNode.Parse("""{ "raw": { "items": [1] } }""")!.AsObject();
        JsonObject native = new() { ["items"] = new JsonArray(2) };
        Dictionary<string, object?> dictionary = new() { ["items"] = new List<int> { 3 } };
        ChatOptions options = new()
        {
            Instructions = "instructions", Temperature = 0.25f, StopSequences = stops,
            RawRepresentationFactory = _ => raw,
            AdditionalProperties = new() { ["native"] = native, ["dictionary"] = dictionary }
        };
        int enumerations = 0;
        int disposals = 0;
        IEnumerable<ChatMessage> Messages()
        {
            Assert.AreEqual(1, ++enumerations);
            try
            {
                foreach (ChatMessage item in source)
                {
                    yield return item;
                }
            }
            finally
            {
                disposals++;
            }
        }

        ChatCompletionRequestBuilder builder = new(context.Model, Messages(), options, false);
        Assert.AreSame(contents, message.Contents);
        CollectionAssert.AreEqual(new AIContent[] { text, contents[1] }, contents);
        Assert.AreEqual("original", text.Text);
        Assert.AreEqual("author", message.AuthorName);
        Assert.AreEqual("CuStOm", message.Role.Value);
        Assert.AreSame(stops, options.StopSequences);
        CollectionAssert.AreEqual(new[] { "stop" }, stops);
        AssertPayload("""{ "raw": { "items": [1] } }""", raw);
        AssertPayload("""{ "items": [2] }""", native);
        Assert.AreEqual(2, options.AdditionalProperties.Count);

        text.Text = "changed";
        message.Role = ChatRole.Assistant;
        message.AuthorName = "changed";
        contents.Clear();
        source.Clear();
        stops.Clear();
        options.Instructions = "changed";
        options.Temperature = 1;
        raw["raw"]!["items"]![0] = 4;
        native["items"]![0] = 5;
        ((List<int>)dictionary["items"]!)[0] = 6;
        options.AdditionalProperties.Clear();

        JsonObject first = builder.Build(ModelModalities.Text);
        AssertPayload("""
            {
              "model": "test-model", "stream": false,
              "messages": [{ "role": "system", "content": "instructions" },
                           { "role": "CuStOm", "name": "author", "content": "original text" }],
              "temperature": 0.25, "stop": ["stop"], "raw": { "items": [1] },
              "native": { "items": [2] }, "dictionary": { "items": [3] }
            }
            """, first);
        JsonObject second = builder.Build(ModelModalities.Text);
        first["messages"]![0]!["content"] = "changed payload";
        first["raw"]!["items"]![0] = 7;
        Assert.AreEqual("instructions", second["messages"]![0]!["content"]!.GetValue<string>());
        Assert.AreEqual(1, second["raw"]!["items"]![0]!.GetValue<int>());
        Assert.AreEqual(4, raw["raw"]!["items"]![0]!.GetValue<int>());
        Assert.AreEqual(1, enumerations);
        Assert.AreEqual(1, disposals);
        Assert.AreEqual(0, context.Requests);
    }

    [TestMethod]
    public void SnapshotRejectsNullEmptyAndInvalidMessages()
    {
        using PayloadContext context = new();

        Assert.ThrowsExactly<ArgumentNullException>(() => context.Build(null!));
        Assert.ThrowsExactly<ArgumentException>(() => context.Build([]));
        Assert.ThrowsExactly<ArgumentException>(() => context.Build([null!]));
        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new(ChatRole.User, "valid"), null!]));
        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new(default(ChatRole), "text")]));
        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new(ChatRole.User, [null!])]));
        Assert.ThrowsExactly<ArgumentException>(() => context.Build([], new ChatOptions { Instructions = "instructions" }));
        Assert.AreEqual(0, context.Requests);
    }

    [TestMethod]
    [DataRow("function-call")]
    [DataRow("function-result")]
    [DataRow("reasoning")]
    [DataRow("image")]
    [DataRow("audio")]
    [DataRow("video")]
    [DataRow("uri")]
    public void AdvancedContentIsRejectedUntilItsPhase(string kind)
    {
        using PayloadContext context = new();
        AIContent content = kind switch
        {
            "function-call" => new FunctionCallContent("call", "function", new Dictionary<string, object?>()),
            "function-result" => new FunctionResultContent("call", new Dictionary<string, object?> { ["result"] = 1 }),
            "reasoning" => new TextReasoningContent("thinking"),
            "image" => new DataContent(new byte[] { 1 }, "image/png"),
            "audio" => new DataContent(new byte[] { 1 }, "audio/wav"),
            "video" => new DataContent(new byte[] { 1 }, "video/mp4"),
            "uri" => new UriContent("https://example.com/image.png", "image/png"),
            _ => throw new AssertFailedException("Unsupported test content.")
        };

        Assert.ThrowsExactly<NotSupportedException>(() => context.Build([new(ChatRole.Assistant, [new TextContent("text"), content])]));
        Assert.AreEqual(0, context.Requests);
    }

    [TestMethod]
    public void ConversionUsesCapturedModalitiesAndKeepsSnapshotReusableAfterFailure()
    {
        using PayloadContext context = new();
        ChatCompletionRequestBuilder builder = new(context.Model, [new(ChatRole.User, "")], null, false);
        context.Model.UpdateModelInfo(new ModelDto
        {
            Id = context.Model.Id, Architecture = new ModelArchitectureDto { InputModalities = ["image"] }
        });

        NotSupportedException error = Assert.ThrowsExactly<NotSupportedException>(() => builder.Build(context.Model.InputModalities));
        JsonObject payload = builder.Build(ModelModalities.Text);

        StringAssert.Contains(error.Message, context.Model.Id);
        StringAssert.Contains(error.Message, "Text");
        AssertPayload("""
            { "model": "test-model", "stream": false, "messages": [{ "role": "user", "content": "" }] }
            """, payload);
    }

    [TestMethod]
    public void ServiceDiscoveryReturnsMatchingInstanceTypesAndMetadata()
    {
        using PayloadContext context = new("folder/model", new Uri("https://example.com:8443/prefix?configured=true"));

        Assert.AreSame(context.Model, context.Model.GetService(typeof(ChatCompletionModel)));
        Assert.AreSame(context.Model, context.Model.GetService(typeof(Model)));
        Assert.AreSame(context.Model, context.Model.GetService(typeof(IChatClient)));
        Assert.AreSame(context.Model, context.Model.GetService(typeof(IDisposable)));
        Assert.AreSame(context.Model, context.Model.GetService(typeof(object)));
        ChatClientMetadata metadata = (ChatClientMetadata)context.Model.GetService(typeof(ChatClientMetadata))!;

        Assert.AreEqual("llamacpp", metadata.ProviderName);
        Assert.AreEqual(context.Client.BaseUri, metadata.ProviderUri);
        Assert.AreEqual(context.Model.Id, metadata.DefaultModelId);
        Assert.AreEqual(new Uri("https://example.com:8443/v1/chat/completions"), context.Client.ResolveEndpoint("v1/chat/completions"));
        Assert.AreEqual(0, context.Requests);
    }

    [TestMethod]
    public void ServiceDiscoveryRejectsNullAndReturnsNullForUnknownOrKeyedRequests()
    {
        using PayloadContext context = new();

        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.GetService(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.GetService(null!, "key"));
        Assert.IsNull(context.Model.GetService(typeof(string)));
        Assert.IsNull(context.Model.GetService(typeof(RestClient)));
        Assert.IsNull(context.Model.GetService(typeof(EmbeddingModel)));
        Assert.IsNull(context.Model.GetService(typeof(IChatClient), "key"));
        Assert.IsNull(context.Model.GetService(typeof(ChatClientMetadata), new object()));
        Assert.IsNull(context.Model.GetService(typeof(object), 0));
    }

    [TestMethod]
    public async Task RepeatedDisposalLeavesSharedTransportUsable()
    {
        using PayloadContext context = new();
        ChatCompletionModel other = new("other-model", context.Client);

        context.Model.Dispose();
        ((IDisposable)context.Model).Dispose();
        using JsonDocument response = await other.Client.SendAsync(HttpMethod.Get, "health");

        Assert.IsTrue(response.RootElement.GetProperty("usable").GetBoolean());
        Assert.AreEqual(1, context.Requests);
        Assert.AreSame(context.Model, context.Model.GetService(typeof(IChatClient)));
        Assert.IsNotNull(context.Model.GetService(typeof(ChatClientMetadata)));
        Assert.IsNotNull(context.Build([new(ChatRole.User, "still usable")]));
    }

    private static void AssertPayload(string expected, JsonObject actual)
        => Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"Unexpected payload: {actual.ToJsonString()}");

    private sealed class PayloadContext : IDisposable
    {
        private readonly HttpClient httpClient;

        public PayloadContext(string id = "test-model", Uri? baseUri = null)
        {
            this.httpClient = new HttpClient(new TestHttpMessageHandler((_, _) =>
            {
                this.Requests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{ "usable": true }""")
                });
            }));
            this.Client = new RestClient(baseUri ?? new Uri("http://localhost/"), null, this.httpClient);
            this.Model = new ChatCompletionModel(id, this.Client);
        }

        public RestClient Client { get; }

        public ChatCompletionModel Model { get; }

        public int Requests { get; private set; }

        public JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions? options = null, bool streaming = false)
            => new ChatCompletionRequestBuilder(this.Model, messages, options, streaming).Build(ModelModalities.Text);

        public void Dispose()
        {
            this.Client.Dispose();
            this.httpClient.Dispose();
        }
    }
}
