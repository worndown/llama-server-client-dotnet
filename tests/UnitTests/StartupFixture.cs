using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;

namespace UnitTests;

/// <summary>
/// Launches the shared staged apphost with isolated data without changing PATH or the application directory.
/// </summary>
internal sealed class StartupFixture : IAsyncDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("LLamaServerClient-start-");
    private LLamaServer? server;
    private Task<LLamaServer>? startup;

    internal StartupFixture()
    {
        this.Write("neutral.gguf", "fixture");
        this.Write("presets.ini", "fixture");
    }

    internal string LauncherDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "ServerProcessFixture", "launcher");
    internal string ExecutablePath => Path.Combine(this.LauncherDirectory, OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server");
    internal string DataDirectory => this.directory.FullName;
    internal int Port { get; set; } = FreePort();
    internal string Host { get; set; } = "127.0.0.1";
    internal string? TlsServerName { get; set; }
    internal ServerCertificateTrust? Trust { get; set; }
    internal TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
    internal Dictionary<string, object> Options { get; } = [];

    public async ValueTask DisposeAsync()
    {
        if (this.startup is not null)
        {
            try
            {
                await this.startup;
            }
            catch (Exception)
            {
                // Observe failed startup and its rollback before removing files it could still write.
                // The test or its stage wait reports the original startup outcome.
            }
        }

        Exception? cleanupFailure = null;
        if (this.server is not null)
        {
            try
            {
                await this.server.DisposeAsync();
            }
            catch (Exception error)
            {
                cleanupFailure = error;
            }
        }

        if (this.Exists("pid"))
        {
            try
            {
                using Process process = Process.GetProcessById(int.Parse(this.Read("pid")));
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (ArgumentException)
            {
            }
            catch (Exception error)
            {
                cleanupFailure = cleanupFailure is null ? error : new AggregateException(cleanupFailure, error);
            }
        }

        if (cleanupFailure is not null)
        {
            ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }

        await FixtureDirectoryCleanup.DeleteAsync(this.directory);
    }

    internal static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static void RequireWildcardNetworkBinding()
    {
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("LLAMA_SERVER_TEST_WILDCARD_BIND") != "1")
        {
            Assert.Inconclusive("Wildcard listeners on Windows require LLAMA_SERVER_TEST_WILDCARD_BIND=1 and a scoped firewall rule for the staged launcher.");
        }
    }

    internal string GetPath(string name) => Path.Combine(this.directory.FullName, name);
    internal void Write(string name, string value = "ready") => File.WriteAllText(this.GetPath(name), value);

    internal string Read(string name)
    {
        using FileStream file = new(this.GetPath(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(file);
        return reader.ReadToEnd();
    }

    internal bool Exists(string name) => File.Exists(this.GetPath(name));
    internal void Delete(string name) => File.Delete(this.GetPath(name));

    internal void UseCertificate(X509Certificate2 certificate)
    {
        this.Write("certificate.pem", certificate.ExportCertificatePem());
        using RSA key = certificate.GetRSAPrivateKey()!;
        this.Write("key.pem", key.ExportPkcs8PrivateKeyPem());
    }

    internal ServerParameters Parameters(bool router = false)
    {
        ServerParameters parameters = router
            ? new RouterParameters
            {
                Path = this.LauncherDirectory, ModelsPreset = this.GetPath("presets.ini"), Host = this.Host, Port = this.Port,
                StartupTimeout = this.Timeout, ApiKey = "fixture-key", TlsServerName = this.TlsServerName, ServerTrust = this.Trust,
                SslCertFile = this.Exists("certificate.pem") ? this.GetPath("certificate.pem") : null,
                SslKeyFile = this.Exists("key.pem") ? this.GetPath("key.pem") : null
            }
            : new ModelParameters
            {
                Path = this.LauncherDirectory, Model = this.GetPath("neutral.gguf"), Host = this.Host, Port = this.Port,
                StartupTimeout = this.Timeout, ApiKey = "fixture-key", TlsServerName = this.TlsServerName, ServerTrust = this.Trust,
                SslCertFile = this.Exists("certificate.pem") ? this.GetPath("certificate.pem") : null,
                SslKeyFile = this.Exists("key.pem") ? this.GetPath("key.pem") : null
            };
        parameters.AdditionalProperties.Add("fixture-mode", "http");
        parameters.AdditionalProperties.Add("fixture-directory", this.directory.FullName);
        foreach (KeyValuePair<string, object> option in this.Options)
        {
            parameters.AdditionalProperties.Add(option.Key, option.Value);
        }

        return parameters;
    }

    internal Task<LLamaServer> StartAsync(bool router = false, CancellationToken token = default, ServerStartupTestHooks? hooks = null)
        => this.startup = this.StartCoreAsync(router, token, hooks);

    private async Task<LLamaServer> StartCoreAsync(bool router, CancellationToken token, ServerStartupTestHooks? hooks)
    {
        ServerParameters parameters = this.Parameters(router);
        if (hooks is not null)
        {
            return this.server = await LLamaServer.StartAsync(parameters, hooks, token);
        }

        return this.server = parameters is ModelParameters model
            ? await LLamaServer.StartAsync(model, token)
            : await LLamaServer.StartAsync((RouterParameters)parameters, token);
    }

    internal async Task WaitAsync(Func<bool> predicate, TimeSpan? timeout = null, string description = "fixture predicate")
    {
        TimeSpan budget = timeout ?? TimeSpan.FromSeconds(60);
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!predicate())
        {
            if (elapsed.Elapsed >= budget)
            {
                throw new TimeoutException($"Timed out after {budget} waiting for {description}; {this.Context(this.startup)}");
            }

            await Task.Delay(10);
        }
    }

    internal Task WaitForFileAsync(string name, TimeSpan? timeout = null)
        => this.WaitAsync(() => this.Exists(name), timeout, $"fixture file '{name}'");

    internal async Task WaitForFileAsync(string name, Task startup, TimeSpan? timeout = null)
    {
        TimeSpan budget = timeout ?? TimeSpan.FromSeconds(60);
        Stopwatch elapsed = Stopwatch.StartNew();
        while (true)
        {
            if (startup.IsCompleted)
            {
                // Await the task itself to retain its original exception and cancellation token.
                try
                {
                    await startup;
                }
                catch (Exception error)
                {
                    string context = $"Waiting for fixture file '{name}'; {this.Context(startup)}";
                    error.Data[nameof(StartupFixture)] = context;
                    Console.WriteLine(context);
                    throw;
                }
                if (!this.Exists(name))
                {
                    throw new InvalidOperationException($"Startup succeeded before fixture file '{name}' was reached; {this.Context(startup)}");
                }
            }

            if (this.Exists(name))
            {
                return;
            }

            if (elapsed.Elapsed >= budget)
            {
                throw new TimeoutException($"Timed out after {budget} waiting for fixture file '{name}' during startup; {this.Context(startup)}");
            }

            await Task.WhenAny(startup, Task.Delay(10));
        }
    }

    private string Context(Task? startup)
    {
        string pid = "unavailable";
        string[] markers = [];
        try
        {
            if (this.Exists("pid"))
            {
                pid = this.Read("pid").Trim();
            }

            if (Directory.Exists(this.DataDirectory))
            {
                markers = Directory.GetFiles(this.DataDirectory, "entered-*")
                    .Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal).ToArray();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Diagnostic reads must not replace the wait's outcome.
        }

        return $"port {this.Port}; startup task status {startup?.Status.ToString() ?? "not started"}; PID {pid}; observed entered-* markers [{string.Join(", ", markers)}].";
    }

    internal void AssertStopped()
    {
        if (!this.Exists("pid"))
        {
            return;
        }

        int pid = int.Parse(this.Read("pid"));
        try
        {
            using Process process = Process.GetProcessById(pid);
            Assert.IsTrue(process.HasExited, $"Fixture child {pid} is still alive.");
        }
        catch (ArgumentException)
        {
        }
    }
}
