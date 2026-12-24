using System.Net;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Process;

namespace UnitTests;

public sealed partial class ServerStartupTests
{
    [TestMethod]
    public async Task PreCanceledCallDoesNotLaunchOrCreateStartupTimers()
    {
        await using Context context = new();
        using CancellationTokenSource caller = new();
        caller.Cancel();
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => context.StartAsync(caller.Token));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(0, context.Launches);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
        Assert.AreEqual(0, context.Child.Stops);
    }

    [TestMethod]
    [DataRow("/health", "caller")]
    [DataRow("/health", "exit")]
    [DataRow("/health", "timeout")]
    [DataRow("/health", "failure")]
    [DataRow("/props", "caller")]
    [DataRow("/props", "exit")]
    [DataRow("/props", "timeout")]
    [DataRow("/models", "caller")]
    [DataRow("/models", "exit")]
    [DataRow("/models", "timeout")]
    [DataRow("/props?model=neutral", "caller")]
    [DataRow("/props?model=neutral", "exit")]
    [DataRow("/props?model=neutral", "timeout")]
    [DataRow("/models/sse", "caller")]
    [DataRow("/models/sse", "exit")]
    [DataRow("/models/sse", "timeout")]
    public async Task InterruptionAtEveryRequestStageObservesPendingWorkAndRollsBack(string target, string cause)
    {
        await using Context context = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource entered = Signal(), canceled = Signal(), cleanup = Signal();
        context.Respond = async (request, token) =>
        {
            if (request.RequestUri!.PathAndQuery == target)
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    canceled.TrySetResult();
                    await cleanup.Task;
                    throw;
                }
            }

            return await context.DefaultResponse(request, token);
        };
        Task<LLamaServer> start = context.StartAsync(caller.Token);
        await entered.Task.WaitAsync(Watchdog);
        IOException pipeFailure = new("controlled pipe failure");
        switch (cause)
        {
            case "caller": caller.Cancel(); break;
            case "exit": context.Child.Exited.SetResult(17); break;
            case "timeout": context.Clock.Advance(context.Timeout); break;
            case "failure": context.Child.Failed.SetResult(pipeFailure); break;
        }

        await canceled.Task.WaitAsync(Watchdog);
        Assert.IsFalse(start.IsCompleted);
        Assert.AreEqual(0, context.Child.Stops);
        cleanup.SetResult();
        if (cause == "caller")
        {
            OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => start.WaitAsync(Watchdog));
            Assert.AreEqual(caller.Token, error.CancellationToken);
        }
        else if (cause == "timeout")
        {
            TimeoutException error = await Assert.ThrowsExactlyAsync<TimeoutException>(() => start.WaitAsync(Watchdog));
            StringAssert.Contains(error.Message, "at http://");
        }
        else if (cause == "failure")
        {
            Assert.AreSame(pipeFailure, await Assert.ThrowsExactlyAsync<IOException>(() => start.WaitAsync(Watchdog)));
        }
        else
        {
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => start.WaitAsync(Watchdog));
            StringAssert.Contains(error.Message, "code 17");
        }

        Assert.AreEqual(0, context.Active);
        Assert.AreEqual(1, context.Child.Stops);
        Assert.IsTrue(context.Child.Rollback);
        Assert.IsTrue(context.TransportDisposed);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }

    [TestMethod]
    [DataRow("caller")]
    [DataRow("exit")]
    [DataRow("timeout")]
    public async Task InterruptionDuringProbeBodyDisposesTheBody(string cause)
    {
        await using Context context = new();
        using CancellationTokenSource caller = new();
        ControlledEventStream body = new();
        context.Respond = (request, token) => request.RequestUri!.AbsolutePath == "/health"
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) })
            : context.DefaultResponse(request, token);
        Task<LLamaServer> start = context.StartAsync(caller.Token);
        await body.ReadStarted.Task.WaitAsync(Watchdog);
        if (cause == "caller")
        {
            caller.Cancel();
        }
        else if (cause == "exit")
        {
            context.Child.Exited.SetResult(0);
        }
        else
        {
            context.Clock.Advance(context.Timeout);
        }

        if (cause == "caller")
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => start.WaitAsync(Watchdog));
        }
        else if (cause == "exit")
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => start.WaitAsync(Watchdog));
        }
        else
        {
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => start.WaitAsync(Watchdog));
        }

        Assert.IsTrue(body.Disposed);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
        Assert.AreEqual(1, context.Child.Stops);
    }

    [TestMethod]
    [DataRow("caller")]
    [DataRow("exit")]
    [DataRow("timeout")]
    public async Task InterruptionDuringBackoffCancelsItsTimer(string cause)
    {
        await using Context context = new();
        using CancellationTokenSource caller = new();
        context.Respond = (_, _) => Task.FromResult(Json("""{"error":{"code":503,"type":"unavailable_error"}}""", HttpStatusCode.ServiceUnavailable));
        Task<LLamaServer> start = context.StartAsync(caller.Token);
        await UntilAsync(() => context.Clock.NextDelay == TimeSpan.FromMilliseconds(50));
        if (cause == "caller")
        {
            caller.Cancel();
        }
        else if (cause == "exit")
        {
            context.Child.Exited.SetResult(0);
        }
        else
        {
            context.Clock.Advance(context.Timeout);
        }

        if (cause == "caller")
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => start.WaitAsync(Watchdog));
        }
        else if (cause == "exit")
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => start.WaitAsync(Watchdog));
        }
        else
        {
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => start.WaitAsync(Watchdog));
        }

        Assert.AreEqual(1, context.Requests.Count);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }

    [TestMethod]
    [DataRow("caller")]
    [DataRow("exit")]
    [DataRow("timeout")]
    public async Task FinalHandoffChecksAllStartupCausesAndDisposesOpenSse(string cause)
    {
        await using Context context = new();
        using CancellationTokenSource caller = new();
        context.BeforePublication = _ =>
        {
            if (cause == "caller")
            {
                caller.Cancel();
            }
            else if (cause == "exit")
            {
                context.Child.Exited.SetResult(0);
            }
            else
            {
                context.Clock.Advance(context.Timeout);
            }
        };
        Task<LLamaServer> start = context.StartAsync(caller.Token);
        if (cause == "caller")
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => start.WaitAsync(Watchdog));
        }
        else if (cause == "exit")
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => start.WaitAsync(Watchdog));
        }
        else
        {
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => start.WaitAsync(Watchdog));
        }

        Assert.IsTrue(context.Streams.All(stream => stream.Disposed));
        Assert.AreEqual(0, context.Clock.ActiveTimers);
        Assert.IsTrue(context.TransportDisposed);
    }

    [TestMethod]
    public async Task CallerCancellationWinsOverDeadlineAndPrematureExit()
    {
        await using Context context = new();
        using CancellationTokenSource caller = new();
        context.BeforePublication = _ =>
        {
            caller.Cancel();
            context.Clock.Advance(context.Timeout);
            context.Child.Exited.SetResult(17);
        };
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => context.StartAsync(caller.Token));
        Assert.AreEqual(caller.Token, error.CancellationToken);
    }

    [TestMethod]
    public async Task DeadlineWinsOverPrematureExit()
    {
        await using Context context = new();
        context.BeforePublication = _ =>
        {
            context.Clock.Advance(context.Timeout);
            context.Child.Exited.SetResult(17);
        };
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => context.StartAsync());
    }

    [TestMethod]
    public async Task CancellationDuringSynchronousBindCheckPreventsLaunch()
    {
        await using Context context = new();
        using CancellationTokenSource caller = new();
        context.CheckBind = _ => caller.Cancel();
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => context.StartAsync(caller.Token));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(0, context.Launches);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }

    [TestMethod]
    public async Task CancellationDuringLaunchRetainsTheChildBeforeRollback()
    {
        await using Context context = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource entered = Signal(), release = Signal();
        context.Launch = async _ =>
        {
            entered.SetResult();
            await release.Task;
            return context.Child;
        };
        Task<LLamaServer> start = context.StartAsync(caller.Token);
        await entered.Task.WaitAsync(Watchdog);
        caller.Cancel();
        Assert.IsFalse(start.IsCompleted);
        release.SetResult();
        await Assert.ThrowsAsync<OperationCanceledException>(() => start.WaitAsync(Watchdog));
        Assert.AreEqual(1, context.Child.Stops);
        Assert.AreEqual(0, context.Requests.Count);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }

    [TestMethod]
    public async Task CancellationAfterSuccessDoesNotEndServerLifetime()
    {
        await using Context context = new();
        using CancellationTokenSource caller = new();
        await using LLamaServer server = await context.StartAsync(caller.Token).WaitAsync(Watchdog);
        caller.Cancel();
        Assert.IsTrue((await server.CheckHealthAsync()).Success);
        Assert.AreEqual(0, context.Child.Stops);
        Assert.IsFalse(context.TransportDisposed);
    }

    [TestMethod]
    public async Task ExitDuringLaunchIsObservedBeforeAnyRequest()
    {
        await using Context context = new();
        context.Launch = _ =>
        {
            context.Child.Exited.SetResult(0);
            return Task.FromResult<IServerProcess>(context.Child);
        };
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => context.StartAsync());
        StringAssert.Contains(error.Message, "launch");
        StringAssert.Contains(error.Message, "code 0");
        Assert.AreEqual(0, context.Requests.Count);
        Assert.AreEqual(1, context.Child.Stops);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }

    [TestMethod]
    public async Task NativeInitializationTimeoutKeepsItsOriginalTokenAndException()
    {
        await using Context context = new();
        using CancellationTokenSource nativeTimeout = new();
        nativeTimeout.Cancel();
        OperationCanceledException expected = new(nativeTimeout.Token);
        context.Respond = (request, token) => request.RequestUri!.AbsolutePath == "/props"
            ? Task.FromException<HttpResponseMessage>(expected)
            : context.DefaultResponse(request, token);
        Assert.AreSame(expected, await Assert.ThrowsAsync<OperationCanceledException>(() => context.StartAsync()));
        Assert.AreEqual(1, context.Child.Stops);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }
}