using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LLamaServerClient.Server;

namespace UnitTests;

/// <summary>
/// Launches the shared staged apphost with isolated data without changing PATH or the application directory.
/// </summary>
internal sealed class StartupFixture : IAsyncDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("LLamaServerClient-start-");
    private LLamaServer? server;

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
    internal TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
    internal Dictionary<string, object> Options { get; } = [];

    public async ValueTask DisposeAsync()
    {
        if (!Directory.Exists(this.DataDirectory))
        {
            return;
        }

        if (this.server is not null)
        {
            await this.server.DisposeAsync();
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
        }

        using CancellationTokenSource deletion = new(TimeSpan.FromSeconds(5));
        while (true)
        {
            try
            {
                this.directory.Delete(recursive: true);
                break;
            }
            catch (Exception error) when (!deletion.IsCancellationRequested && error is IOException or UnauthorizedAccessException)
            {
                // Windows can briefly retain file handles after process exit has been confirmed.
                await Task.Delay(10);
            }
        }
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

    internal async Task<LLamaServer> StartAsync(bool router = false, CancellationToken token = default)
    {
        ServerParameters parameters = this.Parameters(router);
        return this.server = parameters is ModelParameters model
            ? await LLamaServer.StartAsync(model, token)
            : await LLamaServer.StartAsync((RouterParameters)parameters, token);
    }

    internal async Task WaitAsync(Func<bool> predicate)
    {
        using CancellationTokenSource watchdog = new(TimeSpan.FromSeconds(10));
        while (!predicate())
        {
            await Task.Delay(10, watchdog.Token);
        }
    }

    internal Task WaitForFileAsync(string name) => this.WaitAsync(() => this.Exists(name));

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
