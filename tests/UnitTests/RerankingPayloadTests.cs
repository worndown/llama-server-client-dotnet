using System.Text.Json;
using LLamaServerClient.DTO;
using LLamaServerClient.Reranking;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
public sealed class RerankingPayloadTests
{
    [TestMethod]
    [DataRow("text")]
    [DataRow("  café 🌍\r\n\t ")]
    [DataRow("a\0b")]
    public void TextUsesScalarQueryAndDocumentArrayWithExactModelIdentity(string text)
    {
        using PayloadContext context = new("org/model&model=other#fragment+%2F");
        context.Model.InitializeModelProperties(new ModelPropsDto { ModelAlias = "different-alias" });
        RerankingRequest request = new(RerankingContent.Text(text), [RerankingContent.Text(text)]);

        JsonElement payload = Serialize(context.Model.CreateRequestPayload(request));

        CollectionAssert.AreEquivalent(new[] { "model", "query", "documents" },
            payload.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(context.Model.Id, payload.GetProperty("model").GetString());
        Assert.AreEqual(JsonValueKind.String, payload.GetProperty("query").ValueKind);
        Assert.AreEqual(text, payload.GetProperty("query").GetString());
        JsonElement documents = payload.GetProperty("documents");
        Assert.AreEqual(JsonValueKind.Array, documents.ValueKind);
        Assert.AreEqual(1, documents.GetArrayLength());
        Assert.AreEqual(text, documents[0].GetString());
    }

    [TestMethod]
    public void TextDocumentsPreserveInputOrderAndExactText()
    {
        using PayloadContext context = new();
        string[] documents = [" first\t", "\r\nsecond ", " "];
        RerankingRequest request = new(RerankingContent.Text(" query\n"), documents.Select(RerankingContent.Text));

        JsonElement payload = Serialize(context.Model.CreateRequestPayload(request));

        Assert.AreEqual(" query\n", payload.GetProperty("query").GetString());
        CollectionAssert.AreEqual(documents,
            payload.GetProperty("documents").EnumerateArray().Select(value => value.GetString()).ToArray());
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(int.MaxValue)]
    public void SpecifiedTopNIsSentUnchanged(int topN)
    {
        using PayloadContext context = new();
        RerankingRequest request = new(RerankingContent.Text("query"), [RerankingContent.Text("document")]) { TopN = topN };

        JsonElement payload = Serialize(context.Model.CreateRequestPayload(request));

        CollectionAssert.AreEquivalent(new[] { "model", "query", "documents", "top_n" },
            payload.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(topN, payload.GetProperty("top_n").GetInt32());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void QueryAndDocumentsIndependentlyUseTextOrImageObjects(bool queryImages, bool documentImages)
    {
        using PayloadContext context = new();
        RerankingContent query = queryImages
            ? RerankingContent.Image(new byte[] { 1 }, " query\n")
            : RerankingContent.Text(" query\n");
        RerankingContent document = documentImages
            ? RerankingContent.Image(new byte[] { 2 }, " document\t")
            : RerankingContent.Text(" document\t");
        RerankingRequest request = new(query, [document]);

        JsonElement payload = Serialize(context.Model.CreateRequestPayload(request));

        AssertContent(payload.GetProperty("query"), queryImages, " query\n", "AQ==");
        AssertContent(payload.GetProperty("documents")[0], documentImages, " document\t", "Ag==");
    }

    [TestMethod]
    public void MixedDocumentsAndMultipleImagesPreserveOrderAndCopiedMemorySlices()
    {
        using PayloadContext context = new();
        byte[] first = [99, 0, 255, 251, 99];
        byte[] second = [99, 4, 5, 99];
        RerankingContent query = RerankingContent.FromImages([first.AsMemory(1, 3), second.AsMemory(1, 2)], "  query\n");
        RerankingRequest request = new(query, [
            RerankingContent.Text(" first\t"),
            RerankingContent.FromImages([second.AsMemory(1, 2), first.AsMemory(1, 3)], " second\r\n"),
            RerankingContent.Image(first.AsMemory(1, 3))
        ]);
        Array.Fill(first, (byte)0);
        Array.Fill(second, (byte)0);

        JsonElement payload = Serialize(context.Model.CreateRequestPayload(request));
        JsonElement queryPayload = payload.GetProperty("query");
        JsonElement documents = payload.GetProperty("documents");

        CollectionAssert.AreEquivalent(new[] { "model", "query", "documents" },
            payload.EnumerateObject().Select(property => property.Name).ToArray());
        CollectionAssert.AreEquivalent(new[] { "text", "image" },
            queryPayload.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual("  query\n", queryPayload.GetProperty("text").GetString());
        CollectionAssert.AreEqual(new[] { "AP/7", "BAU=" },
            queryPayload.GetProperty("image").EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.AreEqual(3, documents.GetArrayLength());
        Assert.AreEqual(" first\t", documents[0].GetString());
        Assert.AreEqual(" second\r\n", documents[1].GetProperty("text").GetString());
        CollectionAssert.AreEqual(new[] { "BAU=", "AP/7" },
            documents[1].GetProperty("image").EnumerateArray().Select(value => value.GetString()).ToArray());
        CollectionAssert.AreEquivalent(new[] { "image" },
            documents[2].EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual("AP/7", documents[2].GetProperty("image")[0].GetString());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow(" ")]
    [DataRow("  café 🌍\r\n\t ")]
    [DataRow("a\0b")]
    public void ImageTextIsOmittedOnlyWhenAbsentAndPreservedExactly(string? text)
    {
        using PayloadContext context = new();
        RerankingContent content = RerankingContent.Image(new byte[] { 0, 255, 251 }, text);
        RerankingRequest request = new(content, [content]);

        JsonElement payload = Serialize(context.Model.CreateRequestPayload(request));

        foreach (JsonElement value in new[] { payload.GetProperty("query"), payload.GetProperty("documents")[0] })
        {
            CollectionAssert.AreEquivalent(text is null ? new[] { "image" } : new[] { "text", "image" },
                value.EnumerateObject().Select(property => property.Name).ToArray());
            Assert.AreEqual(text is not null, value.TryGetProperty("text", out JsonElement textValue));
            if (text is not null)
            {
                Assert.AreEqual(text, textValue.GetString());
            }

            JsonElement images = value.GetProperty("image");
            Assert.AreEqual(JsonValueKind.Array, images.ValueKind);
            Assert.AreEqual(1, images.GetArrayLength());
            Assert.AreEqual("AP/7", images[0].GetString());
        }
    }

    [TestMethod]
    public void PayloadRejectsNullRequest()
    {
        using PayloadContext context = new();

        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.CreateRequestPayload(null!));
    }

    private static void AssertContent(JsonElement value, bool images, string text, string image)
    {
        Assert.AreEqual(images ? JsonValueKind.Object : JsonValueKind.String, value.ValueKind);
        if (images)
        {
            CollectionAssert.AreEquivalent(new[] { "text", "image" },
                value.EnumerateObject().Select(property => property.Name).ToArray());
            Assert.AreEqual(text, value.GetProperty("text").GetString());
            Assert.AreEqual(1, value.GetProperty("image").GetArrayLength());
            Assert.AreEqual(image, value.GetProperty("image")[0].GetString());
        }
        else
        {
            Assert.AreEqual(text, value.GetString());
        }
    }

    private static JsonElement Serialize(RerankingRequestDto payload)
        => JsonSerializer.SerializeToElement(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private sealed class PayloadContext : IDisposable
    {
        private readonly RestClient client = new(new Uri("http://localhost/"), null);

        public PayloadContext(string id = "test-model")
        {
            this.Model = new RerankerModel(id, this.client);
            this.Model.InitializeModelProperties(new ModelPropsDto
            {
                MediaMarker = "<media>", Modalities = new ModalitiesDto { Vision = true }
            });
        }

        public RerankerModel Model { get; }

        public void Dispose() => this.client.Dispose();
    }
}