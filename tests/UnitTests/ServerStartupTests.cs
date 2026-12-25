using System.Net;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;
using LLamaServerClient.Server.Process;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
public sealed partial class ServerStartupTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FixtureWatchdog = TimeSpan.FromSeconds(60);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HttpResponseMessage Json(string value, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(value) };

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using CancellationTokenSource watchdog = new(Watchdog);
        while (!predicate())
        {
            await Task.Delay(1, watchdog.Token);
        }
    }

    private sealed class Process : IServerProcess
    {
        public TaskCompletionSource<int> Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Exception> Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Stops { get; private set; }
        public bool Rollback { get; private set; }
        public int ChildId => 123;
        public Task<int> Exit => this.Exited.Task;
        public Task<Exception> Failure => this.Failed.Task;
        public bool IsAlive => !this.Exited.Task.IsCompleted;
        public bool IsStopping => this.Stops > 0;

        public Task StopAsync(bool rollback = false)
        {
            this.Stops++;
            this.Rollback = rollback;
            this.Exited.TrySetResult(0);
            return Task.CompletedTask;
        }
    }

    private sealed class Context : IAsyncDisposable
    {
        private readonly StartupFixture fixture = new() { Timeout = TimeSpan.FromSeconds(10) };
        private readonly TestHttpMessageHandler handler;
        private readonly HttpClient http;
        private readonly List<(string Target, string? Bearer)> requests = [];
        private readonly List<ControlledEventStream> streams = [];
        private readonly Lock sync = new();
        private int active;

        public Context()
        {
            this.handler = new TestHttpMessageHandler(async (request, token) =>
            {
                Interlocked.Increment(ref this.active);
                lock (this.sync)
                {
                    this.requests.Add((request.RequestUri!.PathAndQuery, request.Headers.Authorization?.Parameter));
                }

                try
                {
                    return await this.Respond!(request, token);
                }
                finally
                {
                    Interlocked.Decrement(ref this.active);
                }
            });
            this.http = new HttpClient(this.handler);
            this.Respond = this.DefaultResponse;
        }

        public bool Router { get; set; }
        public Process Child { get; } = new();
        public ManualTimeProvider Clock { get; } = new();

        public TimeSpan Timeout
        {
            get => this.fixture.Timeout;
            set => this.fixture.Timeout = value;
        }

        public Dictionary<string, object> Options => this.fixture.Options;
        public int Launches { get; private set; }
        public int Active => Volatile.Read(ref this.active);
        public bool TransportDisposed => this.handler.DisposeCount > 0;
        public string Listing { get; set; } = """{"data":[{"id":"neutral.gguf"}]}""";
        public string Properties { get; set; } = "{}";
        public string? Role { get; set; }
        public Func<ServerLaunchSpec, Task<IServerProcess>>? Launch { get; set; }
        public Action<ServerLaunchSpec> CheckBind { get; set; } = _ => { };
        public Action<LLamaServer>? BeforePublication { get; set; }
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }

        public IReadOnlyList<(string Target, string? Bearer)> Requests
        {
            get
            {
                lock (this.sync)
                {
                    return this.requests.ToArray();
                }
            }
        }

        public IReadOnlyList<ControlledEventStream> Streams
        {
            get
            {
                lock (this.sync)
                {
                    return this.streams.ToArray();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            this.http.Dispose();
            await this.fixture.DisposeAsync();
        }

        public Task<HttpResponseMessage> DefaultResponse(HttpRequestMessage request, CancellationToken token)
        {
            HttpResponseMessage result;
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/health", StringComparison.Ordinal))
            {
                result = Json("""{"status":"ok"}""");
            }
            else if (path.EndsWith("/props", StringComparison.Ordinal))
            {
                result = request.RequestUri.Query.Length > 0
                    ? Json(this.Properties)
                    : Json(this.Role ?? (this.Router ? """{"role":"router"}""" : "{}"));
            }
            else if (path.EndsWith("/models", StringComparison.Ordinal))
            {
                result = Json(this.Listing);
            }
            else if (path.EndsWith("/models/sse", StringComparison.Ordinal))
            {
                ControlledEventStream stream = new();
                lock (this.sync)
                {
                    this.streams.Add(stream);
                }

                result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            }
            else
            {
                throw new AssertFailedException($"Unexpected request: {request.RequestUri}");
            }

            return Task.FromResult(result);
        }

        public Task<LLamaServer> StartAsync(CancellationToken token = default)
        {
            this.Respond ??= this.DefaultResponse;
            return LLamaServer.StartAsync(this.fixture.Parameters(this.Router), new ServerStartupTestHooks
            {
                CheckBind = this.CheckBind, TimeProvider = this.Clock,
                CreateProcess = async spec =>
                {
                    this.Launches++;
                    return this.Launch is { } launch ? await launch(spec) : this.Child;
                },
                CreateClient = (spec, _) => new RestClient(spec.BaseUri, spec.ApiKey, this.http, ownsHttpClient: true),
                EventTiming = new SseTiming { TimeProvider = this.Clock }, BeforePublication = this.BeforePublication
            }, token);
        }
    }
}
