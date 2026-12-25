using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ServerProcessFixture;

/// <summary>
/// Provides deterministic process, pipe and loopback server behavior without llama.cpp.
/// </summary>
internal static class Program
{
    internal static string? GetOption(string[] arguments, string name)
    {
        int index = Array.IndexOf(arguments, name);
        return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
    }

    private static async Task<int> Main(string[] args)
    {
        string mode = GetOption(args, "--fixture-mode") ?? "echo";
        string directory = GetOption(args, "--fixture-directory")!;
        Directory.CreateDirectory(directory);
        int code = int.Parse(GetOption(args, "--fixture-exit-code") ?? "0");
        File.WriteAllText(Path.Combine(directory, "pid"), Environment.ProcessId.ToString());
        if (mode == "http")
        {
            return await FixtureHttpServer.RunAsync(args, directory, code);
        }

        if (mode == "echo")
        {
            // Echo tests contain nonsecret arguments only. Never persist credentials supplied by SDK tests.
            List<string> safeArguments = [];
            for (int i = 0; i < args.Length; i++)
            {
                safeArguments.Add(args[i]);
                if (args[i] == "--api-key" && i + 1 < args.Length)
                {
                    safeArguments.Add("redacted");
                    i++;
                }
            }

            string[] names =
            [
                "LLAMA_ARG_MODEL",
                "LLAMA_SERVER_ENDPOINT",
                "LLAMA_SERVER_API_KEY",
                "FIXTURE_UNRELATED"
            ];

            File.WriteAllText(
                Path.Combine(directory, "arguments.json"),
                JsonSerializer.Serialize(safeArguments));
            
            File.WriteAllText(
                Path.Combine(directory, "environment.json"),
                JsonSerializer.Serialize(
                    names.ToDictionary(name => name, name => Environment.GetEnvironmentVariable(name) is not null)));
            
            File.WriteAllText(
                Path.Combine(directory, "stdin"),
                (Console.Read() == -1).ToString());

            return code;
        }

        if (mode == "burst")
        {
            await Task.WhenAll(
                Task.Run(() => BurstAsync(Console.OpenStandardOutput())),
                Task.Run(() => BurstAsync(Console.OpenStandardError())));
            File.WriteAllText(Path.Combine(directory, "progress"), "complete");
            return code;
        }

        if (mode == "full")
        {
            await Task.WhenAll(
                Task.Run(() => FullAsync(Console.OpenStandardOutput(), directory)),
                Task.Run(() => FullAsync(Console.OpenStandardError(), directory)));
            return code;
        }

        if (mode == "streaming")
        {
            using CancellationTokenSource streamingDeadline = new(TimeSpan.FromSeconds(30));
            await Task.WhenAll(
                Task.Run(() => StreamAsync(Console.OpenStandardOutput(), directory, streamingDeadline.Token)),
                Task.Run(() => StreamAsync(Console.OpenStandardError(), directory, streamingDeadline.Token)));
            return code;
        }

        if (mode == "one-eof")
        {
            await WriteAsync(Console.OpenStandardOutput(), "closed\n");
            if (OperatingSystem.IsWindows())
            {
                CloseHandle(GetStdHandle(-11));
            }
            else
            {
                Close(1);
            }

            File.WriteAllText(Path.Combine(directory, "ready"), "ready");
            await WaitForFileAsync(Path.Combine(directory, "continue"));
            await WriteAsync(Console.OpenStandardError(), "continued\n");
            return code;
        }

        if (mode == "exit")
        {
            return code;
        }

        Process? worker = null;
        if (mode is "tree" or "early-worker")
        {
            string workerDirectory = Path.Combine(directory, "worker");
            ProcessStartInfo startInfo = new(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (string argument in new[] { "--fixture-mode", "worker", "--fixture-directory", workerDirectory })
            {
                startInfo.ArgumentList.Add(argument);
            }

            worker = Process.Start(startInfo)!;
            await WaitForFileAsync(Path.Combine(workerDirectory, "ready"));
            File.WriteAllText(Path.Combine(directory, "worker-pid"), worker.Id.ToString());
        }

        TaskCompletionSource signaled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using PosixSignalRegistration? registration = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                File.WriteAllText(Path.Combine(directory, "signaled"), "received");
                if (mode != "ignore")
                {
                    signaled.TrySetResult();
                }
            });
        File.WriteAllText(Path.Combine(directory, "ready"), "ready");
        if (mode == "early-worker")
        {
            worker?.Dispose();
            return code;
        }

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(45));
        Task release = WaitForFileAsync(Path.Combine(directory, "finish"), deadline.Token);
        try
        {
            await Task.WhenAny(release, signaled.Task).WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            deadline.Cancel();
            try
            {
                await release;
            }
            catch (OperationCanceledException)
            {
            }

            if (worker is not null)
            {
                if (!worker.HasExited)
                {
                    worker.Kill(entireProcessTree: true);
                }

                await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                worker.Dispose();
            }
        }

        return code;
    }

    private static async Task BurstAsync(Stream stream)
    {
        await WriteAsync(stream, "startup\n");
        for (int i = 0; i < 6000; i++)
        {
            await WriteAsync(stream, $"runtime-{i:D5}-fixture-output-secret-{new string('x', 256)}\n");
        }

        await WriteAsync(stream, "final\n");
    }

    private static async Task StreamAsync(Stream stream, string directory, CancellationToken cancellationToken)
    {
        int count = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WriteAsync(stream, $"stream-{count++}-{new string('x', 256)}\n");
                if (count == 400)
                {
                    File.WriteAllText(Path.Combine(directory, "streaming"), "ready");
                }

                await Task.Delay(1, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task FullAsync(Stream stream, string directory)
    {
        await WriteAsync(stream, "startup\r\n");
        await WaitForFileAsync(Path.Combine(directory, "continue"));
        await WriteAsync(stream, "\r\nruntime\ncr\rsplit\r");
        await WriteAsync(stream, "\n");

        // Separate byte writes exercise incremental UTF-8 decoding as well as split delimiters.
        foreach (byte value in Encoding.UTF8.GetBytes("unicode-界😀\n"))
        {
            await stream.WriteAsync(new[] { value });
        }

        await WriteAsync(stream, new string('a', 16383) + "😀" + new string('b', 16384) + "\n");
        await WriteAsync(stream, new string('c', 16384) + "\nfinal");
    }

    private static async Task WriteAsync(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text));
        await stream.FlushAsync();
    }

    private static async Task WaitForFileAsync(string path, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!File.Exists(path))
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int descriptor);
}