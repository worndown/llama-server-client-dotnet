using System.Text.Json;
using IntegrationTests.Tools;
using Microsoft.Extensions.AI;

namespace IntegrationTests;

[TestClass]
[TestCategory("ChatSmokeExtended")]
[DoNotParallelize]
public sealed partial class ChatCompletionExtendedTests : ChatLiveTests
{
    public static IEnumerable<object[]> TextCases() => Variants("system", "instructions", "parts", "unicode", "history", "next-streaming", "next-nonstreaming");
    public static IEnumerable<object[]> ToolModes() => Variants("default", "auto", "none", "any", "specific");
    public static IEnumerable<object[]> ComplexCases() => Variants("omitted", "null");
    public static IEnumerable<object[]> AgentCases() => Variants("weather-manual", "weather-middleware", "search-manual", "search-middleware", "empty-manual", "empty-middleware", "recovery-manual", "recovery-middleware");
    public static IEnumerable<object[]> ParallelCases() => Variants("reversed", "sequential");
    public static IEnumerable<object[]> StructuredCases() => Variants("nested", "after-tools");
    public static IEnumerable<object[]> ReasoningCases() => Variants("suppressed", "history", "preferences");

    [TestMethod]
    [DynamicData(nameof(TextCases))]
    public Task TextAndConversationEdges(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, variant is "system" or "instructions" ? ChatFeature.System : ChatFeature.Text, async run =>
            {
                List<ChatMessage> messages = [];
                ChatOptions options = run.Options();
                string expected;
                if (variant is "system" or "instructions")
                {
                    const string instruction = "For every answer output exactly SYSTEM-CEDAR-52. Do not answer the question normally.";
                    if (variant == "system")
                    {
                        messages.Add(new ChatMessage(ChatRole.System, instruction));
                    }
                    else
                    {
                        options.Instructions = instruction;
                    }

                    messages.Add(new ChatMessage(ChatRole.User, "What is the capital of France?"));
                    expected = "SYSTEM-CEDAR-52";
                }
                else if (variant == "parts")
                {
                    messages.Add(new ChatMessage(ChatRole.User, [new TextContent("The identifier is PARTS-"), new TextContent("CEDAR-66. Return the joined identifier only.")]));
                    expected = "PARTS-CEDAR-66";
                }
                else if (variant == "unicode")
                {
                    const string literal = "café 🌍 \"cedar\" \\ path\n  spaced\t終わり";
                    options.ResponseFormat = ChatResponseFormat.Json;
                    ChatResponse response = await run.InferAsync(
                        [
                            new ChatMessage(ChatRole.User, $"Return JSON with one property value, copying this string exactly, including newline, two spaces and tab: <value>{literal}</value>")
                        ],
                        options);
                    ChatAssertions.Stopped(response);
                    using JsonDocument json = JsonDocument.Parse(response.Text);
                    Assert.AreEqual(literal, json.RootElement.GetProperty("value").GetString());
                    return;
                }
                else
                {
                    messages.Add(new ChatMessage(ChatRole.User, "Remember HISTORY-QUARTZ-83 and the number 17. Acknowledge."));
                    ChatResponse first = await run.InferAsync(messages);
                    ChatAssertions.Stopped(first);
                    messages.AddRange(first.Messages);
                    if (variant == "history")
                    {
                        for (int i = 0; i < 3; i++)
                        {
                            messages.Add(new ChatMessage(ChatRole.User, $"Briefly acknowledge unrelated note {i}: the parcel is blue. Keep the original secret."));
                            ChatResponse turn = await run.InferAsync(messages);
                            ChatAssertions.Stopped(turn);
                            messages.AddRange(turn.Messages);
                        }
                    }

                    messages.Add(new ChatMessage(ChatRole.User, "Return the original secret identifier and the original number plus 25."));
                    ChatResponse final = await run.InferAsync(messages, useStreaming: variant == "next-streaming" || (variant == "history" && streaming));
                    ChatAssertions.Stopped(final);
                    StringAssert.Contains(final.Text, "HISTORY-QUARTZ-83");
                    StringAssert.Contains(final.Text, "42");
                    return;
                }

                ChatResponse result = await run.InferAsync(messages, options);
                ChatAssertions.Stopped(result);
                Assert.AreEqual(expected, result.Text.Trim());
            });

