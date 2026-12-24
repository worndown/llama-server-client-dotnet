using System.Text.Json;
using System.Text.Json.Nodes;
using IntegrationTests.Tools;
using Microsoft.Extensions.AI;

namespace IntegrationTests;

[TestClass]
[TestCategory("ChatSmoke")]
[DoNotParallelize]
public sealed class ChatCompletionModelTests : ChatLiveTests
{
    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task BasicCompletion(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Text, async run => { await run.InferAsync([new ChatMessage(ChatRole.User, "What is 2 + 2?")]); });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task ReturnedAssistantMessagesPreserveConversationHistory(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
        {
            List<ChatMessage> history = [new(ChatRole.User, "Remember the identifier CEDAR-71 and the number 17.")];
            ChatResponse first = await run.InferAsync(history);
            string raw = JsonSerializer.Serialize(first.Messages[0].RawRepresentation);
            history.AddRange(first.Messages);
            history.Add(new ChatMessage(ChatRole.User, "What was the identifier and number?"));
            await run.InferAsync(history);
            Assert.AreEqual(raw, JsonSerializer.Serialize(first.Messages[0].RawRepresentation), "Raw data must remain owned across subsequent requests.");
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task ReasoningResponsePreservesWireContent(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Reasoning, async run => { await run.InferAsync([new ChatMessage(ChatRole.User, "Calculate 17 times 19.")], run.Options(reasoning: true)); });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task ParameterizedToolHistoryPreservesMatchingResult(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Tools, async run =>
        {
            CalculationTool tool = new(run.Ledger);
            FunctionCallContent call = ChatFixtures.Call(tool, "calculate/Original", """{"a":17,"b":25}""");
            FunctionResultContent result = await tool.InvokeCallAsync(call, run.Token);
            Assert.AreEqual(call.CallId, result.CallId);
            Assert.AreEqual(42, JsonSerializer.SerializeToElement(result.Result).GetProperty("sum").GetInt32());
            ChatOptions options = run.Options();
            options.Tools = [tool];
            options.ToolMode = ChatToolMode.None;
            options.AllowMultipleToolCalls = false;
            await run.InferAsync(
                [new ChatMessage(ChatRole.User, "Add 17 and 25."), new ChatMessage(ChatRole.Assistant, [call]), new ChatMessage(ChatRole.Tool, [result])], options);
            Assert.HasCount(1, run.Ledger.Entries);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task ParameterlessToolHistoryPreservesMatchingResult(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Tools, async run =>
        {
            DateTimeTool tool = new(run.Ledger);
            FunctionCallContent call = ChatFixtures.Call(tool, "clock/Original", "{}");
            FunctionResultContent result = await tool.InvokeCallAsync(call, run.Token);
            ChatOptions options = run.Options();
            options.Tools = [tool];
            options.ToolMode = ChatToolMode.None;
            await run.InferAsync(
                [new ChatMessage(ChatRole.User, "What is the date and time?"), new ChatMessage(ChatRole.Assistant, [call]), new ChatMessage(ChatRole.Tool, [result])], options);
            Assert.HasCount(1, run.Ledger.Entries);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task ParallelToolHistoryPreservesDistinctCallIdsAndReversedResults(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.ParallelCalls, async run =>
        {
            LocalTool[] tools = [new DateTimeTool(run.Ledger), new LocationTool(run.Ledger)];
            FunctionCallContent[] calls = tools.Select(t => ChatFixtures.Call(t, t.Name + "/Original", "{}")).ToArray();
            List<AIContent> results = [];
            foreach (FunctionCallContent call in calls.Reverse())
            {
                FunctionResultContent result = await tools.Single(t => t.Name == call.Name).InvokeCallAsync(call, run.Token);
                Assert.AreEqual(call.CallId, result.CallId);
                results.Add(result);
            }

            ChatOptions options = run.Options();
            options.Tools = tools.Cast<AITool>().ToList();
            options.ToolMode = ChatToolMode.None;
            options.AllowMultipleToolCalls = true;

            // Test-owned history exercises serialization without requiring the model to choose both tools.
            await run.InferAsync(
                [new ChatMessage(ChatRole.User, "Report the date and city."), new ChatMessage(ChatRole.Assistant, calls.Cast<AIContent>().ToList()), new ChatMessage(ChatRole.Tool, results)], options);
            Assert.HasCount(2, run.Ledger.Entries);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task JsonObjectRequest(ChatProfile profile, bool streaming) => this.JsonAsync(profile, streaming, false);

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task JsonSchemaRequest(ChatProfile profile, bool streaming) => this.JsonAsync(profile, streaming, true);

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task PngImage(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Image, async run => { await run.InferAsync([new ChatMessage(ChatRole.User, [new TextContent("Describe this image."), ChatFixtures.Media("red.png", useOverride: true)])]); });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task JpegImage(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Image, async run => { await run.InferAsync([new ChatMessage(ChatRole.User, [new TextContent("Describe this image."), ChatFixtures.Media("parrot.jpg")])]); });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task MultipleImagesPreserveInputOrder(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Image, async run =>
        {
            await run.InferAsync([
                new ChatMessage(ChatRole.User,
                    [new TextContent("Describe these images in order."), ChatFixtures.Media("red.png"), ChatFixtures.Media("blue.png")])
            ]);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task AudioInput(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Audio, async run =>
        {
            await run.InferAsync([
                new ChatMessage(ChatRole.User,
                    [new TextContent("Transcribe this recording."), ChatFixtures.Media("speech.wav", useOverride: true)])
            ]);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task VideoInput(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Video, async run =>
        {
            await run.InferAsync([
                new ChatMessage(ChatRole.User,
                    [new TextContent("Describe this video."), ChatFixtures.Media("video.mp4")])
            ]);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task EarlyStreamDisposalReleasesGate(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
            timeout.CancelAfter(ChatRun.RequestTimeout);
            await using (IAsyncEnumerator<ChatResponseUpdate> iterator =
                         run.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Count from 1 to 100.")], run.Options(), timeout.Token).GetAsyncEnumerator())
            {
                Assert.IsTrue(await iterator.MoveNextAsync());
                Assert.IsNotNull(iterator.Current.RawRepresentation);
            }

            await run.RecoverAsync();
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task StreamingUsageExplicitlyDisabled(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
        {
            ChatOptions options = run.Options();
            options.AdditionalProperties!["stream_options"] = new JsonObject { ["include_usage"] = false };
            ChatResponse response = await run.InferAsync([new ChatMessage(ChatRole.User, "What is 2 + 2?")], options, useStreaming: true);
            Assert.IsNull(response.Usage);
        });

    private Task JsonAsync(ChatProfile profile, bool streaming, bool schema) =>
        this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
        {
            ChatOptions options = run.Options();
            options.ResponseFormat = schema
                ? ChatResponseFormat.ForJsonSchema(JsonSerializer.Deserialize<JsonElement>(
                    """{"type":"object","properties":{"color":{"type":"string"},"count":{"type":"integer"}},"required":["color","count"],"additionalProperties":false}"""), "ColorCount")
                : ChatResponseFormat.Json;
            await run.InferAsync([new ChatMessage(ChatRole.User, "Return JSON with a color and a count.")], options);
        });
}