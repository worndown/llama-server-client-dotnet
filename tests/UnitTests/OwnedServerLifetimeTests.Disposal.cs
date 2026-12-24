using LLamaServerClient.Server;
using LLamaServerClient.Server.Output;

namespace UnitTests;

public sealed partial class OwnedServerLifetimeTests
{
    [TestMethod]
    [DataRow("process")]
    [DataRow("stream")]
    [DataRow("callback")]
    public async Task MixedDisposalSharesCleanupAndWaitsForProcessStreamAndCallbacksIndependently(string last)
    {
        using Context context = new();
        ControlledProcess process = new() { HoldStop = true };
        LLamaServer server = await context.CreateAsync(process).WaitAsync(Watchdog);
        TaskCompletionSource streamRelease = NewSignal();
        TaskCompletionSource callbackRelease = NewSignal();
        TaskCompletionSource callbackStarted = NewSignal();
        TaskCompletionSource callbackCompleted = NewSignal();
        ControlledEventStream stream = context.Streams[0];
        stream.CancellationCleanup = streamRelease.Task;
        await stream.ReadStarted.Task.WaitAsync(Watchdog);
        using CancellationTokenRegistration registration = Lifetime(server).Register(() =>
        {
            server.Dispose();
            callbackStarted.TrySetResult();
            Assert.IsTrue(callbackRelease.Task.Wait(Watchdog));
            callbackCompleted.TrySetResult();
        });
        try
        {
            TaskCompletionSource start = NewSignal();
            Task<Task>[] calls = Enumerable.Range(0, 16).Select(index => Task.Run(async () =>
            {
                await start.Task;
                return await StartDisposalAsync(server, index % 2 == 0);
            })).ToArray();
            start.SetResult();
            Task[] shutdowns = await Task.WhenAll(calls).WaitAsync(Watchdog);
            await process.StopStarted.Task.WaitAsync(Watchdog);
            await callbackStarted.Task.WaitAsync(Watchdog);
            Task shared = server.DisposeAsync().AsTask();
            for (int index = 0; index < shutdowns.Length; index++)
            {
                if (index % 2 == 0)
                {
                    Assert.AreSame(shared, shutdowns[index]);
                }
                else
                {
                    Assert.IsTrue(shutdowns[index].IsCompletedSuccessfully);
                }
            }

            Assert.IsFalse(shared.IsCompleted);
            Assert.AreEqual(1, process.StopCalls);
            Assert.AreEqual(0, context.Handler.DisposeCount);
            Assert.IsFalse((await server.CheckHealthAsync()).Success);
            foreach (string part in new[] { "process", "callback", "stream" }.OrderBy(part => part == last))
            {
                if (part == "process")
                {
                    process.CompleteStop();
                    await process.StopCompleted.Task.WaitAsync(Watchdog);
                }
                else if (part == "callback")
                {
                    callbackRelease.TrySetResult();
                    await callbackCompleted.Task.WaitAsync(Watchdog);
                    await stream.CancellationObserved.Task.WaitAsync(Watchdog);
                }
                else
                {
                    streamRelease.TrySetResult();

                    // Linked stream cancellation is independently held back by the callback.
                    if (callbackCompleted.Task.IsCompleted)
                    {
                        await server.EventProcessingTask.WaitAsync(Watchdog);
                    }
                }

                if (part != last)
                {
                    Assert.IsFalse(shared.IsCompleted);
                }
            }

            await shared.WaitAsync(Watchdog);
            Assert.AreSame(shared, server.DisposeAsync().AsTask());
            Assert.AreEqual(1, process.StopCalls);
            Assert.IsFalse(process.Rollback);
            Assert.IsTrue(stream.Disposed);
            Assert.IsTrue(server.EventProcessingTask.IsCompletedSuccessfully);
            Assert.AreEqual(1, context.Handler.DisposeCount);
            Assert.AreEqual(0, context.Clock.ActiveTimers);
        }
        finally
        {
            callbackRelease.TrySetResult();
            streamRelease.TrySetResult();
            process.CompleteStop();
            await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StopFaultReleasesTransportAndDoesNotLeaveTheExitObserverWaiting(bool synchronousFault)
    {
        using Context context = new();
        IOException cause = new("stop failed");
        ControlledProcess process = new() { StopFailure = cause, ThrowOnStop = synchronousFault };
        LLamaServer server = await context.CreateAsync(process).WaitAsync(Watchdog);
        Task shutdown = await StartDisposalAsync(server, true);
        IOException error = await Assert.ThrowsExactlyAsync<IOException>(() => shutdown.WaitAsync(Watchdog));
        Assert.AreSame(cause, error);
        Assert.AreSame(shutdown, server.DisposeAsync().AsTask());
        Assert.AreEqual(1, process.StopCalls);
        Assert.IsFalse(process.Exit.IsCompleted);
        Assert.AreEqual(1, context.Handler.DisposeCount);
        Assert.IsTrue(context.Streams[0].Disposed);
        Assert.IsTrue(server.EventProcessingTask.IsCompletedSuccessfully);
    }

    [TestMethod]
    [DataRow("callback")]
    [DataRow("stream")]
    [DataRow("transport")]
    public async Task CleanupFaultStillStopsTheProcessAndRetainsTheOriginalCause(string stage)
    {
        using Context context = new();
        ControlledProcess process = new();
        InvalidOperationException cause = new("cleanup failed");
        if (stage == "stream")
        {
            context.CreateContent = stream => new FailingStreamContent(stream, cause);
        }

        LLamaServer server = await context.CreateAsync(process).WaitAsync(Watchdog);
        if (stage == "transport")
        {
            context.Handler.DisposeFailure = cause;
        }

        using CancellationTokenRegistration registration = Lifetime(server).Register(() =>
        {
            if (stage == "callback")
            {
                throw cause;
            }
        });
        try
        {
            Task shutdown = server.DisposeAsync().AsTask();
            if (stage == "callback")
            {
                AggregateException error = await Assert.ThrowsExactlyAsync<AggregateException>(() => shutdown.WaitAsync(Watchdog));
                Assert.AreSame(cause, error.InnerExceptions.Single());
            }
            else
            {
                InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => shutdown.WaitAsync(Watchdog));
                Assert.AreSame(cause, error);
            }

            Assert.AreSame(shutdown, server.DisposeAsync().AsTask());
            Assert.AreEqual(1, process.StopCalls);
            Assert.IsTrue(process.Exit.IsCompletedSuccessfully);
            Assert.AreEqual(1, context.Handler.DisposeCount);
            Assert.IsTrue(context.Streams[0].Disposed);
        }
        finally
        {
            context.Handler.DisposeFailure = null;
        }
    }

    [TestMethod]
    public async Task IndependentCleanupFaultsAreAllRetainedByTheSharedTask()
    {
        using Context context = new();
        IOException stopFailure = new("stop failed");
        InvalidOperationException streamFailure = new("stream cleanup failed");
        InvalidOperationException callbackFailure = new("callback failed");
        InvalidOperationException transportFailure = new("transport cleanup failed");
        ControlledProcess process = new() { StopFailure = stopFailure };
        context.CreateContent = stream => new FailingStreamContent(stream, streamFailure);
        LLamaServer server = await context.CreateAsync(process).WaitAsync(Watchdog);
        context.Handler.DisposeFailure = transportFailure;
        using CancellationTokenRegistration registration = Lifetime(server).Register(() => throw callbackFailure);
        try
        {
            Task shutdown = server.DisposeAsync().AsTask();
            AggregateException error = await Assert.ThrowsExactlyAsync<AggregateException>(() => shutdown.WaitAsync(Watchdog));
            CollectionAssert.AreEquivalent(new Exception[] { stopFailure, streamFailure, callbackFailure, transportFailure },
                error.Flatten().InnerExceptions.ToArray());
            Assert.AreSame(shutdown, server.DisposeAsync().AsTask());
            Assert.AreEqual(1, process.StopCalls);
            Assert.AreEqual(1, context.Handler.DisposeCount);
            Assert.IsTrue(context.Streams[0].Disposed);
            Assert.IsTrue(Lifetime(server).IsCancellationRequested);
        }
        finally
        {
            context.Handler.DisposeFailure = null;
        }
    }

    [TestMethod]
    public async Task OutputCallbackCanInitiateSynchronousDisposalWithoutJoiningTheDispatcher()
    {
        using Context context = new();
        ControlledProcess process = new();
        LLamaServer? server = null;
        TaskCompletionSource called = NewSignal();
        ServerOutputDispatcher dispatcher = new(_ =>
        {
            server!.Dispose();
            called.TrySetResult();
        }, 16);
        process.StopWork = async () =>
        {
            await dispatcher.CompleteAsync(Watchdog);
            process.CompleteStop();
        };
        server = await context.CreateAsync(process).WaitAsync(Watchdog);
        dispatcher.Post(new ServerOutputLine(ServerOutputStream.StandardOutput, "runtime"));
        await called.Task.WaitAsync(Watchdog);
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        Assert.IsTrue(dispatcher.Completion.IsCompletedSuccessfully);
        Assert.AreEqual(1, process.StopCalls);
        Assert.AreEqual(1, context.Handler.DisposeCount);
    }
}