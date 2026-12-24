using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;
using LLamaServerClient.Server.Process;
using Microsoft.Extensions.AI;
using UnitTests;

namespace IntegrationTests;

/// <summary>
/// Owns only this row's launch files and retained process handles. Diagnostics never attach native output.
/// </summary>
internal sealed class OwnedServerRun(TestContext context) : IAsyncDisposable
{
    internal static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(30);
    private readonly DiagnosticListener diagnostics = new();
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("LLamaServerClient live ");
    private readonly ConcurrentQueue<ServerOutputLine> output = new();
    private readonly List<Process> roots = [];
    private readonly List<LLamaServer> servers = [];
    private readonly TaskCompletionSource spawned = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Process> workers = [];
    private readonly CancellationTokenSource workflow = new(TimeSpan.FromMinutes(12));
    private string? certificatePath;
    private string? keyPath;
    private ServerCertificateTrust? trust;
    internal string ModelPath { get; private set; } = "";
    internal string? ExecutableDirectory { get; private set; }
    internal string ModelId { get; } = "local-chat-" + Guid.NewGuid().ToString("N");
    internal string ApiKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    internal int Port { get; set; } = StartupFixture.FreePort();
    internal CancellationToken Token => this.workflow.Token;
    internal Task Spawned => this.spawned.Task;
    internal Process Root => this.roots[^1];
    internal int OutputCount => this.output.Count;

    public async ValueTask DisposeAsync()
    {
        this.workflow.Cancel();
        bool leak = false;
        List<Exception> errors = [];
        try
        {
            foreach (LLamaServer server in this.servers)
            {
                try
                {
                    await server.DisposeAsync().AsTask().WaitAsync(CleanupTimeout);
                }
                catch (Exception error)
                {
                    errors.Add(error);
                }
            }
        }
        finally
        {
            // Never enumerate unrelated processes for cleanup or kill a port occupant.
            foreach (Process process in this.roots.Concat(this.workers))
            {
                try
                {
                    if (!process.HasExited)
                    {
                        leak = true;
                        process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync().WaitAsync(CleanupTimeout);
                    }
                }
                catch (Exception error)
                {
                    errors.Add(error);
                }
                finally
                {
                    process.Dispose();
                }
            }

            this.workflow.Dispose();
            Trace.Listeners.Remove(this.diagnostics);
            this.diagnostics.Dispose();
            this.directory.Delete(recursive: true);
        }

        Assert.IsFalse(leak, "Owned process leaked and required independent fallback cleanup.");
        Assert.IsEmpty(errors, "Owned cleanup failed; native details were withheld.");
    }

