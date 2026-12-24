using System.Net;
using System.Text.Json;
using LLamaServerClient.Server;

namespace UnitTests;

[TestClass]
public sealed class HealthCheckTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task HealthyResponseHasNoErrorInformation()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();

        Task<CheckHealthResult> checking = server.CheckHealthAsync();
        CheckHealthResult result = await checking.WaitAsync(Watchdog);

        Assert.IsTrue(checking.IsCompletedSuccessfully);
        Assert.IsTrue(result.Success);
        Assert.IsNull(result.Code);
        Assert.IsNull(result.Message);
        Assert.AreEqual(1, context.HealthRequests);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.OK)]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    public async Task ServerErrorDetailsTakePrecedenceOverHttpStatus(HttpStatusCode status)
    {
        using Context context = new();
        context.Health = _ => Task.FromResult(JsonResponse("""
                                                           {"status":"ok","error":{"code":123,"message":"model is loading","type":"server_error"}}
                                                           """, status));
        await using LLamaServer server = await context.ConnectAsync();

        await AssertFailureAsync(server.CheckHealthAsync(), 123, "model is loading");
    }

    [TestMethod]
    [DataRow(HttpStatusCode.ServiceUnavailable, "{\"status\":\"loading\"}")]
    [DataRow(HttpStatusCode.ServiceUnavailable, "{\"status\":\"ok\"}")]
    [DataRow(HttpStatusCode.BadRequest, "{}")]
    [DataRow(HttpStatusCode.OK, "{\"status\":\"loading\"}")]
    [DataRow(HttpStatusCode.OK, "{\"status\":\"OK\"}")]
    [DataRow(HttpStatusCode.OK, "{}")]
    [DataRow(HttpStatusCode.Created, "{\"status\":\"ok\"}")]
    public async Task UnhealthyResponsesWithoutServerErrorsUseHttpStatus(HttpStatusCode status, string json)
    {
        using Context context = new();
        context.Health = _ => Task.FromResult(JsonResponse(json, status));
        await using LLamaServer server = await context.ConnectAsync();

        await AssertFailureAsync(server.CheckHealthAsync(), (int)status, "Unknown error");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow(" \t ")]
    public async Task MissingOrEmptyServerErrorMessagesUseFallback(string? message)
    {
        using Context context = new();
        context.Health = _ => Task.FromResult(JsonResponse(JsonSerializer.Serialize(new
        {
            error = new { code = 503, message }
        }), HttpStatusCode.ServiceUnavailable));
        await using LLamaServer server = await context.ConnectAsync();

        await AssertFailureAsync(server.CheckHealthAsync(), 503, "Unknown error");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("not JSON")]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{\"status\":42}")]
    public async Task InvalidResponsesReturnFailureWithoutCode(string json)
    {
        using Context context = new();
        context.Health = _ => Task.FromResult(JsonResponse(json, HttpStatusCode.ServiceUnavailable));
        await using LLamaServer server = await context.ConnectAsync();

        await AssertFailureAsync(server.CheckHealthAsync());
    }

    [TestMethod]
    [DataRow("transport")]
    [DataRow("http_status")]
    [DataRow("timeout")]
    [DataRow("io")]
    [DataRow("unexpected")]
    [DataRow("empty_message")]
    public async Task ExceptionsReturnFailureResults(string kind)
    {
        using Context context = new();
        Exception error = kind switch
        {
            "transport" => new HttpRequestException("connection failed"),
            "http_status" => new HttpRequestException("request rejected", null, HttpStatusCode.Forbidden),
            "timeout" => new TimeoutException("health check timed out"),
            "io" => new IOException("response read failed"),
            "empty_message" => new InvalidOperationException(string.Empty),
            _ => new InvalidOperationException("unexpected failure")
        };
        context.Health = _ => Task.FromException<HttpResponseMessage>(error);
        await using LLamaServer server = await context.ConnectAsync();

        await AssertFailureAsync(server.CheckHealthAsync(),
            kind == "http_status" ? (int)HttpStatusCode.Forbidden : null,
            kind == "empty_message" ? "Health check failed." : error.Message);
    }

    [TestMethod]
    public async Task HttpClientTimeoutReturnsFailure()
    {
        using Context context = new();
        context.HttpClient.Timeout = TimeSpan.FromMilliseconds(100);
        context.Health = async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return JsonResponse("{}");
        };
        await using LLamaServer server = await context.ConnectAsync();

        await AssertFailureAsync(server.CheckHealthAsync());
        Assert.AreEqual(1, context.HealthRequests);
    }

    [TestMethod]
    public async Task CancellationBeforeRequestReturnsFailure()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        await AssertFailureAsync(server.CheckHealthAsync(cancellation.Token));
        Assert.AreEqual(0, context.HealthRequests);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationDuringRequestOrBodyReadReturnsFailure(bool duringBodyRead)
    {
        using Context context = new();
        using ControlledEventStream body = new();
        TaskCompletionSource requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Health = async token =>
        {
            requested.TrySetResult();
            if (duringBodyRead)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return JsonResponse("{}");
        };
        await using LLamaServer server = await context.ConnectAsync();
        using CancellationTokenSource cancellation = new(Watchdog);

        Task<CheckHealthResult> checking = server.CheckHealthAsync(cancellation.Token);
        await (duringBodyRead ? body.ReadStarted.Task : requested.Task).WaitAsync(Watchdog);
        Assert.IsFalse(checking.IsCompleted);
        cancellation.Cancel();

        await AssertFailureAsync(checking);
        Assert.AreEqual(1, context.HealthRequests);
    }

    [TestMethod]
    public async Task DisposedServerReturnsFailure()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);

        await AssertFailureAsync(server.CheckHealthAsync());
        Assert.AreEqual(0, context.HealthRequests);
    }

    [TestMethod]
    public async Task DisposedSuppliedHttpClientReturnsFailure()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        context.HttpClient.Dispose();

        await AssertFailureAsync(server.CheckHealthAsync());
        Assert.AreEqual(0, context.HealthRequests);
    }

    private static async Task AssertFailureAsync(Task<CheckHealthResult> checking, int? code = null, string? message = null)
    {
        CheckHealthResult result = await checking.WaitAsync(Watchdog);
        Assert.IsTrue(checking.IsCompletedSuccessfully);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(code, result.Code);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.Message));
        if (message is not null)
        {
            Assert.AreEqual(message, result.Message);
        }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json) };

    private sealed class Context : IDisposable
    {
        private readonly ControlledEventStream events = new();

        public Context()
        {
            this.HttpClient = new HttpClient(new TestHttpMessageHandler((request, token) =>
            {
                if (request.Method != HttpMethod.Get)
                {
                    throw new InvalidOperationException($"Unexpected request method: {request.Method}.");
                }

                switch (request.RequestUri!.AbsolutePath)
                {
                    case "/props":
                        return Task.FromResult(JsonResponse("{\"role\":\"router\"}"));
                    case "/models":
                        return Task.FromResult(JsonResponse("{\"data\":[]}"));
                    case "/models/sse":
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StreamContent(this.events)
                        });
                    case "/health":
                        this.HealthRequests++;
                        return this.Health(token);
                    default:
                        throw new InvalidOperationException($"Unexpected request: {request.RequestUri}.");
                }
            }));
        }

        public HttpClient HttpClient { get; }
        public int HealthRequests { get; private set; }

        public Func<CancellationToken, Task<HttpResponseMessage>> Health { get; set; }
            = _ => Task.FromResult(JsonResponse("{\"status\":\"ok\"}"));

        public void Dispose()
        {
            this.HttpClient.Dispose();
            this.events.Dispose();
        }

        public Task<LLamaServer> ConnectAsync()
            => LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: this.HttpClient).WaitAsync(Watchdog);
    }
}