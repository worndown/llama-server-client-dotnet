namespace UnitTests;

public sealed partial class ChatStreamingLifecycleTests
{
    [TestMethod]
    [DataRow("method", false, false)]
    [DataRow("enumeration", false, false)]
    [DataRow("same", false, false)]
    [DataRow("distinct-method", false, false)]
    [DataRow("distinct-enumeration", false, false)]
    [DataRow("method", false, true)]
    [DataRow("enumeration", false, true)]
    [DataRow("same", false, true)]
    [DataRow("distinct-method", false, true)]
    [DataRow("distinct-enumeration", false, true)]
    [DataRow("method", true, false)]
    [DataRow("enumeration", true, false)]
    [DataRow("same", true, false)]
    [DataRow("distinct-method", true, false)]
    [DataRow("distinct-enumeration", true, false)]
    public async Task MethodAndEnumerationTokensCancelQueuedSendingAndReadingWork(string kind, bool queued, bool reading)
    {
        using Context context = new();
        using CancellationTokenSource method = new();
        using CancellationTokenSource enumeration = new();
        CancellationToken methodToken = kind == "enumeration" ? default : method.Token;
        CancellationToken enumerationToken = kind == "method" ? default : kind == "same" ? method.Token : enumeration.Token;
        CancellationTokenSource caller = kind is "enumeration" or "distinct-enumeration" ? enumeration : method;
        ControlledEnumerable holder = new();
        await using IAsyncEnumerator<int> active = context.Stream(holder).GetAsyncEnumerator();
        if (queued)
        {
            Assert.IsTrue(await active.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        }

        TaskCompletionSource blocked = NewSignal();
        ControlledEnumerable source = new()
        {
            MoveNext = (index, token) =>
            {
                if (reading && index == 1)
                {
                    return ValueTask.FromResult(true);
                }

                blocked.TrySetResult();
                return new ValueTask<bool>(NewCompletion<bool>().Task.WaitAsync(token));
            }
        };
        await using IAsyncEnumerator<int> enumerator = context.Stream(source, methodToken).GetAsyncEnumerator(enumerationToken);
        if (reading)
        {
            Assert.IsTrue(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        }

        Task<bool> canceled = enumerator.MoveNextAsync().AsTask();
        if (!queued)
        {
            await blocked.Task.WaitAsync(Watchdog);
        }
        else
        {
            Assert.AreEqual(0, source.FactoryCount);
        }

        caller.Cancel();
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => canceled.WaitAsync(Watchdog));
        Assert.IsTrue(error.CancellationToken.IsCancellationRequested);
        if (!kind.StartsWith("distinct", StringComparison.Ordinal))
        {
            Assert.AreEqual(caller.Token, error.CancellationToken);
        }

        if (queued)
        {
            Assert.AreEqual(0, source.FactoryCount);
            Assert.AreEqual(0, source.DisposeCount);
            Task next = context.RequestAsync();
            Assert.IsFalse(next.IsCompleted);
            Assert.AreEqual(0, holder.DisposeCount);
            await active.DisposeAsync().AsTask().WaitAsync(Watchdog);
            await next.WaitAsync(Watchdog);
        }
        else
        {
            Assert.AreEqual(1, source.DisposeCount);
            AssertLinkedTokenDisposed(source.FactoryToken);
            await context.RequestAsync().WaitAsync(Watchdog);
        }
    }

    [TestMethod]
    [DataRow("method")]
    [DataRow("enumeration")]
    public async Task RepeatedCanceledWaitersNeverReleaseAnUnacquiredGate(string kind)
    {
        using Context context = new();
        ControlledEnumerable holder = new();
        await using IAsyncEnumerator<int> active = context.Stream(holder).GetAsyncEnumerator();
        Assert.IsTrue(await active.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        for (int iteration = 0; iteration < 12; iteration++)
        {
            using CancellationTokenSource caller = new();
            ControlledEnumerable source = new();
            await using IAsyncEnumerator<int> waiter = context.Stream(source, kind == "method" ? caller.Token : default)
                .GetAsyncEnumerator(kind == "enumeration" ? caller.Token : default);
            Task<bool> move = waiter.MoveNextAsync().AsTask();
            Assert.IsFalse(move.IsCompleted);
            caller.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => move.WaitAsync(Watchdog));
            await waiter.DisposeAsync().AsTask().WaitAsync(Watchdog);
            Assert.AreEqual(0, source.FactoryCount);
            Assert.AreEqual(0, source.DisposeCount);
        }

        Task request = context.RequestAsync();
        Assert.IsFalse(request.IsCompleted);
        Assert.AreEqual(0, holder.DisposeCount);
        await active.DisposeAsync().AsTask().WaitAsync(Watchdog);
        await active.DisposeAsync().AsTask().WaitAsync(Watchdog);
        await request.WaitAsync(Watchdog);
        Assert.AreEqual(1, holder.DisposeCount);
        await context.RequestAsync().WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow("method")]
    [DataRow("enumeration")]
    public async Task PreCanceledCallerWinsOverDisposalAndTerminalFailure(string kind)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        caller.Cancel();
        ControlledEnumerable source = new();
        IAsyncEnumerable<int> stream = context.Stream(source, kind == "method" ? caller.Token : default);
        context.Model.FailOperations(new IOException("terminal failure"));
        context.CancelLifetime();
        await using IAsyncEnumerator<int> enumerator = stream.GetAsyncEnumerator(kind == "enumeration" ? caller.Token : default);
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(0, source.FactoryCount);
        Assert.AreEqual(0, source.DisposeCount);
    }

