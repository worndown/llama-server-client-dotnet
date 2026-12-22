using System.Text.Json;
using Microsoft.Extensions.AI;

namespace IntegrationTests.Tools;

public sealed record ToolInvocation(string CallId, string Name, JsonElement Arguments, JsonElement? Result, string? Error);

public sealed class ToolLedger
{
    private readonly Lock gate = new();
    private readonly List<ToolInvocation> entries = [];
    private int consecutiveErrors;
    public IReadOnlyList<ToolInvocation> Entries { get { lock (gate) { return entries.ToArray(); } } }
    internal void Add(ToolInvocation invocation)
    {
        lock (gate)
        {
            Assert.IsFalse(entries.Any(e => e.CallId == invocation.CallId), "Each call ID must be invoked exactly once.");
            entries.Add(invocation);
            consecutiveErrors = invocation.Error is null ? 0 : consecutiveErrors + 1;
            Assert.IsTrue(consecutiveErrors < 2, "Stop after two consecutive tool errors.");
        }
    }
}

public abstract class LocalTool(ToolLedger ledger, string name, string description, string schema) : AIFunction
{
    private readonly JsonElement jsonSchema = JsonSerializer.Deserialize<JsonElement>(schema);
    private string? manualCallId;
    public override string Name => name;
    public override string Description => description;
    public override JsonElement JsonSchema => jsonSchema.Clone();
    protected ToolLedger Ledger => ledger;
    protected abstract object? Execute(JsonElement arguments);

    public async Task<FunctionResultContent> InvokeCallAsync(FunctionCallContent call, CancellationToken token)
    {
        Assert.AreEqual(Name, call.Name);
        ChatAssertions.Call(call);
        manualCallId = call.CallId;
        try
        {
            object? result = await InvokeAsync(new AIFunctionArguments(call.Arguments!), token);
            return new(call.CallId, result);
        }
        catch (InvalidOperationException error) { return new(call.CallId, new { error = error.Message }); }
        finally { manualCallId = null; }
    }

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement json = JsonSerializer.SerializeToElement(arguments);
        string callId = manualCallId ?? FunctionInvokingChatClient.CurrentContext?.CallContent.CallId ?? throw new InvalidOperationException("A tool invocation requires its call ID.");
        try
        {
            object? result = Execute(json);
            ledger.Add(new(callId, Name, json, JsonSerializer.SerializeToElement(result), null));
            return ValueTask.FromResult(result);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ledger.Add(new(callId, Name, json, null, error.Message));
            throw;
        }
    }
}

public sealed class CalculationTool(ToolLedger ledger) : LocalTool(ledger, "calculate", "Add two integers and return their sum and a distinctive receipt.",
    """{"type":"object","properties":{"a":{"type":"integer"},"b":{"type":"integer"}},"required":["a","b"],"additionalProperties":false}""")
{
    protected override object Execute(JsonElement arguments) => new { sum = arguments.GetProperty("a").GetInt32() + arguments.GetProperty("b").GetInt32(), receipt = "CALC-CEDAR-91" };
}

public sealed class EchoTool(ToolLedger ledger) : LocalTool(ledger, "echo_complex", "Echo complex JSON arguments unchanged.",
    """{"type":"object","properties":{"label":{"type":"string"},"enabled":{"type":"boolean"},"mode":{"type":"string","enum":["fast","careful"]},"items":{"type":"array","items":{"type":"integer"}},"nested":{"type":"object","properties":{"city":{"type":"string"},"note":{"type":["string","null"]}},"required":["city","note"],"additionalProperties":false},"optional":{"type":["string","null"]}},"required":["label","enabled","mode","items","nested"],"additionalProperties":false}""")
{
    protected override object Execute(JsonElement arguments) => arguments.Clone();
}

public sealed class DocumentTextTool(ToolLedger ledger, string text) : LocalTool(ledger, "document_text", "Retrieve a bounded text excerpt by document ID from the local index.",
    """{"type":"object","properties":{"document_id":{"type":"string","enum":["DECLARATION-1776"]}},"required":["document_id"],"additionalProperties":false}""")
{
    protected override object Execute(JsonElement arguments)
    {
        Assert.AreEqual("DECLARATION-1776", arguments.GetProperty("document_id").GetString());
        return new { document_id = "DECLARATION-1776", text, receipt = "DOC-LANTERN-58" };
    }
}

public sealed class FailingTool(ToolLedger ledger) : LocalTool(ledger, "flaky_lookup", "Look up the secret. The first call fails temporarily; call again once to recover.",
    """{"type":"object","properties":{},"additionalProperties":false}""")
{
    private int attempts;
    protected override object Execute(JsonElement arguments) => ++attempts == 1
        ? throw new InvalidOperationException("Temporary lookup failure. Call flaky_lookup again once.") : new { secret = "RECOVER-PINE-64" };
}

public sealed class MediaFactsTool(ToolLedger ledger, ChatFeature features = ChatFeature.Image | ChatFeature.Audio | ChatFeature.Video)
    : LocalTool(ledger, "record_media", "Record facts derived from supplied media and return a receipt.", Schema(features))
{
    private static string Schema(ChatFeature features) => JsonSerializer.Serialize(new
    {
        type = "object",
        properties = new
        {
            color = features.HasFlag(ChatFeature.Image)
                ? (object)new
                {
                    type = "string",
                    description = "The supplied still image's main color as one lowercase basic English color name.",
                    @enum = new[] { "black", "blue", "brown", "gray", "green", "orange", "pink", "purple", "red", "white", "yellow" }
                }
                : new { type = "null" },
            transcript = new { type = features.HasFlag(ChatFeature.Audio) ? "string" : "null" },
            landscape = new { type = features.HasFlag(ChatFeature.Video) ? "string" : "null" }
        },
        required = new[] { "color", "transcript", "landscape" }, additionalProperties = false
    });
    protected override object Execute(JsonElement arguments) => new { receipt = "MEDIA-BIRCH-24", facts = arguments.Clone() };
}
