using System.Text.Json;

namespace IntegrationTests.Tools;

public sealed class FailingTool(ToolLedger ledger)
    : LocalTool(
        ledger,
        "flaky_lookup",
        "Look up the secret. The first call fails temporarily; call again once to recover.",
        """{"type":"object","properties":{},"additionalProperties":false}""")
{
    private int attempts;

    protected override object Execute(JsonElement arguments) =>
        ++this.attempts == 1
            ? throw new InvalidOperationException("Temporary lookup failure. Call flaky_lookup again once.")
            : new { secret = "RECOVER-PINE-64" };
}