    [TestMethod]
    [DataRow("method")]
    [DataRow("enumeration")]
    public async Task CancellationBetweenYieldsStopsBeforeTheNextInnerMove(string kind)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        ControlledEnumerable source = new() { MoveNext = (_, _) => ValueTask.FromResult(true) };
        await using IAsyncEnumerator<int> enumerator = context.Stream(source, kind == "method" ? caller.Token : default)
            .GetAsyncEnumerator(kind == "enumeration" ? caller.Token : default);
        Assert.IsTrue(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        caller.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        Assert.AreEqual(1, source.MoveCount);
        Assert.AreEqual(1, source.DisposeCount);
        await context.RequestAsync().WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CancellationIsCheckedAfterInnerMoveEvenWhenItIgnoresTheToken(bool hasNext)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource<bool> result = NewCompletion<bool>();
        ControlledEnumerable source = new() { MoveNext = (_, _) => new ValueTask<bool>(result.Task) };
        await using IAsyncEnumerator<int> enumerator = context.Stream(source, caller.Token).GetAsyncEnumerator();
        Task<bool> move = enumerator.MoveNextAsync().AsTask();
        await source.Started.Task.WaitAsync(Watchdog);
        caller.Cancel();
        result.SetResult(hasNext);
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => move.WaitAsync(Watchdog));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(1, source.DisposeCount);
        await context.RequestAsync().WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow("method", "canceled")]
    [DataRow("enumeration", "canceled")]
    [DataRow("method", "io")]
    [DataRow("enumeration", "io")]
    public async Task CallerCancellationWinsOverConcurrentTerminalFailure(string kind, string transport)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource release = NewSignal();
        ControlledEnumerable source = new()
        {
            MoveNext = async (_, token) =>
            {
                // Observe the result only after both cancellation sources have fired.
                await release.Task;
                if (transport == "io")
                {
                    throw new IOException("read interrupted");
                }

                token.ThrowIfCancellationRequested();
                return true;
            }
        };
        await using IAsyncEnumerator<int> enumerator = context.Stream(source, kind == "method" ? caller.Token : default)
            .GetAsyncEnumerator(kind == "enumeration" ? caller.Token : default);
        Task<bool> move = enumerator.MoveNextAsync().AsTask();
        await source.Started.Task.WaitAsync(Watchdog);
        context.Model.FailOperations(new IOException("terminal failure"));
        caller.Cancel();
        release.SetResult();
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => move.WaitAsync(Watchdog));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(1, source.DisposeCount);
        AssertLinkedTokenDisposed(source.FactoryToken);
    }
}