    [TestMethod]
    [DynamicData(nameof(ToolModes))]
    public Task ToolChoiceModes(ChatProfile profile, bool streaming, string mode) =>
        this.RunAsync(profile, streaming, ChatFeature.Tools, async run =>
        {
            CalculationTool tool = new(run.Ledger);
            ChatOptions options = run.Options();
            options.Tools = [tool, new DateTimeTool(run.Ledger)];
            options.AllowMultipleToolCalls = false;
            options.ToolMode = mode switch
            {
                "auto" => ChatToolMode.Auto,
                "none" => ChatToolMode.None,
                "any" => ChatToolMode.RequireAny,
                "specific" => ChatToolMode.RequireSpecific(tool.Name), _ => null
            };

            List<ChatMessage> history = [new(ChatRole.User, mode == "none" ? "Compute 17 plus 25 directly. Reply with the number only." : "Call calculate with a=17 and b=25. Report the returned sum and receipt.")];
            ChatResponse first = await run.InferAsync(history, options);
            if (mode == "none")
            {
                ChatAssertions.Stopped(first);
                StringAssert.Contains(first.Text, "42");
                Assert.HasCount(0, run.Ledger.Entries);
                return;
            }

            Assert.AreEqual(ChatFinishReason.ToolCalls, first.FinishReason);
            FunctionCallContent call = first.Messages[0].Contents.OfType<FunctionCallContent>().Single();
            Assert.AreEqual(tool.Name, call.Name);
            JsonElement args = ChatAssertions.Call(call);
            Assert.AreEqual(17, args.GetProperty("a").GetInt32());
            Assert.AreEqual(25, args.GetProperty("b").GetInt32());
            history.AddRange(first.Messages);
            history.Add(new ChatMessage(ChatRole.Tool, [await tool.InvokeCallAsync(call, run.Token)]));
            options.ToolMode = ChatToolMode.None;
            ChatResponse final = await run.InferAsync(history, options);
            ChatAssertions.Stopped(final);
            StringAssert.Contains(final.Text, "42");
            StringAssert.Contains(final.Text, "CALC-CEDAR-91");
            Assert.HasCount(1, run.Ledger.Entries);
        });

    [TestMethod]
    [DynamicData(nameof(ComplexCases))]
    public Task ComplexAndOptionalArguments(ChatProfile profile, bool streaming, string optional) =>
        this.RunAsync(profile, streaming, ChatFeature.Tools, async run =>
        {
            EchoTool tool = new(run.Ledger);
            ChatOptions options = run.Options();
            options.Tools = [tool];
            options.ToolMode = ChatToolMode.RequireSpecific(tool.Name);
            options.AllowMultipleToolCalls = false;
            List<ChatMessage> history = [new(ChatRole.User, $"Call echo_complex with label='café 🌍', enabled=true, mode='careful', items=[17,25], nested={{city:'東京',note:null}}. {(optional == "null" ? "Set optional explicitly to null." : "Omit optional entirely.")} Then report the echoed label and city.")];
            ChatResponse first = await run.InferAsync(history, options);
            Assert.AreEqual(ChatFinishReason.ToolCalls, first.FinishReason);
            FunctionCallContent call = first.Messages[0].Contents.OfType<FunctionCallContent>().Single();
            Assert.AreEqual(tool.Name, call.Name);
            JsonElement args = ChatAssertions.Call(call);
            Assert.AreEqual("café 🌍", args.GetProperty("label").GetString());
            Assert.IsTrue(args.GetProperty("enabled").GetBoolean());
            Assert.AreEqual("careful", args.GetProperty("mode").GetString());
            CollectionAssert.AreEqual(new[] { 17, 25 }, args.GetProperty("items").EnumerateArray().Select(v => v.GetInt32()).ToArray());
            Assert.AreEqual("東京", args.GetProperty("nested").GetProperty("city").GetString());
            Assert.AreEqual(JsonValueKind.Null, args.GetProperty("nested").GetProperty("note").ValueKind);
            if (optional == "null")
            {
                Assert.AreEqual(JsonValueKind.Null, args.GetProperty("optional").ValueKind);
            }
            else
            {
                Assert.IsFalse(args.TryGetProperty("optional", out _));
            }

            history.AddRange(first.Messages);
            history.Add(new ChatMessage(ChatRole.Tool, [await tool.InvokeCallAsync(call, run.Token)]));
            options.ToolMode = ChatToolMode.None;
            ChatResponse final = await run.InferAsync(history, options);
            ChatAssertions.Stopped(final);
            StringAssert.Contains(final.Text, "café 🌍");
            StringAssert.Contains(final.Text, "東京");
            Assert.HasCount(1, run.Ledger.Entries);
        });

