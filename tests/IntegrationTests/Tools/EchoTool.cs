using System.Text.Json;

namespace IntegrationTests.Tools;

public sealed class EchoTool(ToolLedger ledger)
    : LocalTool(
        ledger,
        "echo_complex",
        "Echo complex JSON arguments unchanged.",
        """{"type":"object","properties":{"label":{"type":"string"},"enabled":{"type":"boolean"},"mode":{"type":"string","enum":["fast","careful"]},"items":{"type":"array","items":{"type":"integer"}},"nested":{"type":"object","properties":{"city":{"type":"string"},"note":{"type":["string","null"]}},"required":["city","note"],"additionalProperties":false},"optional":{"type":["string","null"]}},"required":["label","enabled","mode","items","nested"],"additionalProperties":false}""")
{
    protected override object Execute(JsonElement arguments) => arguments.Clone();
}