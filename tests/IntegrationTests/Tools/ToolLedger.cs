using System.Text.Json;

namespace IntegrationTests.Tools;

public sealed record ToolInvocation(string CallId, string Name, JsonElement Arguments, JsonElement? Result, string? Error);

public sealed class ToolLedger
{
    private readonly List<ToolInvocation> entries = [];
    private readonly Lock gate = new();
    private int consecutiveErrors;

    public IReadOnlyList<ToolInvocation> Entries
    {
        get
        {
            lock (this.gate)
            {
                return this.entries.ToArray();
            }
        }
    }

    internal void Add(ToolInvocation invocation)
    {
        lock (this.gate)
        {
            Assert.IsFalse(this.entries.Any(e => e.CallId == invocation.CallId), "Each call ID must be invoked exactly once.");
            this.entries.Add(invocation);
            this.consecutiveErrors = invocation.Error is null ? 0 : this.consecutiveErrors + 1;
            Assert.IsTrue(this.consecutiveErrors < 2, "Stop after two consecutive tool errors.");
        }
    }
}