    [TestMethod]
    [DynamicData(nameof(AgentCases))]
    public Task BoundedAgentWorkflows(ChatProfile profile, bool streaming, string variant) =>
        this.RunAsync(profile, streaming, ChatFeature.Tools, async run =>
        {
            bool middleware = variant.EndsWith("middleware", StringComparison.Ordinal);
            LocalTool[] tools;
            string prompt;
            if (variant.StartsWith("weather", StringComparison.Ordinal))
            {
                tools = [new DateTimeTool(run.Ledger), new LocationTool(run.Ledger), new WeatherTool(run.Ledger)];
                prompt = "First obtain my date and coordinates using get_datetime and get_location (either order is fine). Only after receiving BOTH results, call weather_info with their exact date, latitude and longitude. Report the tool's condition, temperature and advisory. Do not infer inputs or invent the weather.";
            }
            else if (variant.StartsWith("search", StringComparison.Ordinal))
            {
                tools = [new WebSearchTool(run.Ledger), new DocumentTextTool(run.Ledger, ChatFixtures.DeclarationExcerpt())];
                prompt = "Search the local index with web_search(query='Declaration of Independence',pastDays=0,sort=null). Use the returned document_id in document_text. Report the document's adoption date, its statement about equality, and the retrieval receipt.";
            }
            else if (variant.StartsWith("empty", StringComparison.Ordinal))
            {
                tools = [new WebSearchTool(run.Ledger)];
                prompt = "Call web_search(query='missing',pastDays=0), omitting sort. If it returns an empty array, say 'NO-RESULTS' and do not invent documents.";
            }
            else
            {
                tools = [new FailingTool(run.Ledger)];
                prompt = "Call flaky_lookup. If it reports a temporary failure, retry the tool exactly once. Report the secret returned by the successful tool, without inventing it.";
            }

            ChatOptions options = run.Options();
            options.Tools = tools.Cast<AITool>().ToList();
            options.ToolMode = ChatToolMode.Auto;
            List<ChatMessage> history = [new(ChatRole.User, prompt)];
            ChatResponse final = middleware ? await run.MiddlewareAsync(history, options) : await ManualAgentAsync(run, history, options, tools);
            ChatAssertions.Stopped(final, workflow: middleware);
            if (variant.StartsWith("weather", StringComparison.Ordinal))
            {
                Assert.HasCount(3, run.Ledger.Entries);
                Assert.AreEqual(1, run.Ledger.Entries.Count(e => e.Name == "get_datetime"));
                Assert.AreEqual(1, run.Ledger.Entries.Count(e => e.Name == "get_location"));
                Assert.AreEqual("weather_info", run.Ledger.Entries.Last().Name);
                StringAssert.Contains(final.Text.ToLowerInvariant(), "snow");
                StringAssert.Contains(final.Text.Replace('\u2212', '-'), "-3");
                StringAssert.Contains(final.Text, "WEATHER-ORBIT-73");
            }
            else if (variant.StartsWith("search", StringComparison.Ordinal))
            {
                Assert.HasCount(2, run.Ledger.Entries);
                Assert.AreEqual("web_search", run.Ledger.Entries[0].Name);
                Assert.AreEqual("document_text", run.Ledger.Entries[1].Name);
                Assert.AreEqual("Declaration of Independence", run.Ledger.Entries[0].Arguments.GetProperty("query").GetString());
                Assert.IsTrue(!run.Ledger.Entries[0].Arguments.TryGetProperty("sort", out JsonElement sort) || sort.ValueKind == JsonValueKind.Null);
                Assert.AreEqual(run.Ledger.Entries[0].Result!.Value[0].GetProperty("document_id").GetString(), run.Ledger.Entries[1].Arguments.GetProperty("document_id").GetString());
                StringAssert.Contains(final.Text, "1776");
                Assert.IsTrue(final.Text.Contains("July", StringComparison.OrdinalIgnoreCase));
                StringAssert.Contains(final.Text, "4");
                StringAssert.Contains(final.Text.ToLowerInvariant(), "equal");
                StringAssert.Contains(final.Text, "DOC-LANTERN-58");
            }
            else if (variant.StartsWith("empty", StringComparison.Ordinal))
            {
                Assert.HasCount(1, run.Ledger.Entries);
                Assert.AreEqual("missing", run.Ledger.Entries[0].Arguments.GetProperty("query").GetString());
                Assert.IsFalse(run.Ledger.Entries[0].Arguments.TryGetProperty("sort", out _));
                Assert.AreEqual(0, run.Ledger.Entries[0].Result!.Value.GetArrayLength());
                StringAssert.Contains(final.Text, "NO-RESULTS");
            }
            else
            {
                Assert.HasCount(2, run.Ledger.Entries);
                Assert.IsNotNull(run.Ledger.Entries[0].Error);
                Assert.IsNull(run.Ledger.Entries[1].Error);
                StringAssert.Contains(final.Text, "RECOVER-PINE-64");
            }

            AssertLedgerMatchesRounds(run);
        });

