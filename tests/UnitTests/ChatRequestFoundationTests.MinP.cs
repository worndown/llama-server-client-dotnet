using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Extensions;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatRequestFoundationTests
{
    [TestMethod]
    [DataRow(false, 0f)]
    [DataRow(true, 0f)]
    [DataRow(false, 0.05f)]
    [DataRow(true, 0.05f)]
    [DataRow(false, 1f)]
    [DataRow(true, 1f)]
    public void MinPIsSnapshottedIntoBothRequestModes(bool streaming, float minP)
    {
        using PayloadContext context = new();
        JsonObject raw = new() { ["min_p"] = 0.75, ["raw_only"] = true };
        ChatOptions options = new()
        {
            RawRepresentationFactory = _ => raw,
            AdditionalProperties = new AdditionalPropertiesDictionary { ["min_p"] = 0.5, ["other"] = 7 }
        };
        options.MinP = minP;

        ChatCompletionRequestBuilder builder = new(context.Model, [new ChatMessage(ChatRole.User, "text")], options, streaming);
        Assert.AreEqual(minP, options.MinP);
        Assert.AreEqual(minP, options.AdditionalProperties["min_p"]);
        Assert.AreEqual(0.75, raw["min_p"]!.GetValue<double>());
        options.MinP = 0.9f;
        raw["min_p"] = 0.95;

        JsonObject payload = builder.Build(ModelModalities.Text);

        Assert.AreEqual(minP, payload["min_p"]!.GetValue<float>());
        Assert.AreEqual(JsonValueKind.Number, JsonSerializer.SerializeToElement(payload).GetProperty("min_p").ValueKind);
        Assert.AreEqual(streaming, payload["stream"]!.GetValue<bool>());
        Assert.IsTrue(payload["raw_only"]!.GetValue<bool>());
        Assert.AreEqual(7, payload["other"]!.GetValue<int>());
        payload["min_p"] = 0.8;
        Assert.AreEqual(minP, builder.Build(ModelModalities.Text)["min_p"]!.GetValue<float>());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UnspecifiedMinPDoesNotAddNativeField(bool streaming)
    {
        using PayloadContext context = new();
        ChatOptions options = new();
        options.MinP = null;

        Assert.IsFalse(context.Build([new ChatMessage(ChatRole.User, "text")], options, streaming).ContainsKey("min_p"));
        Assert.IsFalse(context.Build([new ChatMessage(ChatRole.User, "text")], null, streaming).ContainsKey("min_p"));
        Assert.IsNull(options.AdditionalProperties);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ClearingMinPRestoresFactoryValue(bool streaming)
    {
        using PayloadContext context = new();
        JsonObject raw = new() { ["min_p"] = 0.125 };
        ChatOptions options = new() { RawRepresentationFactory = _ => raw };
        options.MinP = 0.25f;
        options.MinP = null;

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], options, streaming);

        Assert.AreEqual(0.125, payload["min_p"]!.GetValue<double>());
        Assert.AreEqual(0.125, raw["min_p"]!.GetValue<double>());
        Assert.IsFalse(options.AdditionalProperties!.ContainsKey("min_p"));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void NativeMinPStillUsesExistingMergeWithoutExtensionValidation(bool streaming, bool additional)
    {
        using PayloadContext context = new();
        foreach (object? native in new object?[] { 0.05d, 2f, "native", null })
        {
            JsonObject raw = new() { ["min_p"] = additional ? JsonValue.Create(0.75) : JsonSerializer.SerializeToNode(native) };
            string original = raw.ToJsonString();
            ChatOptions options = new()
            {
                RawRepresentationFactory = _ => raw,
                AdditionalProperties = new AdditionalPropertiesDictionary { ["other"] = 7 }
            };
            if (additional)
            {
                options.AdditionalProperties["min_p"] = native;
            }

            JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], options, streaming);

            Assert.IsTrue(payload.ContainsKey("min_p"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(native), payload["min_p"]));
            Assert.AreEqual(7, payload["other"]!.GetValue<int>());
            Assert.AreEqual(original, raw.ToJsonString());
            Assert.AreEqual(additional ? 2 : 1, options.AdditionalProperties.Count);
        }
    }
}