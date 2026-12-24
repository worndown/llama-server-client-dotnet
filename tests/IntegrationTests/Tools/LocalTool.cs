using System.Text.Json;
using Microsoft.Extensions.AI;

namespace IntegrationTests.Tools;

public abstract class LocalTool(ToolLedger ledger, string name, string description, string schema) : AIFunction
{
    private readonly JsonElement jsonSchema = JsonSerializer.Deserialize<JsonElement>(schema);
    private string? manualCallId;

    public override string Name => name;

    public override string Description => description;

    public override JsonElement JsonSchema => this.jsonSchema.Clone();

    protected ToolLedger Ledger => ledger;

    public async Task<FunctionResultContent> InvokeCallAsync(FunctionCallContent call, CancellationToken token)
    {
        Assert.AreEqual(this.Name, call.Name);
        ChatAssertions.Call(call);
        this.manualCallId = call.CallId;

        try
        {
            object? result = await this.InvokeAsync(new AIFunctionArguments(call.Arguments!), token);
            return new FunctionResultContent(call.CallId, result);
        }
        catch (InvalidOperationException error)
        {
            return new FunctionResultContent(call.CallId, new { error = error.Message });
        }
        finally
        {
            this.manualCallId = null;
        }
    }

    protected abstract object? Execute(JsonElement arguments);

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement json = JsonSerializer.SerializeToElement(arguments);
        string callId = this.manualCallId ?? FunctionInvokingChatClient.CurrentContext?.CallContent.CallId ?? throw new InvalidOperationException("A tool invocation requires its call ID.");

        try
        {
            object? result = this.Execute(json);
            ledger.Add(new ToolInvocation(callId, this.Name, json, JsonSerializer.SerializeToElement(result), null));
            return ValueTask.FromResult(result);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ledger.Add(new ToolInvocation(callId, this.Name, json, null, error.Message));
            throw;
        }
    }
}