    internal static async Task<bool> WaitAsync(Func<bool> condition, TimeSpan timeout)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed >= timeout)
            {
                return false;
            }

            await Task.Delay(25);
        }

        return true;
    }

    internal void Initialize()
    {
        string? model = Environment.GetEnvironmentVariable("LLAMA_SERVER_START_MODEL");
        if (string.IsNullOrWhiteSpace(model))
        {
            Assert.Inconclusive("OMITTED: Set LLAMA_SERVER_START_MODEL to an absolute trusted local chat GGUF for owned startup coverage.");
        }

        Assert.IsTrue(Path.IsPathFullyQualified(model!), "LLAMA_SERVER_START_MODEL must be absolute.");
        Assert.IsTrue(File.Exists(model), "Configured LLAMA_SERVER_START_MODEL does not exist.");
        this.ModelPath = model!;
        this.ExecutableDirectory = Environment.GetEnvironmentVariable("LLAMA_SERVER_START_DIR");
        if (string.IsNullOrWhiteSpace(this.ExecutableDirectory))
        {
            this.ExecutableDirectory = null;
        }

        if (this.ExecutableDirectory is { Length: > 0 })
        {
            Assert.IsTrue(Directory.Exists(this.ExecutableDirectory), "Configured LLAMA_SERVER_START_DIR does not exist.");
        }

        Assert.IsTrue(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), "Owned startup requires Windows or Linux socket ownership support.");
        Trace.Listeners.Add(this.diagnostics);
        File.WriteAllText(this.GetPath("models preset.ini"), $"""
                                                              version = 1

                                                              [{this.ModelId}]
                                                              model = {this.ModelPath}
                                                              ctx-size = 2048
                                                              parallel = 1
                                                              temp = 0.25
                                                              top-k = 17
                                                              load-on-startup = false
                                                              """);
        context.WriteLine($"PLATFORM: {System.Runtime.InteropServices.RuntimeInformation.OSDescription}; {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}; runtime={Environment.Version}; startup={StartupTimeout}; request={RequestTimeout}; cleanup={CleanupTimeout}");
    }

    internal string GetPath(string name) => Path.Combine(this.directory.FullName, name);

    internal void UseCertificate(bool authority, bool wrongName = false, bool untrusted = false)
    {
        using X509Certificate2? root = authority ? TestCertificates.CreateAuthority() : null;
        using X509Certificate2 certificate = TestCertificates.CreateServer(root, wrongName ? "other.invalid" : "localhost");
        this.certificatePath = this.GetPath("server certificate.pem");
        this.keyPath = this.GetPath("server key.pem");
        File.WriteAllText(this.certificatePath, certificate.ExportCertificatePem());
        using RSA key = certificate.GetRSAPrivateKey()!;
        File.WriteAllText(this.keyPath, key.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(this.keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        this.trust = untrusted
            ? null
            : authority
                ? ServerCertificateTrust.FromCertificateAuthority(root!)
                : ServerCertificateTrust.FromSelfSignedCertificate(certificate);
    }

    internal ServerParameters Parameters(bool router, bool overrides = false, bool quiet = false, string? model = null,
        string? projector = null, string? executableDirectory = null)
    {
        ServerParameters parameters = router
            ? overrides
                ? new RouterParameters
                {
                    Path = executableDirectory ?? this.ExecutableDirectory, ModelsPreset = this.GetPath("models preset.ini"),
                    Port = this.Port, ContextSize = 4096, Temperature = 0.7f, StartupTimeout = StartupTimeout,
                    ApiKey = this.ApiKey, Output = this.output.Enqueue, SslCertFile = this.certificatePath,
                    SslKeyFile = this.keyPath, TlsServerName = this.certificatePath is null ? null : "localhost", ServerTrust = this.trust
                }
                : new RouterParameters
                {
                    Path = executableDirectory ?? this.ExecutableDirectory, ModelsPreset = this.GetPath("models preset.ini"),
                    Port = this.Port, StartupTimeout = StartupTimeout, ApiKey = this.ApiKey, Output = this.output.Enqueue,
                    SslCertFile = this.certificatePath, SslKeyFile = this.keyPath,
                    TlsServerName = this.certificatePath is null ? null : "localhost", ServerTrust = this.trust
                }
            : new ModelParameters
            {
                Path = executableDirectory ?? this.ExecutableDirectory, Model = model ?? this.ModelPath, Projector = projector,
                Port = this.Port, ContextSize = 4096, Temperature = 0.7f, StartupTimeout = StartupTimeout,
                ApiKey = this.ApiKey, Output = this.output.Enqueue, SslCertFile = this.certificatePath,
                SslKeyFile = this.keyPath, TlsServerName = this.certificatePath is null ? null : "localhost", ServerTrust = this.trust
            };
        parameters.AdditionalProperties.Add("offline", true);
        parameters.AdditionalProperties.Add("no-webui", true);
        parameters.AdditionalProperties.Add("parallel", 1);
        if (quiet)
        {
            parameters.AdditionalProperties.Add("log-disable", true);
        }

        return parameters;
    }

    internal async Task<LLamaServer> StartAsync(ServerParameters parameters, CancellationToken token = default)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token, this.Token);
        LLamaServer server;
        try
        {
            server = await LLamaServer.StartAsync(parameters, new ServerStartupTestHooks
            {
                CreateProcess = async spec => await OwnedServerProcess.StartAsync(spec, new ServerProcessTestHooks
                {
                    AfterStart = id =>
                    {
                        Process process = Process.GetProcessById(id);
                        _ = process.Handle; // Retain identity before the owner can dispose its own handle.
                        this.roots.Add(process);
                        this.spawned.TrySetResult();
                    }
                })
            }, deadline.Token);
        }
        catch (Exception error)
        {
            Assert.IsFalse(error.ToString().Contains(this.ApiKey, StringComparison.Ordinal), "Startup diagnostics contained the ephemeral credential; details were withheld.");
            throw;
        }

        this.servers.Add(server);
        context.WriteLine($"STARTED: mode={(server.RouterMode ? "router" : "model")}; scheme={server.BaseUri.Scheme}; build={server.BuildInfo}; root={this.Root.Id}; port={this.Port}; outputLines={this.OutputCount}");
        return server;
    }

    internal async Task<ChatCompletionModel> LoadAsync(LLamaServer server)
    {
        Model? model = server.RouterMode ? server.Models.SingleOrDefault(m => m.Id == this.ModelId) : server.Models.Single();
        Assert.IsInstanceOfType<ChatCompletionModel>(model, "The configured fixture must be a chat model.");
        ChatCompletionModel chat = (ChatCompletionModel)model;
        if (server.RouterMode)
        {
            using CancellationTokenSource loading = CancellationTokenSource.CreateLinkedTokenSource(this.Token);
            loading.CancelAfter(StartupTimeout);
            await chat.LoadAsync(loading.Token);
            await this.CaptureWorkerAsync();
        }

        Assert.IsTrue(chat.Status is ModelStatus.Loaded or ModelStatus.Sleeping);
        Assert.IsTrue(chat.PropertiesInitialized);
        return chat;
    }

    internal async Task InferAsync(ChatCompletionModel model)
    {
        using CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(this.Token);
        request.CancelAfter(RequestTimeout);
        ChatResponse response = await model.GetResponseAsync([new ChatMessage(ChatRole.User, "Say hello briefly.")],
            new ChatOptions { MaxOutputTokens = 32 }, request.Token);
        Assert.IsFalse(string.IsNullOrWhiteSpace(response.ResponseId));
        Assert.IsNotNull(response.RawRepresentation);
        Assert.IsTrue(response.Messages.Count > 0 && response.Messages.Any(m => m.Role == ChatRole.Assistant));
        Assert.IsNotNull(response.FinishReason);
        context.WriteLine($"INFERENCE: assistantMessages={response.Messages.Count}; finish={response.FinishReason}; tokens={response.Usage?.TotalTokenCount}");
    }

    internal ConnectionParameters Connection(LLamaServer server) => new()
    {
        BaseUri = server.BaseUri, ApiKey = this.ApiKey, ServerTrust = this.trust
    };

    internal async Task AssertStoppedAsync()
    {
        bool exited = await WaitAsync(() => this.roots.Concat(this.workers).All(p => p.HasExited), CleanupTimeout);
        bool released = await WaitAsync(() => CanBind(this.Port), CleanupTimeout);
        context.WriteLine($"CLEANUP: roots={this.roots.Count}; workers={this.workers.Count}; allExited={exited}; portReleased={released}");
        Assert.IsTrue(exited, "Owned root or verified worker leaked; fallback cleanup does not count as success.");
        Assert.IsTrue(released, "The owned endpoint is still listening after shutdown.");
        this.AssertNoCredentialDiagnostics();
    }

    internal void AssertNoCredentialDiagnostics()
    {
        // Native output is intentionally retained only in memory and never attached, even on failure.
        Assert.IsFalse(this.output.Any(line => line.Text.Contains(this.ApiKey, StringComparison.Ordinal)),
            "Native output contained the ephemeral credential; output was withheld.");
        Assert.IsFalse(this.diagnostics.Lines.Any(line => line.Contains(this.ApiKey, StringComparison.Ordinal)),
            "SDK diagnostics contained the ephemeral credential; diagnostics were withheld.");
    }

    internal bool OutputContains(string text) => this.output.Any(line => line.Text.Contains(text, StringComparison.Ordinal));

    internal async Task CaptureWorkerAsync()
    {
        bool found = await WaitAsync(() =>
        {
            foreach (int id in OwnedServerProcesses.Children(this.Root.Id))
            {
                if (this.workers.Any(p => p.Id == id))
                {
                    continue;
                }

                Process process = Process.GetProcessById(id);
                _ = process.Handle;
                Assert.IsFalse(process.HasExited, "Router worker exited before identity capture.");
                this.workers.Add(process);
                context.WriteLine($"WORKER: root={this.Root.Id}; child={id}; parentRelationship=verified");
                return true;
            }

            return false;
        }, TimeSpan.FromSeconds(10));
        Assert.IsTrue(found, "No resident worker with the test-owned router as parent was found.");
    }

    private static bool CanBind(int port)
    {
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private sealed class DiagnosticListener : TraceListener
    {
        internal ConcurrentQueue<string> Lines { get; } = new();

        public override void Write(string? message)
        {
            if (message is not null)
            {
                this.Lines.Enqueue(message);
            }
        }

        public override void WriteLine(string? message) => this.Write(message);
    }
}