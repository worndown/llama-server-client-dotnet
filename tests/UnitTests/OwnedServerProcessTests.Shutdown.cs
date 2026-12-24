using System.Diagnostics;
using LLamaServerClient.Server.Process;

namespace UnitTests;

public sealed partial class OwnedServerProcessTests
{
    [TestMethod]
    public async Task ConcurrentStopsKillTheRootAndWorkerWhileAnUnrelatedChildStaysAlive()
    {
        await using ProcessFiles controlFiles = new();
        OwnedServerProcess control = await controlFiles.StartAsync("wait");
        await controlFiles.WaitForFileAsync("ready");
        await using ProcessFiles files = new();
        int kills = 0;
        OwnedServerProcess owner = await files.StartAsync("tree", hooks: new ServerProcessTestHooks
        {
            BeforeKill = _ => Interlocked.Increment(ref kills)
        });
        Process worker = await files.RetainWorkerAsync();
        await files.WaitForFileAsync("ready");
        Assert.IsFalse(worker.HasExited);
        Task[] stops = new Task[16];
        await Task.WhenAll(Enumerable.Range(0, stops.Length).Select(index => Task.Run(() => { stops[index] = owner.StopAsync(rollback: true); })));
        Assert.IsTrue(stops.All(stop => ReferenceEquals(stops[0], stop)));
        await stops[0].WaitAsync(TestTimeout);
        await worker.WaitForExitAsync().WaitAsync(TestTimeout);
        Assert.AreEqual(1, kills);
        Assert.IsTrue(files.Root.HasExited);
        Assert.IsTrue(worker.HasExited);
        Assert.IsTrue(control.IsAlive);
        Assert.IsFalse(controlFiles.Root.HasExited);
        Assert.AreSame(stops[0], owner.StopAsync());
    }

    [TestMethod]
    public async Task EarlyRootExitIsReportedBeforeInheritedPipesFinish()
    {
        await using ProcessFiles files = new();
        int kills = 0;
        OwnedServerProcess owner = await files.StartAsync("early-worker", exitCode: 23, hooks: new ServerProcessTestHooks
        {
            BeforeKill = _ => Interlocked.Increment(ref kills)
        });
        Process worker = await files.RetainWorkerAsync();
        Assert.AreEqual(23, await owner.Exit.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.IsFalse(worker.HasExited);
        Assert.IsFalse(owner.Failure.IsCompleted);
        Stopwatch elapsed = Stopwatch.StartNew();
        IOException error = await Assert.ThrowsAsync<IOException>(() => owner.StopAsync());
        Assert.IsTrue(error.Message.Contains("pipe drain", StringComparison.Ordinal));
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5));
        Assert.IsFalse(worker.HasExited);
        Assert.IsFalse(owner.IsAlive);
        Assert.IsTrue(owner.StopAsync().IsFaulted);

