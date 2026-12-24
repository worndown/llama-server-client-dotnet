using LLamaServerClient.Server;
using LLamaServerClient.Transport;

namespace UnitTests;

public sealed partial class OwnedServerLifetimeTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConstructorFailureStopsTheUntransferredOwnerAndKeepsTheOriginalException(bool cleanupFails)
    {
        ControlledProcess process = new() { HoldStop = true };
        InvalidOperationException cause = new("transport construction failed");
        if (cleanupFails)
        {
            process.StopFailure = new IOException("stop failed");
        }

        Task<LLamaServer> creating = LLamaServer.CreateOwnedAsync(new ConnectionParameters { BaseUri = Endpoint }, process,
            hooks: new ServerLifetimeTestHooks { CreateClient = _ => throw cause });
        await process.StopStarted.Task.WaitAsync(Watchdog);
        Assert.IsFalse(creating.IsCompleted);
        Assert.AreEqual(1, process.StopCalls);
        Assert.IsTrue(process.Rollback);
        process.CompleteStop();
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => creating.WaitAsync(Watchdog));
        Assert.AreSame(cause, error);
    }

    [TestMethod]
    [DataRow("construction")]
    [DataRow("props")]
    [DataRow("models")]
    [DataRow("properties")]
    [DataRow("sse")]
    [DataRow("publication")]
    public async Task FailureAfterTransferUsesSharedRollbackAndRetainsTheStartupException(string stage)
    {
        using Context context = new() { Status = "loaded" };
        ControlledProcess process = new() { StopFailure = new IOException("rollback failed") };
        InvalidOperationException cause = new("initialization failed");
        LLamaServer? privateServer = null;
        context.BeforeRequest = (request, _) =>
        {
            string requestStage = request.RequestUri!.AbsolutePath switch
            {
                "/props" when request.RequestUri.Query.Length == 0 => "props",
                "/models" => "models",
                "/props" => "properties",
                "/models/sse" => "sse",
                _ => "other"
            };
            return requestStage == stage ? Task.FromException(cause) : Task.CompletedTask;
        };
        Task<LLamaServer> creating = context.CreateAsync(process, constructed: server =>
        {
            privateServer = server;
            if (stage == "construction")
            {
                throw cause;
            }
        }, beforePublication: _ =>
        {
            if (stage == "publication")
            {
                throw cause;
            }
        });
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => creating.WaitAsync(Watchdog));
        Assert.AreSame(cause, error);
        Assert.IsNotNull(privateServer);
        Assert.AreEqual(1, process.StopCalls);
        Assert.IsTrue(process.Rollback);
        Assert.AreEqual(1, context.Handler.DisposeCount);
        Assert.IsTrue(privateServer.EventProcessingTask.IsCompleted);
        Assert.IsTrue(context.Streams.All(stream => stream.Disposed));
        Assert.AreEqual(0, context.Clock.ActiveTimers);
        Task shutdown = privateServer.DisposeAsync().AsTask();
        IOException cleanupError = await Assert.ThrowsExactlyAsync<IOException>(() => shutdown.WaitAsync(Watchdog));
        Assert.AreSame(process.StopFailure, cleanupError);
        Assert.AreSame(shutdown, privateServer.DisposeAsync().AsTask());
        Assert.AreEqual(1, process.StopCalls);
    }

    [TestMethod]
    [DataRow("props", false)]
    [DataRow("models", false)]
    [DataRow("properties", false)]
    [DataRow("sse", false)]
    [DataRow("props", true)]
    [DataRow("models", true)]
    [DataRow("properties", true)]
    [DataRow("sse", true)]
    public async Task EarlyProcessFailureCancelsAndJoinsInitializationBeforeRollback(string stage, bool pipeFailure)
    {
        using Context context = new() { Status = "loaded" };
        ControlledProcess process = new();
        TaskCompletionSource started = NewSignal();
        TaskCompletionSource canceled = NewSignal();
        TaskCompletionSource release = NewSignal();
        LLamaServer? privateServer = null;
        context.BeforeRequest = async (request, token) =>
        {
            bool matches = stage switch
            {
                "props" => request.RequestUri!.AbsolutePath == "/props" && request.RequestUri.Query.Length == 0,
                "models" => request.RequestUri!.AbsolutePath == "/models",
                "properties" => request.RequestUri!.AbsolutePath == "/props" && request.RequestUri.Query.Length != 0,
                _ => request.RequestUri!.AbsolutePath == "/models/sse"
            };
            if (!matches)
            {
                return;
            }

            using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult());
            started.TrySetResult();
            await release.Task;
            token.ThrowIfCancellationRequested();
        };
        Task<LLamaServer> creating = context.CreateAsync(process, constructed: server => privateServer = server);
        try
        {
            await started.Task.WaitAsync(Watchdog);
            IOException cause = new("pipe failed");
            if (pipeFailure)
            {
                process.Failed.SetResult(cause);
            }
            else
            {
                process.ExitWithCode(0);
            }

            await canceled.Task.WaitAsync(Watchdog);
            Assert.IsFalse(creating.IsCompleted);
            Assert.AreEqual(0, process.StopCalls);
            Assert.AreEqual(0, context.Handler.DisposeCount);
            release.SetResult();
            if (pipeFailure)
            {
                IOException error = await Assert.ThrowsExactlyAsync<IOException>(() => creating.WaitAsync(Watchdog));
                Assert.AreSame(cause, error);
            }
            else
            {
                InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => creating.WaitAsync(Watchdog));
                StringAssert.Contains(error.Message, "code 0");
                StringAssert.Contains(error.Message, "initialization");
            }

            Assert.IsNotNull(privateServer);
            Assert.IsTrue(privateServer.EventProcessingTask.IsCompleted);
            Assert.AreEqual(1, process.StopCalls);
            Assert.AreEqual(1, context.Handler.DisposeCount);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    [DataRow("exit")]
    [DataRow("pipe")]
    [DataRow("cancel")]
    [DataRow("deadline")]
    [DataRow("dispose")]
    [DataRow("liveness")]
    public async Task FinalPublicationCheckRejectsFailedStartupAndCleansUpTheOpenStream(string failure)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        using CancellationTokenSource deadline = new();
        ControlledProcess process = new();
        Task<LLamaServer> creating = context.CreateAsync(process, caller.Token, deadline.Token, beforePublication: server =>
        {
            switch (failure)
            {
                case "exit": process.ExitWithCode(17); break;
                case "pipe": process.Failed.SetResult(new IOException("pipe failed")); break;
                case "cancel": caller.Cancel(); break;
                case "deadline": deadline.Cancel(); break;
                case "dispose": server.Dispose(); break;
                case "liveness": process.AfterAliveCheck = () => process.ExitWithCode(0); break;
            }
        });
        switch (failure)
        {
            case "pipe": await Assert.ThrowsExactlyAsync<IOException>(() => creating.WaitAsync(Watchdog)); break;
            case "cancel":
                OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => creating.WaitAsync(Watchdog));
                Assert.AreEqual(caller.Token, error.CancellationToken);
                break;
            case "deadline": await Assert.ThrowsExactlyAsync<TimeoutException>(() => creating.WaitAsync(Watchdog)); break;
            case "dispose": await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => creating.WaitAsync(Watchdog)); break;
            default: await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => creating.WaitAsync(Watchdog)); break;
        }

        Assert.AreEqual(1, process.StopCalls);
        Assert.AreEqual(1, context.Handler.DisposeCount);
        Assert.AreEqual(1, context.Streams.Count);
        Assert.IsTrue(context.Streams[0].Disposed);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationKeepsTheCallerTokenAndAwaitsIndependentRollback(bool duringInitialization)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        ControlledProcess process = new() { HoldStop = true, StopFailure = new IOException("stop failed") };
        TaskCompletionSource started = NewSignal();
        context.BeforeRequest = async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        if (!duringInitialization)
        {
            caller.Cancel();
        }

        Task<LLamaServer> creating = context.CreateAsync(process, caller.Token);
        if (duringInitialization)
        {
            await started.Task.WaitAsync(Watchdog);
            caller.Cancel();
        }

        await process.StopStarted.Task.WaitAsync(Watchdog);
        Assert.IsFalse(creating.IsCompleted);
        Assert.IsTrue(process.Rollback);
        process.CompleteStop();
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => creating.WaitAsync(Watchdog));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(duringInitialization ? 1 : 0, context.Requests);
        Assert.AreEqual(1, context.Handler.DisposeCount);
        Assert.AreEqual(1, process.StopCalls);
    }
}