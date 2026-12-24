using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LLamaServerClient.Server.Process;

/// <summary>
/// Retains a Linux process descriptor so a graceful signal cannot target a reused process ID.
/// </summary>
internal sealed class ServerProcessSignal : IDisposable
{
    private readonly SafeFileHandle descriptor;

    private ServerProcessSignal(SafeFileHandle descriptor) => this.descriptor = descriptor;

    public void Dispose() => this.descriptor.Dispose();

    internal static ServerProcessSignal? TryAcquire(System.Diagnostics.Process process)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            if (process.HasExited)
            {
                return null;
            }

            int fd = Open(process.Id, 0);
            if (fd < 0)
            {
                return null;
            }

            SafeFileHandle descriptor = new((IntPtr)fd, ownsHandle: true);

            // The retained Process wait state identifies this launch. Reject a descriptor acquired
            // after that child exited, even if the numeric ID has since been reused.
            try
            {
                if (!process.HasExited)
                {
                    return new ServerProcessSignal(descriptor);
                }
            }
            catch
            {
                descriptor.Dispose();
                throw;
            }

            descriptor.Dispose();
        }
        catch (EntryPointNotFoundException)
        {
        }
        catch (DllNotFoundException)
        {
        }

        return null;
    }

    internal bool TryTerminate()
    {
        try
        {
            return Send(this.descriptor, 15, IntPtr.Zero, 0) == 0;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "pidfd_open", SetLastError = true)]
    private static extern int Open(int pid, uint flags);

    [DllImport("libc", EntryPoint = "pidfd_send_signal", SetLastError = true)]
    private static extern int Send(SafeFileHandle descriptor, int signal, IntPtr information, uint flags);
}