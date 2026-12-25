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
    [DoNotParallelize]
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
    [DoNotParallelize]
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
        LLamaServer server = await fixture.StartAsync(router, caller.Token).WaitAsync(FixtureWatchdog);
        Assert.AreEqual(router, server.RouterMode);
        Assert.AreEqual("fixture", server.BuildInfo);
        if (!router)
        {
            ChatCompletionModel model = (ChatCompletionModel)server.Models.Single();
            Assert.AreEqual(ModelStatus.Loaded, model.Status);
            Assert.IsTrue(model.PropertiesInitialized);
            ChatResponse response = await model.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]).WaitAsync(FixtureWatchdog);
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
    [DoNotParallelize]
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
        LLamaServer server = await fixture.StartAsync(router).WaitAsync(FixtureWatchdog);
        Assert.AreEqual("https", server.BaseUri.Scheme);
        Assert.AreEqual(identity, server.BaseUri.Host);
        await fixture.WaitForFileAsync("sse-count");
        fixture.Write("sse-disconnect");
        await fixture.WaitAsync(() => fixture.Exists("sse-count") && fixture.Read("sse-count") == "2", description: "the second SSE connection");
        if (!router)
        {
            await fixture.WaitAsync(() => server.Models.Single().PropertiesInitialized, description: "model properties after SSE reconnect");
        }

        Assert.IsTrue((await server.CheckHealthAsync()).Success);
        Assert.IsTrue(fixture.Read("requests").Split('\n').Where(line => line.Contains("/models/sse ")).All(line => line.EndsWith("bearer=True")));
        await server.DisposeAsync();
        fixture.AssertStopped();
    }

    [TestMethod]
    [DoNotParallelize]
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
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => fixture.StartAsync().WaitAsync(FixtureWatchdog));
        fixture.AssertStopped();
        Assert.IsFalse(fixture.Exists("requests"));
    }

    [TestMethod]
    [DoNotParallelize]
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
        try
        {
            await fixture.WaitForFileAsync("entered-" + stage, start);
            Assert.IsFalse(start.IsCompleted);
            caller.Cancel();
            OperationCanceledException error =
                await Assert.ThrowsAsync<OperationCanceledException>(() => start.WaitAsync(FixtureWatchdog));
            Assert.AreEqual(caller.Token, error.CancellationToken);
            fixture.AssertStopped();
        }
        finally
        {
            await CancelAndObserveAsync(caller, start);
        }
    }

    [TestMethod]
    [DoNotParallelize]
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
        using CancellationTokenSource caller = new();
        Task<LLamaServer> start = fixture.StartAsync(token: caller.Token);
        try
        {
            await fixture.WaitForFileAsync("entered-" + stage, start);
            fixture.Write("finish");
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => start.WaitAsync(FixtureWatchdog));
            StringAssert.Contains(error.Message, "code 0");
            fixture.AssertStopped();
        }
        finally
        {
            await CancelAndObserveAsync(caller, start);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(307)]
    public async Task RealHealthAuthenticationAndRedirectErrorsDoNotRetry(int status)
    {
        await using StartupFixture fixture = new();
        fixture.Write("status-health", status.ToString());
        HttpRequestException error =
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => fixture.StartAsync().WaitAsync(FixtureWatchdog));
        Assert.AreEqual((HttpStatusCode)status, error.StatusCode);
        Assert.AreEqual(1, fixture.Read("requests").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        fixture.AssertStopped();
    }

    [TestMethod]
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task RealOverallTimeoutIncludesBindingAndReleasesChild()
    {
        await using StartupFixture fixture = new() { Timeout = TimeSpan.FromMilliseconds(500) };
        fixture.Options.Add("fixture-bind-delay", 10000);
        TimeoutException error =
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => fixture.StartAsync().WaitAsync(FixtureWatchdog));
        StringAssert.Contains(error.Message, "health");
        fixture.AssertStopped();
    }

    [TestMethod]
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationOrExitWhileRealChildIsBindingInterruptsTheProbe(bool exit)
    {
        await using StartupFixture fixture = new();
        fixture.Write("hold-bind");
        using CancellationTokenSource caller = new();
        Task<LLamaServer> start = fixture.StartAsync(token: caller.Token);
        try
        {
            await fixture.WaitForFileAsync("entered-bind", start);
            Assert.IsFalse(fixture.Exists("ready"));
            if (exit)
            {
                using System.Diagnostics.Process child = System.Diagnostics.Process.GetProcessById(int.Parse(fixture.Read("pid")));
                child.Kill(entireProcessTree: true);
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => start.WaitAsync(FixtureWatchdog));
            }
            else
            {
                caller.Cancel();
                OperationCanceledException error =
                    await Assert.ThrowsAsync<OperationCanceledException>(() => start.WaitAsync(FixtureWatchdog));
                Assert.AreEqual(caller.Token, error.CancellationToken);
            }

            fixture.AssertStopped();
        }
        finally
        {
            await CancelAndObserveAsync(caller, start);
        }
    }

    [TestMethod]
    [DoNotParallelize]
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
        LLamaServer[] servers = await Task.WhenAll(first.StartAsync(), second.StartAsync(router: true)).WaitAsync(FixtureWatchdog);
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
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task RealReplayedLoadedRefreshLeavesInferenceReadyAndReconnectRestoresIt()
    {
        await using StartupFixture fixture = new();
        LLamaServer server = await fixture.StartAsync().WaitAsync(FixtureWatchdog);
        await fixture.WaitForFileAsync("sse-count");
        ChatCompletionModel model = (ChatCompletionModel)server.Models.Single();
        fixture.Delete("entered-properties");
        fixture.Write("hold-properties");
        fixture.Write("sse-event", """{"event":"status_change","model":"neutral.gguf","data":{"status":"loaded","exit_code":0}}""");
        await fixture.WaitForFileAsync("entered-properties");
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.IsTrue(model.PropertiesInitialized);
        ChatResponse response = await model.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]).WaitAsync(FixtureWatchdog);
        Assert.AreEqual("ready", response.Text);
        fixture.Write("json-properties", """{"total_slots":7}""");
        fixture.Delete("hold-properties");
        await fixture.WaitAsync(() => model.TotalSlots == 7, description: "the refreshed model slot count");
        fixture.Write("sse-disconnect");
        await fixture.WaitAsync(() => fixture.Read("sse-count") == "2" && model.PropertiesInitialized, description: "the second SSE connection and restored model properties");
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.AreEqual(7, model.TotalSlots);
        await server.DisposeAsync();
        fixture.AssertStopped();
    }

    [TestMethod]
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow("embedding", typeof(EmbeddingModel))]
    [DataRow("reranking", typeof(RerankerModel))]
    public async Task PublicSingleModelFactoryRecognizesExplicitKindWithStatuslessNeutralListing(string option, Type expected)
    {
        await using StartupFixture fixture = new();
        fixture.Options.Add(option, true);
        LLamaServer server = await fixture.StartAsync().WaitAsync(FixtureWatchdog);
        Assert.AreEqual(expected, server.Models.Single().GetType());
        Assert.IsTrue(server.Models.Single().PropertiesInitialized);
        await server.DisposeAsync();
        fixture.AssertStopped();
    }

    [TestMethod]
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task HttpsRedirectCannotDowngradeToPlaintext()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServer(host: "127.0.0.1");
        await using StartupFixture fixture = new() { Trust = ServerCertificateTrust.FromSelfSignedCertificate(certificate) };
        fixture.UseCertificate(certificate);
        fixture.Write("status-health", "307");
        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => fixture.StartAsync().WaitAsync(FixtureWatchdog));
        Assert.AreEqual(HttpStatusCode.TemporaryRedirect, error.StatusCode);
        Assert.AreEqual(1, fixture.Read("requests").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        fixture.AssertStopped();
    }

    [TestMethod]
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task RealStartupFailureBeforeTheRequestedMarkerIsPreservedAndDataIsRemoved()
    {
        await using StartupFixture fixture = new();
        fixture.Write("status-health", "401");
        using CancellationTokenSource caller = new();
        Task<LLamaServer> start = fixture.StartAsync(token: caller.Token);
        try
        {
            HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
                fixture.WaitForFileAsync("entered-props", start));
            Assert.AreEqual(HttpStatusCode.Unauthorized, error.StatusCode);
            Assert.AreSame(error, await Assert.ThrowsExactlyAsync<HttpRequestException>(() => start));
            Assert.IsFalse(fixture.Exists("entered-props"));
        }
        finally
        {
            await CancelAndObserveAsync(caller, start);
        }

        fixture.AssertStopped();
        await fixture.DisposeAsync();
        Assert.IsFalse(Directory.Exists(fixture.DataDirectory));
    }

    [TestMethod]
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task StageWatchdogBeforeTheRequestedMarkerCancelsAndObservesPendingStartup()
    {
        await using StartupFixture fixture = new();
        fixture.Write("hold-health");
        using CancellationTokenSource caller = new();
        Task<LLamaServer> start = fixture.StartAsync(token: caller.Token);
        try
        {
            await fixture.WaitForFileAsync("entered-health", start);
            TimeoutException error = await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
                fixture.WaitForFileAsync("entered-props", start, TimeSpan.FromMilliseconds(30)));
            StringAssert.Contains(error.Message, "entered-health");
            StringAssert.Contains(error.Message, "entered-props");
            Assert.IsFalse(start.IsCompleted);
        }
        finally
        {
            await CancelAndObserveAsync(caller, start);
        }

        OperationCanceledException cancellation = await Assert.ThrowsAsync<OperationCanceledException>(() => start);
        Assert.AreEqual(caller.Token, cancellation.CancellationToken);
        fixture.AssertStopped();
        await fixture.DisposeAsync();
        Assert.IsFalse(Directory.Exists(fixture.DataDirectory));
    }

    [TestMethod]
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task FixtureDisposalObservesPendingStartupBeforeRemovingItsData()
    {
        await using StartupFixture fixture = new();
        fixture.Write("hold-health");
        using CancellationTokenSource caller = new();
        Task<LLamaServer> start = fixture.StartAsync(token: caller.Token);
        try
        {
            await fixture.WaitForFileAsync("entered-health", start);
            using System.Diagnostics.Process child = System.Diagnostics.Process.GetProcessById(int.Parse(fixture.Read("pid")));
            Task disposal = fixture.DisposeAsync().AsTask();
            Assert.IsFalse(disposal.IsCompleted);
            Assert.IsTrue(Directory.Exists(fixture.DataDirectory));
            caller.Cancel();
            await disposal.WaitAsync(FixtureWatchdog);
            Assert.IsTrue(start.IsCompleted);
            Assert.IsTrue(child.HasExited);
            Assert.IsFalse(Directory.Exists(fixture.DataDirectory));
        }
        finally
        {
            await CancelAndObserveAsync(caller, start);
        }
    }

    private static async Task CancelAndObserveAsync(CancellationTokenSource caller, Task startup)
    {
        await caller.CancelAsync();
        try
        {
            await startup;
        }
        catch (Exception)
        {
            // Cleanup observes the task without replacing the test's primary failure.
        }
    }
}
