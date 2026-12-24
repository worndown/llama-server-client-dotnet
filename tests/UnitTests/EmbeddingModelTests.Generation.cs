using System.Runtime.InteropServices;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Extensions;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class EmbeddingModelTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GeneratorPreservesAuthenticatedTextPayloadsAndServerValues(bool batch)
    {
        using Context context = new("org/model&model=other#fragment+%2F");
        string[] texts = batch ? [" text\n", "\t café 🌍\r\n", " "] : [" text\n"];
        context.Respond = (_, _) => Task.FromResult(Json(JsonSerializer.Serialize(
            Enumerable.Range(0, texts.Length).Reverse().Select(index => new { index, embedding = new[] { new[] { index + 1f, -2.5f, -0f } } }))));
        IEmbeddingGenerator<string, Embedding<float>> generator = context.Model;

        GeneratedEmbeddings<Embedding<float>> result = await generator.GenerateAsync(texts,
            new EmbeddingGenerationOptions { ModelId = context.Model.Id }).WaitAsync(Watchdog);

        Assert.AreEqual(1, context.RequestCount);
        Assert.AreEqual(context.Model.Id, context.Payload.GetProperty("model").GetString());
        Assert.IsFalse(context.Payload.TryGetProperty("embd_normalize", out _));
        if (batch)
        {
            CollectionAssert.AreEqual(texts, context.Payload.GetProperty("content").EnumerateArray().Select(value => value.GetString()).ToArray());
        }
        else
        {
            Assert.AreEqual(texts[0], context.Payload.GetProperty("content").GetString());
        }

        Assert.AreEqual(texts.Length, result.Count);
        Assert.IsNull(result.Usage);
        for (int i = 0; i < result.Count; i++)
        {
            CollectionAssert.AreEqual(new float[] { i + 1, -2.5f, -0f }, result[i].Vector.ToArray());
            Assert.AreEqual(BitConverter.SingleToInt32Bits(-0f), BitConverter.SingleToInt32Bits(result[i].Vector.Span[2]));
            Assert.AreEqual(context.Model.Id, result[i].ModelId);
            Assert.IsNull(result[i].CreatedAt);
        }
    }

    [TestMethod]
    [DataRow(1, "[3,4,12]", "[1]")]
    [DataRow(2, "[3,4,12]", "[0.6,0.8]")]
    [DataRow(2, "[-3,4,-12]", "[-0.6,0.8]")]
    [DataRow(1, "[-3,4,12]", "[-1]")]
    [DataRow(2, "[3.4028235e38,-3.4028235e38,1]", "[0.70710677,-0.70710677]")]
    [DataRow(2, "[1e-45,-1e-45,1]", "[0.70710677,-0.70710677]")]
    [DataRow(2, "[3.4028235e38,1e-45,1]", "[1,0]")]
    [DataRow(2, "[0,1e-45,1]", "[0,1]")]
    public async Task GeneratorReducesAndNormalizesFinitePrefixes(int dimensions, string vector, string expectedJson)
    {
        using Context context = new();
        SetNativeDimensions(context.Model, 3);
        context.Respond = (_, _) => Task.FromResult(Json($"[{{\"index\":0,\"embedding\":[{vector}]}}]"));

        GeneratedEmbeddings<Embedding<float>> result = await context.Model.GenerateAsync(["text"],
            new EmbeddingGenerationOptions { Dimensions = dimensions }).WaitAsync(Watchdog);

        float[] actual = result[0].Vector.ToArray();
        float[] expected = JsonSerializer.Deserialize<float[]>(expectedJson)!;
        Assert.AreEqual(dimensions, result[0].Dimensions);
        for (int i = 0; i < actual.Length; i++)
        {
            Assert.AreEqual(expected[i], actual[i], 1e-6f);
        }

        Assert.AreEqual(1d, Math.Sqrt(actual.Sum(value => (double)value * value)), 1e-6);
        Assert.AreEqual(3, context.Model.EmbeddingDimensions);
        CollectionAssert.AreEquivalent(new[] { "model", "content" }, context.Payload.EnumerateObject().Select(property => property.Name).ToArray());
    }

    [TestMethod]
    [DataRow(false, -1)]
    [DataRow(true, -1)]
    [DataRow(true, 0)]
    [DataRow(true, 1)]
    [DataRow(true, 2)]
    [DataRow(true, 3)]
    [DataRow(true, int.MaxValue)]
    public async Task GeneratorForwardsNormalizationAndAlwaysNormalizesReducedOutput(bool reduce, int normalization)
    {
        using Context context = new();
        SetNativeDimensions(context.Model, 3);
        context.Respond = (_, _) => Task.FromResult(Json("""[{"index":0,"embedding":[[3,4,12]]}]"""));
        EmbeddingGenerationOptions options = new()
        {
            Dimensions = reduce ? 2 : null
        };
        options.Normalization = normalization;

        GeneratedEmbeddings<Embedding<float>> result = await context.Model.GenerateAsync(["text"], options).WaitAsync(Watchdog);

        Assert.AreEqual(normalization, context.Payload.GetProperty("embd_normalize").GetInt32());
        float[] expected = reduce ? [0.6f, 0.8f] : [3, 4, 12];
        CollectionAssert.AreEqual(expected, result[0].Vector.ToArray());
    }

    [TestMethod]
    public async Task GeneratorOmitsNullNormalizationAndPreservesExtremeAndZeroFullVectors()
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json("""
                                                         [{"index":1,"embedding":[[0,0,0,0]]},{"index":0,"embedding":[[3.4028235e38,-3.4028235e38,1e-45,-0]]}]
                                                         """));

        GeneratedEmbeddings<Embedding<float>> result = await context.Model.GenerateAsync(["first", "second"],
            new EmbeddingGenerationOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["embd_normalize"] = null } }).WaitAsync(Watchdog);

        Assert.IsFalse(context.Payload.TryGetProperty("embd_normalize", out _));
        CollectionAssert.AreEqual(new[] { float.MaxValue, float.MinValue, float.Epsilon, -0f }.Select(BitConverter.SingleToInt32Bits).ToArray(),
            result[0].Vector.ToArray().Select(BitConverter.SingleToInt32Bits).ToArray());
        CollectionAssert.AreEqual(new float[4], result[1].Vector.ToArray());
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(0)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(int.MaxValue)]
    public async Task GeneratorRejectsInvalidDimensionsBeforeHttpAndReleasesGate(int dimensions)
    {
        using Context context = new();
        SetNativeDimensions(context.Model, 3);

        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => context.Model.GenerateAsync(["text"], new EmbeddingGenerationOptions { Dimensions = dimensions }).WaitAsync(Watchdog));

        Assert.AreEqual(0, context.RequestCount);
        await context.Model.GenerateAsync(["next"]).WaitAsync(Watchdog);
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public async Task GeneratorRejectsReductionWithUnknownNativeDimensionsBeforeHttp(int dimensions)
    {
        using Context context = new();
        SetNativeDimensions(context.Model, dimensions);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => context.Model.GenerateAsync(["text"], new EmbeddingGenerationOptions { Dimensions = 1 }).WaitAsync(Watchdog));

        Assert.AreEqual(0, context.RequestCount);
        await context.Model.GenerateAsync(["next"]).WaitAsync(Watchdog);
    }

    [TestMethod]
    public void GeneratorRejectsInvalidTextAndOptionsWithoutInvokingRawFactory()
    {
        using Context context = new();
        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.GenerateAsync(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.GenerateAsync(["text", null!]));
        Assert.ThrowsExactly<ArgumentException>(() => context.Model.GenerateAsync([]));
        Assert.ThrowsExactly<ArgumentException>(() => context.Model.GenerateAsync(["text", ""]));
        Assert.ThrowsExactly<ArgumentException>(() => context.Model.GenerateAsync(["text"], new EmbeddingGenerationOptions { ModelId = "TEST-MODEL" }));
        Assert.ThrowsExactly<ArgumentException>(() => context.Model.GenerateAsync(["text"], new EmbeddingGenerationOptions { ModelId = "" }));
        foreach (object invalid in new object[] { "2", 2L, 2f, true, JsonSerializer.Deserialize<JsonElement>("2") })
        {
            Assert.ThrowsExactly<ArgumentException>(() => context.Model.GenerateAsync(["text"],
                new EmbeddingGenerationOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["embd_normalize"] = invalid } }));
        }

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => context.Model.GenerateAsync(["text"],
            new EmbeddingGenerationOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["embd_normalize"] = -2 } }));
        foreach (string name in new[] { "unknown", "dimensions", "model", "Embd_Normalize" })
        {
            Assert.ThrowsExactly<NotSupportedException>(() => context.Model.GenerateAsync(["text"],
                new EmbeddingGenerationOptions { AdditionalProperties = new AdditionalPropertiesDictionary { [name] = null } }));
        }

        bool invoked = false;
        Assert.ThrowsExactly<NotSupportedException>(() => context.Model.GenerateAsync(["text"], new EmbeddingGenerationOptions
        {
            RawRepresentationFactory = _ =>
            {
                invoked = true;
                return null;
            }
        }));
        Assert.IsFalse(invoked);
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    public async Task GeneratorSnapshotsInputsAndOptionsOnceWhileQueued()
    {
        using Context context = new();
        SetNativeDimensions(context.Model, 3);
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (_, token) =>
        {
            started.SetResult();
            return response.Task.WaitAsync(token);
        };
        Task active = context.Model.EmbedAsync("active");
        await started.Task.WaitAsync(Watchdog);
        string[] texts = [" first\n", "\tsecond "];
        int enumerations = 0;

        IEnumerable<string> Values()
        {
            Assert.AreEqual(1, ++enumerations, "Inputs must be enumerated once.");
            foreach (string text in texts)
            {
                yield return text;
            }
        }

        EmbeddingGenerationOptions options = new()
        {
            Dimensions = 2, ModelId = context.Model.Id
        };
        options.Normalization = -1;
        Task<GeneratedEmbeddings<Embedding<float>>> queued = context.Model.GenerateAsync(Values(), options);
        Assert.AreEqual(1, enumerations);
        Assert.IsFalse(queued.IsCompleted);
        texts[0] = "changed";
        options.Dimensions = 3;
        options.ModelId = "changed";
        options.Normalization = 2;
        options.AdditionalProperties!["embd_normalize"] = "invalid";
        options.AdditionalProperties["unknown"] = true;
        options.RawRepresentationFactory = _ => throw new AssertFailedException("A queued request must use snapshotted options.");
        context.Respond = (_, _) => Task.FromResult(Json("""
                                                         [{"index":1,"embedding":[[-4,3,12]]},{"index":0,"embedding":[[3,4,12]]}]
                                                         """));
        response.SetResult(Json(SingleResponse));
        await active.WaitAsync(Watchdog);
        GeneratedEmbeddings<Embedding<float>> result = await queued.WaitAsync(Watchdog);

        CollectionAssert.AreEqual(new[] { " first\n", "\tsecond " },
            context.Payload.GetProperty("content").EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.AreEqual(-1, context.Payload.GetProperty("embd_normalize").GetInt32());
        CollectionAssert.AreEqual(new float[] { 0.6f, 0.8f }, result[0].Vector.ToArray());
        CollectionAssert.AreEqual(new float[] { -0.8f, 0.6f }, result[1].Vector.ToArray());
        Assert.AreEqual(1, enumerations);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GeneratorCapturesNativeDimensionsAtGateAcquisition(bool invalidateQueuedDimensions)
    {
        using Context context = new();
        SetNativeDimensions(context.Model, invalidateQueuedDimensions ? 4 : 2);
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (_, token) =>
        {
            started.SetResult();
            return response.Task.WaitAsync(token);
        };
        Task active = context.Model.EmbedAsync("active");
        await started.Task.WaitAsync(Watchdog);
        Task<GeneratedEmbeddings<Embedding<float>>> queued = context.Model.GenerateAsync(["queued"], new EmbeddingGenerationOptions { Dimensions = 2 });
        SetNativeDimensions(context.Model, invalidateQueuedDimensions ? 2 : 3);
        context.Respond = (_, _) =>
        {
            // Changes during HTTP must not change validation of the full response vector.
            SetNativeDimensions(context.Model, 4);
            return Task.FromResult(Json("""[{"index":0,"embedding":[[3,4,12]]}]"""));
        };
        response.SetResult(Json(SingleResponse));
        await active.WaitAsync(Watchdog);
        if (invalidateQueuedDimensions)
        {
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => queued.WaitAsync(Watchdog));
            Assert.AreEqual(1, context.RequestCount);
        }
        else
        {
            GeneratedEmbeddings<Embedding<float>> result = await queued.WaitAsync(Watchdog);
            CollectionAssert.AreEqual(new float[] { 0.6f, 0.8f }, result[0].Vector.ToArray());
            Assert.AreEqual(2, context.RequestCount);
        }
    }

    [TestMethod]
    [DataRow("[[3,4]]")]
    [DataRow("[[3,4,12,5]]")]
    [DataRow("[[0,0,0]]")]
    [DataRow("[[0,0,12]]")]
    public async Task GeneratorRejectsInvalidReducedVectorsAndRecovers(string vectors)
    {
        using Context context = new();
        SetNativeDimensions(context.Model, 3);
        context.Respond = (_, _) => Task.FromResult(Json($"[{{\"index\":0,\"embedding\":{vectors}}}]"));

        JsonException error = await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.GenerateAsync(["text"],
            new EmbeddingGenerationOptions { Dimensions = 2 }).WaitAsync(Watchdog));

        StringAssert.Contains(error.Message, "Input 0");
        context.Respond = (_, _) => Task.FromResult(Json("""[{"index":0,"embedding":[[3,4,12]]}]"""));
        await context.Model.GenerateAsync(["next"], new EmbeddingGenerationOptions { Dimensions = 2 }).WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GeneratorRejectsEntireBatchForPerTokenOutputAndRecovers(bool reduce)
    {
        using Context context = new();
        SetNativeDimensions(context.Model, 3);
        context.Respond = (_, _) => Task.FromResult(Json("""
                                                         [{"index":1,"embedding":[[3,4,12],[5,6,7]]},{"index":0,"embedding":[[3,4,12]]}]
                                                         """));

        NotSupportedException error = await Assert.ThrowsExactlyAsync<NotSupportedException>(() => context.Model.GenerateAsync(["first", "second"], new EmbeddingGenerationOptions { Dimensions = reduce ? 2 : null }).WaitAsync(Watchdog));

        StringAssert.Contains(error.Message, "Input 1");
        StringAssert.Contains(error.Message, "pooling");
        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        await context.Model.GenerateAsync(["next"]).WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GeneratorResultsOwnIndependentVectors(bool reduce)
    {
        using Context context = new();
        SetNativeDimensions(context.Model, 3);
        context.Respond = (_, _) => Task.FromResult(Json("""
                                                         [{"index":0,"embedding":[[3,4,12]]},{"index":1,"embedding":[[3,4,12]]}]
                                                         """));
        EmbeddingGenerationOptions options = new() { Dimensions = reduce ? 2 : null };
        GeneratedEmbeddings<Embedding<float>> first = await context.Model.GenerateAsync(["first", "second"], options).WaitAsync(Watchdog);
        GeneratedEmbeddings<Embedding<float>> second = await context.Model.GenerateAsync(["third", "fourth"], options).WaitAsync(Watchdog);
        float[] expected = reduce ? [0.6f, 0.8f] : [3, 4, 12];

        Assert.IsTrue(MemoryMarshal.TryGetArray(first[0].Vector, out ArraySegment<float> buffer));
        buffer.Array![buffer.Offset] = 42;

        Assert.AreNotSame(first, second);
        Assert.AreNotSame(first[0], second[0]);
        CollectionAssert.AreEqual(expected, first[1].Vector.ToArray());
        CollectionAssert.AreEqual(expected, second[0].Vector.ToArray());
        CollectionAssert.AreEqual(expected, second[1].Vector.ToArray());
    }

    [TestMethod]
    public async Task GeneratorInterfaceHelpersAndBuilderPreserveServicesAndTransportOwnership()
    {
        using Context context = new();
        SetNativeDimensions(context.Model, 3);
        context.Respond = (_, _) => Task.FromResult(Json("""[{"index":0,"embedding":[[3,4,12]]}]"""));
        IEmbeddingGenerator<string, Embedding<float>> pipeline = new EmbeddingGeneratorBuilder<string, Embedding<float>>(context.Model)
            .ConfigureOptions(options => options.Dimensions ??= 2).Build();
        foreach (Type type in new[] { typeof(EmbeddingModel), typeof(Model), typeof(IEmbeddingGenerator), typeof(IEmbeddingGenerator<string, Embedding<float>>), typeof(IDisposable), typeof(object) })
        {
            Assert.AreSame(context.Model, context.Model.GetService(type));
        }

        Assert.AreSame(context.Model, pipeline.GetService(typeof(EmbeddingModel)));
        EmbeddingGeneratorMetadata metadata = (EmbeddingGeneratorMetadata)pipeline.GetService(typeof(EmbeddingGeneratorMetadata))!;
        Assert.AreEqual("llamacpp", metadata.ProviderName);
        Assert.AreEqual(new Uri("http://localhost/api/"), metadata.ProviderUri);
        Assert.AreEqual(context.Model.Id, metadata.DefaultModelId);
        Assert.AreEqual(3, metadata.DefaultModelDimensions);
        Assert.IsNull(context.Model.GetService(typeof(string)));
        Assert.IsNull(context.Model.GetService(typeof(EmbeddingModel), "key"));
        Assert.IsNull(context.Model.GetService(typeof(EmbeddingGeneratorMetadata), "key"));
        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.GetService(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.GetService(null!, "key"));
        EmbeddingGenerationOptions options = new() { ModelId = context.Model.Id };
        Embedding<float> embedding = await pipeline.GenerateAsync("text", options).WaitAsync(Watchdog);
        ReadOnlyMemory<float> vector = await pipeline.GenerateVectorAsync("text").WaitAsync(Watchdog);
        CollectionAssert.AreEqual(new float[] { 0.6f, 0.8f }, embedding.Vector.ToArray());
        CollectionAssert.AreEqual(embedding.Vector.ToArray(), vector.ToArray());
        Assert.IsNull(options.Dimensions);
        pipeline.Dispose();
        pipeline.Dispose();
        context.Model.Dispose();
        context.Model.Dispose();
        GeneratedEmbeddings<Embedding<float>> full = await context.Model.GenerateAsync(["next"]).WaitAsync(Watchdog);
        CollectionAssert.AreEqual(new float[] { 3, 4, 12 }, full[0].Vector.ToArray());
        Assert.AreEqual(3, ((EmbeddingGeneratorMetadata)context.Model.GetService(typeof(EmbeddingGeneratorMetadata))!).DefaultModelDimensions);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public void GeneratorMetadataReportsUnknownDimensionsAsNull(int dimensions)
    {
        using Context context = new();
        SetNativeDimensions(context.Model, dimensions);
        Assert.IsNull(((EmbeddingGeneratorMetadata)context.Model.GetService(typeof(EmbeddingGeneratorMetadata))!).DefaultModelDimensions);
    }

    private static void SetNativeDimensions(EmbeddingModel model, int dimensions)
        => model.UpdateModelInfo(new ModelDto
        {
            Id = model.Id,
            Architecture = new ModelArchitectureDto { InputModalities = ["text"] },
            Metadata = new ModelMetadataDto
            {
                EmbeddingDimensions = dimensions, VocabType = 0, VocabSize = 0, ContextSize = 0,
                MaxContextSize = 0, TotalParameters = 0, Size = 0, FType = "test"
            }
        });
}