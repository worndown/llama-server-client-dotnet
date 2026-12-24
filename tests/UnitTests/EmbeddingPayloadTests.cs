using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
public sealed class EmbeddingPayloadTests
{
    [TestMethod]
    [DataRow("text")]
    [DataRow("  café 🌍\r\n\t ")]
    [DataRow("a\0b")]
    public void SingleTextUsesScalarContentAndModelIdentity(string text)
    {
        using PayloadContext context = new("folder/model with spaces");
        context.Model.InitializeModelProperties(new ModelPropsDto { ModelAlias = "different-alias" });
        EmbeddingRequest request = new([EmbeddingContent.Text(text)]);

        JsonElement payload = Serialize(context.Model.CreateRequestPayload(request));

        CollectionAssert.AreEquivalent(new[] { "model", "content" }, payload.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(context.Model.Id, payload.GetProperty("model").GetString());
        Assert.AreEqual(JsonValueKind.String, payload.GetProperty("content").ValueKind);
        Assert.AreEqual(text, payload.GetProperty("content").GetString());
    }

    [TestMethod]
    public void TextBatchPreservesInputOrderAndConcatenatesPartsWithoutSeparators()
    {
        using PayloadContext context = new();
        EmbeddingRequest request = new([
            EmbeddingContent.FromParts(EmbeddingPart.Text(" first "), EmbeddingPart.Text(""), EmbeddingPart.Text("\tsecond\n")),
            EmbeddingContent.Text("third"),
            EmbeddingContent.Text(" ")
        ]);

        JsonElement payload = Serialize(context.Model.CreateRequestPayload(request));
        JsonElement contents = payload.GetProperty("content");

        Assert.AreEqual(context.Model.Id, payload.GetProperty("model").GetString());
        Assert.AreEqual(JsonValueKind.Array, contents.ValueKind);
        CollectionAssert.AreEqual(new[] { " first \tsecond\n", "third", " " }, contents.EnumerateArray().Select(content => content.GetString()).ToArray());
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(int.MaxValue)]
    public void SpecifiedNormalizationIsSentUnchanged(int normalization)
    {
        using PayloadContext context = new();
        EmbeddingRequest request = new([EmbeddingContent.Text("text")]) { Normalization = normalization };

        JsonElement payload = Serialize(context.Model.CreateRequestPayload(request));

        CollectionAssert.AreEquivalent(new[] { "model", "content", "embd_normalize" }, payload.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(normalization, payload.GetProperty("embd_normalize").GetInt32());
    }

    [TestMethod]
    public void MixedContentPreservesTextMarkerAndMediaOrder()
    {
        using PayloadContext context = new();
        byte[] source = [99, 0, 255, 251, 99];
        EmbeddingPart image = EmbeddingPart.Image(source.AsMemory(1, 3));
        EmbeddingRequest request = new([
            EmbeddingContent.FromParts(
                EmbeddingPart.Text("  before"), EmbeddingPart.Text("\n"),
                image, EmbeddingPart.Audio(new byte[] { 4, 5 }),
                EmbeddingPart.Text("between\t"), EmbeddingPart.Video(new byte[] { 6 }),
                image, EmbeddingPart.Text(" after "))
        ]);
        Array.Fill(source, (byte)0);

        JsonElement payload = Serialize(context.Model.CreateRequestPayload(request));
        JsonElement content = payload.GetProperty("content");

        Assert.AreEqual(context.Model.Id, payload.GetProperty("model").GetString());
        Assert.IsFalse(payload.TryGetProperty("embd_normalize", out _));
        Assert.AreEqual(JsonValueKind.Object, content.ValueKind);
        CollectionAssert.AreEquivalent(new[] { "prompt_string", "multimodal_data" }, content.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual("  before\n<media><media>between\t<media><media> after ", content.GetProperty("prompt_string").GetString());
        JsonElement data = content.GetProperty("multimodal_data");
        CollectionAssert.AreEqual(new[] { "AP/7", "BAU=", "Bg==", "AP/7" }, data.EnumerateArray().Select(value => value.GetString()).ToArray());
        CollectionAssert.AreEqual(new byte[] { 0, 255, 251 }, Convert.FromBase64String(data[0].GetString()!));
        CollectionAssert.AreEqual(new byte[] { 4, 5 }, Convert.FromBase64String(data[1].GetString()!));
        CollectionAssert.AreEqual(new byte[] { 6 }, Convert.FromBase64String(data[2].GetString()!));
    }

    [TestMethod]
    [DataRow(ModelModalities.Image)]
    [DataRow(ModelModalities.Audio)]
    [DataRow(ModelModalities.Video)]
    public void MediaOnlyContentUsesOneMarkerAndRawBase64WithoutDecoding(ModelModalities modality)
    {
        using PayloadContext context = new();
        EmbeddingRequest request = new([
            EmbeddingContent.FromParts(EmbeddingPart.Text(""), Media(modality, new byte[] { 0, 255, 251 }), EmbeddingPart.Text(""))
        ]);

        JsonElement content = Serialize(context.Model.CreateRequestPayload(request)).GetProperty("content");

        Assert.AreEqual(JsonValueKind.Object, content.ValueKind);
        Assert.AreEqual("<media>", content.GetProperty("prompt_string").GetString());
        CollectionAssert.AreEqual(new[] { "AP/7" }, content.GetProperty("multimodal_data").EnumerateArray().Select(value => value.GetString()).ToArray());
    }

    [TestMethod]
    public void BatchCanCombineTextMixedAndMediaOnlyContents()
    {
        using PayloadContext context = new();
        EmbeddingRequest request = new([
            EmbeddingContent.Text("first"),
            EmbeddingContent.FromParts(EmbeddingPart.Text("second "), EmbeddingPart.Image(new byte[] { 1 })),
            EmbeddingContent.FromParts(EmbeddingPart.Audio(new byte[] { 2 }))
        ]) { Normalization = 0 };

        JsonElement payload = Serialize(context.Model.CreateRequestPayload(request));
        JsonElement contents = payload.GetProperty("content");

        Assert.AreEqual(context.Model.Id, payload.GetProperty("model").GetString());
        Assert.AreEqual(0, payload.GetProperty("embd_normalize").GetInt32());
        Assert.AreEqual(JsonValueKind.Array, contents.ValueKind);
        Assert.AreEqual(3, contents.GetArrayLength());
        Assert.AreEqual("first", contents[0].GetString());
        Assert.AreEqual("second <media>", contents[1].GetProperty("prompt_string").GetString());
        Assert.AreEqual("AQ==", contents[1].GetProperty("multimodal_data")[0].GetString());
        Assert.AreEqual("<media>", contents[2].GetProperty("prompt_string").GetString());
        Assert.AreEqual("Ag==", contents[2].GetProperty("multimodal_data")[0].GetString());
    }

    [TestMethod]
    public void PayloadUsesPropertiesCurrentAtPreparationAndRetainsItsSnapshot()
    {
        using PayloadContext context = new();
        EmbeddingRequest request = new([EmbeddingContent.FromParts(EmbeddingPart.Image(new byte[] { 1 }))]);
        EmbeddingRequestDto first = context.Model.CreateRequestPayload(request);
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            MediaMarker = "[updated]", Modalities = new ModalitiesDto { Vision = true }, IsSleeping = true
        });

        EmbeddingRequestDto second = context.Model.CreateRequestPayload(request);

        Assert.AreEqual("<media>", Serialize(first).GetProperty("content").GetProperty("prompt_string").GetString());
        Assert.AreEqual("[updated]", Serialize(second).GetProperty("content").GetProperty("prompt_string").GetString());
    }

    [TestMethod]
    [DataRow(ModelModalities.Image)]
    [DataRow(ModelModalities.Audio)]
    [DataRow(ModelModalities.Video)]
    public void UnsupportedMediaInBatchIsRejectedUsingCurrentModalities(ModelModalities modality)
    {
        using PayloadContext context = new();
        EmbeddingRequest request = new([
            EmbeddingContent.Text("supported"), EmbeddingContent.FromParts(Media(modality, new byte[] { 1 }))
        ]);
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            MediaMarker = "<media>",
            Modalities = new ModalitiesDto
            {
                Vision = modality != ModelModalities.Image,
                Audio = modality != ModelModalities.Audio,
                Video = modality != ModelModalities.Video
            }
        });

