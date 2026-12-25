using LLamaServerClient;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;
using LLamaServerClient.Server.Process;

namespace UnitTests;

public sealed partial class ServerStartupTests
{
    [TestMethod]
    public async Task ExistingHealthyListenerIsNeverAdoptedContactedOrStopped()
    {
        await using StartupFixture fixture = new();
        await using UnrelatedListener unrelated = new(fixture.Port);
        unrelated.Start();
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.StartAsync().WaitAsync(FixtureWatchdog));
        StringAssert.Contains(error.Message, "bind");
        Assert.IsFalse(fixture.Exists("pid"));
        Assert.AreEqual(0, unrelated.BytesReceived);
        Assert.IsFalse(unrelated.Stopped);

        // The independent listener still answers a request from its own caller after the failed launch.
        using HttpClient caller = new(new SocketsHttpHandler { UseProxy = false });
        string response = await caller.GetStringAsync($"http://127.0.0.1:{fixture.Port}/health");
        Assert.AreEqual("""{"status":"ok"}""", response);
    }

    [TestMethod]
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task BindRaceWinnerReceivesNoHttpBytesAndOwnedChildIsRolledBack()
    {
        await using StartupFixture fixture = new();
        fixture.Write("hold-bind");
        await using UnrelatedListener unrelated = new(fixture.Port);
        OwnedServerProcess? child = null;
        using CancellationTokenSource caller = new();
        Task<LLamaServer> start = fixture.StartAsync(token: caller.Token, hooks: new ServerStartupTestHooks
        {
            CheckBind = OwnedServerTransport.CheckBind,
            CreateProcess = async spec =>
            {
                child = await OwnedServerProcess.StartAsync(spec);
                await fixture.WaitForFileAsync("entered-bind", child.Exit);
                unrelated.Start();
                return child;
            }
        });
        try
        {
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.WaitForFileAsync("ready", start));
            StringAssert.Contains(error.Message, "peer");
            StringAssert.Contains((string)error.Data[nameof(StartupFixture)]!, fixture.Port.ToString());
            Assert.IsNotNull(child);
            Assert.IsFalse(child.IsAlive);
            fixture.AssertStopped();
            Assert.AreEqual(0, unrelated.BytesReceived);
            Assert.IsFalse(unrelated.Stopped);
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
    public async Task LaterReplacementReceivesNoCredentialsFromHealthOrSseReconnect()
    {
        await using StartupFixture fixture = new();
        LLamaServer server = await fixture.StartAsync().WaitAsync(FixtureWatchdog);
        await fixture.WaitForFileAsync("sse-count");
        fixture.Write("stop-listening");
        await fixture.WaitForFileAsync("listener-stopped");
        await using UnrelatedListener unrelated = new(fixture.Port, reuseAddress: true);
        unrelated.Start();
        fixture.Write("sse-disconnect");
        CheckHealthResult health = await server.CheckHealthAsync().WaitAsync(FixtureWatchdog);
        Assert.IsFalse(health.Success);
        await fixture.WaitAsync(() => server.Models.Single().Status == ModelStatus.Unknown, description: "unknown model status after listener replacement");
        await fixture.WaitAsync(() => server.EventFailure is not null, description: "the event ownership failure after listener replacement");
        Assert.AreEqual(0, unrelated.BytesReceived);
        Assert.IsFalse(unrelated.Stopped);
        await server.DisposeAsync();
        fixture.AssertStopped();
        Assert.IsFalse(unrelated.Stopped);
    }

    [TestMethod]
    public async Task NonlocalBindAddressFailsBeforeSpawning()
    {
        await using StartupFixture fixture = new() { Host = "192.0.2.1" };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.StartAsync().WaitAsync(FixtureWatchdog));
        Assert.IsFalse(fixture.Exists("pid"));
    }
}
