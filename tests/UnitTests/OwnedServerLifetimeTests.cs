using System.Net;
using System.Reflection;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Process;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
public sealed partial class OwnedServerLifetimeTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);
    private static readonly Uri Endpoint = new("http://localhost/");

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static CancellationToken Lifetime(LLamaServer server) => (CancellationToken)typeof(LLamaServer).GetField(
        "lifetimeToken", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using CancellationTokenSource watchdog = new(Watchdog);
        while (!predicate())
        {
            await Task.Delay(1, watchdog.Token);
        }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json) };

    private static async Task<Task> StartDisposalAsync(LLamaServer server, bool asynchronous)
    {
        return await Task.Factory.StartNew(() =>
        {
            if (asynchronous)
            {
                return server.DisposeAsync().AsTask();
            }

            server.Dispose();
            return Task.CompletedTask;
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).WaitAsync(Watchdog);
    }

    private sealed class ControlledProcess : IServerProcess
    {
        private int alive = 1;
        private int stops;
        public TaskCompletionSource<int> Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Exception> Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopStarted { get; } = NewSignal();
        public TaskCompletionSource StopCompleted { get; } = NewSignal();
        public int StopCalls => Volatile.Read(ref this.stops);
        public bool HoldStop { get; set; }
        public bool Rollback { get; private set; }
        public Exception? StopFailure { get; set; }
        public bool ThrowOnStop { get; set; }
        public Action? AfterAliveCheck { get; set; }
        public Func<Task>? StopWork { get; set; }
        public int ChildId => 123;
        public Task<int> Exit => this.Exited.Task;
        public Task<Exception> Failure => this.Failed.Task;

        public bool IsAlive
        {
            get
            {
                bool result = Volatile.Read(ref this.alive) != 0;
                this.AfterAliveCheck?.Invoke();
                return result;
            }
        }

        public bool IsStopping => this.StopCalls != 0;

        public Task StopAsync(bool rollback = false)
        {
            Interlocked.Increment(ref this.stops);
            this.Rollback = rollback;
            this.StopStarted.TrySetResult();
            if (this.ThrowOnStop)
            {
                throw this.StopFailure!;
            }

            if (this.StopWork is { } work)
            {
                return work();
            }

            if (!this.HoldStop)
            {
                this.CompleteStop();
            }

            return this.StopCompleted.Task;
        }

        public void CompleteStop()
        {
            if (this.StopFailure is { } error)
            {
                this.StopCompleted.TrySetException(error);
            }
            else
            {
                this.ExitWithCode(0);
                this.StopCompleted.TrySetResult();
            }
        }

        public void ExitWithCode(int code)
        {
            Volatile.Write(ref this.alive, 0);
            this.Exited.TrySetResult(code);
        }
    }

    private sealed class Context : IDisposable
    {
        private readonly List<ControlledEventStream> streams = [];
        private int requests, opens, operations;

        public Context()
        {
            this.Handler = new TrackingHandler(async (request, token) =>
            {
                Interlocked.Increment(ref this.requests);
                await this.BeforeRequest(request, token);
                switch (request.RequestUri!.AbsolutePath)
                {
                    case "/props" when request.RequestUri.Query.Length == 0:
                        return JsonResponse("{\"role\":\"router\"}");
                    case "/models":
                        return JsonResponse($$$"""{"data":[{"id":"alpha","status":{"value":"{{{this.Status}}}"}}]}""");
                    case "/props": return JsonResponse("{}");
                    case "/health": return JsonResponse("{\"status\":\"ok\"}");
                    case "/models/sse":
                        Interlocked.Increment(ref this.opens);
                        if (this.OpenFailure is { } failure)
                        {
                            return JsonResponse("{}", failure);
                        }

                        ControlledEventStream stream = new();
                        lock (this.streams)
                        {
                            this.streams.Add(stream);
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = this.CreateContent(stream) };
                    case "/models/load":
                    case "/models/unload":
                        Interlocked.Increment(ref this.operations);
                        return await this.Operation(token);
                    default: throw new AssertFailedException($"Unexpected request: {request.RequestUri}");
                }
            });
            this.HttpClient = new HttpClient(this.Handler);
        }

        public TrackingHandler Handler { get; }
        public HttpClient HttpClient { get; }
        public ManualTimeProvider Clock { get; } = new();
        public string Status { get; set; } = "unloaded";
        public int Requests => Volatile.Read(ref this.requests);
        public int Opens => Volatile.Read(ref this.opens);
        public int Operations => Volatile.Read(ref this.operations);
        public HttpStatusCode? OpenFailure { get; set; }

        public IReadOnlyList<ControlledEventStream> Streams
        {
            get
            {
                lock (this.streams)
                {
                    return this.streams.ToArray();
                }
            }
        }

        public Func<HttpRequestMessage, CancellationToken, Task> BeforeRequest { get; set; } = (_, _) => Task.CompletedTask;
        public Func<ControlledEventStream, HttpContent> CreateContent { get; set; } = stream => new StreamContent(stream);
        public Func<CancellationToken, Task<HttpResponseMessage>> Operation { get; set; } = _ => Task.FromResult(JsonResponse("{\"success\":true}"));
        public void Dispose() => this.HttpClient.Dispose();

        public Task<LLamaServer> CreateAsync(
            ControlledProcess process, CancellationToken token = default, CancellationToken deadline = default,
            Action<LLamaServer>? constructed = null, Action<LLamaServer>? beforePublication = null, bool ownsTransport = true)
            => LLamaServer.CreateOwnedAsync(new ConnectionParameters { BaseUri = Endpoint }, process, token, deadline,
                new ServerLifetimeTestHooks
                {
                    CreateClient = uri => new RestClient(uri, null, this.HttpClient, ownsTransport),
                    Timing = new SseTiming { TimeProvider = this.Clock },
                    Constructed = constructed,
                    BeforePublication = beforePublication
                });
    }

    private sealed class TrackingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int DisposeCount { get; private set; }
        public Exception? DisposeFailure { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            this.DisposeCount++;
            base.Dispose(disposing);
            if (this.DisposeFailure is { } error)
            {
                throw error;
            }
        }
    }

    private sealed class FailingStreamContent(Stream stream, Exception failure) : StreamContent(stream)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            throw failure;
        }
    }
}