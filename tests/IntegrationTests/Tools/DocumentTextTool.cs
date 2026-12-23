using System.Text.Json;

namespace IntegrationTests.Tools;

public sealed class DocumentTextTool(ToolLedger ledger, string text)
    : LocalTool(
        ledger,
        "document_text",
        "Retrieve a bounded text excerpt by document ID from the local index.",
        """{"type":"object","properties":{"document_id":{"type":"string","enum":["DECLARATION-1776"]}},"required":["document_id"],"additionalProperties":false}""")
{
    protected override object Execute(JsonElement arguments)
    {
        Assert.AreEqual("DECLARATION-1776", arguments.GetProperty("document_id").GetString());

        return new
        {
            document_id = "DECLARATION-1776",
            text,
            receipt = "DOC-LANTERN-58"
        };
    }
}