using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Server;
using LLamaServerClient.Transport;
using UnitTests;

namespace IntegrationTests;

[TestClass]
[TestCategory("ServerStartLive")]
[DoNotParallelize]
public sealed class OwnedServerTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ModelAndRouterSupportInferenceAuthenticationAndAttachedObservers(bool router, bool https)
    {
        await using OwnedServerRun run = new(this.TestContext);
        run.Initialize();
        if (https)
        {
            run.UseCertificate(authority: !router);
        }

        await using LLamaServer server = await run.StartAsync(run.Parameters(router));
        Assert.AreEqual(router, server.RouterMode);
        Assert.AreEqual(https ? "https" : "http", server.BaseUri.Scheme);
        Assert.AreEqual(https ? "localhost" : "127.0.0.1", server.BaseUri.Host);
        Assert.AreEqual(run.Port, server.BaseUri.Port);
        if (!router)
        {
            Assert.HasCount(1, server.Models);
        }
        else
        {
            using RestClient props = Client(run, server);
            Response<JsonElement> response = await props.SendWithResponseAsync<JsonElement>(HttpMethod.Get, "props", cancellationToken: run.Token);
            Assert.AreEqual(1, response.Value.GetProperty("max_instances").GetInt32());
            Assert.AreEqual(ModelStatus.Unloaded, server.Models.Single(m => m.Id == run.ModelId).Status);
        }

        ChatCompletionModel model = await run.LoadAsync(server);

        // Single-model inference is the first action after obtaining the ready model: no polling, sleep or manual load.
        await run.InferAsync(model);
        AssertSettings(model, router ? 2048 : 4096, router ? 0.25f : 0.7f, router ? 17 : null);
        Assert.IsTrue((await server.CheckHealthAsync(run.Token)).Success);
        Assert.IsTrue(await OwnedServerRun.WaitAsync(() => run.OutputCount > 0, TimeSpan.FromSeconds(5)), "Normal verbosity produced no observable startup output.");

        using (RestClient anonymous = new(server.BaseUri, null, serverTrust: run.Connection(server).ServerTrust))
        {
            HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
                anonymous.SendWithResponseAsync<JsonElement>(HttpMethod.Get, "models", cancellationToken: run.Token));
            Assert.AreEqual(HttpStatusCode.Unauthorized, error.StatusCode);
        }

        await using (LLamaServer observer = await LLamaServer.ConnectAsync(run.Connection(server), run.Token))
        {
            Assert.AreEqual(router, observer.RouterMode);
            Assert.IsTrue((await observer.CheckHealthAsync(run.Token)).Success);
            ChatCompletionModel observed = (ChatCompletionModel)observer.Models.Single(m => m.Id == model.Id);
            Assert.IsTrue(observed.PropertiesInitialized);
            await run.InferAsync(observed);
        }

        Assert.IsTrue((await server.CheckHealthAsync(run.Token)).Success, "Disposing an attached observer stopped the owner.");
        if (router)
        {
            await model.UnloadAsync(run.Token);
            Assert.AreEqual(ModelStatus.Unloaded, model.Status);
            await run.LoadAsync(server);
            AssertSettings(model, 2048, 0.25f, 17);
        }

        await server.DisposeAsync();
        await run.AssertStoppedAsync();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RouterOverridesPreserveUnsetSamplingAndStopResidentWorkerBeforeRestart(bool https)
    {
        await using OwnedServerRun run = new(this.TestContext);
        run.Initialize();
        if (https)
        {
            run.UseCertificate(authority: true);
        }

        for (int cycle = 0; cycle < 2; cycle++)
        {
            await using LLamaServer server = await run.StartAsync(run.Parameters(router: true, overrides: true));
            ChatCompletionModel model = await run.LoadAsync(server);
            AssertSettings(model, 4096, 0.7f, 17);
            await run.InferAsync(model);
            if (cycle == 0)
            {
                server.Dispose();
            }

            await server.DisposeAsync();
            await run.AssertStoppedAsync();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LogDisableDoesNotAffectReadiness(bool router)
    {
        await using OwnedServerRun run = new(this.TestContext);
        run.Initialize();
        await using LLamaServer server = await run.StartAsync(run.Parameters(router, quiet: true));
        await run.InferAsync(await run.LoadAsync(server));
        Assert.IsTrue((await server.CheckHealthAsync(run.Token)).Success);
        await server.DisposeAsync();
        await run.AssertStoppedAsync();
    }

    [TestMethod]
    public async Task InvalidGgufPreservesNativeFailureAndReleasesEndpointForRelaunch()
    {
        await using OwnedServerRun run = new(this.TestContext);
        run.Initialize();
        string invalid = run.GetPath("invalid model.gguf");
        File.WriteAllText(invalid, "This is a test-owned invalid GGUF.");
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            run.StartAsync(run.Parameters(router: false, model: invalid)));
        StringAssert.Contains(error.Message, "exited");
        StringAssert.Contains(error.Message, "code");
        await run.AssertStoppedAsync();
        await using LLamaServer server = await run.StartAsync(run.Parameters(router: false));
        await run.InferAsync(await run.LoadAsync(server));
        await server.DisposeAsync();
        await run.AssertStoppedAsync();
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task TlsTrustAndNameFailuresRollBackWithoutPlaintextFallback(bool router, bool wrongName)
    {
        await using OwnedServerRun run = new(this.TestContext);
        run.Initialize();
        run.UseCertificate(authority: false, wrongName, untrusted: !wrongName);
        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => run.StartAsync(run.Parameters(router)));
        Assert.AreEqual(HttpRequestError.SecureConnectionError, error.HttpRequestError);
        Assert.IsNull(error.StatusCode);
        await run.AssertStoppedAsync();
        run.UseCertificate(authority: false);
        await using LLamaServer server = await run.StartAsync(run.Parameters(router));
        Assert.AreEqual("https", server.BaseUri.Scheme);
        await run.InferAsync(await run.LoadAsync(server));
        await server.DisposeAsync();
        await run.AssertStoppedAsync();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConfirmedNonTlsBuildRejectsCertificatePair(bool router)
    {
        await using OwnedServerRun run = new(this.TestContext);
        run.Initialize();
        string? directory = Environment.GetEnvironmentVariable("LLAMA_SERVER_START_NO_TLS_DIR");
        if (string.IsNullOrWhiteSpace(directory))
        {
            Assert.Inconclusive("OMITTED: Set LLAMA_SERVER_START_NO_TLS_DIR to a separately confirmed non-TLS build for rejection coverage.");
        }

        Assert.IsTrue(Directory.Exists(directory), "Configured non-TLS executable directory does not exist.");
        await using (LLamaServer control = await run.StartAsync(run.Parameters(router, executableDirectory: directory)))
        {
            await run.InferAsync(await run.LoadAsync(control));
            await control.DisposeAsync();
        }

        await run.AssertStoppedAsync();
        run.UseCertificate(authority: false);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => run.StartAsync(run.Parameters(router, executableDirectory: directory)));
        Assert.IsTrue(run.OutputContains("built without SSL support"), "The build did not confirm lack of TLS support; native output was withheld.");
        await run.AssertStoppedAsync();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SlowFixtureCancellationAndTimeoutAfterSpawnCompleteRollback(bool timeout)
    {
        await using OwnedServerRun run = new(this.TestContext);
        run.Initialize();
        await using StartupFixture fixture = new() { Port = run.Port, Timeout = timeout ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(20) };
        fixture.Options.Add("fixture-bind-delay", 30000);
        using CancellationTokenSource caller = new();
        Task<LLamaServer> start = run.StartAsync(fixture.Parameters(), caller.Token);
        await run.Spawned.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsFalse(start.IsCompleted, "The fixture did not hold startup after spawn.");
        if (timeout)
        {
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => start);
        }
        else
        {
            caller.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => start);
        }

        await run.AssertStoppedAsync();
        await using LLamaServer server = await run.StartAsync(run.Parameters(router: false));
        await run.InferAsync(await run.LoadAsync(server));
        await server.DisposeAsync();
        await run.AssertStoppedAsync();
    }

    [TestMethod]
    public async Task OccupiedPortAndAttachedClientDisposalLeaveControlServerAndCallerTransportUsable()
    {
        await using OwnedServerRun control = new(this.TestContext);
        control.Initialize();
        await using LLamaServer server = await control.StartAsync(control.Parameters(router: false));
        await using OwnedServerRun candidate = new(this.TestContext);
        candidate.Initialize();
        candidate.Port = control.Port;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => candidate.StartAsync(candidate.Parameters(router: true)));
        Assert.IsFalse(candidate.Spawned.IsCompleted, "Occupied-port rejection spawned a child.");

        using HttpClient http = new() { Timeout = OwnedServerRun.RequestTimeout };
        await using (LLamaServer observer = await LLamaServer.ConnectAsync(server.BaseUri, control.ApiKey, http, control.Token))
        {
            Assert.IsTrue((await observer.CheckHealthAsync(control.Token)).Success);
        }

        using HttpResponseMessage health = await http.GetAsync(new Uri(server.BaseUri, "health"), control.Token);
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        await using (LLamaServer observer = await LLamaServer.ConnectAsync(server.BaseUri, control.ApiKey, cancellationToken: control.Token))
        {
            Assert.IsTrue((await observer.CheckHealthAsync(control.Token)).Success);
        }

        Assert.IsTrue((await server.CheckHealthAsync(control.Token)).Success);
        await control.InferAsync(await control.LoadAsync(server));
        await server.DisposeAsync();
        await control.AssertStoppedAsync();
    }

    [TestMethod]
    public async Task OptionalMatchedProjectorInitializesAdditionalInputModalities()
    {
        await using OwnedServerRun run = new(this.TestContext);
        run.Initialize();
        string? projector = Environment.GetEnvironmentVariable("LLAMA_SERVER_START_PROJECTOR");
        if (string.IsNullOrWhiteSpace(projector))
        {
            Assert.Inconclusive("OMITTED: Set LLAMA_SERVER_START_PROJECTOR to a matching local projector for additional modality coverage.");
        }

        Assert.IsTrue(Path.IsPathFullyQualified(projector!) && File.Exists(projector), "Configured projector must be an existing absolute path.");
        await using LLamaServer server = await run.StartAsync(run.Parameters(router: false, projector: projector));
        ChatCompletionModel model = await run.LoadAsync(server);
        Assert.IsTrue((model.InputModalities & (ModelModalities.Image | ModelModalities.Audio | ModelModalities.Video)) != 0,
            "Matched projector did not advertise an additional input modality.");
        await run.InferAsync(model);
        await server.DisposeAsync();
        await run.AssertStoppedAsync();
    }

    private static RestClient Client(OwnedServerRun run, LLamaServer server)
        => new(server.BaseUri, run.ApiKey, serverTrust: run.Connection(server).ServerTrust);

    private static void AssertSettings(ChatCompletionModel model, int context, float temperature, int? topK)
    {
        Assert.AreEqual(1, model.TotalSlots);
        Assert.AreEqual(context, model.ContextLength);
        Assert.IsNotNull(model.SamplingSettings);
        Assert.AreEqual(temperature, model.SamplingSettings.Temperature, 0.0001f);
        if (topK is { } expected)
        {
            Assert.AreEqual(expected, model.SamplingSettings.TopK);
        }
    }
}