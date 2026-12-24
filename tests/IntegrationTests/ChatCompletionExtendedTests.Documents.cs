using System.Text.Json;
using Microsoft.Extensions.AI;

namespace IntegrationTests;

public sealed partial class ChatCompletionExtendedTests
{
    public static IEnumerable<object[]> DocumentCases() => Variants("pdf", "csv", "json", "text");
    public static IEnumerable<object[]> MimeCases() => Variants("pdf-data", "pdf-uri", "csv-data", "csv-uri", "json-data", "json-uri", "text-data", "text-uri", "binary-data", "binary-uri");

    [TestMethod]
    [DynamicData(nameof(DocumentCases))]
    public Task ExtractedDocumentTextPreservesRequest(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
            {
                string text = variant switch
                {
                    "pdf" => ChatFixtures.DeclarationExcerpt(),
                    "csv" => ChatFixtures.Text("inventory.csv"),
                    "json" => ChatFixtures.Text("record.json"),
                    _ => ChatFixtures.Text("note.txt")
                };

                string question = variant switch
                {
                    "pdf" => "From this extracted document, report the adoption date and the statement about equality.",
                    "csv" => "Parse this CSV including the quoted comma and escaped quotes. Return JSON with id as the common row ID string, first_description as the first row's description string, and rows as an array in CSV order with each row's quantity and unit_price as integers.",
                    "json" => "Read this JSON. Return JSON with id, label, note (preserve null), enabled (preserve boolean), and sum of values.",
                    _ => "Extract this plain text. Return JSON with id equal to the Identifier and phrase equal to the Secret phrase."
                };

                ChatOptions options = run.Options();
                if (variant != "pdf")
                {
                    string schema = variant switch
                    {
                        "csv" => """{"type":"object","properties":{"id":{"type":"string"},"first_description":{"type":"string"},"rows":{"type":"array","items":{"type":"object","properties":{"quantity":{"type":"integer"},"unit_price":{"type":"integer"}},"required":["quantity","unit_price"],"additionalProperties":false}}},"required":["id","first_description","rows"],"additionalProperties":false}""",
                        "json" => """{"type":"object","properties":{"id":{"type":"string"},"label":{"type":"string"},"note":{"type":["string","null"]},"enabled":{"type":"boolean"},"sum":{"type":"integer"}},"required":["id","label","note","enabled","sum"],"additionalProperties":false}""",
                        _ => """{"type":"object","properties":{"id":{"type":"string"},"phrase":{"type":"string"}},"required":["id","phrase"],"additionalProperties":false}"""
                    };

                    options.ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonSerializer.Deserialize<JsonElement>(schema), "ExtractedDocument");
                }

                await run.InferAsync([new ChatMessage(ChatRole.User, [new TextContent(question + "\n\n"), new TextContent(text)])], options);
            });

    [TestMethod]
    [DynamicData(nameof(MimeCases))]
    public Task UnsupportedMimeTypesRejectAndReleaseResources(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
            {
                string type = variant.Split('-')[0];
                string mime = type switch
                {
                    "pdf" => "application/pdf",
                    "csv" => "text/csv",
                    "json" => "application/json",
                    "text" => "text/plain",
                    _ => "application/octet-stream"
                };

                string name = type switch
                {
                    "pdf" => "document.pdf",
                    "csv" => "inventory.csv",
                    "json" => "record.json",
                    "text" => "note.txt",
                    _ => "binary.bin"
                };

                string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
                Assert.IsTrue(File.Exists(path), $"Missing fixture {path}.");
                byte[] bytes = await File.ReadAllBytesAsync(path, run.Token);
                AIContent content = variant.EndsWith("uri", StringComparison.Ordinal)
                    ? new UriContent(new Uri($"data:{mime};base64,{Convert.ToBase64String(bytes)}"), mime)
                    : new DataContent(bytes, mime);
                NotSupportedException error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
                {
                    List<ChatMessage> messages = [new(ChatRole.User, [new TextContent("Read the document."), content])];
                    if (streaming)
                    {
                        await foreach (ChatResponseUpdate _ in run.Model.GetStreamingResponseAsync(messages, run.Options(), run.Token))
                        {
                        }
                    }
                    else
                    {
                        await run.Model.GetResponseAsync(messages, run.Options(), run.Token);
                    }
                });

                StringAssert.Contains(error.Message, mime);
                await run.RecoverAsync();
            });
}