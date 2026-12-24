using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.Chat;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatMediaInputTests
{
    [TestMethod]
    public void MediaCoexistsWithAssistantReasoningAndToolCallsAndPreservesToolResults()
    {
        using Context context = new();
        JsonObject payload = context.Build([
            new ChatMessage(ChatRole.Assistant, [
                new TextReasoningContent("first "), new TextContent("answer "),
                new DataContent(new byte[] { 1 }, "image/png"), new TextReasoningContent("thought"),
                new FunctionCallContent("original-ID", "Inspect", new Dictionary<string, object?> { ["value"] = 1 }), new TextContent("tail")
            ]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("original-ID", "result")])
        ]);

        AssertJson("""
                   [{"role":"assistant","content":[{"type":"text","text":"answer "},
                     {"type":"image_url","image_url":{"url":"data:image/png;base64,AQ=="}},
                     {"type":"text","text":"tail"}],"reasoning_content":"first thought",
                     "tool_calls":[{"id":"original-ID","type":"function","function":{"name":"Inspect","arguments":"{\"value\":1}"}}]},
                    {"role":"tool","tool_call_id":"original-ID","content":"result"}]
                   """, payload["messages"]!);
    }

    [TestMethod]
    public void MediaSnapshotOwnsBytesUrisDetailAndRepeatedPayloads()
    {
        using Context context = new();
        byte[] bytes = [1, 2, 3];
        JsonObject native = new() { ["detail"] = "high" };
        DataContent image = new(bytes, "image/png") { AdditionalProperties = new AdditionalPropertiesDictionary { ["detail"] = native["detail"] } };
        UriContent uri = new("HTTPS://MEDIA.invalid:443/original%2fitem", "image/jpeg") { AdditionalProperties = new AdditionalPropertiesDictionary { ["detail"] = "auto" } };
        TextContent text = new("original text");
        List<AIContent> contents = [image, uri, text];
        ChatMessage message = new(ChatRole.User, contents) { AuthorName = "original author" };
        int enumerations = 0;

        IEnumerable<ChatMessage> Messages()
        {
            Assert.AreEqual(1, ++enumerations);
            yield return message;
        }

        ChatCompletionRequestBuilder builder = new(context.Model, Messages(), null, false);
        Assert.AreSame(contents, message.Contents);
        Assert.AreSame(native["detail"], image.AdditionalProperties["detail"]);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, bytes);
        bytes[0] = 9;
        image.AdditionalProperties["detail"] = "low";
        native["detail"] = "low";
        uri.Uri = new Uri("file:///Z:/changed");
        uri.MediaType = "audio/wav";
        uri.AdditionalProperties!["detail"] = "low";
        text.Text = "changed";
        contents.Clear();
        message.AuthorName = "changed";
        message.Role = ChatRole.Assistant;

        Assert.ThrowsExactly<NotSupportedException>(() => builder.Build(ModelModalities.Text));
        JsonObject first = builder.Build(ModelModalities.Image | ModelModalities.Text);
        JsonObject second = builder.Build(ModelModalities.Image | ModelModalities.Text);
        AssertJson("""
                   [{"role":"user","name":"original author","content":[
                     {"type":"image_url","image_url":{"url":"data:image/png;base64,AQID","detail":"high"}},
                     {"type":"image_url","image_url":{"url":"HTTPS://MEDIA.invalid:443/original%2fitem","detail":"auto"}},
                     {"type":"text","text":"original text"}]}]
                   """, first["messages"]!);
        first["messages"]![0]!["content"]![0]!["image_url"]!["detail"] = "changed payload";
        Assert.AreEqual("high", second["messages"]![0]!["content"]![0]!["image_url"]!["detail"]!.GetValue<string>());
        Assert.AreEqual(1, enumerations);
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    public void JsonElementImageDetailIsOwnedAfterDocumentDisposal()
    {
        using Context context = new();
        ChatCompletionRequestBuilder builder;
        using (JsonDocument detail = JsonDocument.Parse("\"high\""))
        {
            UriContent image = new("https://media.invalid/image", "image/png") { AdditionalProperties = new AdditionalPropertiesDictionary { ["detail"] = detail.RootElement } };
            builder = new ChatCompletionRequestBuilder(context.Model, [new ChatMessage(ChatRole.User, [image])], null, false);
        }

        JsonObject payload = builder.Build(ModelModalities.Image);

        Assert.AreEqual("high", payload["messages"]![0]!["content"]![0]!["image_url"]!["detail"]!.GetValue<string>());
    }

    [TestMethod]
    public void NonstreamingAndFutureStreamingUseTheSameMediaSnapshotConversion()
    {
        using Context context = new();
        ChatMessage[] messages =
        [
            new(ChatRole.User, [
                new TextContent("describe"),
                new DataContent(new byte[] { 1 }, "image/png"), new UriContent("file:///Z:/audio", "audio/wav"),
                new DataContent(new byte[] { 2 }, "video/mp4")
            ])
        ];

        JsonObject nonstreaming = context.Build(messages);
        JsonObject streaming = context.Build(messages, streaming: true);

        Assert.IsTrue(JsonNode.DeepEquals(nonstreaming["messages"], streaming["messages"]));
        Assert.IsTrue(streaming["stream"]!.GetValue<bool>());
        Assert.IsTrue(streaming["stream_options"]!["include_usage"]!.GetValue<bool>());
        Assert.AreEqual(0, context.RequestCount);
    }
}