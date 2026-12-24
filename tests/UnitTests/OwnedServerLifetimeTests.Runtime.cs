using System.Net;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Server;
using LLamaServerClient.Transport;

namespace UnitTests;

public sealed partial class OwnedServerLifetimeTests
{
    [TestMethod]
    [DataRow(0, false, false)]
    [DataRow(17, false, false)]
    [DataRow(0, true, false)]
    [DataRow(17, true, false)]
    [DataRow(0, false, true)]
    [DataRow(17, true, true)]
    public async Task RuntimeExitInterruptsActiveAndQueuedWorkAndRejectsFurtherOperations(int code, bool duringHttp, bool load)
    {
        using Context context = new() { Status = load ? "unloaded" : "loaded" };
        ControlledProcess process = new() { HoldStop = true };
        if (duringHttp)
        {
            context.Operation = async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return JsonResponse("{}");
            };
        }

        LLamaServer server = await context.CreateAsync(process).WaitAsync(Watchdog);
        await context.Streams[0].ReadStarted.Task.WaitAsync(Watchdog);
        Model model = server.Models[0];
        Task active = load ? model.LoadAsync() : model.UnloadAsync();
        Task queued = load ? model.UnloadAsync() : model.LoadAsync();
        Assert.IsFalse(active.IsCompleted);
        Assert.IsFalse(queued.IsCompleted);
        Assert.AreEqual(1, context.Operations);
        try
        {
            process.ExitWithCode(code);

            // Only the retained exit observer can initiate this shutdown.
            await process.StopStarted.Task.WaitAsync(Watchdog);
            await context.Streams[0].CancellationObserved.Task.WaitAsync(Watchdog);
            Task shutdown = server.DisposeAsync().AsTask();
            Assert.IsFalse(shutdown.IsCompleted);
            await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Watchdog));
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Watchdog));
            ObjectDisposedException error = await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => model.LoadAsync());
            Assert.AreEqual(nameof(LLamaServer), error.ObjectName);
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => model.UnloadAsync());
            Assert.IsFalse((await server.CheckHealthAsync()).Success);
            Assert.AreEqual(1, context.Operations);
            int opens = context.Opens;
            context.Clock.Advance(TimeSpan.FromMinutes(1));
            Assert.AreEqual(opens, context.Opens);
            Assert.AreEqual(0, context.Clock.ActiveTimers);
            process.CompleteStop();
            await shutdown.WaitAsync(Watchdog);
            Assert.AreEqual(1, process.StopCalls);
            Assert.IsTrue(server.EventProcessingTask.IsCompletedSuccessfully);
            Assert.IsNull(server.EventFailure);
            Assert.AreEqual(1, context.Handler.DisposeCount);
            Assert.AreSame(shutdown, server.DisposeAsync().AsTask());
        }
        finally
        {
            process.CompleteStop();
            await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        }
    }

    [TestMethod]
    public async Task RuntimePipeFailureStopsTheServerEvenWithoutAnExitSignal()
    {
        using Context context = new();
        IOException cause = new("pipe failure cleanup failed");
        ControlledProcess process = new() { StopFailure = cause };
        LLamaServer server = await context.CreateAsync(process).WaitAsync(Watchdog);
        process.Failed.SetResult(new IOException("pipe read failed"));
        await process.StopStarted.Task.WaitAsync(Watchdog);
        IOException error = await Assert.ThrowsExactlyAsync<IOException>(() => server.DisposeAsync().AsTask().WaitAsync(Watchdog));
        Assert.AreSame(cause, error);
        Assert.IsFalse(process.Exit.IsCompleted);
        Assert.AreEqual(1, process.StopCalls);
        Assert.AreEqual(1, context.Handler.DisposeCount);
        Assert.IsTrue(context.Streams[0].Disposed);
        Assert.IsFalse((await server.CheckHealthAsync()).Success);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RuntimeExitStopsSseRetryAndEstablishment(bool duringEstablishment)
    {
        using Context context = new();
        ControlledProcess process = new();
        await using LLamaServer server = await context.CreateAsync(process).WaitAsync(Watchdog);
        TaskCompletionSource opening = NewSignal();
        TaskCompletionSource canceled = NewSignal();
        context.BeforeRequest = async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath != "/models/sse")
            {
                return;
            }

            using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult());
            opening.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        context.Streams[0].Complete();
        await UntilAsync(() => context.Clock.NextDelay == TimeSpan.FromMilliseconds(250));
        if (duringEstablishment)
        {
            context.Clock.Advance(TimeSpan.FromMilliseconds(250));
            await opening.Task.WaitAsync(Watchdog);
        }

        process.ExitWithCode(0);
        await process.StopStarted.Task.WaitAsync(Watchdog);
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        if (duringEstablishment)
        {
            await canceled.Task.WaitAsync(Watchdog);
        }

        int requests = context.Requests;
        context.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(requests, context.Requests);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
        Assert.AreEqual(1, process.StopCalls);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SseDisconnectionAndTerminalErrorLeaveProcessOwnershipWithTheCaller(bool terminal)
    {
        using Context context = new();
        ControlledProcess process = new();
        await using LLamaServer server = await context.CreateAsync(process).WaitAsync(Watchdog);
        if (terminal)
        {
            context.OpenFailure = HttpStatusCode.Unauthorized;
        }

        context.Streams[0].Complete();
        await UntilAsync(() => context.Clock.NextDelay == TimeSpan.FromMilliseconds(250));
        context.Clock.Advance(TimeSpan.FromMilliseconds(250));
        if (terminal)
        {
            await server.EventProcessingTask.WaitAsync(Watchdog);
            Assert.IsInstanceOfType<HttpRequestException>(server.EventFailure);
        }
        else
        {
            await UntilAsync(() => context.Streams.Count == 2);
            await context.Streams[1].ReadStarted.Task.WaitAsync(Watchdog);
            Assert.IsNull(server.EventFailure);
        }

        Assert.AreEqual(0, process.StopCalls);
        Assert.IsTrue(process.IsAlive);
        Assert.IsTrue((await server.CheckHealthAsync()).Success);
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        Assert.AreEqual(1, process.StopCalls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RuntimeShutdownPreservesRecordedFailureAndCallerCancellation(bool callerCanceled)
    {
        using Context context = new();
        ControlledProcess process = new();
        TaskCompletionSource release = NewSignal();
        context.Operation = async _ =>
        {
            await release.Task;
            throw new ObjectDisposedException("interrupted request");
        };
        await using LLamaServer server = await context.CreateAsync(process).WaitAsync(Watchdog);
        using CancellationTokenSource caller = new();
        Model model = server.Models[0];
        Task active = model.LoadAsync(caller.Token);
        Task queued = model.UnloadAsync();
        IOException cause = new("recorded terminal failure");
        try
        {
            model.FailOperations(cause);
            if (callerCanceled)
            {
                caller.Cancel();
            }

            process.ExitWithCode(0);
            await process.StopStarted.Task.WaitAsync(Watchdog);
            await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
            release.SetResult();
            if (callerCanceled)
            {
                OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Watchdog));
                Assert.AreEqual(caller.Token, error.CancellationToken);
            }
            else
            {
                Assert.AreSame(cause, await Assert.ThrowsExactlyAsync<IOException>(() => active.WaitAsync(Watchdog)));
            }

            Assert.AreSame(cause, await Assert.ThrowsExactlyAsync<IOException>(() => queued.WaitAsync(Watchdog)));
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => model.LoadAsync());
            Assert.AreEqual(1, context.Operations);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    public async Task SuccessfulPublicationDetachesStartupCancellationAndAdapterDisposalLeavesTheOwnerUsable()
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        using CancellationTokenSource deadline = new();
        ControlledProcess process = new();
        CancellationToken startup = default;
        context.BeforeRequest = (_, token) =>
        {
            if (startup == default)
            {
                startup = token;
            }

            return Task.CompletedTask;
        };
        await using LLamaServer server = await context.CreateAsync(process, caller.Token, deadline.Token).WaitAsync(Watchdog);
        caller.Cancel();
        deadline.Cancel();
        Assert.IsFalse(startup.IsCancellationRequested);
        Assert.IsFalse(Lifetime(server).IsCancellationRequested);
        ((ChatCompletionModel)server.Models[0]).Dispose();
        Assert.IsTrue((await server.CheckHealthAsync()).Success);
        Task load = server.Models[0].LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await load.WaitAsync(Watchdog);
        Assert.AreEqual(0, process.StopCalls);
        Assert.IsTrue(process.IsAlive);
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        Assert.AreEqual(1, process.StopCalls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposingAnExternalConnectionLeavesTheOwnerAndSuppliedTransportUsable(bool explicitParameters)
    {
        using Context context = new();
        ControlledProcess process = new();
        await using LLamaServer owner = await context.CreateAsync(process, ownsTransport: false).WaitAsync(Watchdog);
        LLamaServer external = explicitParameters
            ? await LLamaServer.ConnectAsync(new ConnectionParameters { BaseUri = Endpoint, HttpClient = context.HttpClient })
            : await LLamaServer.ConnectAsync(Endpoint, httClient: context.HttpClient);
        await external.DisposeAsync().AsTask().WaitAsync(Watchdog);
        Assert.AreEqual(0, process.StopCalls);
        Assert.AreEqual(0, context.Handler.DisposeCount);
        Assert.IsTrue(process.IsAlive);
        Assert.IsTrue((await owner.CheckHealthAsync()).Success);
        using HttpResponseMessage response = await context.HttpClient.GetAsync(new Uri(Endpoint, "health"));
        Assert.IsTrue(response.IsSuccessStatusCode);
        Task load = owner.Models[0].LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await load.WaitAsync(Watchdog);
        await owner.DisposeAsync().AsTask().WaitAsync(Watchdog);
        Assert.AreEqual(1, process.StopCalls);
        Assert.AreEqual(0, context.Handler.DisposeCount);
    }
}