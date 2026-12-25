using System.Net;
using System.Net.Sockets;
using LLamaServerClient.Server.Launch;
using LLamaServerClient.Server.Process;

namespace UnitTests;

[TestClass]
public sealed class ServerSocketOwnershipTests
{
    [TestMethod]
    [DataRow("0100007F:F5A8", "127.0.0.1", 62888)]
    [DataRow("00000000000000000000000001000000:F5A8", "::1", 62888)]
    [DataRow("0000000000000000FFFF00000100007F:C001", "::ffff:127.0.0.1", 49153)]
    public void LinuxEndpointRecordsRetainAddressAndNetworkPort(string record, string address, int port)
    {
        if (!BitConverter.IsLittleEndian)
        {
            Assert.Inconclusive("These fixtures use little-endian proc records.");
        }

        Assert.AreEqual(new IPEndPoint(IPAddress.Parse(address), port), ServerSocketOwnership.ParseLinuxEndpoint(record));
    }

    [TestMethod]
    public void LinuxOwnershipRequiresChildDescriptorAndBothAcceptedEndpoints()
    {
        string[] fields = "0: 0100007F:F5A8 0100007F:C001 01 0 0 0 0 0 1234".Split(' ');
        IPEndPoint local = new(IPAddress.Loopback, 62888), remote = new(IPAddress.Loopback, 49153);
        Assert.IsTrue(ServerSocketOwnership.MatchesLinuxRecord(fields, ["1234"], local, remote));
        Assert.IsFalse(ServerSocketOwnership.MatchesLinuxRecord(fields, ["4321"], local, remote));
        Assert.IsFalse(ServerSocketOwnership.MatchesLinuxRecord(fields, ["1234"], remote, local));
        Assert.IsFalse(ServerSocketOwnership.MatchesLinuxRecord(fields, ["1234"], local, new IPEndPoint(IPAddress.Loopback, 49154)));
        Assert.IsTrue(ServerSocketOwnership.MatchesLinuxRecord(fields, ["1234"],
            new IPEndPoint(IPAddress.Loopback.MapToIPv6(), 62888), remote));
    }

    [TestMethod]
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [DataRow("127.0.0.1")]
    [DataRow("::1")]
    public Task RealFixtureSocketIsVerifiedBeforeSendingAnyHttpBytes(string host)
        => AssertFixtureSocketOwnershipAsync(host);

    [TestMethod]
    [DoNotParallelize]
    [TestCategory("WindowsLinuxOwnedStartup")]
    [TestCategory("ServerProcessFixture")]
    [TestCategory("WildcardNetworkBinding")]
    [DataRow("0.0.0.0")]
    [DataRow("::")]
    public Task RealWildcardFixtureSocketIsVerifiedBeforeSendingAnyHttpBytes(string host)
    {
        StartupFixture.RequireWildcardNetworkBinding();
        return AssertFixtureSocketOwnershipAsync(host);
    }

    private static async Task AssertFixtureSocketOwnershipAsync(string host)
    {
        if (host.Contains(':') && !Socket.OSSupportsIPv6)
        {
            Assert.Inconclusive("IPv6 is unavailable.");
        }

        await using StartupFixture fixture = new() { Host = host };
        ServerLaunchSpec spec = ServerLaunchSpecBuilder.Build(fixture.Parameters());
        OwnedServerTransport.CheckBind(spec);
        OwnedServerProcess child = await OwnedServerProcess.StartAsync(spec);
        try
        {
            await fixture.WaitForFileAsync("ready");
            using Socket socket = new(spec.ConnectionAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(spec.ConnectionAddress, spec.Port);
            await new ServerSocketOwnership().VerifyAsync(child, (IPEndPoint)socket.LocalEndPoint!,
                (IPEndPoint)socket.RemoteEndPoint!, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(fixture.Exists("requests"));
        }
        finally
        {
            await child.StopAsync(rollback: true);
        }

        fixture.AssertStopped();
    }
}
