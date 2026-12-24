using LLamaServerClient;
using LLamaServerClient.Reranking;
using LLamaServerClient.Server;

namespace IntegrationTests;

[TestClass]
[TestCategory("RerankingSmoke")]
[DoNotParallelize]
public sealed class RerankerModelTests
{
    [TestMethod]
    [DataRow("LLAMA_SERVER_RERANKING_MODEL")]
    [DataRow("LLAMA_SERVER_MULTIMODAL_RERANKING_MODEL")]
    public async Task ConfiguredModelReranksSingleTextAndBatch(string variable)
    {
        string modelId = RequireConfiguration(variable);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        RerankerModel model = await LoadModelAsync(server, modelId, timeout.Token);

        RerankingResponse single = await model.RerankAsync(
            "What is machine learning?", "Machine learning is a subset of artificial intelligence.", timeout.Token);
        RerankingResponse batch = await model.RerankAsync("What is machine learning?",
            new[] { "Machine learning is a subset of artificial intelligence.", "A python is a large snake.", "The lake is quiet." },
            timeout.Token);

        AssertResults(single, modelId, 1);
        AssertResults(batch, modelId, 3);
    }

    [TestMethod]
    [DataRow("LLAMA_SERVER_RERANKING_MODEL", null)]
    [DataRow("LLAMA_SERVER_RERANKING_MODEL", 1)]
    [DataRow("LLAMA_SERVER_RERANKING_MODEL", 8)]
    [DataRow("LLAMA_SERVER_RERANKING_MODEL", 0)]
    [DataRow("LLAMA_SERVER_MULTIMODAL_RERANKING_MODEL", null)]
    [DataRow("LLAMA_SERVER_MULTIMODAL_RERANKING_MODEL", 1)]
    [DataRow("LLAMA_SERVER_MULTIMODAL_RERANKING_MODEL", 8)]
    [DataRow("LLAMA_SERVER_MULTIMODAL_RERANKING_MODEL", 0)]
    public async Task ConfiguredModelHonorsTopN(string variable, int? topN)
    {
        string modelId = RequireConfiguration(variable);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        RerankerModel model = await LoadModelAsync(server, modelId, timeout.Token);
        RerankingRequest request = new(RerankingContent.Text("What is machine learning?"), [
            RerankingContent.Text("Machine learning is a subset of artificial intelligence."),
            RerankingContent.Text("A python is a large snake."),
            RerankingContent.Text("The lake is quiet.")
        ]) { TopN = topN };

        RerankingResponse response = await model.RerankAsync(request, timeout.Token);

        AssertResults(response, modelId, request.Documents.Count, topN);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ConfiguredMultimodalModelReranksImagesInQueryDocumentsAndBothSides(bool queryImages, bool documentImages)
    {
        string modelId = RequireConfiguration("LLAMA_SERVER_MULTIMODAL_RERANKING_MODEL");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        byte[] red = await ReadImageAsync("red.png", timeout.Token);
        byte[] blue = await ReadImageAsync("blue.png", timeout.Token);
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        RerankerModel model = await LoadModelAsync(server, modelId, timeout.Token);
        Assert.IsTrue(model.InputModalities.HasFlag(ModelModalities.Image), $"Model '{modelId}' must support image input.");
        RerankingContent query = queryImages ? RerankingContent.Image(red) : RerankingContent.Text("A red square.");
        RerankingRequest request = new(query, documentImages
            ? [RerankingContent.Image(red), RerankingContent.Image(blue, "A blue square.")]
            : [RerankingContent.Text("A red square."), RerankingContent.Text("A blue square.")]);

        RerankingResponse response = await model.RerankAsync(request, timeout.Token);

        AssertResults(response, modelId, request.Documents.Count);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(2)]
    [DataRow(8)]
    [DataRow(0)]
    public async Task ConfiguredMultimodalModelReranksMixedDocumentsAndMultipleImages(int? topN)
    {
        string modelId = RequireConfiguration("LLAMA_SERVER_MULTIMODAL_RERANKING_MODEL");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        byte[] red = await ReadImageAsync("red.png", timeout.Token);
        byte[] blue = await ReadImageAsync("blue.png", timeout.Token);
        await using LLamaServer server = await ConnectAsync(timeout.Token);
        RerankerModel model = await LoadModelAsync(server, modelId, timeout.Token);
        Assert.IsTrue(model.InputModalities.HasFlag(ModelModalities.Image), $"Model '{modelId}' must support image input.");
        RerankingRequest request = new(RerankingContent.FromImages([red, blue], "Red and blue squares."), [
            RerankingContent.Text("Two colored squares."),
            RerankingContent.Image(red),
            RerankingContent.Image(blue, "A blue square."),
            RerankingContent.FromImages([red, blue], "Red followed by blue.")
        ]) { TopN = topN };

        RerankingResponse response = await model.RerankAsync(request, timeout.Token);

        AssertResults(response, modelId, request.Documents.Count, topN);
    }

    private static string RequireConfiguration(string variable)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value))
        {
            Assert.Inconclusive($"Set {variable} to enable this reranking smoke test.");
        }

        return value;
    }

    private static Task<LLamaServer> ConnectAsync(CancellationToken cancellationToken)
        => LLamaServer.ConnectAsync(new Uri(RequireConfiguration("LLAMA_SERVER_ENDPOINT")),
            Environment.GetEnvironmentVariable("LLAMA_SERVER_API_KEY"), cancellationToken: cancellationToken);

    private static async Task<RerankerModel> LoadModelAsync(LLamaServer server, string modelId, CancellationToken cancellationToken)
    {
        Model? selected = server.Models.SingleOrDefault(model => model.Id == modelId);
        Assert.IsNotNull(selected, $"Install and configure model '{modelId}' on the server before running this test.");
        Assert.IsInstanceOfType<RerankerModel>(selected, $"Model '{modelId}' must be classified for document reranking.");
        Assert.IsTrue(selected.Status is ModelStatus.Loaded or ModelStatus.Sleeping or ModelStatus.Unloaded or ModelStatus.Loading,
            $"Model '{modelId}' must be available without downloading before running this test.");
        RerankerModel model = (RerankerModel)selected;
        if (model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
        {
            await model.LoadAsync(cancellationToken);
        }

        Assert.IsTrue(model.InputModalities.HasFlag(ModelModalities.Text), $"Model '{modelId}' must support text input.");
        return model;
    }

    private static Task<byte[]> ReadImageAsync(string name, CancellationToken cancellationToken)
        => File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", name), cancellationToken);

    private static void AssertResults(RerankingResponse response, string modelId, int documentCount, int? topN = null)
    {
        Assert.AreEqual(modelId, response.Model);
        Assert.AreEqual(Math.Min(topN ?? documentCount, documentCount), response.Results.Count);
        Assert.IsTrue(response.Usage.PromptTokens > 0, "Usage must include every scored pair, even when TopN is zero.");
        Assert.IsTrue(response.Usage.TotalTokens > 0);
        HashSet<int> indices = [];
        double previousScore = double.PositiveInfinity;
        foreach (RerankingResult result in response.Results)
        {
            Assert.IsTrue(result.Index >= 0 && result.Index < documentCount);
            Assert.IsTrue(indices.Add(result.Index), "Result indices must be unique.");
            Assert.IsTrue(double.IsFinite(result.RelevanceScore));
            Assert.IsTrue(result.RelevanceScore <= previousScore, "Results must retain descending server ranking order.");
            previousScore = result.RelevanceScore;
        }
    }
}