        NotSupportedException error = Assert.ThrowsExactly<NotSupportedException>(() => context.Model.CreateRequestPayload(request));

        StringAssert.Contains(error.Message, modality.ToString());
        StringAssert.Contains(error.Message, context.Model.Id);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UnsupportedTextIsRejectedForTextOnlyAndMixedContent(bool mixed)
    {
        using PayloadContext context = new();
        context.Model.UpdateModelInfo(new ModelDto
        {
            Id = context.Model.Id, Architecture = new ModelArchitectureDto { InputModalities = ["image"] }
        });
        EmbeddingContent content = mixed
            ? EmbeddingContent.FromParts(EmbeddingPart.Image(new byte[] { 1 }), EmbeddingPart.Text("text"))
            : EmbeddingContent.Text("text");

        Assert.ThrowsExactly<NotSupportedException>(() => context.Model.CreateRequestPayload(new EmbeddingRequest([content])));
    }

    [TestMethod]
    public void EmptyTextPartsDoNotRequireTextModalityForMediaOnlyContent()
    {
        using PayloadContext context = new();
        context.Model.UpdateModelInfo(new ModelDto
        {
            Id = context.Model.Id, Architecture = new ModelArchitectureDto { InputModalities = ["image"] }
        });
        EmbeddingRequest request = new([
            EmbeddingContent.FromParts(EmbeddingPart.Text(""), EmbeddingPart.Image(new byte[] { 1 }), EmbeddingPart.Text(""))
        ]);

        JsonElement content = Serialize(context.Model.CreateRequestPayload(request)).GetProperty("content");

        Assert.AreEqual("<media>", content.GetProperty("prompt_string").GetString());
    }

