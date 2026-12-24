using System.Text.Json;

namespace IntegrationTests.Tools;

public sealed class WebSearchTool(ToolLedger ledger)
    : LocalTool(ledger, "web_search", "Search the deterministic local document index. Query 'missing' returns no results.",
        """{"type":"object","properties":{"query":{"type":"string"},"pastDays":{"type":"integer"},"sort":{"type":["string","null"]}},"required":["query","pastDays"],"additionalProperties":false}""")
{
    protected override object Execute(JsonElement arguments)
    {
        Assert.IsTrue(arguments.GetProperty("pastDays").GetInt32() >= 0);
        return arguments.GetProperty("query").GetString() == "missing"
            ? Array.Empty<object>()
            : [new { document_id = "DECLARATION-1776", title = "Declaration of Independence", excerpt = "July 4, 1776" }];
    }
}