    [TestMethod]
    [DynamicData(nameof(ParallelCases))]
    public Task SameFunctionCallsAndResultAssociation(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, variant == "reversed" ? ChatFeature.ParallelCalls : ChatFeature.Tools, async run =>
            {
                CalculationTool tool = new(run.Ledger);
                ChatOptions options = run.Options();
                options.Tools = [tool];
                options.ToolMode = ChatToolMode.Auto;
                options.AllowMultipleToolCalls = variant == "reversed";
                List<ChatMessage> history = [new(ChatRole.User, $"Call calculate twice: (a=17,b=25) for first and (a=8,b=9) for second. {(variant == "reversed" ? "Make both actual calls in ONE response in parallel." : "Make ONE call per response, then make the other after its result arrives.")} Return JSON with first and second equal to the two sums, plus receipt from the tools.")];
                ChatResponse first = await run.InferAsync(history, options);
                Assert.AreEqual(ChatFinishReason.ToolCalls, first.FinishReason);
                FunctionCallContent[] calls = first.Messages[0].Contents.OfType<FunctionCallContent>().ToArray();
                Assert.HasCount(variant == "reversed" ? 2 : 1, calls);
                history.AddRange(first.Messages);
                List<AIContent> results = [];
                foreach (FunctionCallContent call in calls.Reverse())
                {
                    results.Add(await tool.InvokeCallAsync(call, run.Token));
                }

                history.Add(new ChatMessage(ChatRole.Tool, results));
                if (variant == "sequential")
                {
                    ChatResponse second = await run.InferAsync(history, options);
                    Assert.AreEqual(ChatFinishReason.ToolCalls, second.FinishReason);
                    FunctionCallContent call = second.Messages[0].Contents.OfType<FunctionCallContent>().Single();
                    history.AddRange(second.Messages);
                    history.Add(new ChatMessage(ChatRole.Tool, [await tool.InvokeCallAsync(call, run.Token)]));
                }

                options.ToolMode = ChatToolMode.None;
                options.ResponseFormat = ChatResponseFormat.Json;
                ChatResponse final = await run.InferAsync(history, options);
                ChatAssertions.Stopped(final);
                using JsonDocument json = JsonDocument.Parse(final.Text);
                Assert.AreEqual(42, json.RootElement.GetProperty("first").GetInt32());
                Assert.AreEqual(17, json.RootElement.GetProperty("second").GetInt32());
                StringAssert.Contains(final.Text, "CALC-CEDAR-91");
                Assert.HasCount(2, run.Ledger.Entries);
                CollectionAssert.AreEquivalent(new[] { "17,25", "8,9" }, run.Ledger.Entries.Select(e => $"{e.Arguments.GetProperty("a").GetInt32()},{e.Arguments.GetProperty("b").GetInt32()}").ToArray());
                AssertLedgerMatchesRounds(run);
            });

