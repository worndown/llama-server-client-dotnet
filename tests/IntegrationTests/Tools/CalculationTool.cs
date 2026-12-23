using System.Text.Json;

namespace IntegrationTests.Tools;

public sealed class CalculationTool(ToolLedger ledger)
    : LocalTool(
        ledger,
        "calculate",
        "Add two integers and return their sum and a distinctive receipt.",
        """{"type":"object","properties":{"a":{"type":"integer"},"b":{"type":"integer"}},"required":["a","b"],"additionalProperties":false}""")
{
    protected override object Execute(JsonElement arguments) =>
        new
        {
            sum = arguments.GetProperty("a").GetInt32() + arguments.GetProperty("b").GetInt32(),
            receipt = "CALC-CEDAR-91"
        };
}