    [TestMethod]
    public void EmptyCurrentMarkerRejectsMediaAndAllowsText()
    {
        using PayloadContext context = new();
        EmbeddingRequest media = new([EmbeddingContent.FromParts(EmbeddingPart.Image(new byte[] { 1 }))]);
        context.Model.InitializeModelProperties(new ModelPropsDto { Modalities = new ModalitiesDto { Vision = true } });

        Assert.ThrowsExactly<InvalidOperationException>(() => context.Model.CreateRequestPayload(media));
        JsonElement payload = Serialize(context.Model.CreateRequestPayload(new EmbeddingRequest([EmbeddingContent.Text("text")])));

        Assert.AreEqual("text", payload.GetProperty("content").GetString());
    }

    [TestMethod]
    [DataRow(ModelModalities.Image)]
    [DataRow(ModelModalities.Audio)]
    [DataRow(ModelModalities.Video)]
    public void UnsupportedMediaThrowsNotSupportedEvenWhenMarkerIsEmpty(ModelModalities modality)
    {
        using PayloadContext context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto());
        EmbeddingRequest request = new([EmbeddingContent.FromParts(Media(modality, new byte[] { 1 }))]);

        Assert.ThrowsExactly<NotSupportedException>(() => context.Model.CreateRequestPayload(request));
    }

    [TestMethod]
    [DataRow("<media>before", false)]
    [DataRow("before<media>after", false)]
    [DataRow("after<media>", true)]
    public void LiteralCurrentMarkerIsRejectedInMultimodalText(string text, bool afterMedia)
    {
        using PayloadContext context = new();
        EmbeddingPart media = EmbeddingPart.Image(new byte[] { 1 });
        EmbeddingContent content = afterMedia
            ? EmbeddingContent.FromParts(media, EmbeddingPart.Text(text))
            : EmbeddingContent.FromParts(EmbeddingPart.Text(text), media);

        Assert.ThrowsExactly<ArgumentException>(() => context.Model.CreateRequestPayload(new EmbeddingRequest([content])));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void LiteralMarkerSplitAcrossAdjacentTextPartsIsRejected(bool afterMedia)
    {
        using PayloadContext context = new();
        EmbeddingPart media = EmbeddingPart.Image(new byte[] { 1 });
        EmbeddingPart first = EmbeddingPart.Text("before<me");
        EmbeddingPart second = EmbeddingPart.Text("dia>after");
        EmbeddingContent content = afterMedia
            ? EmbeddingContent.FromParts(media, first, EmbeddingPart.Text(""), second)
            : EmbeddingContent.FromParts(first, EmbeddingPart.Text(""), second, media);

        Assert.ThrowsExactly<ArgumentException>(() => context.Model.CreateRequestPayload(new EmbeddingRequest([content])));
    }

    [TestMethod]
    public void MarkerValidationUsesExactCurrentMarkerAndAllowsItInTextOnlyContent()
    {
        using PayloadContext context = new();
        EmbeddingRequest request = new([
            EmbeddingContent.FromParts(EmbeddingPart.Text("<media><MEDIA>"), EmbeddingPart.Image(new byte[] { 1 })),
            EmbeddingContent.Text("[updated]")
        ]);
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            MediaMarker = "[updated]", Modalities = new ModalitiesDto { Vision = true }
        });

        JsonElement contents = Serialize(context.Model.CreateRequestPayload(request)).GetProperty("content");

        Assert.AreEqual("<media><MEDIA>[updated]", contents[0].GetProperty("prompt_string").GetString());
        Assert.AreEqual("[updated]", contents[1].GetString());
        EmbeddingRequest invalid = new([
            EmbeddingContent.FromParts(EmbeddingPart.Text("[updated]"), EmbeddingPart.Image(new byte[] { 1 }))
        ]);
        Assert.ThrowsExactly<ArgumentException>(() => context.Model.CreateRequestPayload(invalid));
    }

    [TestMethod]
    [DataRow("<MEDIA>")]
    [DataRow("<Media>")]
    [DataRow("before <medi> after")]
    public void MultimodalMarkerMatchingIsOrdinal(string text)
    {
        using PayloadContext context = new();
        EmbeddingRequest request = new([
            EmbeddingContent.FromParts(EmbeddingPart.Text(text), EmbeddingPart.Image(new byte[] { 1 }))
        ]);

        JsonElement content = Serialize(context.Model.CreateRequestPayload(request)).GetProperty("content");

        Assert.AreEqual(text + "<media>", content.GetProperty("prompt_string").GetString());
    }

    [TestMethod]
    public void PayloadRejectsNullRequest()
    {
        using PayloadContext context = new();

        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.CreateRequestPayload(null!));
    }

    private static JsonElement Serialize(EmbeddingRequestDto payload)
        => JsonSerializer.SerializeToElement(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static EmbeddingPart Media(ModelModalities modality, ReadOnlyMemory<byte> data) => modality switch
    {
        ModelModalities.Image => EmbeddingPart.Image(data),
        ModelModalities.Audio => EmbeddingPart.Audio(data),
        ModelModalities.Video => EmbeddingPart.Video(data),
        _ => throw new AssertFailedException("Unsupported test modality.")
    };

    private sealed class PayloadContext : IDisposable
    {
        private readonly RestClient client = new(new Uri("http://localhost/"), null);

        public PayloadContext(string id = "test-model")
        {
            this.Model = new EmbeddingModel(id, this.client);
            this.Model.InitializeModelProperties(new ModelPropsDto
            {
                MediaMarker = "<media>", Modalities = new ModalitiesDto { Vision = true, Audio = true, Video = true }
            });
        }

        public EmbeddingModel Model { get; }

        public void Dispose() => this.client.Dispose();
    }
}