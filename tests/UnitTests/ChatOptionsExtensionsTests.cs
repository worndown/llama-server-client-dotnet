using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient.Extensions;
using Microsoft.Extensions.AI;

namespace UnitTests;

[TestClass]
public sealed class ChatOptionsExtensionsTests
{
    [TestMethod]
    public void UnspecifiedMinPDoesNotCreateDictionary()
    {
        ChatOptions options = new();

        Assert.IsNull(options.MinP);
        options.MinP = null;

        Assert.IsNull(options.MinP);
        Assert.IsNull(options.AdditionalProperties);
    }

    [TestMethod]
    [DataRow(0f)]
    [DataRow(0.05f)]
    [DataRow(1f)]
    public void MinPStoresSupportedValuesUnderNativeKey(float minP)
    {
        ChatOptions options = new();

        options.MinP = minP;

        Assert.AreEqual(minP, options.MinP);
        Assert.AreEqual(minP, options.AdditionalProperties!["min_p"]);
        Assert.AreEqual(1, options.AdditionalProperties.Count);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(0f)]
    [DataRow(0.05f)]
    [DataRow(1f)]
    public void MinPReadsValuesSuppliedThroughDictionary(float? minP)
    {
        AdditionalPropertiesDictionary properties = new() { ["min_p"] = minP, ["other"] = true };
        ChatOptions options = new() { AdditionalProperties = properties };

        Assert.AreEqual(minP, options.MinP);
        Assert.AreSame(properties, options.AdditionalProperties);
        Assert.AreEqual(2, properties.Count);
        Assert.AreEqual(minP, properties["min_p"]);
    }

    [TestMethod]
    public void MinPUpdatesAndRemovesOnlyNativeKey()
    {
        object other = new();
        AdditionalPropertiesDictionary properties = new() { ["other"] = other };
        ChatOptions options = new() { AdditionalProperties = properties };
        Assert.IsNull(options.MinP);

        options.MinP = 0.25f;
        options.MinP = 0.5f;
        Assert.AreEqual(0.5f, properties["min_p"]);
        properties["min_p"] = 0.75f;
        Assert.AreEqual(0.75f, options.MinP);
        options.MinP = null;
        options.MinP = null;

        Assert.IsNull(options.MinP);
        Assert.AreSame(properties, options.AdditionalProperties);
        Assert.IsFalse(properties.ContainsKey("min_p"));
        Assert.AreSame(other, properties["other"]);
        Assert.AreEqual(1, properties.Count);
    }

    [TestMethod]
    [DataRow(-0.05f)]
    [DataRow(1.05f)]
    [DataRow(float.NaN)]
    [DataRow(float.PositiveInfinity)]
    [DataRow(float.NegativeInfinity)]
    public void MinPSetterRejectsInvalidValuesBeforeChangingDictionary(float minP)
    {
        ChatOptions options = new();

        ArgumentOutOfRangeException exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.MinP = minP);
        Assert.AreEqual("value", exception.ParamName);
        Assert.AreEqual(minP, exception.ActualValue);
        Assert.IsNull(options.AdditionalProperties);

        options.MinP = 0.25f;
        AdditionalPropertiesDictionary properties = options.AdditionalProperties!;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.MinP = minP);

        Assert.AreSame(properties, options.AdditionalProperties);
        Assert.AreEqual(0.25f, options.MinP);
        Assert.AreEqual(0.25f, properties["min_p"]);
        Assert.AreEqual(1, properties.Count);
    }

    [TestMethod]
    public void MinPGetterRejectsInvalidNativeTypes()
    {
        foreach (object invalid in new object[] { "0.05", 0, 0L, 0.05d, 0.05m, true, JsonSerializer.Deserialize<JsonElement>("0.05"), JsonValue.Create(0.05f)! })
        {
            ChatOptions options = new() { AdditionalProperties = new AdditionalPropertiesDictionary { ["min_p"] = invalid } };

            ArgumentException exception = Assert.ThrowsExactly<ArgumentException>(() => _ = options.MinP);

            Assert.AreEqual("options", exception.ParamName);
            Assert.AreSame(invalid, options.AdditionalProperties["min_p"]);
        }
    }

    [TestMethod]
    [DataRow(-0.05f)]
    [DataRow(1.05f)]
    [DataRow(float.NaN)]
    [DataRow(float.PositiveInfinity)]
    [DataRow(float.NegativeInfinity)]
    public void MinPGetterRejectsInvalidNativeRange(float minP)
    {
        AdditionalPropertiesDictionary properties = new() { ["min_p"] = minP };
        ChatOptions options = new() { AdditionalProperties = properties };

        ArgumentOutOfRangeException exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = options.MinP);

        Assert.AreEqual("value", exception.ParamName);
        Assert.AreEqual(minP, exception.ActualValue);
        Assert.AreSame(properties, options.AdditionalProperties);
        Assert.AreEqual(minP, properties["min_p"]);
        Assert.AreEqual(1, properties.Count);
    }

    [TestMethod]
    public void MinPRejectsNullOptions()
    {
        ChatOptions options = null!;

        Assert.ThrowsExactly<ArgumentNullException>(() => _ = options.MinP);
        Assert.ThrowsExactly<ArgumentNullException>(() => options.MinP = 0.05f);
        Assert.ThrowsExactly<ArgumentNullException>(() => options.MinP = null);
    }
}