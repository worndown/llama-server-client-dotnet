using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using IntegrationTests.Tools;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Transport;
using Microsoft.Extensions.AI;

namespace IntegrationTests;

[TestClass]
[TestCategory("ChatHarness")]
[DoNotParallelize]
public sealed class ChatHarnessTests
{
    public TestContext TestContext { get; set; } = null!;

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
    public async Task ProfilesSurviveMSTestDataContractRoundTrip()
    {
        ChatProfile[] profiles = ChatCases.ParseProfiles("""[{"modelId":"model","requiredFeatures":["Tools","Image"],"nativeOptions":{"top_k":20,"top_p":0.95,"min_p":0,"chat_template_kwargs":{"enable_thinking":true,"values":["café 🌍",false,null]}}},{"modelId":"invalid-profile","requiredFeatures":[]}]""");
        profiles[1].ConfigurationError = "Invalid LLAMA_SERVER_CHAT_PROFILES: configuration marker";

        foreach (ChatProfile profile in profiles)
        {
            // Match MSTest's serialization of DynamicData arguments across discovery and execution.
            DataContractJsonSerializer serializer = new(typeof(ChatProfile), new DataContractJsonSerializerSettings
            {
                UseSimpleDictionaryFormat = true, EmitTypeInformation = EmitTypeInformation.Always
            });
            using MemoryStream stream = new();
            serializer.WriteObject(stream, profile);
            stream.Position = 0;
            ChatProfile restored = (ChatProfile)serializer.ReadObject(stream)!;

            Assert.AreEqual(profile.ModelId, restored.ModelId);
            CollectionAssert.AreEqual(profile.RequiredFeatures, restored.RequiredFeatures);
            Assert.AreEqual(profile.ConfigurationError, restored.ConfigurationError);
            Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(profile), JsonSerializer.SerializeToElement(restored)));

            await using ChatRun run = new(restored, false, this.TestContext);
            ChatOptions options = run.Options();
            foreach (KeyValuePair<string, JsonElement> pair in profile.NativeOptions)
            {
                Assert.IsTrue(JsonElement.DeepEquals(pair.Value, (JsonElement)options.AdditionalProperties![pair.Key]!));
            }
        }
    }

    [TestMethod]
    public async Task OriginalTestFailureSurvivesDiagnosticsSerializationFailure()
    {
        ChatProfile profile = new()
        {
            ModelId = "invalid-profile", ConfigurationError = "original failure marker",
            NativeOptions = new Dictionary<string, JsonElement> { ["undefined"] = default }
        };
        FailingHarness harness = new() { TestContext = this.TestContext };
        AssertFailedException error = await Assert.ThrowsAsync<AssertFailedException>(() => harness.ExecuteAsync(profile));
        StringAssert.Contains(error.Message, profile.ConfigurationError);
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

    [TestMethod]
    [DataRow(true, "xhigh,medium,low", false, "low")]
    [DataRow(true, "xhigh,medium,low", true, "low")]
    [DataRow(true, "low,none", false, "none")]
    [DataRow(true, "none,low", true, "low")]
    [DataRow(true, "high,medium", false, "medium")]
    [DataRow(true, "xhigh,high", true, "high")]
    [DataRow(true, "xhigh", false, "xhigh")]
    [DataRow(true, "none", true, null)]
    [DataRow(true, "", false, null)]
    [DataRow(true, "future", true, null)]
    [DataRow(false, "low", false, null)]
    [DataRow(false, "low", true, null)]
    public void ChatDefaultsUseAdvertisedEffortWithoutAnOutputCap(bool supportsEffort, string levels, bool reasoning, string? expected)
    {
        using HttpClient http = new();
        using RestClient client = new(new Uri("http://localhost/"), null, http);
        ChatCompletionModel model = new("model", client);
        model.InitializeModelProperties(new ModelPropsDto
        {
            ChatTemplateCaps = new ChatTemplateCapabilitiesDto { SupportsReasoningEffort = supportsEffort, ReasoningEffortLevels = levels.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList() }
        });
        ChatOptions options = ChatRun.CreateOptions(new ChatProfile { ModelId = model.Id }, model, reasoning);
        JsonObject payload = new ChatCompletionRequestBuilder(model, [new ChatMessage(ChatRole.User, "Describe the landscape.")], options, false).Build(ModelModalities.Text);

        Assert.IsNull(options.MaxOutputTokens);
        Assert.IsFalse(payload.ContainsKey("max_completion_tokens"));
        Assert.IsFalse(payload.ContainsKey("max_tokens"));
        Assert.IsFalse(payload.ContainsKey("n_predict"));
        Assert.AreEqual(expected, payload["reasoning_effort"]?.GetValue<string>());
        Assert.AreEqual(expected is not null, payload.ContainsKey("reasoning_effort"));
        Assert.AreEqual(reasoning ? "deepseek" : null, payload["reasoning_format"]?.GetValue<string>());
        Assert.AreEqual(!reasoning, payload.ContainsKey("reasoning_budget_tokens"));
        if (!reasoning)
        {
            Assert.AreEqual(0, payload["reasoning_budget_tokens"]!.GetValue<int>());
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ExplicitNativeEffortAndOutputLimitOverrideChatDefaults(bool reasoning)
    {
        using HttpClient http = new();
        using RestClient client = new(new Uri("http://localhost/"), null, http);
        ChatCompletionModel model = new("model", client);
        model.InitializeModelProperties(new ModelPropsDto
        {
            ChatTemplateCaps = new ChatTemplateCapabilitiesDto { SupportsReasoningEffort = true, ReasoningEffortLevels = ["low", "high"] }
        });
        ChatProfile profile = ChatCases.ParseProfiles("""[{"modelId":"model","requiredFeatures":[],"nativeOptions":{"reasoning_effort":"high","max_completion_tokens":4096,"reasoning_budget_tokens":32}}]""")[0];
        ChatOptions options = ChatRun.CreateOptions(profile, model, reasoning);
        JsonObject payload = new ChatCompletionRequestBuilder(model, [new ChatMessage(ChatRole.User, "text")], options, false).Build(ModelModalities.Text);

        Assert.AreEqual("high", payload["reasoning_effort"]!.GetValue<string>());
        Assert.AreEqual(4096, payload["max_completion_tokens"]!.GetValue<int>());
        Assert.AreEqual(32, payload["reasoning_budget_tokens"]!.GetValue<int>());
    }

    private sealed class FailingHarness : ChatLiveTests
    {
        public Task ExecuteAsync(ChatProfile profile)
            => this.RunAsync(profile, false, ChatFeature.Text, _ => Task.CompletedTask);
    }
}