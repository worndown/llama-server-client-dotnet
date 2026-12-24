using System.Net;
using System.Text.Json;

namespace UnitTests;

public sealed partial class ChatStreamingLifecycleTests
{
    [TestMethod]
    [DataRow("factory")]
    [DataRow("enumerator")]
    [DataRow("move")]
    [DataRow("current")]
    [DataRow("dispose")]
    public async Task FailuresPreserveTheirInstanceAndAlwaysReleaseTheGate(string stage)
    {
        using Context context = new();
        for (int iteration = 0; iteration < 4; iteration++)
        {
            IOException original = new($"{stage} failed");
            ControlledEnumerable source = new();
            CancellationToken factoryToken = default;
            if (stage == "enumerator")
            {
                source.EnumerationFailure = original;
            }

            if (stage == "move")
            {
                source.MoveNext = (_, _) => ValueTask.FromException<bool>(original);
            }

            if (stage == "current")
            {
                source.ReadCurrent = () => throw original;
            }

            if (stage == "dispose")
            {
                source.DisposeFailure = original;
            }

            IAsyncEnumerable<int> stream = stage == "factory"
                ? context.Model.RunStreamingRequestAsync<int>((_, _, token) =>
                {
                    factoryToken = token;
                    throw original;
                })
                : context.Stream(source);
            await using IAsyncEnumerator<int> enumerator = stream.GetAsyncEnumerator();
            Task finish;
            if (stage == "dispose")
            {
                Assert.IsTrue(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
                finish = enumerator.DisposeAsync().AsTask();
            }
            else
            {
                finish = enumerator.MoveNextAsync().AsTask();
            }

            Assert.AreSame(original, await Assert.ThrowsExactlyAsync<IOException>(() => finish.WaitAsync(Watchdog)));
            Assert.AreEqual(stage is "factory" or "enumerator" ? 0 : 1, source.DisposeCount);
            AssertLinkedTokenDisposed(stage == "factory" ? factoryToken : source.FactoryToken);
            await enumerator.DisposeAsync().AsTask().WaitAsync(Watchdog);
            await context.RequestAsync().WaitAsync(Watchdog);
        }
    }

    [TestMethod]
    public async Task NativeTransportCancellationRetainsItsExceptionAndAllowsTheNextRequest()
    {
        using Context context = new();
        TaskCanceledException original = new("native HTTP timeout", new TimeoutException("HTTP timeout"));
        ControlledEnumerable source = new() { MoveNext = (_, _) => ValueTask.FromException<bool>(original) };
        await using IAsyncEnumerator<int> enumerator = context.Stream(source).GetAsyncEnumerator();
        Assert.AreSame(original, await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog)));
        Assert.IsInstanceOfType<TimeoutException>(original.InnerException);
        Assert.AreEqual(1, source.DisposeCount);
        await context.RequestAsync().WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow("canceled")]
    [DataRow("io")]
    [DataRow("http")]
    [DataRow("disposed")]
    public async Task ShutdownInterruptsActiveAndQueuedStreamsAndOperationsAndRejectsFutureWork(string kind)
    {
        using Context context = new();
        Exception? transport = null;
        ControlledEnumerable source = new()
        {
            MoveNext = async (_, token) =>
            {
                try
                {
                    return await NewCompletion<bool>().Task.WaitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    if (kind == "canceled")
                    {
                        throw;
                    }

                    transport = kind switch
                    {
                        "io" => new IOException("read interrupted"),
                        "http" => new HttpRequestException("send interrupted"),
                        _ => (Exception)new ObjectDisposedException("response")
                    };
                    throw transport;
                }
            }
        };
        await using IAsyncEnumerator<int> active = context.Stream(source).GetAsyncEnumerator();
        Task<bool> activeMove = active.MoveNextAsync().AsTask();
        await source.Started.Task.WaitAsync(Watchdog);
        ControlledEnumerable queuedSource = new();
        await using IAsyncEnumerator<int> queued = context.Stream(queuedSource).GetAsyncEnumerator();
        Task<bool> queuedMove = queued.MoveNextAsync().AsTask();
        Task request = context.RequestAsync();
        Task load = context.Model.LoadAsync();
        context.CancelLifetime();
        OperationCanceledException failure = await Assert.ThrowsAsync<OperationCanceledException>(() => activeMove.WaitAsync(Watchdog));
        if (kind != "canceled")
        {
            Assert.AreSame(transport, failure.InnerException);
            Assert.AreEqual(context.LifetimeToken, failure.CancellationToken);
        }

        await Assert.ThrowsAsync<OperationCanceledException>(() => queuedMove.WaitAsync(Watchdog));
        await Assert.ThrowsAsync<OperationCanceledException>(() => request.WaitAsync(Watchdog));
        await Assert.ThrowsAsync<OperationCanceledException>(() => load.WaitAsync(Watchdog));
        await using IAsyncEnumerator<int> future = context.Stream(new ControlledEnumerable()).GetAsyncEnumerator();
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => future.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        Assert.AreEqual(1, source.DisposeCount);
        Assert.AreEqual(0, queuedSource.FactoryCount);
        Assert.AreEqual(0, context.RequestCount);
        AssertLinkedTokenDisposed(source.FactoryToken);
    }

    [TestMethod]
    [DataRow("io")]
    [DataRow("json")]
    [DataRow("http")]
    [DataRow("timeout")]
    [DataRow("removed")]
    public async Task TerminalFailureKeepsItsOriginalTypeInstanceAndThrowLocationForAllWork(string kind)
    {
        using Context context = new();
        Exception original = kind switch
        {
            "json" => new JsonException("malformed event"),
            "http" => new HttpRequestException("event connection failed", null, HttpStatusCode.ServiceUnavailable),
            "timeout" => new TimeoutException("event recovery deadline"),
            "removed" => new InvalidOperationException("model no longer listed"),
            _ => new IOException("event stream broke")
        };
        try
        {
            ThrowTerminalFailure(original);
        }
        catch (Exception failure)
        {
            context.Model.FailOperations(failure);
        }

        // First test future work; a separate context below exercises active and queued work.
        await using IAsyncEnumerator<int> future = context.Stream(new ControlledEnumerable()).GetAsyncEnumerator();
        Assert.AreSame(original, await CaptureFailureAsync(future.MoveNextAsync().AsTask()));
        StringAssert.Contains(original.StackTrace!, nameof(ThrowTerminalFailure));

        using Context running = new();
        ControlledEnumerable source = new()
        {
            MoveNext = (_, token) => new ValueTask<bool>(NewCompletion<bool>().Task.WaitAsync(token))
        };
        await using IAsyncEnumerator<int> active = running.Stream(source).GetAsyncEnumerator();
        Task<bool> activeMove = active.MoveNextAsync().AsTask();
        await source.Started.Task.WaitAsync(Watchdog);
        ControlledEnumerable queuedSource = new();
        await using IAsyncEnumerator<int> queued = running.Stream(queuedSource).GetAsyncEnumerator();
        Task<bool> queuedMove = queued.MoveNextAsync().AsTask();
        Task request = running.RequestAsync();
        Task load = running.Model.LoadAsync();
        Task unload = running.Model.UnloadAsync();
        running.Model.FailOperations(original);
        running.Model.FailOperations(new Exception("later failure"));
        Assert.AreSame(original, await CaptureFailureAsync(activeMove));
        Assert.AreSame(original, await CaptureFailureAsync(queuedMove));
        Assert.AreSame(original, await CaptureFailureAsync(request));
        Assert.AreSame(original, await CaptureFailureAsync(load));
        Assert.AreSame(original, await CaptureFailureAsync(unload));
        Assert.AreEqual(1, source.DisposeCount);
        Assert.AreEqual(0, queuedSource.FactoryCount);
        Assert.AreEqual(0, running.RequestCount);
        AssertLinkedTokenDisposed(source.FactoryToken);
    }

    [TestMethod]
    [DataRow("shutdown")]
    [DataRow("terminal")]
    [DataRow("caller")]
    public async Task DisposalFailuresUseTheSameShutdownTerminalAndCallerPrecedence(string kind)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource cleanup = NewSignal();
        IOException transport = new("cleanup interrupted");
        JsonException terminal = new("terminal failure");
        ControlledEnumerable source = new() { Cleanup = cleanup.Task, DisposeFailure = transport };
        await using IAsyncEnumerator<int> enumerator = context.Stream(source, caller.Token).GetAsyncEnumerator();
        Assert.IsTrue(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        Task dispose = enumerator.DisposeAsync().AsTask();
        await source.DisposeStarted.Task.WaitAsync(Watchdog);
        if (kind == "shutdown")
        {
            context.CancelLifetime();
        }
        else
        {
            context.Model.FailOperations(terminal);
            if (kind == "caller")
            {
                caller.Cancel();
            }
        }

        cleanup.SetResult();
        if (kind == "terminal")
        {
            Assert.AreSame(terminal, await CaptureFailureAsync(dispose));
        }
        else
        {
            OperationCanceledException failure = await Assert.ThrowsAsync<OperationCanceledException>(() => dispose.WaitAsync(Watchdog));
            Assert.AreEqual(kind == "caller" ? caller.Token : context.LifetimeToken, failure.CancellationToken);
            if (kind == "shutdown")
            {
                Assert.AreSame(transport, failure.InnerException);
            }
        }

        Assert.AreEqual(1, source.DisposeCount);
        AssertLinkedTokenDisposed(source.FactoryToken);
    }

    private static void ThrowTerminalFailure(Exception error) => throw error;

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