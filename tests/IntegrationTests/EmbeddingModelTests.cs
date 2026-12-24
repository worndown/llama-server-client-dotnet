using LLamaServerClient;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Extensions;
using LLamaServerClient.Server;
using Microsoft.Extensions.AI;

namespace IntegrationTests;

[TestClass]
[TestCategory("EmbeddingSmoke")]
[DoNotParallelize]
public sealed class EmbeddingModelTests
{
    [TestMethod]
    public async Task ConfiguredModelEmbedsSingleTextAndBatch()
    {
        string modelId = RequireConfiguration("LLAMA_SERVER_EMBEDDING_MODEL");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        EmbeddingModel model = await LoadModelAsync(server, modelId, timeout.Token);

        EmbeddingResponse single = await model.EmbedAsync("The quick brown fox jumps over the lazy dog.", timeout.Token);
        EmbeddingResponse batch = await model.EmbedAsync(
            new[] { "The quick brown fox jumps over the lazy dog.", "A quiet morning beside the lake." }, timeout.Token);

        AssertResults(single, 1);
        AssertResults(batch, 2);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ConfiguredPooledModelGeneratesFullAndReducedText(bool batch, bool reduce)
    {
        string modelId = RequireConfiguration("LLAMA_SERVER_EMBEDDING_MODEL");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        EmbeddingModel model = await LoadModelAsync(server, modelId, timeout.Token);
        Assert.IsTrue(model.EmbeddingDimensions > 1, "Configure a pooled embedding model with known native dimensions greater than one.");
        IEmbeddingGenerator<string, Embedding<float>> generator = model;
        string[] texts = batch
            ? ["The quick brown fox jumps over the lazy dog.", "A quiet morning beside the lake."]
            : ["The quick brown fox jumps over the lazy dog."];
        EmbeddingGenerationOptions options = new()
        {
            ModelId = modelId, Dimensions = reduce ? model.EmbeddingDimensions / 2 : null
        };
        options.Normalization = -1;

        GeneratedEmbeddings<Embedding<float>> result = await generator.GenerateAsync(texts, options, timeout.Token);

        Assert.AreEqual(texts.Length, result.Count);
        Assert.IsNull(result.Usage);
        foreach (Embedding<float> embedding in result)
        {
            Assert.AreEqual(modelId, embedding.ModelId);
            Assert.IsNull(embedding.CreatedAt);
            Assert.AreEqual(options.Dimensions ?? model.EmbeddingDimensions, embedding.Dimensions);
            float[] vector = embedding.Vector.ToArray();
            Assert.IsTrue(vector.All(float.IsFinite));
            if (reduce)
            {
                Assert.AreEqual(1d, Math.Sqrt(vector.Sum(value => (double)value * value)), 1e-5);
            }
        }
    }

    [TestMethod]
    public async Task ConfiguredUnpooledModelPreservesPerTokenVectors()
    {
        string modelId = RequireConfiguration("LLAMA_SERVER_UNPOOLED_EMBEDDING_MODEL");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        EmbeddingModel model = await LoadModelAsync(server, modelId, timeout.Token);
        EmbeddingRequest request = new([
            EmbeddingContent.Text("The quick brown fox jumps over the lazy dog."),
            EmbeddingContent.Text("A quiet morning beside the lake before the sun rises.")
        ]) { Normalization = -1 };

        EmbeddingResponse response = await model.EmbedAsync(request, timeout.Token);

        AssertResults(response, 2);
        foreach (EmbeddingResult result in response.Results)
        {
            Assert.IsTrue(result.Vectors.Count > 1, "Configure this model with pooling disabled (--pooling none).");
        }
    }

    [TestMethod]
    [DataRow(ModelModalities.Image, "LLAMA_SERVER_TEST_IMAGE")]
    [DataRow(ModelModalities.Audio, "LLAMA_SERVER_TEST_AUDIO")]
    [DataRow(ModelModalities.Video, "LLAMA_SERVER_TEST_VIDEO")]
    public async Task ConfiguredMultimodalModelEmbedsTextMixedAndMediaOnlyInputs(ModelModalities modality, string variable)
    {
        string modelId = RequireConfiguration("LLAMA_SERVER_MULTIMODAL_EMBEDDING_MODEL");
        string mediaPath = RequireConfiguration(variable);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        byte[] bytes = await File.ReadAllBytesAsync(mediaPath, timeout.Token);
        EmbeddingPart media = modality switch
        {
            ModelModalities.Image => EmbeddingPart.Image(bytes),
            ModelModalities.Audio => EmbeddingPart.Audio(bytes),
            ModelModalities.Video => EmbeddingPart.Video(bytes),
            _ => throw new AssertFailedException("Unsupported test modality.")
        };
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        EmbeddingModel model = await LoadModelAsync(server, modelId, timeout.Token);
        if (!model.InputModalities.HasFlag(modality))
        {
            Assert.Inconclusive($"OMITTED: '{modelId}' does not support {modality} input.");
        }
        
        EmbeddingRequest request = new([
            EmbeddingContent.Text("A description of the supplied media."),
            EmbeddingContent.FromParts(EmbeddingPart.Text("Compare: "), media, EmbeddingPart.Text(" and "), media),
            EmbeddingContent.FromParts(media)
        ]);

        EmbeddingResponse response = await model.EmbedAsync(request, timeout.Token);

        AssertResults(response, 3);
    }

    private static string RequireConfiguration(string variable)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value))
        {
            Assert.Inconclusive($"Set {variable} to enable this embedding smoke test.");
        }

        return value;
    }

    private static Task<LLamaServer> ConnectAsync(CancellationToken cancellationToken)
        => LLamaServer.ConnectAsync(new Uri(RequireConfiguration("LLAMA_SERVER_ENDPOINT")),
            Environment.GetEnvironmentVariable("LLAMA_SERVER_API_KEY"), cancellationToken: cancellationToken);

    private static async Task<EmbeddingModel> LoadModelAsync(LLamaServer server, string modelId, CancellationToken cancellationToken)
    {
        Model? selected = server.Models.SingleOrDefault(model => model.Id == modelId);
        Assert.IsNotNull(selected, $"Install and configure model '{modelId}' on the server before running this test.");
        Assert.IsInstanceOfType<EmbeddingModel>(selected, $"Model '{modelId}' must be classified for embedding generation.");
        Assert.IsTrue(selected.Status is ModelStatus.Loaded or ModelStatus.Sleeping or ModelStatus.Unloaded or ModelStatus.Loading,
            $"Model '{modelId}' must be available without downloading before running this test.");
        EmbeddingModel model = (EmbeddingModel)selected;
        if (model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
        {
            await model.LoadAsync(cancellationToken);
        }

        return model;
    }

    private static void AssertResults(EmbeddingResponse response, int count)
    {
        Assert.AreEqual(count, response.Results.Count);
        int dimensions = response.Results[0].Vectors[0].Length;
        Assert.IsTrue(dimensions > 0);
        for (int i = 0; i < count; i++)
        {
            EmbeddingResult result = response.Results[i];
            Assert.AreEqual(i, result.Index);
            Assert.IsTrue(result.Vectors.Count > 0);
            foreach (ReadOnlyMemory<float> vector in result.Vectors)
            {
                Assert.AreEqual(dimensions, vector.Length);
                Assert.IsTrue(vector.ToArray().All(float.IsFinite));
            }
        }
    }
}