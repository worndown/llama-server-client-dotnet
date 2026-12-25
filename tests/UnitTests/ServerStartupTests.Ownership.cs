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
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.StartAsync().WaitAsync(Watchdog));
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
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task BindRaceWinnerReceivesNoHttpBytesAndOwnedChildIsRolledBack()
    {
        await using StartupFixture fixture = new();
        fixture.Options.Add("fixture-bind-delay", 10000);
        await using UnrelatedListener unrelated = new(fixture.Port);
        OwnedServerProcess? child = null;
        Task<LLamaServer> start = LLamaServer.StartAsync(fixture.Parameters(), new ServerStartupTestHooks
        {
            CheckBind = spec =>
            {
                OwnedServerTransport.CheckBind(spec);
                unrelated.Start();
            },
            CreateProcess = async spec => child = await OwnedServerProcess.StartAsync(spec)
        });
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => start.WaitAsync(Watchdog));
        StringAssert.Contains(error.Message, "peer");
        Assert.IsNotNull(child);
        Assert.IsFalse(child.IsAlive);
        fixture.AssertStopped();
        Assert.AreEqual(0, unrelated.BytesReceived);
        Assert.IsFalse(unrelated.Stopped);
    }

    [TestMethod]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    public async Task LaterReplacementReceivesNoCredentialsFromHealthOrSseReconnect()
    {
        await using StartupFixture fixture = new();
        LLamaServer server = await fixture.StartAsync().WaitAsync(Watchdog);
        await fixture.WaitForFileAsync("sse-count");
        fixture.Write("stop-listening");
        await fixture.WaitForFileAsync("listener-stopped");
        await using UnrelatedListener unrelated = new(fixture.Port, reuseAddress: true);
        unrelated.Start();
        fixture.Write("sse-disconnect");
        CheckHealthResult health = await server.CheckHealthAsync().WaitAsync(Watchdog);
        Assert.IsFalse(health.Success);
        await fixture.WaitAsync(() => server.Models.Single().Status == ModelStatus.Unknown);
        await fixture.WaitAsync(() => server.EventFailure is not null);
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
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.StartAsync().WaitAsync(Watchdog));
        Assert.IsFalse(fixture.Exists("pid"));
    }
}
