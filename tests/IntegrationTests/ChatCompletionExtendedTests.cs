using System.Text.Json;
using IntegrationTests.Tools;
using Microsoft.Extensions.AI;

namespace IntegrationTests;

[TestClass]
[TestCategory("ChatSmokeExtended")]
[DoNotParallelize]
public sealed partial class ChatCompletionExtendedTests : ChatLiveTests
{
    public static IEnumerable<object[]> TextCases() => Variants("system", "instructions", "parts", "history", "next-streaming", "next-nonstreaming");
    public static IEnumerable<object[]> ToolModes() => Variants("default", "auto", "none", "any", "specific");
    public static IEnumerable<object[]> ComplexCases() => Variants("omitted", "null");
    public static IEnumerable<object[]> StructuredCases() => Variants("nested", "after-tools");
    public static IEnumerable<object[]> ReasoningCases() => Variants("suppressed", "history", "preferences");

    [TestMethod]
    [DynamicData(nameof(TextCases))]
    public Task TextAndConversationRequestsPreserveInputs(ChatProfile profile, bool streaming, string variant)
        => this.RunAsync(profile, streaming, variant is "system" or "instructions" ? ChatFeature.System : ChatFeature.Text, async run =>
        {
            List<ChatMessage> messages = [];
            ChatOptions options = run.Options();
            if (variant is "system" or "instructions")
            {
                const string instruction = "Keep answers brief.";
                if (variant == "system")
                {
                    messages.Add(new ChatMessage(ChatRole.System, instruction));
                }
                else
                {
                    options.Instructions = instruction;
                }

                messages.Add(new ChatMessage(ChatRole.User, "What is the capital of France?"));
            }
            else if (variant == "parts")
            {
                messages.Add(new ChatMessage(ChatRole.User, [new TextContent("The identifier is PARTS-"), new TextContent("CEDAR-66. Acknowledge it.")]));
            }
            else
            {
                messages.Add(new ChatMessage(ChatRole.User, "Remember HISTORY-QUARTZ-83 and the number 17."));
                ChatResponse first = await run.InferAsync(messages);
                messages.AddRange(first.Messages);
                if (variant == "history")
                {
                    for (int i = 0; i < 3; i++)
                    {
                        messages.Add(new ChatMessage(ChatRole.User, $"Acknowledge note {i}: the parcel is blue."));
                        ChatResponse turn = await run.InferAsync(messages);
                        messages.AddRange(turn.Messages);
                    }
                }

                messages.Add(new ChatMessage(ChatRole.User, "What was the original identifier and number?"));
                await run.InferAsync(messages, useStreaming: variant == "next-streaming" || (variant == "history" && streaming));
                return;
            }

            await run.InferAsync(messages, options);
        });

    [TestMethod]
    [DynamicData(nameof(ToolModes))]
    public Task ToolChoiceModesPreserveWireOptions(ChatProfile profile, bool streaming, string mode) =>
        this.RunAsync(profile, streaming, ChatFeature.Tools, async run =>
        {
            CalculationTool tool = new(run.Ledger);
            ChatOptions options = run.Options();
            options.Tools = [tool, new DateTimeTool(run.Ledger)];
            options.AllowMultipleToolCalls = false;
            options.ToolMode = mode switch
            {
                "auto" => ChatToolMode.Auto, "none" => ChatToolMode.None,
                "any" => ChatToolMode.RequireAny, "specific" => ChatToolMode.RequireSpecific(tool.Name), _ => null
            };
            await run.InferAsync([new ChatMessage(ChatRole.User, "Add 17 and 25.")], options);

            // Response parsing is checked against the wire, regardless of which tool the model chooses.
            Assert.HasCount(0, run.Ledger.Entries);
        });

