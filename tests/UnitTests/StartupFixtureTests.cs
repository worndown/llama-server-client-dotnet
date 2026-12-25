namespace UnitTests;

[TestClass]
public sealed class StartupFixtureTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StageWaitPreservesTheOriginalStartupFailure(bool alreadyFailed)
    {
        await using StartupFixture fixture = new();
        TaskCompletionSource startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IOException original = new("controlled startup failure");
        if (alreadyFailed)
        {
            startup.SetException(original);
        }

        Task wait = fixture.WaitForFileAsync("entered-props", startup.Task);
        if (!alreadyFailed)
        {
            Assert.IsFalse(wait.IsCompleted);
            startup.SetException(original);
        }

        Assert.AreSame(original, await Assert.ThrowsExactlyAsync<IOException>(() => wait.WaitAsync(TimeSpan.FromSeconds(60))));
        StringAssert.Contains((string)original.Data[nameof(StartupFixture)]!, "entered-props");
        StringAssert.Contains((string)original.Data[nameof(StartupFixture)]!, "Faulted");
    }

    [TestMethod]
    public async Task StageWaitPreservesStartupCancellationAndItsToken()
    {
        await using StartupFixture fixture = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task wait = fixture.WaitForFileAsync("entered-props", startup.Task);
        caller.Cancel();
        startup.SetCanceled(caller.Token);
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.IsTrue(startup.Task.IsCanceled);
    }

    [TestMethod]
    public async Task StageWaitRejectsSuccessfulStartupBeforeTheMarker()
    {
        await using StartupFixture fixture = new();
        TaskCompletionSource startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task wait = fixture.WaitForFileAsync("entered-props", startup.Task);
        startup.SetResult();
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => wait.WaitAsync(TimeSpan.FromSeconds(60)));
        StringAssert.Contains(error.Message, "succeeded before");
        StringAssert.Contains(error.Message, "entered-props");
        StringAssert.Contains(error.Message, fixture.Port.ToString());
        StringAssert.Contains(error.Message, "RanToCompletion");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StageWaitCompletesWhenTheMarkerArrives(bool completedStartup)
    {
        await using StartupFixture fixture = new();
        TaskCompletionSource startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task wait = fixture.WaitForFileAsync("entered-props", startup.Task);
        fixture.Write("entered-props");
        if (completedStartup)
        {
            startup.SetResult();
        }

        await wait.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.IsTrue(fixture.Exists("entered-props"));
    }

    [TestMethod]
    public async Task StageWatchdogReportsTheMarkerPortTaskPidAndObservedStages()
    {
        await using StartupFixture fixture = new();
        fixture.Write("pid", "12345");
        try
        {
            fixture.Write("entered-health");
            TaskCompletionSource startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TimeoutException error = await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
                fixture.WaitForFileAsync("entered-props", startup.Task, TimeSpan.FromMilliseconds(30)));
            StringAssert.Contains(error.Message, "entered-props");
            StringAssert.Contains(error.Message, fixture.Port.ToString());
            StringAssert.Contains(error.Message, startup.Task.Status.ToString());
            StringAssert.Contains(error.Message, "PID 12345");
            StringAssert.Contains(error.Message, "entered-health");
        }
        finally
        {
            // This diagnostic marker does not identify an owned process.
            fixture.Delete("pid");
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OrdinaryWatchdogsDescribeTheFileOrPredicate(bool file)
    {
        await using StartupFixture fixture = new();
        TimeSpan budget = TimeSpan.FromMilliseconds(30);
        TimeoutException error = await Assert.ThrowsExactlyAsync<TimeoutException>(() => file
            ? fixture.WaitForFileAsync("sse-count", budget)
            : fixture.WaitAsync(() => false, budget, "model properties to refresh"));
        StringAssert.Contains(error.Message, file ? "sse-count" : "model properties to refresh");
        StringAssert.Contains(error.Message, fixture.Port.ToString());
        StringAssert.Contains(error.Message, "not started");
        StringAssert.Contains(error.Message, "PID unavailable");
    }
}