        // The root has already exited. Cleanup closes its pipes and never targets the worker by ID.
        Assert.AreEqual(0, kills);
    }

    [TestMethod]
    public async Task StopDuringOutputKeepsDrainingUntilConfirmedExit()
    {
        await using ProcessFiles files = new();
        int lines = 0;
        OwnedServerProcess owner = await files.StartAsync("streaming", _ => Interlocked.Increment(ref lines));
        await files.WaitForFileAsync("streaming");
        Assert.IsTrue(owner.IsAlive);
        await owner.StopAsync(rollback: true).WaitAsync(TestTimeout);
        Assert.IsTrue(lines >= 400);
        Assert.IsTrue(files.Root.HasExited);
        Assert.IsTrue(owner.Exit.IsCompletedSuccessfully);
        Assert.IsFalse(owner.Failure.IsCompleted);
    }

    [TestMethod]
    public async Task PartialSetupFailureStopsTheSpawnedChildAndPreservesTheOriginalError()
    {
        await using ProcessFiles files = new();
        InvalidOperationException original = new("setup failure");
        OwnedServerProcess? created = null;
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => files.StartAsync("wait", hooks: new ServerProcessTestHooks
        {
            Created = owner => created = owner,
            AfterStart = _ => throw original
        }));
        Assert.AreSame(original, error);
        Assert.IsNotNull(created);
        Assert.IsTrue(files.Root.HasExited);
        Assert.IsFalse(created.IsAlive);
        await created.StopAsync().WaitAsync(TestTimeout);
        Assert.IsTrue(created.OutputCompletion.IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task FatalReadErrorSignalsFailureAndStopsTheChildWithoutTracingRawData()
    {
        using OutputTrace trace = new();
        await using ProcessFiles files = new();
        OwnedServerProcess owner = await files.StartAsync("wait", hooks: new ServerProcessTestHooks
        {
            Read = (_, _, _) => ValueTask.FromException<int>(new IOException("fixture-output-secret"))
        });
        Exception error = await owner.Failure.WaitAsync(TestTimeout);
        await Assert.ThrowsAsync<IOException>(() => owner.StopAsync());
        Assert.IsTrue(error.Message.Contains("pipe read", StringComparison.Ordinal));
        Assert.IsFalse(error.ToString().Contains("fixture-output-secret", StringComparison.Ordinal));
        Assert.IsFalse(trace.Text.Contains("fixture-output-secret", StringComparison.Ordinal));
        Assert.IsTrue(files.Root.HasExited);
        Assert.IsFalse(owner.IsAlive);
    }

    [TestMethod]
    public async Task TreeTerminationFailureStillStopsTheRootAndRetainsThePartialFailure()
    {
        await using ProcessFiles files = new();
        IOException original = new("simulated tree failure");
        OwnedServerProcess owner = await files.StartAsync("wait", hooks: new ServerProcessTestHooks
        {
            BeforeKill = tree =>
            {
                if (tree)
                {
                    throw original;
                }
            }
        });
        await files.WaitForFileAsync("ready");
        IOException error = await Assert.ThrowsAsync<IOException>(() => owner.StopAsync(rollback: true));
        Assert.IsTrue(error.Message.Contains("tree termination", StringComparison.Ordinal));
        Assert.AreSame(original, error.InnerException);
        Assert.IsTrue(files.Root.HasExited);
        Assert.IsTrue(owner.Exit.IsCompletedSuccessfully);
        Assert.IsTrue(owner.StopAsync().IsFaulted);
    }

    [TestMethod]
    public async Task StopDenialReportsAllStagesWithinIndependentBudgetsAndAlwaysCompletes()
    {
        await using ProcessFiles files = new();
        OwnedServerProcess owner = await files.StartAsync("wait", hooks: new ServerProcessTestHooks
        {
            BeforeKill = _ => throw new UnauthorizedAccessException("simulated stop denial"),
            ExitTimeout = TimeSpan.FromMilliseconds(100),
            PipeTimeout = TimeSpan.FromMilliseconds(100)
        });
        await files.WaitForFileAsync("ready");
        Stopwatch elapsed = Stopwatch.StartNew();
        Task stop = owner.StopAsync(rollback: true);
        AggregateException error = await Assert.ThrowsAsync<AggregateException>(() => stop.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(3));
        Assert.AreEqual(4, error.InnerExceptions.Count);
        foreach (string stage in new[] { "tree termination", "root termination", "exit confirmation", "pipe drain" })
        {
            Assert.IsTrue(error.InnerExceptions.Any(failure => failure.Message.Contains(stage, StringComparison.Ordinal)));
        }

        Assert.IsFalse(files.Root.HasExited);
        Assert.IsFalse(owner.IsAlive);
        Assert.IsTrue(owner.OutputCompletion.IsCompletedSuccessfully);
        Assert.AreSame(stop, owner.StopAsync());
        Assert.IsTrue(stop.IsFaulted);
    }

    [TestMethod]
    public async Task HungReaderIsClosedAndObservedWithoutExtendingTheTwoSecondDrainBudget()
    {
        await using ProcessFiles files = new();
        TaskCompletionSource<int> read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        OwnedServerProcess owner = await files.StartAsync("wait", hooks: new ServerProcessTestHooks
        {
            Read = (_, _, _) => new ValueTask<int>(read.Task)
        });
        try
        {
            await files.WaitForFileAsync("ready");
            Stopwatch elapsed = Stopwatch.StartNew();
            IOException error = await Assert.ThrowsAsync<IOException>(() => owner.StopAsync(rollback: true).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(error.Message.Contains("pipe drain", StringComparison.Ordinal));
            Assert.IsTrue(elapsed.Elapsed >= TimeSpan.FromSeconds(1.8));
            Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5));
            Assert.IsTrue(files.Root.HasExited);
            Assert.IsFalse(owner.IsAlive);
            Assert.IsFalse(owner.Failure.IsCompleted);
            Assert.IsTrue(owner.StopAsync().IsFaulted);
        }
        finally
        {
            read.TrySetResult(0);
        }
    }

    [TestMethod]
    public async Task IgnoredGracefulSignalUsesForcedFallback()
    {
        await using ProcessFiles files = new();
        int signals = 0;
        int kills = 0;
        OwnedServerProcess owner = await files.StartAsync("ignore", hooks: new ServerProcessTestHooks
        {
            Signal = () =>
            {
                Interlocked.Increment(ref signals);
                return true;
            },
            GraceTimeout = TimeSpan.FromMilliseconds(100),
            BeforeKill = _ => Interlocked.Increment(ref kills)
        });
        await files.WaitForFileAsync("ready");
        await owner.StopAsync().WaitAsync(TestTimeout);
        Assert.AreEqual(1, signals);
        Assert.AreEqual(1, kills);
        Assert.IsTrue(files.Root.HasExited);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LinuxGracefulSignalReachesOnlyTheOwnedRootAndFallsBackWhenIgnored(bool ignore)
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Linux process descriptors are unavailable on this platform.");
        }

        await using ProcessFiles controlFiles = new();
        OwnedServerProcess control = await controlFiles.StartAsync("wait");
        await controlFiles.WaitForFileAsync("ready");
        await using ProcessFiles files = new();
        int kills = 0;
        OwnedServerProcess owner = await files.StartAsync(ignore ? "ignore" : "tree", hooks: new ServerProcessTestHooks
        {
            BeforeKill = _ => Interlocked.Increment(ref kills)
        });
        Process? worker = ignore ? null : await files.RetainWorkerAsync();
        await files.WaitForFileAsync("ready");
        using ServerProcessSignal? probe = ServerProcessSignal.TryAcquire(files.Root);
        if (probe is null)
        {
            Assert.Inconclusive("The host does not provide verified process descriptors.");
        }

        await owner.StopAsync().WaitAsync(TestTimeout);
        Assert.IsTrue(File.Exists(files.GetPath("signaled")));
        Assert.AreEqual(ignore ? 1 : 0, kills);
        Assert.IsTrue(files.Root.HasExited);
        if (worker is not null)
        {
            await worker.WaitForExitAsync().WaitAsync(TestTimeout);
        }

        Assert.IsTrue(control.IsAlive);
        Assert.IsFalse(File.Exists(controlFiles.GetPath("signaled")));
    }

    [TestMethod]
    public async Task UnavailableGracefulSignalForcesTerminationWithoutWaitingFiveSeconds()
    {
        await using ProcessFiles files = new();
        int kills = 0;
        OwnedServerProcess owner = await files.StartAsync("wait", hooks: new ServerProcessTestHooks
        {
            Signal = OperatingSystem.IsWindows() ? null : () => false,
            BeforeKill = _ => Interlocked.Increment(ref kills)
        });
        await files.WaitForFileAsync("ready");
        Stopwatch elapsed = Stopwatch.StartNew();
        await owner.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(3));
        Assert.AreEqual(1, kills);
        Assert.IsTrue(files.Root.HasExited);
    }

    [TestMethod]
    public async Task NaturalExitRacingWithTerminationIsSuccessfulOnlyAfterExitConfirmation()
    {
        await using ProcessFiles files = new();
        OwnedServerProcess owner = await files.StartAsync("wait", hooks: new ServerProcessTestHooks
        {
            BeforeKill = _ =>
            {
                files.Write("finish");
                Assert.IsTrue(files.Root.WaitForExit(5000));
            }
        });
        await files.WaitForFileAsync("ready");
        await owner.StopAsync(rollback: true).WaitAsync(TestTimeout);
        Assert.AreEqual(0, await owner.Exit);
        Assert.IsTrue(files.Root.HasExited);
    }

    [TestMethod]
    public async Task GracefulSignalFailureStillAttemptsForcedTermination()
    {
        await using ProcessFiles files = new();
        OwnedServerProcess owner = await files.StartAsync("wait", hooks: new ServerProcessTestHooks
        {
            Signal = () => throw new IOException("simulated signal failure")
        });
        await files.WaitForFileAsync("ready");
        IOException error = await Assert.ThrowsAsync<IOException>(() => owner.StopAsync());
        Assert.IsTrue(error.Message.Contains("graceful signal", StringComparison.Ordinal));
        Assert.IsTrue(files.Root.HasExited);
    }
}