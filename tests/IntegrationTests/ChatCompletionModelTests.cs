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
        this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
        {
            ChatResponse response = await run.InferAsync([new ChatMessage(ChatRole.User, "What is 2 + 2? Reply with the number only.")]);
            ChatAssertions.Stopped(response);
            StringAssert.Contains(response.Text, "4");
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task ReturnedAssistantMessagesFormARealConversation(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
        {
            List<ChatMessage> history = [new(ChatRole.User, "Remember the secret identifier CEDAR-71 and the number 17. Acknowledge briefly.")];
            ChatResponse first = await run.InferAsync(history);
            ChatAssertions.Stopped(first);
            string raw = JsonSerializer.Serialize(first.Messages[0].RawRepresentation);
            history.AddRange(first.Messages);
            history.Add(new ChatMessage(ChatRole.User, "What was the identifier, and what is the remembered number plus 25?"));
            ChatResponse final = await run.InferAsync(history);
            ChatAssertions.Stopped(final);
            StringAssert.Contains(final.Text, "CEDAR-71");
            StringAssert.Contains(final.Text, "42");
            Assert.AreEqual(raw, JsonSerializer.Serialize(first.Messages[0].RawRepresentation), "Raw data must remain owned across subsequent requests.");
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task SeparateReasoningAndCorrectFinalText(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Reasoning, async run =>
        {
            ChatResponse response = await run.InferAsync([new ChatMessage(ChatRole.User, "Calculate 17 times 19. Think through multiplication, then give a brief final answer.")], run.Options(reasoning: true));
            ChatAssertions.Stopped(response);
            Assert.IsTrue(response.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Any(c => !string.IsNullOrWhiteSpace(c.Text)), "Actual separate reasoning is required.");
            StringAssert.Contains(response.Text, "323");
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task ParameterizedCallConsumesItsMatchingResult(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Tools, async run =>
        {
            CalculationTool tool = new(run.Ledger);
            ChatOptions options = run.Options();
            options.Tools = [tool];
            options.ToolMode = ChatToolMode.RequireSpecific(tool.Name);
            options.AllowMultipleToolCalls = false;
            List<ChatMessage> history = [new(ChatRole.User, "Use calculate with a=17 and b=25. Report the sum AND the receipt returned by the tool.")];
            ChatResponse first = await run.InferAsync(history, options);
            Assert.AreEqual(ChatFinishReason.ToolCalls, first.FinishReason);
            FunctionCallContent call = first.Messages[0].Contents.OfType<FunctionCallContent>().Single();
            JsonElement arguments = ChatAssertions.Call(call);
            Assert.AreEqual(17, arguments.GetProperty("a").GetInt32());
            Assert.AreEqual(25, arguments.GetProperty("b").GetInt32());
            Assert.AreEqual(2, arguments.EnumerateObject().Count());
            FunctionResultContent result = await tool.InvokeCallAsync(call, run.Token);
            Assert.AreEqual(call.CallId, result.CallId);
            Assert.AreEqual(42, JsonSerializer.SerializeToElement(result.Result).GetProperty("sum").GetInt32());
            history.AddRange(first.Messages);
            history.Add(new ChatMessage(ChatRole.Tool, [result]));
            options.ToolMode = ChatToolMode.None;
            ChatResponse final = await run.InferAsync(history, options);
            ChatAssertions.Stopped(final);
            StringAssert.Contains(final.Text, "42");
            StringAssert.Contains(final.Text, "CALC-CEDAR-91");
            Assert.HasCount(1, run.Ledger.Entries);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task ParameterlessCallConsumesItsMatchingResult(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Tools, async run =>
        {
            DateTimeTool tool = new(run.Ledger);
            ChatOptions options = run.Options();
            options.Tools = [tool];
            options.ToolMode = ChatToolMode.RequireSpecific(tool.Name);
            List<ChatMessage> history = [new(ChatRole.User, "Call get_datetime with no arguments. Report the exact date and time returned.")];
            ChatResponse first = await run.InferAsync(history, options);
            Assert.AreEqual(ChatFinishReason.ToolCalls, first.FinishReason);
            FunctionCallContent call = first.Messages[0].Contents.OfType<FunctionCallContent>().Single();
            Assert.AreEqual(0, ChatAssertions.Call(call).EnumerateObject().Count());
            history.AddRange(first.Messages);
            history.Add(new ChatMessage(ChatRole.Tool, [await tool.InvokeCallAsync(call, run.Token)]));
            options.ToolMode = ChatToolMode.None;
            ChatResponse final = await run.InferAsync(history, options);
            ChatAssertions.Stopped(final);
            StringAssert.Contains(final.Text, DateTimeTool.Date);
            StringAssert.Contains(final.Text, "10:30");
            Assert.HasCount(1, run.Ledger.Entries);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task ProducesTwoActualDistinctParallelCalls(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.ParallelCalls, async run =>
        {
            LocalTool[] tools = [new DateTimeTool(run.Ledger), new LocationTool(run.Ledger)];
            ChatOptions options = run.Options();
            options.Tools = tools.Cast<AITool>().ToList();
            options.ToolMode = ChatToolMode.RequireAny;
            options.AllowMultipleToolCalls = true;
            List<ChatMessage> history = [new(ChatRole.User, "In one response call BOTH get_datetime and get_location in parallel, with no arguments. Then report the returned date and city.")];
            ChatResponse first = await run.InferAsync(history, options);
            Assert.AreEqual(ChatFinishReason.ToolCalls, first.FinishReason);
            FunctionCallContent[] calls = first.Messages[0].Contents.OfType<FunctionCallContent>().ToArray();
            Assert.HasCount(2, calls);
            Assert.AreEqual(2, calls.Select(c => c.CallId).Distinct().Count());
            CollectionAssert.AreEquivalent(tools.Select(t => t.Name).ToArray(), calls.Select(c => c.Name).ToArray());
            List<AIContent> results = [];
            foreach (FunctionCallContent call in calls)
            {
                Assert.AreEqual(0, ChatAssertions.Call(call).EnumerateObject().Count());
                FunctionResultContent result = await tools.Single(t => t.Name == call.Name).InvokeCallAsync(call, run.Token);
                Assert.AreEqual(call.CallId, result.CallId);
                results.Add(result);
            }

            history.AddRange(first.Messages);
            history.Add(new ChatMessage(ChatRole.Tool, results));
            options.ToolMode = ChatToolMode.None;
            ChatResponse final = await run.InferAsync(history, options);
            ChatAssertions.Stopped(final);
            StringAssert.Contains(final.Text, DateTimeTool.Date);
            StringAssert.Contains(final.Text, "Portland");
            Assert.HasCount(2, run.Ledger.Entries);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task MiddlewareManagedRoundTrip(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Tools, async run =>
        {
            ChatOptions options = run.Options();
            options.Tools = [new CalculationTool(run.Ledger)];
            options.ToolMode = ChatToolMode.Auto;
            options.AllowMultipleToolCalls = false;
            ChatResponse response = await run.MiddlewareAsync([new ChatMessage(ChatRole.User, "You must call calculate with a=17 and b=25. Report the returned sum and receipt. Do not invent a receipt.")], options);
            StringAssert.Contains(response.Text, "42");
            StringAssert.Contains(response.Text, "CALC-CEDAR-91");
            Assert.HasCount(1, run.Ledger.Entries);
            Assert.HasCount(2, run.Rounds);
            Assert.AreEqual(17, run.Ledger.Entries[0].Arguments.GetProperty("a").GetInt32());
            Assert.AreEqual(25, run.Ledger.Entries[0].Arguments.GetProperty("b").GetInt32());
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task JsonObject(ChatProfile profile, bool streaming) => this.JsonAsync(profile, streaming, false);

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task JsonSchema(ChatProfile profile, bool streaming) => this.JsonAsync(profile, streaming, true);

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task PngImage(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Image, async run =>
        {
            ChatResponse response = await run.InferAsync([new ChatMessage(ChatRole.User, [new TextContent("Name the main color of this image."), ChatFixtures.Media("red.png", useOverride: true)])]);
            ChatAssertions.Stopped(response);
            StringAssert.Contains(response.Text.ToLowerInvariant(), "red");
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task JpegParrot(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Image, async run =>
        {
            ChatResponse response = await run.InferAsync([new ChatMessage(ChatRole.User, [new TextContent("Describe the animal and its plumage colors."), ChatFixtures.Media("parrot.jpg")])]);
            ChatAssertions.Stopped(response);
            string text = response.Text.ToLowerInvariant();
            Assert.IsTrue(text.Contains("parrot") || text.Contains("bird"));
            StringAssert.Contains(text, "blue");
            StringAssert.Contains(text, "yellow");
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task MultipleImagesInOneMessage(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Image, async run =>
        {
            ChatOptions options = run.Options();
            options.ResponseFormat = ChatResponseFormat.Json;
            ChatResponse response = await run.InferAsync(
                [
                    new ChatMessage(
                        ChatRole.User,
                        [
                            new TextContent("Return JSON with first and second set to each image's main color (using English words, not RGB values), in supplied order."),
                            ChatFixtures.Media("red.png"),
                            ChatFixtures.Media("blue.png")
                        ])
                ],
                options);
            using JsonDocument json = JsonDocument.Parse(response.Text);
            Assert.Contains("red", json.RootElement.GetProperty("first").GetString()?.ToLowerInvariant() ?? string.Empty);
            Assert.Contains("blue", json.RootElement.GetProperty("second").GetString()?.ToLowerInvariant() ?? string.Empty);
            ChatAssertions.Stopped(response);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task SpeechTranscription(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Audio, async run =>
        {
            ChatResponse response = await run.InferAsync(
                [
                    new ChatMessage(
                        ChatRole.User,
                        [
                            new TextContent("Transcribe the entire spoken recording verbatim."),
                            ChatFixtures.Media("speech.wav", useOverride: true)
                        ])
                ]);
            ChatAssertions.Stopped(response);
            ChatFixtures.Speech(response.Text);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task SnowyMountainVideo(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Video, async run =>
        {
            ChatResponse response = await run.InferAsync(
                [
                    new ChatMessage(
                        ChatRole.User,
                        [
                            new TextContent("Describe the landscape and surrounding vegetation in this video."),
                            ChatFixtures.Media("video.mp4")
                        ])
                ]);
            ChatAssertions.Stopped(response);
            ChatFixtures.Mountain(response.Text);
        });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task EarlyStreamDisposalReleasesGate(ChatProfile profile, bool streaming) =>
        this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
            timeout.CancelAfter(ChatRun.RequestTimeout);
            await using (IAsyncEnumerator<ChatResponseUpdate> iterator =
                         run.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Count from 1 to 100, one number per line.")], run.Options(), timeout.Token).GetAsyncEnumerator())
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
            ChatResponse response = await run.InferAsync([new ChatMessage(ChatRole.User, "What is 2 + 2? Reply with the number only.")], options, useStreaming: true);
            ChatAssertions.Stopped(response);
            Assert.IsNull(response.Usage);
            StringAssert.Contains(response.Text, "4");
        });

    private Task JsonAsync(ChatProfile profile, bool streaming, bool schema) =>
        this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
        {
            ChatOptions options = run.Options();
            options.ResponseFormat = schema
                ? ChatResponseFormat.ForJsonSchema(JsonSerializer.Deserialize<JsonElement>(
                    """{"type":"object","properties":{"color":{"type":"string","enum":["red"]},"count":{"type":"integer","enum":[2]}},"required":["color","count"],"additionalProperties":false}"""), "ColorCount")
                : ChatResponseFormat.Json;
            ChatResponse response = await run.InferAsync([new ChatMessage(ChatRole.User, "Return a JSON object with color red and count 2, exactly those two properties.")], options);
            ChatAssertions.Stopped(response);
            using JsonDocument document = JsonDocument.Parse(response.Text);
            Assert.AreEqual(2, document.RootElement.EnumerateObject().Count());
            Assert.AreEqual("red", document.RootElement.GetProperty("color").GetString());
            Assert.AreEqual(2, document.RootElement.GetProperty("count").GetInt32());
        });
}