    [TestMethod]
    [DynamicData(nameof(ComplexCases))]
    public Task ComplexAndOptionalArgumentsPreserveHistory(ChatProfile profile, bool streaming, string optional) =>
        this.RunAsync(profile, streaming, ChatFeature.Tools, async run =>
        {
            EchoTool tool = new(run.Ledger);
            string json = optional == "null"
                ? """{"label":"café 🌍","enabled":true,"mode":"careful","items":[17,25],"nested":{"city":"東京","note":null},"optional":null}"""
                : """{"label":"café 🌍","enabled":true,"mode":"careful","items":[17,25],"nested":{"city":"東京","note":null}}""";
            FunctionCallContent call = ChatFixtures.Call(tool, "echo/Original", json);
            FunctionResultContent result = await tool.InvokeCallAsync(call, run.Token);
            ChatOptions options = run.Options();
            options.Tools = [tool];
            options.ToolMode = ChatToolMode.None;
            options.AllowMultipleToolCalls = false;
            await run.InferAsync(
                [new ChatMessage(ChatRole.User, "Summarize the echoed data."), new ChatMessage(ChatRole.Assistant, [call]), new ChatMessage(ChatRole.Tool, [result])], options);
            Assert.HasCount(1, run.Ledger.Entries);
        });

    [TestMethod]
    [DynamicData(nameof(StructuredCases))]
    public Task NestedSchemaAndSchemaAfterToolsPreserveRequest(ChatProfile profile, bool streaming, string variant)
        => this.RunAsync(profile, streaming, variant == "after-tools" ? ChatFeature.Tools : ChatFeature.Text, async run =>
        {
            ChatOptions options = run.Options();
            options.MaxOutputTokens = 512;
            List<ChatMessage> history =
            [
                new(ChatRole.User, variant == "after-tools"
                    ? "Return a JSON summary."
                    : """Return a short JSON object with id "inventory", exactly one item: color "blue", count 1, note null; enabled true.""")
            ];
            if (variant == "after-tools")
            {
                CalculationTool tool = new(run.Ledger);
                FunctionCallContent call = ChatFixtures.Call(tool, "schema-calculate/Original", """{"a":17,"b":25}""");
                history.Add(new ChatMessage(ChatRole.Assistant, [call]));
                history.Add(new ChatMessage(ChatRole.Tool, [await tool.InvokeCallAsync(call, run.Token)]));
                options.Tools = [tool];
                options.ToolMode = ChatToolMode.None;
                options.ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonSerializer.Deserialize<JsonElement>(
                    """{"type":"object","properties":{"sum":{"type":"integer"},"receipt":{"type":"string"}},"required":["sum","receipt"],"additionalProperties":false}"""), "CalculationReceipt");
            }
            else
            {
                options.ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonSerializer.Deserialize<JsonElement>(
                    """{"type":"object","properties":{"id":{"type":"string"},"items":{"type":"array","items":{"type":"object","properties":{"color":{"type":"string"},"count":{"type":"integer"},"note":{"type":["string","null"]}},"required":["color","count","note"],"additionalProperties":false}},"enabled":{"type":"boolean"}},"required":["id","items","enabled"],"additionalProperties":false}"""), "NestedInventory");
            }

            ChatResponse response = await run.InferAsync(history, options);
            Assert.AreNotEqual(ChatFinishReason.Length, response.FinishReason, "Structured JSON output was truncated at the 512-token limit.");
        });

    [TestMethod]
    [DynamicData(nameof(ReasoningCases))]
    public Task ReasoningPreferencesAndHistoryPreserveWireContent(ChatProfile profile, bool streaming, string variant)
        => this.RunAsync(profile, streaming, variant == "history" ? ChatFeature.ReasoningHistory : ChatFeature.Reasoning, async run =>
        {
            ChatOptions options = run.Options(reasoning: true);
            options.Reasoning!.Output = variant == "suppressed" ? ReasoningOutput.None : ReasoningOutput.Full;
            List<ChatMessage> history = [new(ChatRole.User, "Calculate 17 times 19.")];
            ChatResponse first = await run.InferAsync(history, options);
            if (variant == "history")
            {
                string raw = JsonSerializer.Serialize(first.Messages[0].RawRepresentation);
                history.AddRange(first.Messages);
                history.Add(new ChatMessage(ChatRole.User, "Now add 7 to your answer."));
                await run.InferAsync(history, options);
                Assert.AreEqual(raw, JsonSerializer.Serialize(first.Messages[0].RawRepresentation));
            }
        });

    private static IEnumerable<object[]> Variants(params string[] variants)
        => ChatCases.Profiles().SelectMany(row => variants.Select(variant => new object[] { row[0], row[1], variant }));
}