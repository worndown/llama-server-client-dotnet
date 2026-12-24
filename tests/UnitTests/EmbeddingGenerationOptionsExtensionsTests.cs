using System.Text.Json;
using LLamaServerClient.Extensions;
using Microsoft.Extensions.AI;

namespace UnitTests;

[TestClass]
public sealed class EmbeddingGenerationOptionsExtensionsTests
{
    [TestMethod]
    public void UnspecifiedNormalizationDoesNotCreateDictionary()
    {
        EmbeddingGenerationOptions options = new();

        Assert.IsNull(options.Normalization);
        options.Normalization = null;

        Assert.IsNull(options.Normalization);
        Assert.IsNull(options.AdditionalProperties);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(int.MaxValue)]
    public void NormalizationStoresSupportedValuesUnderNativeKey(int normalization)
    {
        EmbeddingGenerationOptions options = new();

        options.Normalization = normalization;

        Assert.AreEqual(normalization, options.Normalization);
        Assert.AreEqual(normalization, options.AdditionalProperties!["embd_normalize"]);
        Assert.AreEqual(1, options.AdditionalProperties.Count);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(-1)]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(int.MaxValue)]
    public void NormalizationReadsValuesSuppliedThroughDictionary(int? normalization)
    {
        AdditionalPropertiesDictionary properties = new() { ["embd_normalize"] = normalization, ["other"] = true };
        EmbeddingGenerationOptions options = new() { AdditionalProperties = properties };

        Assert.AreEqual(normalization, options.Normalization);
        Assert.AreSame(properties, options.AdditionalProperties);
        Assert.AreEqual(2, properties.Count);
        Assert.AreEqual(normalization, properties["embd_normalize"]);
    }

    [TestMethod]
    public void NormalizationUpdatesAndRemovesOnlyNativeKey()
    {
        object other = new();
        AdditionalPropertiesDictionary properties = new() { ["other"] = other };
        EmbeddingGenerationOptions options = new() { AdditionalProperties = properties };
        Assert.IsNull(options.Normalization);

        options.Normalization = 2;
        properties["embd_normalize"] = -1;
        Assert.AreEqual(-1, options.Normalization);
        options.Normalization = null;
        options.Normalization = null;

        Assert.IsNull(options.Normalization);
        Assert.AreSame(properties, options.AdditionalProperties);
        Assert.IsFalse(properties.ContainsKey("embd_normalize"));
        Assert.AreSame(other, properties["other"]);
        Assert.AreEqual(1, properties.Count);
    }

    [TestMethod]
    [DataRow(-2)]
    [DataRow(int.MinValue)]
    public void NormalizationSetterRejectsInvalidValuesBeforeChangingDictionary(int normalization)
    {
        EmbeddingGenerationOptions options = new();

        ArgumentOutOfRangeException exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.Normalization = normalization);
        Assert.AreEqual("value", exception.ParamName);
        Assert.AreEqual(normalization, exception.ActualValue);
        Assert.IsNull(options.AdditionalProperties);

        options.Normalization = 2;
        AdditionalPropertiesDictionary properties = options.AdditionalProperties!;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.Normalization = normalization);

        Assert.AreSame(properties, options.AdditionalProperties);
        Assert.AreEqual(2, options.Normalization);
        Assert.AreEqual(2, properties["embd_normalize"]);
        Assert.AreEqual(1, properties.Count);
    }

    [TestMethod]
    public void NormalizationGetterRejectsInvalidNativeTypes()
    {
        foreach (object invalid in new object[] { "2", 2L, 2f, true, JsonSerializer.Deserialize<JsonElement>("2") })
        {
            EmbeddingGenerationOptions options = new() { AdditionalProperties = new AdditionalPropertiesDictionary { ["embd_normalize"] = invalid } };

            ArgumentException exception = Assert.ThrowsExactly<ArgumentException>(() => _ = options.Normalization);

            Assert.AreEqual("options", exception.ParamName);
            Assert.AreSame(invalid, options.AdditionalProperties["embd_normalize"]);
        }
    }

    [TestMethod]
    [DataRow(-2)]
    [DataRow(int.MinValue)]
    public void NormalizationGetterRejectsInvalidNativeRange(int normalization)
    {
        EmbeddingGenerationOptions options = new() { AdditionalProperties = new AdditionalPropertiesDictionary { ["embd_normalize"] = normalization } };

        ArgumentOutOfRangeException exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = options.Normalization);

        Assert.AreEqual(normalization, exception.ActualValue);
        Assert.AreEqual(normalization, options.AdditionalProperties["embd_normalize"]);
    }

    [TestMethod]
    public void NormalizationRejectsNullOptions()
    {
        EmbeddingGenerationOptions options = null!;

        Assert.ThrowsExactly<ArgumentNullException>(() => _ = options.Normalization);
        Assert.ThrowsExactly<ArgumentNullException>(() => options.Normalization = 2);
    }
}