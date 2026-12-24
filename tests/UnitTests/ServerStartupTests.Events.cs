using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.Server;

namespace UnitTests;

public sealed partial class ServerStartupTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReplayedLoadedEventPreservesReadinessInBothSnapshotOrders(bool eventBeforeSnapshot)
    {
        await using Context context = new();
        TaskCompletionSource snapshot = Signal(), refresh = Signal(), snapshotEntered = Signal(), refreshEntered = Signal();
        int listings = 0, properties = 0;
        context.Respond = async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/models" && Interlocked.Increment(ref listings) == 2)
            {
                snapshotEntered.TrySetResult();
                if (eventBeforeSnapshot)
                {
                    await snapshot.Task.WaitAsync(token);
                }
            }

            if (request.RequestUri.Query.Length > 0 && Interlocked.Increment(ref properties) == 2)
            {
                refreshEntered.TrySetResult();
                await refresh.Task.WaitAsync(token);
            }

            return await context.DefaultResponse(request, token);
        };
        await using LLamaServer server = await context.StartAsync().WaitAsync(Watchdog);
        await snapshotEntered.Task.WaitAsync(Watchdog);
        Model model = server.Models.Single();
        context.Streams[0].Lifecycle("neutral.gguf", "loaded");
        await refreshEntered.Task.WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.IsTrue(model.PropertiesInitialized);
        Assert.IsTrue(model.InputModalities.HasFlag(ModelModalities.Text));
        snapshot.TrySetResult();
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        refresh.SetResult();
        await UntilAsync(() => context.Clock.ActiveTimers == 0);
        Assert.IsTrue(model.PropertiesInitialized);
        Assert.IsTrue(model.InputModalities.HasFlag(ModelModalities.Text));
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task GenuineResidencyChangeStillClearsReadinessUntilCurrentRefreshCompletes()
    {
        await using Context context = new();
        await using LLamaServer server = await context.StartAsync().WaitAsync(Watchdog);
        Model model = server.Models.Single();
        TaskCompletionSource entered = Signal(), release = Signal();
        context.Respond = async (request, token) =>
        {
            if (request.RequestUri!.Query.Length > 0)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }

            return await context.DefaultResponse(request, token);
        };
        context.Streams[0].Lifecycle("neutral.gguf", "loading");
        await UntilAsync(() => model.Status == ModelStatus.Loading);
        Assert.IsFalse(model.PropertiesInitialized);
        context.Streams[0].Lifecycle("neutral.gguf", "loaded");
        await entered.Task.WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Loading, model.Status);
        release.SetResult();
        await UntilAsync(() => model.PropertiesInitialized);
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
    }

    [TestMethod]
    public async Task StatuslessListingRefreshesPropertiesAfterReconnect()
    {
        await using Context context = new();
        await using LLamaServer server = await context.StartAsync().WaitAsync(Watchdog);
        Model model = server.Models.Single();
        context.Streams[0].Complete();
        await UntilAsync(() => context.Clock.NextDelay == TimeSpan.FromMilliseconds(250));
        Assert.AreEqual(ModelStatus.Unknown, model.Status);
        Assert.IsFalse(model.PropertiesInitialized);
        context.Clock.Advance(TimeSpan.FromMilliseconds(250));
        await UntilAsync(() => context.Streams.Count == 2 && model.PropertiesInitialized);
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.IsTrue(context.Streams[0].Disposed);
        Assert.AreEqual(2, context.Requests.Count(request => request.Target.Contains('?')));
    }

    [TestMethod]
    public async Task PreviouslyObservedTerminalEventFailureCannotBePublishedAsAUsableRouter()
    {
        await using Context context = new() { Router = true };
        int listings = 0;
        context.Respond = (request, token) => request.RequestUri!.AbsolutePath == "/models" && Interlocked.Increment(ref listings) == 2
            ? Task.FromResult(Json("{"))
            : context.DefaultResponse(request, token);
        context.BeforePublication = server => server.EventProcessingTask.WaitAsync(Watchdog).GetAwaiter().GetResult();
        await Assert.ThrowsExactlyAsync<JsonException>(() => context.StartAsync().WaitAsync(Watchdog));
        Assert.AreEqual(1, context.Child.Stops);
        Assert.IsTrue(context.Streams.All(stream => stream.Disposed));
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }
}