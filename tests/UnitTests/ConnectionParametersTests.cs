using System.Net;
using System.Security.Cryptography.X509Certificates;
using LLamaServerClient.Server;

namespace UnitTests;

[TestClass]
public sealed class ConnectionParametersTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    public void NullRequiredInputsAreRejected()
    {
        Assert.AreEqual("parameters", Assert.ThrowsExactly<ArgumentNullException>(() => LLamaServer.ConnectAsync((ConnectionParameters)null!)).ParamName);
        Assert.AreEqual("baseUri", Assert.ThrowsExactly<ArgumentNullException>(() => LLamaServer.ConnectAsync(new ConnectionParameters { BaseUri = null! })).ParamName);
        Assert.AreEqual("certificate", Assert.ThrowsExactly<ArgumentNullException>(() => ServerCertificateTrust.FromCertificateAuthority(null!)).ParamName);
        Assert.AreEqual("certificate", Assert.ThrowsExactly<ArgumentNullException>(() => ServerCertificateTrust.FromSelfSignedCertificate(null!)).ParamName);
    }

    [TestMethod]
    [DataRow("relative")]
    [DataRow("ftp://localhost/")]
    [DataRow("http://user@localhost/")]
    public void InvalidEndpointsAreRejected(string endpoint)
    {
        ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => LLamaServer.ConnectAsync(
            new ConnectionParameters { BaseUri = new Uri(endpoint, UriKind.RelativeOrAbsolute) }));
        Assert.AreEqual("baseUri", error.ParamName);
    }

    [TestMethod]
    [DataRow("http")]
    [DataRow("https")]
    public void TrustConflictsAreRejectedBeforeNetworkActivity(string scheme)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServer();
        int requests = 0;
        using HttpClient httpClient = new(new TestHttpMessageHandler((_, _) =>
        {
            requests++;
            throw new AssertFailedException("Validation must precede requests.");
        }));
        ServerCertificateTrust trust = ServerCertificateTrust.FromSelfSignedCertificate(certificate);
        ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => LLamaServer.ConnectAsync(
            new ConnectionParameters
            {
                BaseUri = new Uri($"{scheme}://localhost/"),
                ServerTrust = trust,
                HttpClient = scheme == "https" ? httpClient : null
            }));
        Assert.AreEqual("serverTrust", error.ParamName);
        Assert.AreEqual(0, requests);
    }

    [TestMethod]
    [DataRow("success", null)]
    [DataRow("success", "test-key")]
    [DataRow("failure", "test-key")]
    [DataRow("cancellation", "test-key")]
    public async Task SuppliedClientRetainsSettingsAndOwnership(string scenario, string? key)
    {
        using ControlledEventStream events = new();
        using CancellationTokenSource cancellation = new();
        TaskCompletionSource requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool initializing = true;
        using HttpClient httpClient = new(new TestHttpMessageHandler(async (request, token) =>
        {
            Assert.AreEqual(!initializing || key is null ? null : $"Bearer {key}", request.Headers.Authorization?.ToString());
            Assert.AreEqual("caller-value", request.Headers.GetValues("X-Caller").Single());
            if (initializing && scenario == "failure")
            {
                throw new IOException("Initialization failed.");
            }

            if (initializing && scenario == "cancellation")
            {
                requested.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return request.RequestUri!.AbsolutePath switch
            {
                "/api/props" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"role\":\"router\"}") },
                "/api/models" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}") },
                "/api/models/sse" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(events) },
                _ => new HttpResponseMessage(HttpStatusCode.OK)
            };
        }));
        httpClient.DefaultRequestHeaders.Add("X-Caller", "caller-value");
        httpClient.BaseAddress = new Uri("http://caller.example/");
        httpClient.Timeout = TimeSpan.FromSeconds(30);
        Task<LLamaServer> connecting = LLamaServer.ConnectAsync(new ConnectionParameters
        {
            BaseUri = new Uri("https://localhost/api?discard=yes#fragment"),
            ApiKey = key,
            HttpClient = httpClient
        }, cancellation.Token);
        if (scenario == "failure")
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => connecting.WaitAsync(Watchdog));
        }
        else if (scenario == "cancellation")
        {
            await requested.Task.WaitAsync(Watchdog);
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => connecting.WaitAsync(Watchdog));
        }
        else
        {
            await using LLamaServer server = await connecting.WaitAsync(Watchdog);
            Assert.AreEqual(new Uri("https://localhost/api/?discard=yes#fragment"), server.BaseUri);
        }

        initializing = false;
        Assert.AreEqual(new Uri("http://caller.example/"), httpClient.BaseAddress);
        Assert.AreEqual(TimeSpan.FromSeconds(30), httpClient.Timeout);
        Assert.IsNull(httpClient.DefaultRequestHeaders.Authorization);
        using HttpResponseMessage response = await httpClient.GetAsync("https://localhost/probe").WaitAsync(Watchdog);
        Assert.IsTrue(response.IsSuccessStatusCode);
    }
}