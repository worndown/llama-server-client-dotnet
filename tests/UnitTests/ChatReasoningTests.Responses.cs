using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatReasoningTests
{
    [TestMethod]
    [DataRow("unset", null, false)]
    [DataRow("full", null, false)]
    [DataRow("none", null, false)]
    [DataRow("unset", "", false)]
    [DataRow("full", "", false)]
    [DataRow("none", "", false)]
    [DataRow("unset", "Answer", false)]
    [DataRow("full", "Answer", false)]
    [DataRow("none", "Answer", false)]
    [DataRow("unset", null, true)]
    [DataRow("full", null, true)]
    [DataRow("none", null, true)]
    [DataRow("unset", "Answer", true)]
    [DataRow("full", "Answer", true)]
    [DataRow("none", "Answer", true)]
    public async Task ReasoningOnlyAnswerAndToolResponsesKeepSemanticContentsSeparateAndOwnRawFields(
        string mode, string? text, bool tools)
    {
        using Context context = new();
        string body = tools ? Response(text, Thoughts, ToolCall) : Response(text);
        context.Respond = _ => body;
        ChatOptions options = new() { Reasoning = new ReasoningOptions { Output = Output(mode) } };

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")], options).WaitAsync(Watchdog);
        context.Dispose();

        Assert.AreEqual(text ?? "", response.Text);
        Assert.AreEqual("chat-123", response.ResponseId);
        Assert.AreEqual("server-model", response.ModelId);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1735689600), response.CreatedAt);
        Assert.AreEqual(tools ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop, response.FinishReason);
        Assert.HasCount(1, response.Messages);
        ChatMessage message = response.Messages[0];
        Assert.AreEqual(ChatRole.Assistant, message.Role);
        Assert.AreEqual(response.ResponseId, message.MessageId);
        Assert.AreEqual(response.CreatedAt, message.CreatedAt);
        TextReasoningContent[] reasoning = message.Contents.OfType<TextReasoningContent>().ToArray();
        Assert.HasCount(mode == "none" ? 0 : 1, reasoning);
        if (reasoning.Length != 0)
        {
            Assert.AreEqual(Thoughts, reasoning[0].Text);
            Assert.AreEqual(Thoughts, ((JsonElement)reasoning[0].RawRepresentation!).GetString());
            Assert.IsNull(reasoning[0].ProtectedData);
            Assert.AreSame(reasoning[0], message.Contents[0]);
        }

        TextContent[] answers = message.Contents.OfType<TextContent>().ToArray();
        Assert.HasCount(text is null ? 0 : 1, answers);
        if (answers.Length != 0)
        {
            Assert.AreEqual(text, answers[0].Text);
        }

        FunctionCallContent[] calls = message.Contents.OfType<FunctionCallContent>().ToArray();
        Assert.HasCount(tools ? 1 : 0, calls);
        if (tools)
        {
            Assert.AreEqual("call-original/ID", calls[0].CallId);
            Assert.AreEqual("GetWeather", calls[0].Name);
            Assert.AreEqual("café 🌍", ((JsonElement)calls[0].Arguments!["City"]!).GetString());
            Assert.IsNull(calls[0].Exception);
            Assert.AreEqual("call-original/ID", ((JsonElement)calls[0].RawRepresentation!).GetProperty("id").GetString());
        }

        Assert.HasCount(reasoning.Length + answers.Length + calls.Length, message.Contents);
        using JsonDocument expected = JsonDocument.Parse(body);
        JsonElement wireMessage = expected.RootElement.GetProperty("choices")[0].GetProperty("message");
        Assert.IsTrue(JsonElement.DeepEquals(expected.RootElement, (JsonElement)response.RawRepresentation!));
        Assert.IsTrue(JsonElement.DeepEquals(wireMessage, (JsonElement)message.RawRepresentation!));
        Assert.AreEqual(Thoughts, ((JsonElement)message.AdditionalProperties!["reasoning_content"]!).GetString());
        Assert.AreEqual(mode != "unset", context.Payloads[0].ContainsKey("reasoning_format"));
        if (mode != "unset")
        {
            Assert.AreEqual("deepseek", context.Payloads[0]["reasoning_format"]!.GetValue<string>());
        }

        Assert.IsFalse(context.Payloads[0].ContainsKey("reasoning_budget_tokens"));
    }

    [TestMethod]
    [DataRow("full")]
    [DataRow("none")]
    public async Task MissingAnswerContentIsValidForReasoningOnlyResponses(string mode)
    {
        using Context context = new();
        JsonObject body = JsonNode.Parse(Response(null))!.AsObject();
        body["choices"]![0]!["message"]!.AsObject().Remove("content");
        context.Respond = _ => body.ToJsonString();

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { Reasoning = new ReasoningOptions { Output = Output(mode) } }).WaitAsync(Watchdog);

        Assert.AreEqual("", response.Text);
        Assert.HasCount(mode == "none" ? 0 : 1, response.Messages[0].Contents);
        Assert.IsFalse(((JsonElement)response.Messages[0].RawRepresentation!).TryGetProperty("content", out _));
    }

    [TestMethod]
    [DataRow("unset", null)]
    [DataRow("full", null)]
    [DataRow("none", null)]
    [DataRow("unset", "null")]
    [DataRow("full", "null")]
    [DataRow("none", "null")]
    [DataRow("unset", "\"\"")]
    [DataRow("full", "\"\"")]
    [DataRow("none", "\"\"")]
    public async Task MissingNullAndEmptyReasoningKeepAnswerBehaviorAndOriginalWireValues(string mode, string? value)
    {
        using Context context = new();
        JsonObject body = JsonNode.Parse(TextResponse)!.AsObject();
        if (value is not null)
        {
            body["choices"]![0]!["message"]!["reasoning_content"] = JsonNode.Parse(value);
        }

        context.Respond = _ => body.ToJsonString();

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { Reasoning = new ReasoningOptions { Output = Output(mode) } }).WaitAsync(Watchdog);

        Assert.AreEqual("Done", response.Text);
        Assert.HasCount(1, response.Messages[0].Contents);
        Assert.IsInstanceOfType<TextContent>(response.Messages[0].Contents[0]);
        AssertJson(body.ToJsonString(), JsonSerializer.SerializeToNode(response.RawRepresentation)!);
    }

    [TestMethod]
    [DataRow("full", "1")]
    [DataRow("none", "1")]
    [DataRow("full", "true")]
    [DataRow("none", "true")]
    [DataRow("full", "{}")]
    [DataRow("none", "{}")]
    [DataRow("full", "[]")]
    [DataRow("none", "[]")]
    public async Task InvalidReasoningFieldsFailEvenWhenOutputIsSuppressedAndReleaseGate(string mode, string value)
    {
        using Context context = new();
        JsonObject body = JsonNode.Parse(TextResponse)!.AsObject();
        body["choices"]![0]!["message"]!["reasoning_content"] = JsonNode.Parse(value);
        context.Respond = _ => body.ToJsonString();

        await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { Reasoning = new ReasoningOptions { Output = Output(mode) } }).WaitAsync(Watchdog));

        context.Respond = _ => TextResponse;
        Assert.AreEqual("Done", (await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog)).Text);
        Assert.HasCount(2, context.Payloads);
    }

    [TestMethod]
    public async Task NativeNoneFormatLeavesThoughtTagsInOrdinaryTextUnchanged()
    {
        using Context context = new();
        const string text = "<think>  Thinking\nabout café 🌍. </think>\nAnswer <analysis>keep this too</analysis>";
        context.Respond = _ => Response(text, null);

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")], new ChatOptions
        {
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low },
            AdditionalProperties = new AdditionalPropertiesDictionary { ["reasoning_format"] = "none" }
        }).WaitAsync(Watchdog);

        Assert.AreEqual("none", context.Payloads[0]["reasoning_format"]!.GetValue<string>());
        Assert.AreEqual(text, response.Text);
        Assert.HasCount(1, response.Messages[0].Contents);
        Assert.AreEqual(text, ((TextContent)response.Messages[0].Contents[0]).Text);
    }

    [TestMethod]
    public async Task EffortNoneStillAcceptsReportedReasoningWithoutInferringTokenCounts()
    {
        using Context context = new();
        JsonObject body = JsonNode.Parse(Response("Answer"))!.AsObject();
        body["usage"] = JsonNode.Parse("""{"prompt_tokens":10,"completion_tokens":17,"total_tokens":27}""");
        body["timings"] = JsonNode.Parse("""{"predicted_n":99,"reasoning_n":12}""");
        context.Respond = _ => body.ToJsonString();

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")], new ChatOptions
        {
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None, Output = ReasoningOutput.Full }
        }).WaitAsync(Watchdog);

        Assert.AreEqual("none", context.Payloads[0]["reasoning_effort"]!.GetValue<string>());
        Assert.AreEqual(Thoughts, response.Messages[0].Contents.OfType<TextReasoningContent>().Single().Text);
        Assert.AreEqual("Answer", response.Text);
        Assert.AreEqual(17L, response.Usage!.OutputTokenCount);
        Assert.IsNull(response.Usage.ReasoningTokenCount);
        Assert.AreEqual(12, ((JsonElement)response.AdditionalProperties!["timings"]!).GetProperty("reasoning_n").GetInt32());
        Assert.IsFalse(context.Payloads[0].ContainsKey("reasoning_budget_tokens"));
    }

    [TestMethod]
    public async Task OutputPreferenceDoesNotLeakBetweenRequestsOnTheSameModel()
    {
        using Context context = new();
        context.Respond = _ => Response("Answer");
        ChatOptions options = new() { Reasoning = new ReasoningOptions { Output = ReasoningOutput.None } };

        ChatResponse suppressed = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "first")], options).WaitAsync(Watchdog);
        options.Reasoning.Output = ReasoningOutput.Full;
        ChatResponse full = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "second")], options).WaitAsync(Watchdog);
        ChatResponse defaults = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "third")]).WaitAsync(Watchdog);

        Assert.HasCount(0, suppressed.Messages[0].Contents.OfType<TextReasoningContent>().ToArray());
        Assert.AreEqual(Thoughts, full.Messages[0].Contents.OfType<TextReasoningContent>().Single().Text);
        Assert.AreEqual(Thoughts, defaults.Messages[0].Contents.OfType<TextReasoningContent>().Single().Text);
        Assert.AreEqual("Answer", suppressed.Text);
        Assert.AreEqual("deepseek", context.Payloads[0]["reasoning_format"]!.GetValue<string>());
        Assert.AreEqual("deepseek", context.Payloads[1]["reasoning_format"]!.GetValue<string>());
        Assert.IsFalse(context.Payloads[2].ContainsKey("reasoning_format"));
        Assert.AreEqual(Thoughts, ((JsonElement)suppressed.RawRepresentation!).GetProperty("choices")[0]
            .GetProperty("message").GetProperty("reasoning_content").GetString());
    }
}