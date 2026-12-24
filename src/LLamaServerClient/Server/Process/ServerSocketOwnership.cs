using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;

namespace LLamaServerClient.Server.Process;

/// <summary>
/// Reads OS socket ownership under normal user permissions, never relying on child output or a health response.
/// </summary>
internal sealed class ServerSocketOwnership : IServerSocketOwnership
{
    public async Task VerifyAsync(IServerProcess process, IPEndPoint local, IPEndPoint remote, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            throw new ServerOwnershipException("Owned server socket verification is supported on Windows and Linux; ownership cannot be established on this platform.");
        }

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(1));
        using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            while (true)
            {
                attempt.Token.ThrowIfCancellationRequested();
                if (!process.IsAlive)
                {
                    throw new ServerOwnershipException($"Owned child exited during socket verification at {remote}.");
                }

                if (OperatingSystem.IsWindows())
                {
                    int? owner = FindWindowsOwner(remote, local);
                    if (owner == process.ChildId)
                    {
                        return;
                    }

                    if (owner is not null)
                    {
                        throw new ServerOwnershipException($"The peer at {remote} belongs to another process during socket verification.");
                    }
                }
                else if (HasLinuxSocket(process.ChildId, remote, local))
                {
                    return;
                }

                // connect() can finish before accept(). Wait only within the request and verification budgets.
                await Task.Delay(10, attempt.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ServerOwnershipException($"The peer at {remote} could not be verified as an accepted socket of the owned child.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw new ServerOwnershipException($"Socket ownership information is unavailable at {remote} ({error.GetType().Name}).");
        }
    }

    internal static bool MatchesLinuxRecord(string[] fields, HashSet<string> inodes, IPEndPoint local, IPEndPoint remote)
        => fields.Length >= 10 && inodes.Contains(fields[9]) &&
           SameEndpoint(ParseLinuxEndpoint(fields[1]), local) && SameEndpoint(ParseLinuxEndpoint(fields[2]), remote);

    internal static IPEndPoint ParseLinuxEndpoint(string text)
    {
        string[] parts = text.Split(':');
        byte[] address = Convert.FromHexString(parts[0]);
        if (BitConverter.IsLittleEndian)
        {
            for (int i = 0; i < address.Length; i += 4)
            {
                Array.Reverse(address, i, 4);
            }
        }

        return new IPEndPoint(new IPAddress(address), int.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    private static bool SameEndpoint(IPEndPoint first, IPEndPoint second)
        => first.Port == second.Port && first.Address.MapToIPv6().Equals(second.Address.MapToIPv6());

    private static int? FindWindowsOwner(IPEndPoint local, IPEndPoint remote)
    {
        foreach (int family in new[] { 2, 23 })
        {
            uint size = 0;
            uint result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 5, 0);
            if (result != 122 && result != 0)
            {
                throw new Win32Exception((int)result);
            }

            IntPtr buffer = Marshal.AllocHGlobal(checked((int)size));
            try
            {
                result = GetExtendedTcpTable(buffer, ref size, false, family, 5, 0);
                if (result == 122)
                {
                    continue;
                } // A growing table is retried by the bounded outer loop.

                if (result != 0)
                {
                    throw new Win32Exception((int)result);
                }

                byte[] bytes = new byte[size];
                Marshal.Copy(buffer, bytes, 0, bytes.Length);
                int count = BitConverter.ToInt32(bytes, 0);
                int stride = family == 2 ? 24 : 56;
                for (int i = 0; i < count; i++)
                {
                    int row = 4 + i * stride;
                    IPEndPoint rowLocal = family == 2
                        ? new IPEndPoint(new IPAddress(bytes.AsSpan(row + 4, 4)), BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(row + 8)))
                        : new IPEndPoint(new IPAddress(bytes.AsSpan(row, 16), BitConverter.ToUInt32(bytes, row + 16)),
                            BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(row + 20)));
                    IPEndPoint rowRemote = family == 2
                        ? new IPEndPoint(new IPAddress(bytes.AsSpan(row + 12, 4)), BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(row + 16)))
                        : new IPEndPoint(new IPAddress(bytes.AsSpan(row + 24, 16), BitConverter.ToUInt32(bytes, row + 40)),
                            BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(row + 44)));
                    if (SameEndpoint(local, rowLocal) && SameEndpoint(remote, rowRemote))
                    {
                        return BitConverter.ToInt32(bytes, row + (family == 2 ? 20 : 52));
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return null;
    }

    private static bool HasLinuxSocket(int childId, IPEndPoint local, IPEndPoint remote)
    {
        HashSet<string> inodes = new(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFiles($"/proc/{childId}/fd"))
        {
            string? target;
            try
            {
                target = new FileInfo(path).LinkTarget;
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            if (target is not null && target.StartsWith("socket:[", StringComparison.Ordinal) && target.EndsWith(']'))
            {
                inodes.Add(target[8..^1]);
            }
        }

        foreach (string name in new[] { "tcp", "tcp6" })
        {
            string path = $"/proc/{childId}/net/{name}";
            if (!File.Exists(path))
            {
                continue;
            }

            foreach (string line in File.ReadLines(path).Skip(1))
            {
                string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (MatchesLinuxRecord(fields, inodes, local, remote))
                {
                    return true;
                }
            }
        }

        return false;
    }

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref uint size, [MarshalAs(UnmanagedType.Bool)] bool order,
        int addressFamily, int tableClass, uint reserved);
}