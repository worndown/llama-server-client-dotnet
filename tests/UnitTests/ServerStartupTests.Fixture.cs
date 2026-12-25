using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Reranking;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ServerStartupTests
{
    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow(false, "127.0.0.1", false)]
    [DataRow(true, "127.0.0.1", false)]
    [DataRow(false, "127.0.0.1", true)]
    [DataRow(true, "127.0.0.1", true)]
    [DataRow(false, "::1", false)]
    [DataRow(false, "::ffff:127.0.0.1", false)]
    public Task PublicFactoriesOwnRealSilentFixtureAndReturnUsableClients(bool router, string host, bool prefix)
        => AssertPublicFactoryFixtureAsync(router, host, prefix);

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [TestCategory("WildcardNetworkBinding")]
    [DataRow(false, "0.0.0.0", true)]
    [DataRow(true, "0.0.0.0", true)]
    [DataRow(true, "::", true)]
    public Task PublicFactoriesOwnRealSilentWildcardFixtureAndReturnUsableClients(bool router, string host, bool prefix)
    {
        StartupFixture.RequireWildcardNetworkBinding();
        return AssertPublicFactoryFixtureAsync(router, host, prefix);
    }

    private static async Task AssertPublicFactoryFixtureAsync(bool router, string host, bool prefix)
    {
        if (host.Contains(':') && !Socket.OSSupportsIPv6)
        {
            Assert.Inconclusive("IPv6 is unavailable.");
        }

        await using StartupFixture fixture = new() { Host = host };
        fixture.Options.Add("fixture-loading-probes", 2);
        fixture.Options.Add("fixture-bind-delay", 100);
        fixture.Options.Add("log-disable", true);
        if (prefix)
        {
            fixture.Options.Add("api-prefix", "/sdk");
        }

        using CancellationTokenSource caller = new();
        LLamaServer server = await fixture.StartAsync(router, caller.Token).WaitAsync(Watchdog);
        Assert.AreEqual(router, server.RouterMode);
        Assert.AreEqual("fixture", server.BuildInfo);
        if (!router)
        {
            ChatCompletionModel model = (ChatCompletionModel)server.Models.Single();
            Assert.AreEqual(ModelStatus.Loaded, model.Status);
            Assert.IsTrue(model.PropertiesInitialized);
            ChatResponse response = await model.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]).WaitAsync(Watchdog);
            Assert.AreEqual("ready", response.Text);
        }
        else
        {
            Assert.AreEqual(ModelStatus.Unloaded, server.Models.Single().Status);
        }

        string[] requests = fixture.Read("requests").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.AreEqual(3, requests.Count(request => request.StartsWith(prefix ? "/sdk/health " : "/health ", StringComparison.Ordinal)));
        Assert.IsTrue(requests.Where(request => !request.Contains("/health ", StringComparison.Ordinal)).All(request => request.EndsWith("bearer=True")));
        Assert.IsTrue(requests.Where(request => request.Contains("/health ", StringComparison.Ordinal)).All(request => request.EndsWith(prefix ? "bearer=True" : "bearer=False")));
        caller.Cancel();
        Assert.IsTrue((await server.CheckHealthAsync()).Success);
        await server.DisposeAsync();
        fixture.AssertStopped();
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow(false, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, false, false)]
    [DataRow(true, true, false)]
    [DataRow(false, false, true)]
    [DataRow(true, true, true)]
    public async Task HttpsPublicFactoriesVerifyIpOrUnresolvableDnsIdentityAndReconnect(bool router, bool authority, bool dns)
    {
        using X509Certificate2? root = authority ? TestCertificates.CreateAuthority() : null;
        string identity = dns ? "owned-server.invalid" : "127.0.0.1";
        using X509Certificate2 certificate = TestCertificates.CreateServer(root, identity);
        await using StartupFixture fixture = new()
        {
            TlsServerName = dns ? identity : null,
            Trust = authority ? ServerCertificateTrust.FromCertificateAuthority(root!) : ServerCertificateTrust.FromSelfSignedCertificate(certificate)
        };
        fixture.UseCertificate(certificate);
        LLamaServer server = await fixture.StartAsync(router).WaitAsync(Watchdog);
        Assert.AreEqual("https", server.BaseUri.Scheme);
        Assert.AreEqual(identity, server.BaseUri.Host);
        await fixture.WaitForFileAsync("sse-count");
        fixture.Write("sse-disconnect");
        await fixture.WaitAsync(() => fixture.Exists("sse-count") && fixture.Read("sse-count") == "2");
        if (!router)
        {
            await fixture.WaitAsync(() => server.Models.Single().PropertiesInitialized);
        }

        Assert.IsTrue((await server.CheckHealthAsync()).Success);
        Assert.IsTrue(fixture.Read("requests").Split('\n').Where(line => line.Contains("/models/sse ")).All(line => line.EndsWith("bearer=True")));
        await server.DisposeAsync();
        fixture.AssertStopped();
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow("untrusted")]
    [DataRow("wrong-name")]
    public async Task CertificateFailureStopsChildBeforeAnyHttpDataOrBearerIsSent(string reason)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServer(host: reason == "wrong-name" ? "other.invalid" : "127.0.0.1");
        await using StartupFixture fixture = new()
        {
            Trust = reason == "wrong-name" ? ServerCertificateTrust.FromSelfSignedCertificate(certificate) : null
        };
        fixture.UseCertificate(certificate);
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => fixture.StartAsync().WaitAsync(Watchdog));
        fixture.AssertStopped();
        Assert.IsFalse(fixture.Exists("requests"));
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow("health")]
    [DataRow("props")]
    [DataRow("models")]
    [DataRow("properties")]
    [DataRow("sse")]
    public async Task CancellationAtRealFixtureStagesCompletesChildCleanup(string stage)
    {
        await using StartupFixture fixture = new();
        fixture.Write("hold-" + stage);
        using CancellationTokenSource caller = new();
        Task<LLamaServer> start = fixture.StartAsync(token: caller.Token);
        await fixture.WaitForFileAsync("entered-" + stage);
        Assert.IsFalse(start.IsCompleted);
        caller.Cancel();
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => start.WaitAsync(Watchdog));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        fixture.AssertStopped();
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow("health")]
    [DataRow("props")]
    [DataRow("models")]
    [DataRow("properties")]
    [DataRow("sse")]
    public async Task RealChildExitInterruptsStartupAtEachStage(string stage)
    {
        await using StartupFixture fixture = new();
        fixture.Write("hold-" + stage);
        Task<LLamaServer> start = fixture.StartAsync();
        await fixture.WaitForFileAsync("entered-" + stage);
        fixture.Write("finish");
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => start.WaitAsync(Watchdog));
        StringAssert.Contains(error.Message, "code 0");
        fixture.AssertStopped();
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(307)]
    public async Task RealHealthAuthenticationAndRedirectErrorsDoNotRetry(int status)
    {
        await using StartupFixture fixture = new();
        fixture.Write("status-health", status.ToString());
        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => fixture.StartAsync().WaitAsync(Watchdog));
        Assert.AreEqual((HttpStatusCode)status, error.StatusCode);
        Assert.AreEqual(1, fixture.Read("requests").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        fixture.AssertStopped();
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task RealOverallTimeoutIncludesBindingAndReleasesChild()
    {
        await using StartupFixture fixture = new() { Timeout = TimeSpan.FromMilliseconds(500) };
        fixture.Options.Add("fixture-bind-delay", 10000);
        TimeoutException error = await Assert.ThrowsExactlyAsync<TimeoutException>(() => fixture.StartAsync().WaitAsync(Watchdog));
        StringAssert.Contains(error.Message, "health");
        fixture.AssertStopped();
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationOrExitWhileRealChildIsBindingInterruptsTheProbe(bool exit)
    {
        await using StartupFixture fixture = new();
        fixture.Options.Add("fixture-bind-delay", 10000);
        using CancellationTokenSource caller = new();
        Task<LLamaServer> start = fixture.StartAsync(token: caller.Token);
        await fixture.WaitForFileAsync("pid");
        Assert.IsFalse(fixture.Exists("ready"));
        if (exit)
        {
            using System.Diagnostics.Process child = System.Diagnostics.Process.GetProcessById(int.Parse(fixture.Read("pid")));
            child.Kill(entireProcessTree: true);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => start.WaitAsync(Watchdog));
        }
        else
        {
            caller.Cancel();
            OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => start.WaitAsync(Watchdog));
            Assert.AreEqual(caller.Token, error.CancellationToken);
        }

        fixture.AssertStopped();
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task ConcurrentPublicStartsOnDistinctPortsRemainIndependent()
    {
        await using StartupFixture first = new();
        await using StartupFixture second = new();
        string executable = ServerLaunchSpecBuilder.Build(first.Parameters()).Executable;
        Assert.AreEqual(first.ExecutablePath, executable);
        Assert.AreEqual(executable, ServerLaunchSpecBuilder.Build(second.Parameters(router: true)).Executable);
        Assert.AreNotEqual(first.DataDirectory, second.DataDirectory);
        Assert.AreEqual(first.GetPath("neutral.gguf"), ((ModelParameters)first.Parameters()).Model);
        Assert.AreEqual(second.GetPath("presets.ini"), ((RouterParameters)second.Parameters(router: true)).ModelsPreset);
        LLamaServer[] servers = await Task.WhenAll(first.StartAsync(), second.StartAsync(router: true)).WaitAsync(Watchdog);
        Assert.AreNotEqual(servers[0].BaseUri.Port, servers[1].BaseUri.Port);
        await servers[0].DisposeAsync();
        first.AssertStopped();
        await first.DisposeAsync();
        Assert.IsFalse(Directory.Exists(first.DataDirectory));
        Assert.IsTrue(Directory.Exists(second.DataDirectory));
        Assert.IsTrue(File.Exists(executable));
        Assert.IsTrue((await servers[1].CheckHealthAsync()).Success);
        await servers[1].DisposeAsync();
        second.AssertStopped();
        await second.DisposeAsync();
        Assert.IsFalse(Directory.Exists(second.DataDirectory));
        Assert.IsTrue(File.Exists(executable));
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task RealReplayedLoadedRefreshLeavesInferenceReadyAndReconnectRestoresIt()
    {
        await using StartupFixture fixture = new();
        LLamaServer server = await fixture.StartAsync().WaitAsync(Watchdog);
        await fixture.WaitForFileAsync("sse-count");
        ChatCompletionModel model = (ChatCompletionModel)server.Models.Single();
        fixture.Delete("entered-properties");
        fixture.Write("hold-properties");
        fixture.Write("sse-event", """{"event":"status_change","model":"neutral.gguf","data":{"status":"loaded","exit_code":0}}""");
        await fixture.WaitForFileAsync("entered-properties");
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.IsTrue(model.PropertiesInitialized);
        ChatResponse response = await model.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]).WaitAsync(Watchdog);
        Assert.AreEqual("ready", response.Text);
        fixture.Write("json-properties", """{"total_slots":7}""");
        fixture.Delete("hold-properties");
        await fixture.WaitAsync(() => model.TotalSlots == 7);
        fixture.Write("sse-disconnect");
        await fixture.WaitAsync(() => fixture.Read("sse-count") == "2" && model.PropertiesInitialized);
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.AreEqual(7, model.TotalSlots);
        await server.DisposeAsync();
        fixture.AssertStopped();
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow("embedding", typeof(EmbeddingModel))]
    [DataRow("reranking", typeof(RerankerModel))]
    public async Task PublicSingleModelFactoryRecognizesExplicitKindWithStatuslessNeutralListing(string option, Type expected)
    {
        await using StartupFixture fixture = new();
        fixture.Options.Add(option, true);
        LLamaServer server = await fixture.StartAsync().WaitAsync(Watchdog);
        Assert.AreEqual(expected, server.Models.Single().GetType());
        Assert.IsTrue(server.Models.Single().PropertiesInitialized);
        await server.DisposeAsync();
        fixture.AssertStopped();
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task HttpsRedirectCannotDowngradeToPlaintext()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServer(host: "127.0.0.1");
        await using StartupFixture fixture = new() { Trust = ServerCertificateTrust.FromSelfSignedCertificate(certificate) };
        fixture.UseCertificate(certificate);
        fixture.Write("status-health", "307");
        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => fixture.StartAsync().WaitAsync(Watchdog));
        Assert.AreEqual(HttpStatusCode.TemporaryRedirect, error.StatusCode);
        Assert.AreEqual(1, fixture.Read("requests").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        fixture.AssertStopped();
    }
}
