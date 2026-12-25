using System.Diagnostics;
using System.Text;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Process;

namespace UnitTests;

public sealed partial class OwnedServerProcessTests
{
    [TestMethod]
    public async Task ConsumingCallbackReceivesEveryBurstRecordFromBothStreams()
    {
        await using ProcessFiles files = new();
        List<ServerOutputLine> lines = [];
        OwnedServerProcess owner = await files.StartAsync("burst", lines.Add, capacity: null);
        Assert.AreEqual(0, await owner.Exit.WaitAsync(TestTimeout));
        await owner.StopAsync().WaitAsync(TestTimeout);
        foreach (ServerOutputStream stream in Enum.GetValues<ServerOutputStream>())
        {
            ServerOutputLine[] records = lines.Where(line => line.Stream == stream).ToArray();
            Assert.AreEqual(6002, records.Length);
            Assert.IsTrue(records[0].Text == "startup");
            for (int i = 0; i < 6000; i++)
            {
                Assert.IsTrue(records[i + 1].Text == $"runtime-{i:D5}-fixture-output-secret-{new string('x', 256)}");
            }

            Assert.IsTrue(records[^1].Text == "final");
            Assert.IsTrue(records.All(line => !line.IsPartial));
        }

        Assert.AreEqual(0L, owner.DroppedOutputCount);
    }

    [TestMethod]
    public async Task ThrowingCallbackDoesNotStopTheChildOrExposeExceptionText()
    {
        using OutputTrace trace = new();
        await using ProcessFiles files = new();
        OwnedServerProcess owner = await files.StartAsync("burst",
            _ => throw new InvalidOperationException("fixture-output-secret"), capacity: null);
        Assert.AreEqual(0, await owner.Exit.WaitAsync(TestTimeout));
        Assert.AreEqual("complete", files.Read("progress"));
        await owner.StopAsync().WaitAsync(TestTimeout);
        Assert.AreEqual(12004L, owner.CallbackFailureCount);
        Assert.AreEqual(0L, owner.DroppedOutputCount);
        Assert.IsTrue(trace.Text.Contains("callback failure count: 12004", StringComparison.Ordinal));
        Assert.IsFalse(trace.Text.Contains("fixture-output-secret", StringComparison.Ordinal));
        Assert.IsFalse(trace.Text.Contains("fixture-input-secret", StringComparison.Ordinal));
        Assert.IsFalse(owner.Failure.IsCompleted);
    }

    [TestMethod]
    public async Task BlockedCallbackIsInterruptedAfterTwoSecondsAndNeverDispatchesAnotherRecord()
    {
        using OutputTrace trace = new();
        using ManualResetEventSlim release = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using ProcessFiles files = new();
        OwnedServerProcess owner = await files.StartAsync("burst", _ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            release.Wait(TestTimeout);
        }, capacity: null);
        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            Assert.AreEqual(0, await owner.Exit.WaitAsync(TestTimeout));
            Assert.AreEqual("complete", files.Read("progress"));
            Stopwatch elapsed = Stopwatch.StartNew();
            await owner.StopAsync().WaitAsync(TimeSpan.FromSeconds(6));
            Assert.IsTrue(elapsed.Elapsed >= TimeSpan.FromSeconds(1.8));
            Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, Volatile.Read(ref calls));
            Assert.AreEqual(0, owner.PendingOutputCount);
            Assert.AreEqual(0L, owner.DroppedOutputCount);
            Assert.IsFalse(owner.IsAlive);
            Assert.IsFalse(owner.OutputCompletion.IsCompleted);
            Assert.IsTrue(trace.Text.Contains("dispatch interrupted", StringComparison.Ordinal));
            Assert.IsFalse(trace.Text.Contains("fixture-output-secret", StringComparison.Ordinal));
            Assert.IsFalse(trace.Text.Contains("fixture-input-secret", StringComparison.Ordinal));
        }
        finally
        {
            release.Set();
            await owner.OutputCompletion.WaitAsync(TestTimeout);
        }

        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task SaturatedDefaultQueueDropsIncomingRecordsAndReportsTheFinalCount()
    {
        using OutputTrace trace = new();
        using ManualResetEventSlim release = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using ProcessFiles files = new();
        OwnedServerProcess owner = await files.StartAsync("burst", _ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            release.Wait(TestTimeout);
        });
        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            Assert.AreEqual(0, await owner.Exit.WaitAsync(TestTimeout));
            await WaitUntilAsync(() => owner.DroppedOutputCount == 10979);
            Assert.AreEqual(1024, owner.PendingOutputCount);
            Assert.AreEqual(1, Volatile.Read(ref calls));
            Assert.AreEqual("complete", files.Read("progress"));
            release.Set();
            await owner.StopAsync().WaitAsync(TestTimeout);
        }
        finally
        {
            release.Set();
        }

        Assert.AreEqual(1025, calls);
        Assert.AreEqual(10979L, owner.DroppedOutputCount);
        Assert.IsTrue(trace.Text.Contains("queue overflow", StringComparison.Ordinal));
        Assert.IsTrue(trace.Text.Contains("final dropped notification count: 10979", StringComparison.Ordinal));
        Assert.IsFalse(trace.Text.Contains("fixture-output-secret", StringComparison.Ordinal));
        Assert.IsFalse(trace.Text.Contains("fixture-input-secret", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task OrdinaryEofOnOnePipeLeavesTheOtherPipeUsable()
    {
        await using ProcessFiles files = new();
        List<ServerOutputLine> lines = [];
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        OwnedServerProcess owner = await files.StartAsync("one-eof", line =>
        {
            lines.Add(line);
            if (line.Text == "closed")
            {
                closed.TrySetResult();
            }
        });
        await closed.Task.WaitAsync(TestTimeout);
        await files.WaitForFileAsync("ready");
        Assert.IsTrue(owner.IsAlive);
        Assert.IsFalse(owner.Failure.IsCompleted);
        files.Write("continue");
        Assert.AreEqual(0, await owner.Exit.WaitAsync(TestTimeout));
        await owner.StopAsync().WaitAsync(TestTimeout);
        CollectionAssert.AreEqual(new[] { (ServerOutputStream.StandardOutput, "closed"), (ServerOutputStream.StandardError, "continued") },
            lines.Select(line => (line.Stream, line.Text)).ToArray());
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed >= TestTimeout)
            {
                throw new TimeoutException("Timed out waiting for the fixture output predicate.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class OutputTrace : TraceListener
    {
        private readonly StringBuilder text = new();
        internal OutputTrace() => Trace.Listeners.Add(this);

        internal string Text
        {
            get
            {
                lock (this.text)
                {
                    return this.text.ToString();
                }
            }
        }

        public override void Write(string? message)
        {
            lock (this.text)
            {
                this.text.Append(message);
            }
        }

        public override void WriteLine(string? message)
        {
            lock (this.text)
            {
                this.text.AppendLine(message);
            }
        }

        protected override void Dispose(bool disposing)
        {
            Trace.Listeners.Remove(this);
            base.Dispose(disposing);
        }
    }
}
