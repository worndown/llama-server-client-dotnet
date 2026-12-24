using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Server;

namespace UnitTests;

public sealed partial class SseRecoveryTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ReconnectExhaustionPreservesDeadlineOrNativeHttpTimeout(bool reconciliation, bool nativeTimeout)
    {
        using Context context = new();
        if (reconciliation)
        {
            context.Snapshot = token => NewCompletion<ModelsResponseDto>().Task.WaitAsync(token);
        }
        else
        {
            context.Open = (index, token) => index == 1
                ? Task.FromResult(StreamResponse(context.NewStream()))
                : NewCompletion<HttpResponseMessage>().Task.WaitAsync(token);
        }

        if (nativeTimeout)
        {
            context.HttpClient.Timeout = TimeSpan.FromMilliseconds(50);
        }

        await using LLamaServer server = await context.ConnectAsync();
        Task active = server.Models[0].LoadAsync();
        Task queued = server.Models[0].UnloadAsync();
        context.Streams[0].Complete();
        for (int retry = 0; retry < context.Timing.RetryDelays.Count; retry++)
        {
            await AdvanceRetryAsync(context, retry);
            await UntilAsync(() => context.OpenCount == retry + 2 &&
                                   (!reconciliation || context.ModelRequests == retry + 3));
            if (!nativeTimeout)
            {
                await UntilAsync(() => context.Clock.NextDelay == context.Timing.AttemptTimeout);
                context.Clock.Advance(context.Timing.AttemptTimeout);
            }
        }

        await server.EventProcessingTask.WaitAsync(Watchdog);
        Exception failure;
        if (nativeTimeout)
        {
            failure = await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Watchdog));
            Assert.IsInstanceOfType<TimeoutException>(failure.InnerException);
        }
        else
        {
            failure = await Assert.ThrowsExactlyAsync<TimeoutException>(() => active.WaitAsync(Watchdog));
            StringAssert.Contains(failure.Message, reconciliation ? "reconciliation" : "establishment");
            StringAssert.Contains(failure.StackTrace!, "WithDeadlineAsync");
        }

        Assert.AreSame(failure, server.EventFailure);
        Assert.AreSame(failure, await CaptureFailureAsync(queued));
        Assert.AreSame(failure, await CaptureFailureAsync(server.Models[0].LoadAsync()));
        Assert.AreEqual(6, context.OpenCount);
        Assert.AreEqual(1, context.OperationRequests);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }

    [TestMethod]
    public async Task NativeHttpRefreshTimeoutRemainsCancellationAndAllowsNextLoad()
    {
        using Context context = new();
        context.Properties = (_, token) => NewCompletion<HttpResponseMessage>().Task.WaitAsync(token);
        context.HttpClient.Timeout = TimeSpan.FromMilliseconds(50);
        await using LLamaServer server = await context.ConnectAsync();
        Task active = server.Models[0].LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        OperationCanceledException failure = await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Watchdog));
        Assert.IsInstanceOfType<TimeoutException>(failure.InnerException);
        Assert.IsNull(server.EventFailure);
        Assert.AreEqual(ModelStatus.Unknown, server.Models[0].Status);
        context.Properties = (_, _) => Task.FromResult(JsonResponse("{}"));
        Task next = server.Models[0].LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await next.WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow("null-data")]
    [DataRow("null-entry")]
    [DataRow("duplicate")]
    [DataRow("null-status")]
    public async Task InvalidReconciliationFailsAllOperationsWithOriginalJsonException(string kind)
    {
        using Context context = new();
        ModelsResponseDto malformed = Models();
        switch (kind)
        {
            case "null-data": malformed.Data = null!; break;
            case "null-entry": malformed.Data.Add(null!); break;
            case "duplicate": malformed.Data.Add(malformed.Data[0]); break;
            case "null-status": malformed.Data[0].Status = null!; break;
        }

        context.Snapshot = _ => Task.FromResult(malformed);
        await using LLamaServer server = await context.ConnectAsync();
        Task active = server.Models[0].LoadAsync();
        Task queued = server.Models[0].UnloadAsync();
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        JsonException failure = await Assert.ThrowsExactlyAsync<JsonException>(() => active.WaitAsync(Watchdog));
        StringAssert.Contains(failure.StackTrace!, "ResponseValidation");
        Assert.AreSame(failure, await CaptureFailureAsync(queued));
        Assert.AreSame(failure, await CaptureFailureAsync(server.Models[0].LoadAsync()));
        await server.EventProcessingTask.WaitAsync(Watchdog);
        Assert.AreSame(failure, server.EventFailure);
        Assert.AreEqual(2, context.OpenCount);
    }

    [TestMethod]
    public async Task RefreshFailureRetainsOriginalThrowLocationAndInstance()
    {
        using Context context = new();
        IOException original = new("property stream broke");
        context.Properties = (_, _) => ThrowRefreshFailure(original);
        await using LLamaServer server = await context.ConnectAsync();
        Task active = server.Models[0].LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        IOException failure = await Assert.ThrowsExactlyAsync<IOException>(() => active.WaitAsync(Watchdog));
        Assert.AreSame(original, failure);
        StringAssert.Contains(failure.StackTrace!, nameof(ThrowRefreshFailure));
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReconnectExhaustionKeepsLastTransportOrHttpFailure(bool httpError)
    {
        using Context context = new();
        Exception? last = null;
        context.Open = (index, _) => index == 1
            ? Task.FromResult(StreamResponse(context.NewStream()))
            : ThrowReconnectFailure(last = httpError
                ? new HttpRequestException($"attempt {index}", null, HttpStatusCode.ServiceUnavailable)
                : new IOException($"attempt {index}"));
        await using LLamaServer server = await context.ConnectAsync();
        Task active = server.Models[0].LoadAsync();
        context.Streams[0].Complete();
        for (int retry = 0; retry < context.Timing.RetryDelays.Count; retry++)
        {
            await AdvanceRetryAsync(context, retry);
        }

        Exception failure = await CaptureFailureAsync(active);
        Assert.AreSame(last, failure);
        StringAssert.Contains(failure.Message, "attempt 6");
        StringAssert.Contains(failure.StackTrace!, nameof(ThrowReconnectFailure));
        if (failure is HttpRequestException http)
        {
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, http.StatusCode);
        }

        await server.EventProcessingTask.WaitAsync(Watchdog);
        Assert.AreSame(failure, server.EventFailure);
        Assert.AreEqual(6, context.OpenCount);
    }

    private static Task<HttpResponseMessage> ThrowRefreshFailure(IOException error) => throw error;
    private static Task<HttpResponseMessage> ThrowReconnectFailure(Exception error) => throw error;

    private static async Task<Exception> CaptureFailureAsync(Task task)
    {
        try
        {
            await task.WaitAsync(Watchdog);
        }
        catch (Exception error)
        {
            return error;
        }

        throw new AssertFailedException("The operation should have failed.");
    }
}