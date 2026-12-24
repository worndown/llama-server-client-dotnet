using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Server;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatNonstreamingTests
{
    [TestMethod]
    public async Task SleepingRequestsAwaitHttpWithoutWaitingForStatusEvents()
    {
        using Context context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto { IsSleeping = true });
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (_, token) =>
        {
            started.SetResult();
            return response.Task.WaitAsync(token);
        };

        Task<ChatResponse> chat = context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]);
        await started.Task.WaitAsync(Watchdog);
        Assert.IsFalse(chat.IsCompleted);
        Assert.AreEqual(ModelStatus.Sleeping, context.Model.Status);
        response.SetResult(Json(TextResponse));
        Assert.AreEqual("Hello, café 🌍!", (await chat.WaitAsync(Watchdog)).Text);
        Assert.AreEqual(ModelStatus.Sleeping, context.Model.Status);
    }

    [TestMethod]
    public async Task ConcurrentChatRequestsAreSerializedAndReturnIndependentResponses()
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (_, token) =>
        {
            started.SetResult();
            return response.Task.WaitAsync(token);
        };

        Task<ChatResponse> first = context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "first")]);
        await started.Task.WaitAsync(Watchdog);
        Task<ChatResponse> second = context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "second")]);
        Assert.IsFalse(second.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        context.Respond = (_, _) => Task.FromResult(Json(ChangeResponse("id", "\"second-id\"")));
        response.SetResult(Json(TextResponse));
        ChatResponse[] results = await Task.WhenAll(first, second).WaitAsync(Watchdog);

        Assert.AreEqual(2, context.RequestCount);
        Assert.AreEqual("chat-123", results[0].ResponseId);
        Assert.AreEqual("second-id", results[1].ResponseId);
        Assert.AreEqual("chat-123", ((JsonElement)results[0].RawRepresentation!).GetProperty("id").GetString());
        Assert.AreEqual("second-id", ((JsonElement)results[1].RawRepresentation!).GetProperty("id").GetString());
        Assert.AreEqual("second", context.Payload.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [TestMethod]
    [DataRow(ModelStatus.Unknown)]
    [DataRow(ModelStatus.Unloaded)]
    [DataRow(ModelStatus.Loading)]
    [DataRow(ModelStatus.Downloading)]
    [DataRow(ModelStatus.Incomplete)]
    [DataRow(ModelStatus.Loaded)]
    [DataRow(ModelStatus.Sleeping)]
    public async Task RequestsRequirePropertiesForCurrentResidency(ModelStatus status)
    {
        using Context context = new();
        context.Model.SetModelStatus(ModelStatus.Unloaded);
        context.Model.SetModelStatus(status);

        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog));

        StringAssert.Contains(error.Message, context.Model.Id);
        Assert.AreEqual(0, context.RequestCount);
        context.Model.InitializeModelProperties(new ModelPropsDto());
        await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ChatSerializesLoadAndUnloadRequests(bool load)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (path, token) =>
        {
            if (path == "/api/v1/chat/completions")
            {
                started.SetResult();
                return response.Task.WaitAsync(token);
            }

            context.Model.SetModelStatus(load ? ModelStatus.Loaded : ModelStatus.Unloaded);
            return Task.FromResult(Json("{\"success\":true}"));
        };

        Task chat = context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]);
        await started.Task.WaitAsync(Watchdog);
        Task lifecycle = load ? context.Model.LoadAsync() : context.Model.UnloadAsync();
        Assert.IsFalse(lifecycle.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        response.SetResult(Json(TextResponse));
        await Task.WhenAll(chat, lifecycle).WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueuedChatChecksReadinessAfterLifecycleCompletion(bool load)
    {
        using Context context = new();
        context.Model.SetModelStatus(load ? ModelStatus.Unloaded : ModelStatus.Loaded);
        TaskCompletionSource started = NewSignal();
        context.Respond = (path, _) =>
        {
            if (path != "/api/v1/chat/completions")
            {
                started.SetResult();
            }

            return Task.FromResult(Json(path == "/api/v1/chat/completions" ? TextResponse : "{\"success\":true}"));
        };

        Task lifecycle = load ? context.Model.LoadAsync() : context.Model.UnloadAsync();
        await started.Task.WaitAsync(Watchdog);
        Task chat = context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]);
        Assert.IsFalse(chat.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        if (load)
        {
            context.Model.InitializeModelProperties(new ModelPropsDto());
        }
        else
        {
            context.Model.SetModelStatus(ModelStatus.Unloaded);
        }

        await lifecycle.WaitAsync(Watchdog);
        if (load)
        {
            await chat.WaitAsync(Watchdog);
            Assert.AreEqual(2, context.RequestCount);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => chat.WaitAsync(Watchdog));
            Assert.AreEqual(1, context.RequestCount);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueuedRequestsUseCurrentModalitiesAndIndependentInputSnapshot(bool supported)
    {
        using Context context = new();
        SetModalities(context.Model, supported ? [] : ["text"]);
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();

        // Keep the gate occupied until the queued request has snapshotted its inputs.
        context.Respond = (_, token) =>
        {
            started.SetResult();
            return response.Task.WaitAsync(token);
        };
        Task load = context.Model.LoadAsync();
        await started.Task.WaitAsync(Watchdog);
        TextContent text = new("original");
        ChatMessage message = new(ChatRole.User, [text]) { AuthorName = "author" };
        ChatOptions options = new() { Temperature = 0.25f, AdditionalProperties = new AdditionalPropertiesDictionary { ["native"] = new JsonArray(1) } };
        int enumerations = 0;

        IEnumerable<ChatMessage> Messages()
        {
            Assert.AreEqual(1, ++enumerations);
            yield return message;
        }

        Task<ChatResponse> queued = context.Model.GetResponseAsync(Messages(), options);
        text.Text = "modified";
        message.AuthorName = "modified";
        options.Temperature = 1;
        ((JsonArray)options.AdditionalProperties["native"]!).Add(2);
        SetModalities(context.Model, supported ? ["text"] : []);
        context.Respond = (_, _) => Task.FromResult(Json(TextResponse));
        response.SetResult(Json("{\"success\":true}"));
        await load.WaitAsync(Watchdog);
        if (supported)
        {
            await queued.WaitAsync(Watchdog);
            Assert.AreEqual("original", context.Payload.GetProperty("messages")[0].GetProperty("content").GetString());
            Assert.AreEqual("author", context.Payload.GetProperty("messages")[0].GetProperty("name").GetString());
            Assert.AreEqual(0.25, context.Payload.GetProperty("temperature").GetDouble());
            Assert.AreEqual(1, context.Payload.GetProperty("native").GetArrayLength());
            Assert.AreEqual(2, context.RequestCount);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => queued.WaitAsync(Watchdog));
            Assert.AreEqual(1, context.RequestCount);
            SetModalities(context.Model, ["text"]);
            await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
        }

        Assert.AreEqual(1, enumerations);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CallerCancellationReleasesActiveOrQueuedRequest(bool queued)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (_, token) =>
        {
            started.TrySetResult();
            return response.Task.WaitAsync(token);
        };

        Task first = context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")], cancellationToken: queued ? default : caller.Token);
        await started.Task.WaitAsync(Watchdog);
        Task canceled = queued ? context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "queued")], cancellationToken: caller.Token) : first;
        caller.Cancel();
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => canceled.WaitAsync(Watchdog));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(1, context.RequestCount);
        if (queued)
        {
            Assert.IsFalse(first.IsCompleted);
            response.SetResult(Json(TextResponse));
            await first.WaitAsync(Watchdog);
        }

        context.Respond = (_, _) => Task.FromResult(Json(TextResponse));
        await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    public async Task PreCanceledCallerTakesPrecedenceOverDisposalAndTerminalFailure()
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        caller.Cancel();
        context.Model.FailOperations(new IOException("terminal failure"));
        context.CancelLifetime();

        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")], cancellationToken: caller.Token).WaitAsync(Watchdog));

        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CallerCancellationTakesPrecedenceOverTerminalFailureDuringHttp(bool cancelCaller)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource release = NewSignal();
        TaskCompletionSource started = NewSignal();
        context.Respond = async (_, token) =>
        {
            started.SetResult();

            // Delay observing cancellation until both sources have been canceled.
            await release.Task;
            token.ThrowIfCancellationRequested();
            return Json(TextResponse);
        };

        Task chat = context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")], cancellationToken: caller.Token);
        await started.Task.WaitAsync(Watchdog);
        IOException original = new("terminal failure");
        context.Model.FailOperations(original);
        if (cancelCaller)
        {
            caller.Cancel();
        }

        release.SetResult();
        if (cancelCaller)
        {
            OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => chat.WaitAsync(Watchdog));
            Assert.AreEqual(caller.Token, error.CancellationToken);
        }
        else
        {
            IOException error = await Assert.ThrowsExactlyAsync<IOException>(() => chat.WaitAsync(Watchdog));
            Assert.AreSame(original, error);
        }
    }

    [TestMethod]
    [DataRow("canceled")]
    [DataRow("io")]
    [DataRow("http")]
    [DataRow("disposed")]
    public async Task ShutdownCancelsActiveAndQueuedRequestsAndRejectsFutureRequests(string kind)
    {
        using Context context = new();
        TaskCompletionSource started = NewSignal();
        context.Respond = async (_, token) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                if (kind == "canceled")
                {
                    throw;
                }

                throw kind switch
                {
                    "io" => new IOException("interrupted request"),
                    "http" => new HttpRequestException("interrupted request"),
                    _ => (Exception)new ObjectDisposedException("request")
                };
            }

            return Json(TextResponse);
        };

        Task active = context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]);
        await started.Task.WaitAsync(Watchdog);
        Task queued = context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "queued")]);
        context.CancelLifetime();
        await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Watchdog));
        await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Watchdog));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "future")]).WaitAsync(Watchdog));
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    public async Task NativeHttpTimeoutIsPreservedAndGateCanBeReused()
    {
        using Context context = new();
        context.HttpClient.Timeout = TimeSpan.FromMilliseconds(50);
        context.Respond = async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json(TextResponse);
        };

        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog));

        Assert.IsInstanceOfType<TimeoutException>(error.InnerException);
        context.Respond = (_, _) => Task.FromResult(Json(TextResponse));
        await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow("remove")]
    [DataRow("terminal")]
    [DataRow("shutdown")]
    public async Task ServerEventsAndDisposalInterruptActiveQueuedAndFutureChatRequests(string kind)
    {
        using ControlledEventStream events = new();
        TaskCompletionSource started = NewSignal();
        int chatRequests = 0;
        int invalidSnapshot = 0;
        using HttpClient httpClient = new(new TestHttpMessageHandler(async (request, token) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/props": return Json(request.RequestUri.Query.Length == 0 ? "{\"role\":\"router\"}" : "{}");
                case "/models": return Json(Volatile.Read(ref invalidSnapshot) != 0 ? "{\"data\":null}" : """{"data":[{"id":"chat-model","status":{"value":"sleeping"},"architecture":{"input_modalities":["text"]}}]}""");
                case "/models/sse": return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(events) };
                case "/v1/chat/completions":
                    Interlocked.Increment(ref chatRequests);
                    started.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return Json(TextResponse);
                default: throw new AssertFailedException($"Unexpected request: {request.RequestUri}");
            }
        }));
        await using LLamaServer server = await LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: httpClient);
        await events.ReadStarted.Task.WaitAsync(Watchdog);
        ChatCompletionModel model = (ChatCompletionModel)server.Models[0];

        // The startup snapshot publishes Sleeping after applying current properties and metadata.
        await UntilAsync(() => model.IsSleeping && model.PropertiesInitialized);
        Task active = model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]);
        Task dispatchedOrCompleted = await Task.WhenAny(started.Task, active).WaitAsync(Watchdog);
        await dispatchedOrCompleted;
        Assert.IsTrue(started.Task.IsCompletedSuccessfully, "The active request must reach the HTTP handler.");
        Task queued = model.GetResponseAsync([new ChatMessage(ChatRole.User, "queued")]);
        switch (kind)
        {
            case "remove": events.Publish("""{"model":"chat-model","event":"model_remove"}"""); break;
            case "terminal":
                Interlocked.Exchange(ref invalidSnapshot, 1);
                events.Publish("""{"event":"models_reload"}""");
                break;
            default: await server.DisposeAsync(); break;
        }

        if (kind == "shutdown")
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Watchdog));
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Watchdog));
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => model.GetResponseAsync([new ChatMessage(ChatRole.User, "future")]).WaitAsync(Watchdog));
        }
        else
        {
            Exception failure = kind == "remove"
                ? await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => active.WaitAsync(Watchdog))
                : await Assert.ThrowsExactlyAsync<JsonException>(() => active.WaitAsync(Watchdog));
            Assert.AreSame(failure, await CaptureFailureAsync(queued));
            Assert.AreSame(failure, await CaptureFailureAsync(model.GetResponseAsync([new ChatMessage(ChatRole.User, "future")])));
            if (kind == "remove")
            {
                StringAssert.Contains(failure.Message, "no longer listed");

                // Cancellation can complete before the updated registry is published.
                await UntilAsync(() => server.Models.Count == 0);
                Assert.IsNull(server.EventFailure);
            }
            else
            {
                Assert.AreSame(failure, server.EventFailure);
                StringAssert.Contains(failure.StackTrace!, "ResponseValidation");
            }
        }

        Assert.AreEqual(1, chatRequests);
    }

    private static void SetModalities(ChatCompletionModel model, string[] modalities)
        => model.UpdateModelInfo(new ModelDto { Id = model.Id, Architecture = new ModelArchitectureDto { InputModalities = modalities } });

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using CancellationTokenSource watchdog = new(Watchdog);
        while (!predicate())
        {
            await Task.Delay(1, watchdog.Token);
        }
    }

    private static async Task<Exception> CaptureFailureAsync(Task task)
    {
        try
        {
            await task.WaitAsync(Watchdog);
        }
        catch (Exception error)
        {
            return error;
        }

        throw new AssertFailedException("The request should have failed.");
    }
}