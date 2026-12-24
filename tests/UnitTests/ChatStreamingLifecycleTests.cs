using System.Net;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
[TestCategory("ChatStreamingLifecycle")]
public sealed partial class ChatStreamingLifecycleTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task EnumerationStartsLazilyAndDisposesEachInnerEnumeratorAndLinkedToken()
    {
        using Context context = new();
        ControlledEnumerable source = new();
        IAsyncEnumerable<int> stream = context.Stream(source);
        Assert.AreEqual(0, source.FactoryCount);
        await using (IAsyncEnumerator<int> unused = stream.GetAsyncEnumerator())
        {
            Assert.AreEqual(0, source.FactoryCount);
        }

        for (int iteration = 1; iteration <= 2; iteration++)
        {
            await using IAsyncEnumerator<int> enumerator = stream.GetAsyncEnumerator();
            Assert.IsTrue(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
            Assert.AreEqual(42, enumerator.Current);
            Assert.AreEqual(iteration, source.FactoryCount);
            Assert.AreEqual(iteration, source.EnumeratorCount);

            // The runner advances only when the consumer asks for another item.
            Assert.AreEqual(2 * iteration - 1, source.MoveCount);
            Assert.AreEqual(source.FactoryToken, source.EnumerationToken);
            Assert.IsFalse(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
            Assert.AreEqual(iteration, source.DisposeCount);
            AssertLinkedTokenDisposed(source.FactoryToken);
        }

        Assert.AreEqual(2, source.DisposeCount);
        await context.RequestAsync().WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow("complete")]
    [DataRow("failure")]
    [DataRow("early")]
    public async Task RequestsAndStreamsQueueUntilInnerCleanupCompletes(string exit)
    {
        using Context context = new();
        ControlledEnumerable source = new();
        TaskCompletionSource cleanup = NewSignal();
        source.Cleanup = cleanup.Task;
        IOException original = new("stream failed");
        source.MoveNext = (index, _) => index == 1 ? ValueTask.FromResult(true)
            : exit == "failure" ? ValueTask.FromException<bool>(original) : ValueTask.FromResult(false);
        await using IAsyncEnumerator<int> active = context.Stream(source).GetAsyncEnumerator();
        Assert.IsTrue(await active.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        TaskCompletionSource requestStarted = NewSignal();
        Task request = context.Model.RunRequestAsync((_, _, _) =>
        {
            requestStarted.SetResult();
            return Task.FromResult(1);
        }, default);
        ControlledEnumerable nextSource = new();
        await using IAsyncEnumerator<int> next = context.Stream(nextSource).GetAsyncEnumerator();
        Task<bool> nextMove = next.MoveNextAsync().AsTask();
        Assert.IsFalse(request.IsCompleted);
        Assert.IsFalse(nextMove.IsCompleted);
        Assert.AreEqual(0, nextSource.FactoryCount);

        Task finish = exit == "early" ? active.DisposeAsync().AsTask() : active.MoveNextAsync().AsTask();
        await source.DisposeStarted.Task.WaitAsync(Watchdog);
        Assert.IsFalse(finish.IsCompleted);
        Assert.IsFalse(requestStarted.Task.IsCompleted);
        Assert.AreEqual(0, nextSource.FactoryCount);
        cleanup.SetResult();
        if (exit == "failure")
        {
            Assert.AreSame(original, await Assert.ThrowsExactlyAsync<IOException>(() => finish.WaitAsync(Watchdog)));
        }
        else
        {
            await finish.WaitAsync(Watchdog);
        }

        Assert.IsTrue(await nextMove.WaitAsync(Watchdog));
        await next.DisposeAsync().AsTask().WaitAsync(Watchdog);
        await request.WaitAsync(Watchdog);
        Assert.AreEqual(1, source.DisposeCount);
        AssertLinkedTokenDisposed(source.FactoryToken);
        await context.RequestAsync().WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow("complete", true)]
    [DataRow("failure", true)]
    [DataRow("early", true)]
    [DataRow("complete", false)]
    [DataRow("failure", false)]
    [DataRow("early", false)]
    public async Task LoadAndUnloadQueueBehindActiveStream(string exit, bool load)
    {
        using Context context = new();
        ControlledEnumerable source = new();
        TaskCompletionSource cleanup = NewSignal();
        source.Cleanup = cleanup.Task;
        source.MoveNext = (index, _) => index == 1 ? ValueTask.FromResult(true)
            : exit == "failure" ? ValueTask.FromException<bool>(new IOException("stream failed")) : ValueTask.FromResult(false);
        context.Respond = (_, _) =>
        {
            context.Model.SetModelStatus(load ? ModelStatus.Loaded : ModelStatus.Unloaded);
            return Task.FromResult(Json("{\"success\":true}"));
        };
        await using IAsyncEnumerator<int> active = context.Stream(source).GetAsyncEnumerator();
        Assert.IsTrue(await active.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        Task lifecycle = load ? context.Model.LoadAsync() : context.Model.UnloadAsync();
        Assert.IsFalse(lifecycle.IsCompleted);
        Assert.AreEqual(0, context.RequestCount);
        Task finish = exit == "early" ? active.DisposeAsync().AsTask() : active.MoveNextAsync().AsTask();
        await source.DisposeStarted.Task.WaitAsync(Watchdog);
        Assert.IsFalse(lifecycle.IsCompleted);
        Assert.AreEqual(0, context.RequestCount);
        cleanup.SetResult();
        if (exit == "failure")
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => finish.WaitAsync(Watchdog));
        }
        else
        {
            await finish.WaitAsync(Watchdog);
        }

        await lifecycle.WaitAsync(Watchdog);
        Assert.AreEqual(1, context.RequestCount);
        Assert.AreEqual(1, source.DisposeCount);
    }

    [TestMethod]
    public async Task ConsumerBreakDisposesInnerEnumeratorAndReleasesGate()
    {
        using Context context = new();
        ControlledEnumerable source = new() { MoveNext = (_, _) => ValueTask.FromResult(true) };
        await foreach (int item in context.Stream(source))
        {
            Assert.AreEqual(42, item);
            break;
        }

        Assert.AreEqual(1, source.MoveCount);
        Assert.AreEqual(1, source.DisposeCount);
        AssertLinkedTokenDisposed(source.FactoryToken);
        await context.RequestAsync().WaitAsync(Watchdog);
    }

    private static void AssertLinkedTokenDisposed(CancellationToken token)
        => Assert.ThrowsExactly<ObjectDisposedException>(() => _ = token.WaitHandle);

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ControlledEnumerable : IAsyncEnumerable<int>
    {
        public int FactoryCount { get; set; }
        public int EnumeratorCount { get; private set; }
        public int MoveCount { get; private set; }
        public int DisposeCount { get; private set; }
        public ModelModalities Modalities { get; set; }
        public string MediaMarker { get; set; } = string.Empty;
        public CancellationToken FactoryToken { get; set; }
        public CancellationToken EnumerationToken { get; private set; }
        public TaskCompletionSource Started { get; } = NewSignal();
        public TaskCompletionSource DisposeStarted { get; } = NewSignal();
        public Task? Cleanup { get; set; }
        public Exception? EnumerationFailure { get; set; }
        public Exception? DisposeFailure { get; set; }
        public Func<int, CancellationToken, ValueTask<bool>> MoveNext { get; set; } = (index, _) => ValueTask.FromResult(index == 1);
        public Func<int> ReadCurrent { get; set; } = () => 42;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            this.EnumeratorCount++;
            this.EnumerationToken = cancellationToken;
            if (this.EnumerationFailure is { } error)
            {
                throw error;
            }

            return new Enumerator(this, cancellationToken);
        }

        private sealed class Enumerator(ControlledEnumerable source, CancellationToken token) : IAsyncEnumerator<int>
        {
            private int index;
            public int Current => source.ReadCurrent();

            public ValueTask<bool> MoveNextAsync()
            {
                source.MoveCount++;
                source.Started.TrySetResult();
                return source.MoveNext(++this.index, token);
            }

            public async ValueTask DisposeAsync()
            {
                source.DisposeCount++;
                source.DisposeStarted.TrySetResult();
                if (source.Cleanup is { } cleanup)
                {
                    await cleanup;
                }

                if (source.DisposeFailure is { } error)
                {
                    throw error;
                }
            }
        }
    }

    private sealed class Context : IDisposable
    {
        private readonly RestClient client;
        private readonly HttpClient httpClient;
        private readonly CancellationTokenSource lifetime = new(Watchdog);
        private int requestCount;

        public Context()
        {
            this.httpClient = new HttpClient(new TestHttpMessageHandler((request, token) =>
            {
                Interlocked.Increment(ref this.requestCount);
                return this.Respond(request.RequestUri!.AbsolutePath, token);
            }));
            this.client = new RestClient(new Uri("http://localhost/"), "test-key", this.httpClient);
            this.Model = new ChatCompletionModel("chat-model", this.client, this.lifetime.Token);
            this.Model.InitializeModelProperties(new ModelPropsDto { MediaMarker = "<media>" });
        }

        public ChatCompletionModel Model { get; }
        public int RequestCount => Volatile.Read(ref this.requestCount);
        public CancellationToken LifetimeToken => this.lifetime.Token;

        public Func<string, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }
            = (_, _) => Task.FromResult(Json("{\"success\":true}"));

        public void Dispose()
        {
            this.lifetime.Cancel();
            this.lifetime.Dispose();
            this.client.Dispose();
            this.httpClient.Dispose();
        }

        public IAsyncEnumerable<int> Stream(ControlledEnumerable source, CancellationToken callerToken = default)
            => this.Model.RunStreamingRequestAsync((modalities, marker, token) =>
            {
                source.FactoryCount++;
                source.Modalities = modalities;
                source.MediaMarker = marker;
                source.FactoryToken = token;
                return source;
            }, callerToken);

        public Task<int> RequestAsync(CancellationToken callerToken = default)
            => this.Model.RunRequestAsync((_, _, _) => Task.FromResult(1), callerToken);

        public void CancelLifetime() => this.lifetime.Cancel();
    }
}