using System.Net;
using System.Net.Sockets;
using LLamaServerClient.Server.Launch;
using LLamaServerClient.Transport;

namespace LLamaServerClient.Server.Process;

/// <summary>
/// Restricts every newly opened connection to the retained child's verified local socket.
/// </summary>
internal static class OwnedServerTransport
{
    internal static void CheckBind(ServerLaunchSpec spec)
    {
        using Socket socket = new(spec.BindAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        socket.ExclusiveAddressUse = true;
        if (spec.BindAddress.AddressFamily == AddressFamily.InterNetworkV6)
        {
            socket.DualMode = spec.BindAddress.IsIPv4MappedToIPv6 || spec.BindAddress.Equals(IPAddress.IPv6Any);
        }

        try
        {
            socket.Bind(new IPEndPoint(spec.BindAddress, spec.Port));
        }
        catch (SocketException error)
        {
            throw new InvalidOperationException($"Cannot bind the requested local endpoint during startup at {spec.BaseUri} ({error.SocketErrorCode}).", error);
        }
    }

    internal static RestClient Create(ServerLaunchSpec spec, IServerProcess process,
        IServerSocketOwnership? ownership = null)
    {
        ownership ??= new ServerSocketOwnership();
        SocketsHttpHandler handler = new() { UseProxy = false, AllowAutoRedirect = false };
        handler.ConnectCallback = async (context, token) =>
        {
            if (!string.Equals(context.DnsEndPoint.Host.Trim('[', ']'), spec.BaseUri.IdnHost.Trim('[', ']'), StringComparison.OrdinalIgnoreCase) ||
                context.DnsEndPoint.Port != spec.Port)
            {
                throw new ServerOwnershipException($"Unexpected connection authority at {spec.BaseUri}.");
            }

            Socket socket = new(spec.ConnectionAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            if (spec.ConnectionAddress.IsIPv4MappedToIPv6)
            {
                socket.DualMode = true;
            }

            try
            {
                if (!process.IsAlive)
                {
                    throw new ServerOwnershipException($"Owned child is no longer alive at {spec.BaseUri}.");
                }

                await socket.ConnectAsync(new IPEndPoint(spec.ConnectionAddress, spec.Port), token).ConfigureAwait(false);
                await ownership.VerifyAsync(process, (IPEndPoint)socket.LocalEndPoint!, (IPEndPoint)socket.RemoteEndPoint!, token)
                    .ConfigureAwait(false);
                if (!process.IsAlive)
                {
                    throw new ServerOwnershipException($"Owned child exited while verifying the peer at {spec.BaseUri}.");
                }

                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
        return RestClient.CreateOwned(spec.BaseUri, spec.ApiKey, spec.ServerTrust, handler);
    }
}

/// <summary>
/// Identifies ownership failures even when HttpClient wraps a connection callback exception.
/// </summary>
internal sealed class ServerOwnershipException(string message) : InvalidOperationException(message);

/// <summary>
/// Verifies both endpoints of the accepted server socket before HTTP or TLS writes can begin.
/// </summary>
internal interface IServerSocketOwnership
{
    Task VerifyAsync(IServerProcess process, IPEndPoint local, IPEndPoint remote, CancellationToken cancellationToken);
}