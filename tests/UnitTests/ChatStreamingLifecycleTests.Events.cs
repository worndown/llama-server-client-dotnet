using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.Server;

namespace UnitTests;

public sealed partial class ChatStreamingLifecycleTests
{
    [TestMethod]
    [DataRow("remove")]
    [DataRow("terminal")]
    [DataRow("shutdown")]
    public async Task ServerEventsAndDisposalInterruptActiveQueuedAndFutureStreams(string kind)
    {
        using ControlledEventStream events = new();
        int invalidSnapshot = 0;
        int operationRequests = 0;
        using HttpClient httpClient = new(new TestHttpMessageHandler((request, _) =>
        {
            HttpResponseMessage response = request.RequestUri!.AbsolutePath switch
            {
                "/props" => Json(request.RequestUri.Query.Length == 0 ? "{\"role\":\"router\"}" : "{}"),
                "/models" => Json(Volatile.Read(ref invalidSnapshot) != 0 ? "{\"data\":null}" : """{"data":[{"id":"chat-model","status":{"value":"sleeping"},"architecture":{"input_modalities":["text"]}}]}"""),
                "/models/sse" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(events) },
                _ => OperationResponse()
            };
            return Task.FromResult(response);
        }));

        HttpResponseMessage OperationResponse()
        {
            Interlocked.Increment(ref operationRequests);
            return Json("{\"success\":true}");
        }

        await using LLamaServer server = await LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: httpClient);
        await events.ReadStarted.Task.WaitAsync(Watchdog);
        Model model = server.Models[0];
        await UntilAsync(() => model.IsSleeping && model.PropertiesInitialized);
        ControlledEnumerable source = new()
        {
            MoveNext = (_, token) => new ValueTask<bool>(NewCompletion<bool>().Task.WaitAsync(token))
        };

        IAsyncEnumerable<int> Stream(ControlledEnumerable inner) => model.RunStreamingRequestAsync((_, _, token) =>
        {
            inner.FactoryCount++;
            inner.FactoryToken = token;
            return inner;
        });

        await using IAsyncEnumerator<int> active = Stream(source).GetAsyncEnumerator();
        Task<bool> activeMove = active.MoveNextAsync().AsTask();
        await source.Started.Task.WaitAsync(Watchdog);
        ControlledEnumerable queuedSource = new();
        await using IAsyncEnumerator<int> queued = Stream(queuedSource).GetAsyncEnumerator();
        Task<bool> queuedMove = queued.MoveNextAsync().AsTask();
        Task request = model.RunRequestAsync((_, _, _) => Task.FromResult(1), default);
        Task load = model.LoadAsync();
        Task unload = model.UnloadAsync();
        ControlledEnumerable futureSource = new();
        IAsyncEnumerable<int> futureStream = Stream(futureSource);
        switch (kind)
        {
            case "remove": events.Publish("""{"model":"chat-model","event":"model_remove"}"""); break;
            case "terminal":
                Interlocked.Exchange(ref invalidSnapshot, 1);
                events.Publish("""{"event":"models_reload"}""");
                break;
            default: await server.DisposeAsync(); break;
        }

        await using IAsyncEnumerator<int> future = futureStream.GetAsyncEnumerator();
        if (kind == "shutdown")
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => activeMove.WaitAsync(Watchdog));
            await Assert.ThrowsAsync<OperationCanceledException>(() => queuedMove.WaitAsync(Watchdog));
            await Assert.ThrowsAsync<OperationCanceledException>(() => request.WaitAsync(Watchdog));
            await Assert.ThrowsAsync<OperationCanceledException>(() => load.WaitAsync(Watchdog));
            await Assert.ThrowsAsync<OperationCanceledException>(() => unload.WaitAsync(Watchdog));
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => future.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        }
        else
        {
            Exception failure = kind == "remove"
                ? await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => activeMove.WaitAsync(Watchdog))
                : await Assert.ThrowsExactlyAsync<JsonException>(() => activeMove.WaitAsync(Watchdog));
            Assert.AreSame(failure, await CaptureFailureAsync(queuedMove));
            Assert.AreSame(failure, await CaptureFailureAsync(request));
            Assert.AreSame(failure, await CaptureFailureAsync(load));
            Assert.AreSame(failure, await CaptureFailureAsync(unload));
            Assert.AreSame(failure, await CaptureFailureAsync(future.MoveNextAsync().AsTask()));
            if (kind == "remove")
            {
                StringAssert.Contains(failure.Message, "no longer listed");
                await UntilAsync(() => server.Models.Count == 0);
                Assert.IsNull(server.EventFailure);
            }
            else
            {
                Assert.AreSame(failure, server.EventFailure);
                StringAssert.Contains(failure.StackTrace!, "ResponseValidation");
            }
        }

        Assert.AreEqual(1, source.DisposeCount);
        Assert.AreEqual(0, queuedSource.FactoryCount);
        Assert.AreEqual(0, futureSource.FactoryCount);
        Assert.AreEqual(0, operationRequests);
        AssertLinkedTokenDisposed(source.FactoryToken);
    }

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using CancellationTokenSource watchdog = new(Watchdog);
        while (!predicate())
        {
            await Task.Delay(1, watchdog.Token);
        }
    }
}