    [TestMethod]
    [DynamicData(nameof(StructuredCases))]
    public Task NestedSchemaAndSchemaAfterTools(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, variant == "after-tools" ? ChatFeature.Tools : ChatFeature.Text, async run =>
            {
                ChatOptions options = run.Options();
                List<ChatMessage> history = [];
                if (variant == "after-tools")
                {
                    CalculationTool tool = new(run.Ledger);
                    options.Tools = [tool];
                    options.ToolMode = ChatToolMode.RequireSpecific(tool.Name);
                    history.Add(new ChatMessage(ChatRole.User, "Call calculate with a=17,b=25, then use the returned sum and receipt in a JSON final answer."));
                    ChatResponse first = await run.InferAsync(history, options);
                    Assert.AreEqual(ChatFinishReason.ToolCalls, first.FinishReason);
                    FunctionCallContent call = first.Messages[0].Contents.OfType<FunctionCallContent>().Single();
                    JsonElement args = ChatAssertions.Call(call);
                    Assert.AreEqual(17, args.GetProperty("a").GetInt32());
                    Assert.AreEqual(25, args.GetProperty("b").GetInt32());
                    history.AddRange(first.Messages);
                    history.Add(new ChatMessage(ChatRole.Tool, [await tool.InvokeCallAsync(call, run.Token)]));
                    options.ToolMode = ChatToolMode.None;
                    options.ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"sum":{"type":"integer"},"receipt":{"type":"string"}},"required":["sum","receipt"],"additionalProperties":false}"""), "CalculationReceipt");
                    ChatResponse final = await run.InferAsync(history, options);
                    ChatAssertions.Stopped(final);
                    using JsonDocument json = JsonDocument.Parse(final.Text);
                    Assert.AreEqual(42, json.RootElement.GetProperty("sum").GetInt32());
                    Assert.AreEqual("CALC-CEDAR-91", json.RootElement.GetProperty("receipt").GetString());
                    Assert.HasCount(1, run.Ledger.Entries);
                    return;
                }

                options.ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"id":{"type":"string","enum":["SCHEMA-OPAL-29"]},"items":{"type":"array","items":{"type":"object","properties":{"color":{"type":"string","enum":["red","blue"]},"count":{"type":"integer"},"note":{"type":["string","null"]}},"required":["color","count","note"],"additionalProperties":false}},"enabled":{"type":"boolean"}},"required":["id","items","enabled"],"additionalProperties":false}"""), "NestedInventory");
                ChatResponse response = await run.InferAsync([new ChatMessage(ChatRole.User, "Return id SCHEMA-OPAL-29, enabled true, and items exactly [{color:red,count:2,note:null},{color:blue,count:3,note:'café 🌍'}].")], options);
                ChatAssertions.Stopped(response);
                using JsonDocument result = JsonDocument.Parse(response.Text);
                Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>("""{"id":"SCHEMA-OPAL-29","enabled":true,"items":[{"color":"red","count":2,"note":null},{"color":"blue","count":3,"note":"café 🌍"}]}"""), result.RootElement));
            });

    [TestMethod]
    [DynamicData(nameof(ReasoningCases))]
    public Task ReasoningPreferencesAndHistory(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, variant == "history" ? ChatFeature.ReasoningHistory : ChatFeature.Reasoning, async run =>
            {
                ChatOptions options = run.Options(reasoning: true);
                options.Reasoning!.Output = variant == "suppressed" ? ReasoningOutput.None : ReasoningOutput.Full;
                List<ChatMessage> history = [new(ChatRole.User, "Calculate 17 times 19. Think through the multiplication, then give a brief final answer.")];
                ChatResponse first = await run.InferAsync(history, options);
                ChatAssertions.Stopped(first);
                StringAssert.Contains(first.Text, "323");
                Assert.AreEqual(variant != "suppressed", first.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Any(c => !string.IsNullOrWhiteSpace(c.Text)));
                Assert.IsTrue(RawReasoning(run.Rounds[0]).Length > 0, "Raw separate reasoning must survive suppression and disposal.");
                if (variant == "suppressed")
                {
                    return;
                }

                if (variant == "history")
                {
                    history.AddRange(first.Messages);
                    history.Add(new ChatMessage(ChatRole.User, "Add 7 to your previous result. Think briefly, then give the answer."));
                }
                else
                {
                    history = [new ChatMessage(ChatRole.User, "Calculate 17 times 19. Think through it, then answer.")];
                    options.Reasoning.Output = ReasoningOutput.None;
                }

                ChatResponse second = await run.InferAsync(history, options);
                ChatAssertions.Stopped(second);
                StringAssert.Contains(second.Text, variant == "history" ? "330" : "323");
                Assert.AreEqual(variant == "history", second.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Any(c => !string.IsNullOrWhiteSpace(c.Text)));
                Assert.IsTrue(RawReasoning(run.Rounds[1]).Length > 0);
                Assert.IsTrue(first.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Any(), "Later output preferences must not mutate earlier responses.");
            });

    private static IEnumerable<object[]> Variants(params string[] variants)
        => ChatCases.Profiles().SelectMany(row => variants.Select(variant => new object[] { row[0], row[1], variant }));

    private static async Task<ChatResponse> ManualAgentAsync(ChatRun run, List<ChatMessage> history, ChatOptions options, LocalTool[] tools)
    {
        for (int round = 0; round < 6; round++)
        {
            ChatResponse response = await run.InferAsync(history, options);
            FunctionCallContent[] calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToArray();
            if (calls.Length == 0)
            {
                return response;
            }

            Assert.AreEqual(ChatFinishReason.ToolCalls, response.FinishReason);
            history.AddRange(response.Messages);
            List<AIContent> results = [];
            foreach (FunctionCallContent call in calls)
            {
                results.Add(await tools.Single(t => t.Name == call.Name).InvokeCallAsync(call, run.Token));
            }

            history.Add(new ChatMessage(ChatRole.Tool, results));
        }

        throw new AssertFailedException("The agent exceeded six underlying model requests.");
    }

    private static void AssertLedgerMatchesRounds(ChatRun run)
    {
        FunctionCallContent[] calls = run.Rounds.SelectMany(r => r.Response!.Messages).SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToArray();
        Assert.AreEqual(calls.Length, run.Ledger.Entries.Count);
        Assert.AreEqual(calls.Length, calls.Select(c => c.CallId).Distinct().Count());
        foreach (FunctionCallContent call in calls)
        {
            ToolInvocation entry = run.Ledger.Entries.Single(e => e.CallId == call.CallId);
            Assert.AreEqual(call.Name, entry.Name);
            Assert.IsTrue(JsonElement.DeepEquals(ChatAssertions.Call(call), entry.Arguments));
            FunctionResultContent result = run.Rounds.SelectMany(r => r.Messages).SelectMany(m => m.Contents).OfType<FunctionResultContent>().First(r => r.CallId == call.CallId);
            if (entry.Error is null)
            {
                Assert.IsTrue(JsonElement.DeepEquals(entry.Result!.Value, JsonSerializer.SerializeToElement(result.Result)));
            }
        }

        // Dependent calls must see actual earlier result messages, not just run after another tool in the same round.
        foreach (FunctionCallContent dependent in calls.Where(c => c.Name is "weather_info" or "document_text"))
        {
            string[] prerequisiteNames = dependent.Name == "weather_info" ? ["get_datetime", "get_location"] : ["web_search"];
            ChatRound round = run.Rounds.Single(r => r.Response!.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any(c => c.CallId == dependent.CallId));
            foreach (string prerequisite in prerequisiteNames)
            {
                string id = calls.Single(c => c.Name == prerequisite).CallId;
                Assert.IsTrue(round.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any(r => r.CallId == id), $"{dependent.Name} must receive {prerequisite}'s result in an earlier round.");
            }
        }
    }

    private static string RawReasoning(ChatRound round)
    {
        if (!round.Streaming)
        {
            return ((JsonElement)round.Response!.Messages[0].RawRepresentation!).GetProperty("reasoning_content").GetString() ?? "";
        }

        return string.Concat(round.Updates.Where(u => u.MessageId is not null).Select(u => ((JsonElement)u.RawRepresentation!).GetProperty("choices")[0].GetProperty("delta"))
            .Where(d => d.TryGetProperty("reasoning_content", out JsonElement r) && r.ValueKind == JsonValueKind.String).Select(d => d.GetProperty("reasoning_content").GetString()));
    }
}