using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient.DTO;
using LLamaServerClient.Reranking;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
public sealed class RerankingResponseTests
{
    private const string SingleResponse = """
                                          {"model":"server-model","object":"list","usage":{"prompt_tokens":7,"total_tokens":12},
                                           "results":[{"index":0,"relevance_score":0.95}]}
                                          """;

    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SenderUsesAuthenticatedNativeEndpointAndExactModelIdentity(bool images)
    {
        using Context context = new("org/model&model=other#fragment+%2F");
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            ModelAlias = "different-alias", MediaMarker = "<media>", Modalities = new ModalitiesDto { Vision = true }
        });
        RerankingContent content = images
            ? RerankingContent.Image(new byte[] { 0, 255, 251 }, " text\n")
            : RerankingContent.Text(" text\n");
        RerankingRequest request = new(content, [content]);

        RerankingResponse response = await context.Model.RerankAsync(request).WaitAsync(Watchdog);

        CollectionAssert.AreEquivalent(new[] { "model", "query", "documents" },
            context.Payload.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(context.Model.Id, context.Payload.GetProperty("model").GetString());
        Assert.AreEqual(1, context.Payload.GetProperty("documents").GetArrayLength());
        foreach (JsonElement value in new[] { context.Payload.GetProperty("query"), context.Payload.GetProperty("documents")[0] })
        {
            Assert.AreEqual(" text\n", images ? value.GetProperty("text").GetString() : value.GetString());
            if (images)
            {
                CollectionAssert.AreEquivalent(new[] { "text", "image" },
                    value.EnumerateObject().Select(property => property.Name).ToArray());
                Assert.AreEqual("AP/7", value.GetProperty("image")[0].GetString());
            }
        }

        Assert.AreEqual(1, context.RequestCount);
        Assert.AreEqual("server-model", response.Model);
        Assert.AreEqual(7, response.Usage.PromptTokens);
        Assert.AreEqual(12, response.Usage.TotalTokens);
        Assert.AreEqual(0, response.Results[0].Index);
        Assert.AreEqual(0.95, response.Results[0].RelevanceScore);
    }

    [TestMethod]
    public async Task TruncatedSubsetPreservesTiesAndServerRankingOrder()
    {
        using Context context = new();
        context.Body = """
                       {"model":"server-model","object":"list","usage":{"prompt_tokens":12,"total_tokens":7},
                        "results":[{"index":3,"relevance_score":1.5},{"index":1,"relevance_score":1.5},{"index":2,"relevance_score":-2.5}]}
                       """;

        RerankingResponse response = await context.Model.RerankAsync(Request(5, 3)).WaitAsync(Watchdog);

        Assert.AreEqual(3, context.Payload.GetProperty("top_n").GetInt32());
        Assert.AreEqual(5, context.Payload.GetProperty("documents").GetArrayLength());
        CollectionAssert.AreEqual(new[] { 3, 1, 2 }, response.Results.Select(result => result.Index).ToArray());
        CollectionAssert.AreEqual(new[] { 1.5, 1.5, -2.5 }, response.Results.Select(result => result.RelevanceScore).ToArray());
        Assert.AreEqual(12, response.Usage.PromptTokens);
        Assert.AreEqual(7, response.Usage.TotalTokens);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(int.MaxValue)]
    public async Task DefaultAndLargerTopNRequireEveryDocumentWithoutSortingByIndex(int? topN)
    {
        using Context context = new();
        context.Body = """
                       {"model":"server-model","object":"list","usage":{"prompt_tokens":0,"total_tokens":0},
                        "results":[{"index":1,"relevance_score":0.9},{"index":0,"relevance_score":0.1}]}
                       """;

        RerankingResponse response = await context.Model.RerankAsync(Request(2, topN)).WaitAsync(Watchdog);

        Assert.AreEqual(topN is not null, context.Payload.TryGetProperty("top_n", out _));
        CollectionAssert.AreEqual(new[] { 1, 0 }, response.Results.Select(result => result.Index).ToArray());
        Assert.AreEqual(0, response.Usage.PromptTokens);
        Assert.AreEqual(0, response.Usage.TotalTokens);
    }

    [TestMethod]
    public async Task ZeroTopNAcceptsEmptyResultsWithNonzeroUsage()
    {
        using Context context = new();
        context.Body = """
                       {"model":"server-model","object":"list","usage":{"prompt_tokens":7,"total_tokens":12},"results":[]}
                       """;

        RerankingResponse response = await context.Model.RerankAsync(Request(3, 0)).WaitAsync(Watchdog);

        Assert.AreEqual(0, context.Payload.GetProperty("top_n").GetInt32());
        Assert.AreEqual(3, context.Payload.GetProperty("documents").GetArrayLength());
        Assert.AreEqual(0, response.Results.Count);
        Assert.AreEqual(7, response.Usage.PromptTokens);
        Assert.AreEqual(12, response.Usage.TotalTokens);
    }

    [TestMethod]
    public async Task FiniteScoresIncludingFailureSentinelArePreservedWithoutNormalization()
    {
        using Context context = new();
        context.Body = """
                       {"model":"server-model","object":"list","usage":{"prompt_tokens":2147483647,"total_tokens":2147483647},
                        "results":[{"index":5,"relevance_score":1.7976931348623157e308},{"index":3,"relevance_score":1.5},
                                   {"index":4,"relevance_score":5e-324},{"index":1,"relevance_score":-0},
                                   {"index":2,"relevance_score":-3.4028234663852886e38},{"index":0,"relevance_score":-1.7976931348623157e308}]}
                       """;

        RerankingResponse response = await context.Model.RerankAsync(Request(6)).WaitAsync(Watchdog);

        double[] expected = [double.MaxValue, 1.5, double.Epsilon, -0.0, -(double)float.MaxValue, double.MinValue];
        CollectionAssert.AreEqual(expected.Select(BitConverter.DoubleToInt64Bits).ToArray(),
            response.Results.Select(result => BitConverter.DoubleToInt64Bits(result.RelevanceScore)).ToArray());
        Assert.AreEqual(int.MaxValue, response.Usage.PromptTokens);
        Assert.AreEqual(int.MaxValue, response.Usage.TotalTokens);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("{")]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{}")]
    [DataRow("123")]
    public async Task MalformedEnvelopesThrowJsonException(string body)
    {
        using Context context = new() { Body = body };

        await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.RerankAsync(Request(1)).WaitAsync(Watchdog));
        await context.VerifySemaphoreReleasedAsync();
    }

    [TestMethod]
    [DataRow("model", null)]
    [DataRow("model", "null")]
    [DataRow("model", "\"\"")]
    [DataRow("model", "\" \\t \"")]
    [DataRow("model", "123")]
    [DataRow("object", null)]
    [DataRow("object", "null")]
    [DataRow("object", "\"\"")]
    [DataRow("object", "\"List\"")]
    [DataRow("object", "\"list \"")]
    [DataRow("object", "[]")]
    [DataRow("usage", null)]
    [DataRow("usage", "null")]
    [DataRow("usage", "[]")]
    [DataRow("results", null)]
    [DataRow("results", "null")]
    [DataRow("results", "{}")]
    public async Task MissingOrInvalidEnvelopeFieldsThrowJsonException(string property, string? value)
    {
        using Context context = new();
        JsonObject envelope = JsonNode.Parse(SingleResponse)!.AsObject();
        if (value is null)
        {
            envelope.Remove(property);
        }
        else
        {
            envelope[property] = JsonNode.Parse(value);
        }

        context.Body = envelope.ToJsonString();

        await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.RerankAsync(Request(1)).WaitAsync(Watchdog));
        await context.VerifySemaphoreReleasedAsync();
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"prompt_tokens\":0}")]
    [DataRow("{\"total_tokens\":0}")]
    [DataRow("{\"prompt_tokens\":null,\"total_tokens\":0}")]
    [DataRow("{\"prompt_tokens\":0,\"total_tokens\":null}")]
    [DataRow("{\"prompt_tokens\":-1,\"total_tokens\":0}")]
    [DataRow("{\"prompt_tokens\":0,\"total_tokens\":-1}")]
    [DataRow("{\"prompt_tokens\":0.5,\"total_tokens\":0}")]
    [DataRow("{\"prompt_tokens\":0,\"total_tokens\":0.5}")]
    [DataRow("{\"prompt_tokens\":2147483648,\"total_tokens\":0}")]
    [DataRow("{\"prompt_tokens\":0,\"total_tokens\":2147483648}")]
    [DataRow("{\"prompt_tokens\":true,\"total_tokens\":0}")]
    public async Task MissingOrInvalidUsageThrowsJsonException(string usage)
    {
        using Context context = new();
        context.Body = $$"""
                         {"model":"server-model","object":"list","usage":{{usage}},"results":[{"index":0,"relevance_score":0.95}]}
                         """;

        await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.RerankAsync(Request(1)).WaitAsync(Watchdog));
        await context.VerifySemaphoreReleasedAsync();
    }

    [TestMethod]
    [DataRow("[]", 1, null)]
    [DataRow("[null]", 1, null)]
    [DataRow("[{}]", 1, null)]
    [DataRow("[{\"relevance_score\":0.5}]", 1, null)]
    [DataRow("[{\"index\":0}]", 1, null)]
    [DataRow("[{\"index\":null,\"relevance_score\":0.5}]", 1, null)]
    [DataRow("[{\"index\":0.5,\"relevance_score\":0.5}]", 1, null)]
    [DataRow("[{\"index\":-1,\"relevance_score\":0.5}]", 1, null)]
    [DataRow("[{\"index\":1,\"relevance_score\":0.5}]", 1, null)]
    [DataRow("[{\"index\":0,\"relevance_score\":null}]", 1, null)]
    [DataRow("[{\"index\":0,\"relevance_score\":\"NaN\"}]", 1, null)]
    [DataRow("[{\"index\":0,\"relevance_score\":\"Infinity\"}]", 1, null)]
    [DataRow("[{\"index\":0,\"relevance_score\":\"-Infinity\"}]", 1, null)]
    [DataRow("[{\"index\":0,\"relevance_score\":1e1000}]", 1, null)]
    [DataRow("[{\"index\":0,\"relevance_score\":-1e1000}]", 1, null)]
    [DataRow("[{\"index\":0,\"relevance_score\":true}]", 1, null)]
    [DataRow("[{\"index\":0,\"relevance_score\":0.5}]", 2, null)]
    [DataRow("[{\"index\":0,\"relevance_score\":0.5}]", 1, 0)]
    [DataRow("[{\"index\":0,\"relevance_score\":0.5}]", 3, 2)]
    [DataRow("[{\"index\":0,\"relevance_score\":0.5}]", 2, 3)]
    [DataRow("[{\"index\":0,\"relevance_score\":0.5},{\"index\":1,\"relevance_score\":0.4}]", 2, 1)]
    [DataRow("[{\"index\":0,\"relevance_score\":0.5},{\"index\":0,\"relevance_score\":0.4}]", 2, null)]
    [DataRow("[{\"index\":2,\"relevance_score\":0.5},{\"index\":2,\"relevance_score\":0.4}]", 3, 2)]
    [DataRow("[{\"index\":0,\"relevance_score\":0.5},{\"index\":3,\"relevance_score\":0.4}]", 3, 2)]
    [DataRow("[{\"index\":0,\"relevance_score\":0.4},{\"index\":1,\"relevance_score\":0.5}]", 2, null)]
    [DataRow("[{\"index\":2,\"relevance_score\":0.4},{\"index\":0,\"relevance_score\":0.5}]", 3, 2)]
    public async Task UnusableResultsThrowJsonException(string results, int count, int? topN)
    {
        using Context context = new();
        context.Body = $$"""
                         {"model":"server-model","object":"list","usage":{"prompt_tokens":7,"total_tokens":12},"results":{{results}}}
                         """;

        await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.RerankAsync(Request(count, topN)).WaitAsync(Watchdog));
        await context.VerifySemaphoreReleasedAsync();
    }

    private static RerankingRequest Request(int count, int? topN = null)
        => new(RerankingContent.Text("query"), Enumerable.Repeat(RerankingContent.Text("document"), count)) { TopN = topN };

    private sealed class Context : IDisposable
    {
        private readonly RestClient client;
        private readonly HttpClient httpClient;
        private int requestCount;

        public Context(string id = "test-model")
        {
            this.httpClient = new HttpClient(new TestHttpMessageHandler(async (request, token) =>
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
                Assert.AreEqual("test-key", request.Headers.Authorization?.Parameter);
                Assert.AreEqual("/api/reranking", request.RequestUri!.AbsolutePath);
                Assert.AreEqual("", request.RequestUri.Query);
                Assert.AreEqual("", request.RequestUri.Fragment);
                this.Payload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                Interlocked.Increment(ref this.requestCount);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(this.Body) };
            }));
            this.client = new RestClient(new Uri("http://localhost/api/"), "test-key", this.httpClient);
            this.Model = new RerankerModel(id, this.client);
            this.Model.InitializeModelProperties(new ModelPropsDto());
        }

        public RerankerModel Model { get; }
        public JsonElement Payload { get; private set; }
        public int RequestCount => Volatile.Read(ref this.requestCount);
        public string Body { get; set; } = SingleResponse;

        public void Dispose()
        {
            this.client.Dispose();
            this.httpClient.Dispose();
        }

        public async Task VerifySemaphoreReleasedAsync()
        {
            this.Body = SingleResponse;
            await this.Model.RerankAsync(Request(1)).WaitAsync(Watchdog);
            Assert.AreEqual(2, this.RequestCount);
        }
    }
}