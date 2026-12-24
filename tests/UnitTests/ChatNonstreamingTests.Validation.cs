using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatNonstreamingTests
{
    [TestMethod]
    [DataRow("")]
    [DataRow("{")]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("1")]
    [DataRow("true")]
    [DataRow("\"response\"")]
    [DataRow("{}")]
    public async Task MalformedEnvelopesThrowJsonExceptionAndReleaseGate(string body)
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json(body));

        await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog));

        context.Respond = (_, _) => Task.FromResult(Json(TextResponse));
        await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow("id", null)]
    [DataRow("id", "null")]
    [DataRow("id", "\"\"")]
    [DataRow("id", "\" \"")]
    [DataRow("id", "123")]
    [DataRow("model", null)]
    [DataRow("model", "null")]
    [DataRow("model", "\"\"")]
    [DataRow("model", "false")]
    [DataRow("created", null)]
    [DataRow("created", "null")]
    [DataRow("created", "\"1735689600\"")]
    [DataRow("created", "1.5")]
    [DataRow("created", "false")]
    [DataRow("created", "-62135596801")]
    [DataRow("created", "253402300800")]
    [DataRow("created", "9223372036854775808")]
    [DataRow("choices", null)]
    [DataRow("choices", "null")]
    [DataRow("choices", "{}")]
    [DataRow("choices", "[]")]
    [DataRow("choices", "[null]")]
    [DataRow("choices", "[1]")]
    [DataRow("choices", "[{}]")]
    [DataRow("choices", "[{\"index\":0},{\"index\":0}]")]
    [DataRow("choices.0.index", null)]
    [DataRow("choices.0.index", "null")]
    [DataRow("choices.0.index", "\"0\"")]
    [DataRow("choices.0.index", "0.0")]
    [DataRow("choices.0.index", "0.5")]
    [DataRow("choices.0.index", "false")]
    [DataRow("choices.0.index", "-1")]
    [DataRow("choices.0.index", "1")]
    [DataRow("choices.0.index", "2147483648")]
    [DataRow("choices.0.finish_reason", null)]
    [DataRow("choices.0.finish_reason", "null")]
    [DataRow("choices.0.finish_reason", "\"\"")]
    [DataRow("choices.0.finish_reason", "\" \"")]
    [DataRow("choices.0.finish_reason", "0")]
    [DataRow("choices.0.message", null)]
    [DataRow("choices.0.message", "null")]
    [DataRow("choices.0.message", "[]")]
    [DataRow("choices.0.message", "\"text\"")]
    [DataRow("choices.0.message.role", null)]
    [DataRow("choices.0.message.role", "null")]
    [DataRow("choices.0.message.role", "\"\"")]
    [DataRow("choices.0.message.role", "\" \"")]
    [DataRow("choices.0.message.role", "1")]
    [DataRow("choices.0.message.content", "1")]
    [DataRow("choices.0.message.content", "true")]
    [DataRow("choices.0.message.content", "{}")]
    [DataRow("choices.0.message.content", "[]")]
    [DataRow("choices.0.message.name", "1")]
    [DataRow("choices.0.message.created", "null")]
    [DataRow("choices.0.message.created", "1.5")]
    [DataRow("choices.0.message.created", "253402300800")]
    [DataRow("choices.0.message.reasoning_content", "1")]
    [DataRow("choices.0.message.tool_calls", "{}")]
    [DataRow("usage", "[]")]
    [DataRow("usage", "1")]
    [DataRow("usage", "{\"prompt_tokens\":null}")]
    [DataRow("usage", "{\"prompt_tokens\":-1}")]
    [DataRow("usage", "{\"prompt_tokens\":1.5}")]
    [DataRow("usage", "{\"prompt_tokens\":\"1\"}")]
    [DataRow("usage", "{\"prompt_tokens\":9223372036854775808}")]
    [DataRow("usage", "{\"completion_tokens\":null}")]
    [DataRow("usage", "{\"completion_tokens\":-1}")]
    [DataRow("usage", "{\"completion_tokens\":false}")]
    [DataRow("usage", "{\"completion_tokens\":1e100}")]
    [DataRow("usage", "{\"total_tokens\":null}")]
    [DataRow("usage", "{\"total_tokens\":-1}")]
    [DataRow("usage", "{\"total_tokens\":1.5}")]
    [DataRow("usage", "{\"total_tokens\":{}}")]
    [DataRow("usage", "{\"prompt_tokens_details\":[]}")]
    [DataRow("usage", "{\"prompt_tokens_details\":{\"cached_tokens\":null}}")]
    [DataRow("usage", "{\"prompt_tokens_details\":{\"cached_tokens\":-1}}")]
    [DataRow("usage", "{\"prompt_tokens_details\":{\"cached_tokens\":1.5}}")]
    [DataRow("usage", "{\"prompt_tokens_details\":{\"cached_tokens\":\"1\"}}")]
    [DataRow("usage", "{\"prompt_tokens_details\":{\"cached_tokens\":9223372036854775808}}")]
    public async Task MalformedKnownFieldsThrowJsonExceptionAndReleaseGate(string field, string? value)
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json(ChangeResponse(field, value)));

        await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog));

        context.Respond = (_, _) => Task.FromResult(Json(TextResponse));
        await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest, "{\"error\":{\"code\":123,\"message\":\"server detail\"}}")]
    [DataRow(HttpStatusCode.Unauthorized, "{\"error\":{\"message\":\"server detail\"}}")]
    [DataRow(HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":123,\"message\":\"server detail\"}}")]
    [DataRow(HttpStatusCode.InternalServerError, "{")]
    [DataRow(HttpStatusCode.ServiceUnavailable, "")]
    public async Task HttpFailuresPreserveActualStatusAndServerDetailsAndReleaseGate(HttpStatusCode status, string body)
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json(body, status));

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog));

        Assert.AreEqual(status, error.StatusCode);
        if (body.Contains("server detail"))
        {
            StringAssert.Contains(error.Message, "server detail");
        }

        if (body.Contains("123"))
        {
            StringAssert.Contains(error.Message, "123");
        }

        context.Respond = (_, _) => Task.FromResult(Json(TextResponse));
        await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow("http")]
    [DataRow("io")]
    public async Task TransportFailuresPropagateUnchangedAndReleaseGate(string kind)
    {
        using Context context = new();
        Exception original = kind == "http" ? new HttpRequestException("transport failure") : new IOException("transport failure");
        context.Respond = (_, _) => Task.FromException<HttpResponseMessage>(original);

        Exception failure = await CaptureFailureAsync(context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]));

        Assert.AreSame(original, failure);
        context.Respond = (_, _) => Task.FromResult(Json(TextResponse));
        await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }
}