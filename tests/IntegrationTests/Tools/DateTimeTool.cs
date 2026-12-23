namespace IntegrationTests.Tools;

public sealed class DateTimeTool(ToolLedger ledger)
    : LocalTool(ledger, "get_datetime", "Return the fixed test clock.", """{"type":"object","properties":{},"additionalProperties":false}""")
{
    public const string Date = "2026-12-22";
    protected override object Execute(System.Text.Json.JsonElement arguments) => new { date = Date, time = "10:30:00", timezone = "America/Los_Angeles" };
}
