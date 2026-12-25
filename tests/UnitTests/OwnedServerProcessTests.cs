using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;
using LLamaServerClient.Server.Output;
using LLamaServerClient.Server.Process;

namespace UnitTests;

[TestClass]
[TestCategory("ServerProcessFixture")]
[DoNotParallelize]
public sealed partial class OwnedServerProcessTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(60);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RealExecutableRoundTripsArgumentsAndFiltersOnlyTheChildEnvironment(bool router)
    {
        await using ProcessFiles files = new();
        Dictionary<string, string?> original = ReadEnvironment();
        OwnedServerProcess owner = await files.StartAsync("echo", router: router, hooks: new ServerProcessTestHooks
        {
            ConfigureStartInfo = info =>
            {
                info.Environment["LLAMA_ARG_MODEL"] = "native-marker";
                info.Environment["LLAMA_SERVER_ENDPOINT"] = "endpoint-marker";
                info.Environment["LLAMA_SERVER_API_KEY"] = "credential-marker";
                info.Environment["FIXTURE_UNRELATED"] = "unrelated-marker";
            }
        });
        Assert.AreEqual(0, await owner.Exit.WaitAsync(TestTimeout));
        await owner.StopAsync().WaitAsync(TestTimeout);

        CollectionAssert.AreEqual(files.Spec!.Arguments.ToArray(),
            JsonSerializer.Deserialize<string[]>(files.Read("arguments.json"))!);
        Dictionary<string, bool> presence = JsonSerializer.Deserialize<Dictionary<string, bool>>(files.Read("environment.json"))!;
        Assert.IsFalse(presence["LLAMA_ARG_MODEL"]);
        Assert.IsFalse(presence["LLAMA_SERVER_ENDPOINT"]);
        Assert.IsFalse(presence["LLAMA_SERVER_API_KEY"]);
        Assert.IsTrue(presence["FIXTURE_UNRELATED"]);
        Assert.AreEqual("True", files.Read("stdin"));
        Assert.IsFalse(owner.IsAlive);
        Assert.IsFalse(owner.Failure.IsCompleted);
        CollectionAssert.AreEquivalent(original.ToArray(), ReadEnvironment().ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MissingOrUnlaunchableExecutableReleasesTheUnstartedOwner(bool missing)
    {
        await using ProcessFiles files = new();
        ServerLaunchSpec spec = files.Build("echo", _ => { });
        if (missing)
        {
            File.Delete(spec.Executable);
        }
        else
        {
            File.WriteAllText(spec.Executable, "unlaunchable fixture");
        }

        OwnedServerProcess? created = null;
        Exception? error = null;
        try
        {
            await OwnedServerProcess.StartAsync(spec, new ServerProcessTestHooks { Created = owner => created = owner });
        }
        catch (Exception failure)
        {
            error = failure;
        }

        Assert.IsNotNull(error);
        Assert.IsNotNull(created);
        Assert.IsFalse(created.IsAlive);
        Assert.AreEqual(0, created.ChildId);
        Assert.IsTrue(created.IsStopping);
        Assert.IsTrue(created.OutputCompletion.IsCompletedSuccessfully);
        await created.StopAsync().WaitAsync(TestTimeout);
        Assert.IsFalse(File.Exists(files.GetPath("pid")));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(17)]
    public async Task ImmediateExitIsRetainedIncludingExitCodeZero(int code)
    {
        await using ProcessFiles files = new();
        OwnedServerProcess owner = await files.StartAsync("exit", exitCode: code);
        Assert.AreEqual(code, await owner.Exit.WaitAsync(TestTimeout));
        await owner.StopAsync().WaitAsync(TestTimeout);
        Assert.AreEqual(code, owner.Exit.Result);
        Assert.IsFalse(owner.IsAlive);
    }

    [TestMethod]
    public async Task BothPipesDrainBurstsLargerThanPipeCapacityWithoutAnObserver()
    {
        await using ProcessFiles files = new();
        OwnedServerProcess owner = await files.StartAsync("burst");
        Assert.AreEqual(0, await owner.Exit.WaitAsync(TestTimeout));
        Assert.AreEqual("complete", files.Read("progress"));
        await owner.StopAsync().WaitAsync(TestTimeout);
        Assert.AreEqual(0L, owner.DroppedOutputCount);
        Assert.AreEqual(0, owner.PendingOutputCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FullCapturePreservesEveryLineFragmentAndStreamOrder(bool singleCharacterReads)
    {
        await using ProcessFiles files = new();
        List<ServerOutputLine> lines = [];
        TaskCompletionSource startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        int callbacks = 0;
        bool serial = true;
        bool background = true;
        Action<ServerOutputLine> output = line =>
        {
            serial &= Interlocked.Increment(ref callbacks) == 1;
            background &= SynchronizationContext.Current is null;
            lines.Add(line);
            if (line.Text == "startup" && Interlocked.Increment(ref starts) == 2)
            {
                startup.TrySetResult();
            }

            Interlocked.Decrement(ref callbacks);
        };
        SynchronizationContext? previous = SynchronizationContext.Current;
        Task<OwnedServerProcess> launch;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            launch = files.StartAsync("full", output, capacity: null, hooks: new ServerProcessTestHooks
            {
                Read = singleCharacterReads ? (reader, buffer, token) => reader.ReadAsync(buffer[..1], token) : null
            });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        OwnedServerProcess owner = await launch;
        await startup.Task.WaitAsync(TestTimeout);
        Assert.IsTrue(owner.IsAlive);
        files.Write("continue");
        Assert.AreEqual(0, await owner.Exit.WaitAsync(TestTimeout));
        await owner.StopAsync().WaitAsync(TestTimeout);

        (string Text, bool Partial)[] expected =
        [
            ("startup", false), ("", false), ("runtime", false), ("cr", false), ("split", false),
            ("unicode-界😀", false), (new string('a', 16383), true), ("😀" + new string('b', 16382), true),
            ("bb", false), (new string('c', 16384), false), ("final", false)
        ];
        foreach (ServerOutputStream stream in Enum.GetValues<ServerOutputStream>())
        {
            CollectionAssert.AreEqual(expected, lines.Where(line => line.Stream == stream)
                .Select(line => (line.Text, line.IsPartial)).ToArray());
        }

        Assert.IsTrue(serial);
        Assert.IsTrue(background);
        Assert.IsTrue(lines.All(line => line.Text.Length <= ServerOutputReader.MaximumFragmentLength));
        Assert.AreEqual(0L, owner.DroppedOutputCount);
    }

    private static Dictionary<string, string?> ReadEnvironment()
        => Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value);

    private sealed class ProcessFiles : IAsyncDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("LLamaServerClient-process-");
        private readonly List<Process> processes = [];
        private OwnedServerProcess? owner;

        internal ProcessFiles()
        {
            string source = Path.Combine(AppContext.BaseDirectory, "ServerProcessFixture", "launcher");
            string executableDirectory = this.GetPath("executable with spaces");
            Directory.CreateDirectory(executableDirectory);
            foreach (string file in Directory.GetFiles(source))
            {
                File.Copy(file, Path.Combine(executableDirectory, Path.GetFileName(file)));
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(Path.Combine(executableDirectory, "llama-server"),
                    File.GetUnixFileMode(Path.Combine(source, "llama-server")));
            }

            this.Write("model with spaces.gguf");
            this.Write("presets with spaces.ini");
        }

        internal ServerLaunchSpec? Spec { get; private set; }
        internal Process Root => this.processes[0];

        public async ValueTask DisposeAsync()
        {
            if (this.owner is not null)
            {
                try
                {
                    await this.owner.StopAsync(rollback: true).WaitAsync(TestTimeout);
                }
                catch (Exception)
                {
                    // A cached failed stop cannot terminate a deliberately surviving child.
                    // Retained process handles provide independent cleanup below.
                }
            }

            List<Exception> failures = [];
            foreach (Process process in this.processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }

                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception error)
                {
                    failures.Add(error);
                }
                finally
                {
                    try
                    {
                        process.Dispose();
                    }
                    catch (Exception error)
                    {
                        failures.Add(error);
                    }
                }
            }

            if (failures.Count == 1)
            {
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }
            else if (failures.Count > 1)
            {
                throw new AggregateException("Fixture process cleanup failed.", failures);
            }

            await FixtureDirectoryCleanup.DeleteAsync(this.directory);
        }

        internal string GetPath(string path) => Path.Combine(this.directory.FullName, path);
        internal string Read(string path) => File.ReadAllText(this.GetPath(path));
        internal void Write(string path) => File.WriteAllText(this.GetPath(path), "milestone");

        internal ServerLaunchSpec Build(string mode, Action<ServerOutputLine>? output = null, int? capacity = 1024,
            bool router = false, int exitCode = 0)
        {
            ServerParameters parameters = router
                ? new RouterParameters
                {
                    ModelsPreset = "presets with spaces.ini", Path = "executable with spaces",
                    ApiKey = mode == "burst" ? "fixture-input-secret" : null, Output = output, OutputBufferCapacity = capacity
                }
                : new ModelParameters
                {
                    Model = "model with spaces.gguf", Path = "executable with spaces",
                    ApiKey = mode == "burst" ? "fixture-input-secret" : null, Output = output, OutputBufferCapacity = capacity
                };
            parameters.AdditionalProperties.Add("fixture-mode", mode);
            parameters.AdditionalProperties.Add("fixture-directory", this.directory.FullName);
            parameters.AdditionalProperties.Add("fixture-exit-code", exitCode);
            parameters.AdditionalProperties.Add("fixture-value", "spaces 模型 😀 \"quoted\" \\end;$(literal)&|");
            return this.Spec = ServerLaunchSpecBuilder.Build(parameters, this.directory.FullName, OperatingSystem.IsWindows(), []);
        }

        internal async Task<OwnedServerProcess> StartAsync(string mode, Action<ServerOutputLine>? output = null,
            int? capacity = 1024, ServerProcessTestHooks? hooks = null, bool router = false, int exitCode = 0)
        {
            hooks ??= new ServerProcessTestHooks();
            this.owner = await OwnedServerProcess.StartAsync(this.Build(mode, output, capacity, router, exitCode), new ServerProcessTestHooks
            {
                Created = hooks.Created,
                ConfigureStartInfo = hooks.ConfigureStartInfo,
                AfterStart = id =>
                {
                    try
                    {
                        this.processes.Add(Process.GetProcessById(id));
                    }
                    catch (ArgumentException)
                    {
                    }

                    hooks.AfterStart?.Invoke(id);
                },
                Read = hooks.Read,
                BeforeKill = hooks.BeforeKill,
                Signal = hooks.Signal,
                GraceTimeout = hooks.GraceTimeout,
                ExitTimeout = hooks.ExitTimeout,
                PipeTimeout = hooks.PipeTimeout,
                DispatchTimeout = hooks.DispatchTimeout
            }).ConfigureAwait(false);
            return this.owner;
        }

        internal async Task WaitForFileAsync(string path)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            while (!File.Exists(this.GetPath(path)))
            {
                if (elapsed.Elapsed >= TestTimeout)
                {
                    throw new TimeoutException($"Timed out waiting for fixture file '{path}' in '{this.directory.FullName}'; child PID {this.owner?.ChildId}.");
                }

                await Task.Delay(10);
            }
        }

        internal async Task<Process> RetainWorkerAsync()
        {
            await this.WaitForFileAsync("worker-pid");
            Process worker = Process.GetProcessById(int.Parse(this.Read("worker-pid")));
            this.processes.Add(worker);
            return worker;
        }
    }
}
