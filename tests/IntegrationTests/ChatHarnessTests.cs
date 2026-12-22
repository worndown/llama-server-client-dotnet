using System.Text.Json;
using IntegrationTests.Tools;
using Microsoft.Extensions.AI;

namespace IntegrationTests;

[TestClass]
[TestCategory("ChatHarness")]
[DoNotParallelize]
public sealed class ChatHarnessTests
{
    [TestMethod]
    public void ProfilesKeepExactIdsAndNativeOptions()
    {
        ChatProfile[] profiles = ChatCases.ParseProfiles("""[{"modelId":"model","requiredFeatures":["Tools","Image"],"nativeOptions":{"chat_template_kwargs":{"enable_thinking":true}}},{"modelId":"Model","requiredFeatures":[]}]""");
        Assert.HasCount(2, profiles);
        Assert.AreEqual("model", profiles[0].ModelId);
        Assert.AreEqual("Model", profiles[1].ModelId);
        CollectionAssert.AreEqual(new[] { ChatFeature.Tools, ChatFeature.Image }, profiles[0].RequiredFeatures);
        Assert.IsTrue(profiles[0].NativeOptions["chat_template_kwargs"].GetProperty("enable_thinking").GetBoolean());
        Assert.HasCount(0, profiles[1].RequiredFeatures);
    }

    [TestMethod]
    [DataRow("[]")]
    [DataRow("null")]
    [DataRow("[{}]")]
    [DataRow("[{\"modelId\":\"m\"}]")]
    [DataRow("[{\"modelId\":\"m\",\"requiredFeatures\":[\"unknown\"]}]")]
    [DataRow("[{\"modelId\":\"m\",\"requiredFeatures\":[\"Tools, Image\"]}]")]
    [DataRow("[{\"modelId\":\"m\",\"requiredFeatures\":[\"0\"]}]")]
    [DataRow("[{\"modelId\":\"m\",\"requiredFeatures\":[],\"extra\":true}]")]
    [DataRow("[{\"modelId\":\"m\",\"requiredFeatures\":[]},{\"modelId\":\"m\",\"requiredFeatures\":[]}]")]
    [DataRow("[{\"modelId\":\"m\",\"requiredFeatures\":[],\"nativeOptions\":null}]")]
    [DataRow("[{\"modelId\":\"m\",\"requiredFeatures\":[],\"requiredFeatures\":[]}]")]
    public void InvalidProfilesAreFailures(string json) => Assert.Throws<JsonException>(() => ChatCases.ParseProfiles(json));

    [TestMethod]
    public void SuppliedFixturesAndExtractedPdfMatchManifest()
    {
        using JsonDocument manifest = JsonDocument.Parse(ChatFixtures.Text("manifest.json"));
        foreach (JsonProperty fixture in manifest.RootElement.EnumerateObject())
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture.Name);
            Assert.IsTrue(File.Exists(path), $"Fixture not copied: {fixture.Name}");
            Assert.IsTrue(new FileInfo(path).Length > 0);
        }

        string excerpt = ChatFixtures.Normalize(ChatFixtures.DeclarationExcerpt());
        StringAssert.Contains(excerpt, "july");
        StringAssert.Contains(excerpt, "1776");
        StringAssert.Contains(excerpt, "equal");
        Assert.AreEqual("image/png", ChatFixtures.Media("red.png").MediaType);
        Assert.AreEqual("image/jpeg", ChatFixtures.Media("parrot.jpg").MediaType);
        Assert.AreEqual("audio/wav", ChatFixtures.Media("speech.wav").MediaType);
        Assert.AreEqual("video/mp4", ChatFixtures.Media("video.mp4").MediaType);
        StringAssert.Contains(ChatFixtures.Text("inventory.csv"), "\"Cedar, \"\"quoted\"\" box\"");
        using JsonDocument record = JsonDocument.Parse(ChatFixtures.Text("record.json"));
        Assert.AreEqual(JsonValueKind.Null, record.RootElement.GetProperty("note").ValueKind);
    }

    [TestMethod]
    public async Task DeterministicToolsPreserveCallIdsAndRecoverFromFailure()
    {
        ToolLedger ledger = new();

        static FunctionCallContent Call(LocalTool tool, string id, string json)
        {
            JsonElement arguments = JsonSerializer.Deserialize<JsonElement>(json);
            return new FunctionCallContent(id, tool.Name, arguments.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone()))
            {
                RawRepresentation = JsonSerializer.SerializeToElement(new { id, type = "function", function = new { name = tool.Name, arguments = json } })
            };
        }

        DateTimeTool clock = new(ledger);
        LocationTool location = new(ledger);
        WeatherTool weather = new(ledger);
        CalculationTool calculation = new(ledger);
        FailingTool flaky = new(ledger);
        await clock.InvokeCallAsync(Call(clock, "clock", "{}"), default);
        await location.InvokeCallAsync(Call(location, "location", "{}"), default);
        FunctionResultContent result = await weather.InvokeCallAsync(Call(weather, "weather", """{"date":"2026-12-22","latitude":45.5231,"longitude":-122.6765}"""), default);
        Assert.AreEqual("weather", result.CallId);
        Assert.AreEqual("WEATHER-ORBIT-73", JsonSerializer.SerializeToElement(result.Result).GetProperty("advisory").GetString());
        result = await calculation.InvokeCallAsync(Call(calculation, "calculate", """{"a":17,"b":25}"""), default);
        Assert.AreEqual(42, JsonSerializer.SerializeToElement(result.Result).GetProperty("sum").GetInt32());
        await flaky.InvokeCallAsync(Call(flaky, "failure", "{}"), default);
        result = await flaky.InvokeCallAsync(Call(flaky, "recovery", "{}"), default);
        Assert.AreEqual("RECOVER-PINE-64", JsonSerializer.SerializeToElement(result.Result).GetProperty("secret").GetString());
        Assert.HasCount(6, ledger.Entries);
        Assert.IsNotNull(ledger.Entries[4].Error);
        Assert.IsNull(ledger.Entries[5].Error);
        foreach (LocalTool tool in new LocalTool[] { clock, location, weather, calculation, flaky, new WebSearchTool(ledger), new EchoTool(ledger), new DocumentTextTool(ledger, "text"), new MediaFactsTool(ledger) })
        {
            using JsonDocument schema = JsonDocument.Parse(tool.JsonSchema.GetRawText());
            Assert.AreEqual("object", schema.RootElement.GetProperty("type").GetString());
        }
    }

    [TestMethod]
    public void PerRoundRecordsSurviveMiddlewareResponseMutation()
    {
        ChatResponse response = new(new ChatMessage(ChatRole.Assistant, "first"))
        {
            ResponseId = "first-id", Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 3, TotalTokenCount = 13, CachedInputTokenCount = 4 }
        };
        ChatRound round = new([new ChatMessage(ChatRole.User, "question")], new ChatOptions(), false) { Response = response };
        response.Usage.InputTokenCount = 40;
        response.Usage.OutputTokenCount = 9;
        response.Usage.TotalTokenCount = 49;
        response.ResponseId = "final-id";
        response.Messages.Add(new ChatMessage(ChatRole.Tool, "result"));
        Assert.AreEqual(10L, round.Usage!.InputTokenCount);
        Assert.AreEqual(3L, round.Usage.OutputTokenCount);
        Assert.AreEqual(13L, round.Usage.TotalTokenCount);
        Assert.AreEqual("first-id", round.Response!.ResponseId);
        Assert.HasCount(1, round.Response.Messages);
    }
}