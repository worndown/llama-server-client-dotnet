using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;

namespace UnitTests;

[TestClass]
public sealed partial class ServerLaunchSpecTests
{
    private const string TestKey = "launch-secret-key";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MinimumLaunchHasTheCompleteExpectedArgumentVector(bool router)
    {
        using LaunchFiles files = new();
        ServerLaunchSpec spec = files.Build(CreateParameters(router));
        string[] expected = router
            ?
            [
                "--host", "127.0.0.1", "--port", "62888", "--log-verbosity", "3",
                "--models-preset", files.GetPath("models/presets.ini"), "--models-max", "1"
            ]
            :
            [
                "--host", "127.0.0.1", "--port", "62888", "--log-verbosity", "3",
                "--model", files.GetPath("models/my model.gguf"), "--ctx-size", "0"
            ];

        CollectionAssert.AreEqual(expected, spec.Arguments.ToArray());
        Assert.AreEqual(router ? ServerLaunchMode.Router : ServerLaunchMode.Model, spec.Mode);
        Assert.AreEqual(files.Executable, spec.Executable);
        Assert.AreEqual(files.WorkingDirectory, spec.WorkingDirectory);
        Assert.AreEqual(new Uri("http://127.0.0.1:62888/"), spec.BaseUri);
        Assert.IsNull(spec.ApiKey);
        Assert.IsNull(spec.ServerTrust);
        Assert.AreEqual(TimeSpan.FromMinutes(5), spec.StartupTimeout);
        Assert.IsNull(spec.Output);
        Assert.AreEqual(1024, spec.OutputBufferCapacity);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FullyPopulatedLaunchPreservesAllSettingsAndArgumentOrder(bool router)
    {
        using LaunchFiles files = new();
        using X509Certificate2 certificate = TestCertificates.CreateServer();
        ServerCertificateTrust trust = ServerCertificateTrust.FromSelfSignedCertificate(certificate);
        Action<ServerOutputLine> output = _ => { };
        ServerParameters parameters = CreateParameters(router,
            ("Path", "tools"), ("Host", "::"), ("Port", 63000), ("ApiKey", TestKey),
            ("SslKeyFile", "certificates/server key.pem"), ("SslCertFile", "certificates/server 模型.pem"),
            ("TlsServerName", "server.example"), ("ServerTrust", trust), ("Verbosity", 5),
            ("ContextSize", 0), ("Temperature", 0.7f), ("TopP", 0.9f), ("TopK", 40), ("MinP", 0.1f),
            ("PresencePenalty", -0.5f), ("RepeatPenalty", 1.1f), ("FrequencyPenalty", -0.25f),
            ("StartupTimeout", Timeout.InfiniteTimeSpan), ("Output", output), ("OutputBufferCapacity", null),
            router ? ("ModelsMax", 0) : ("Projector", "models/projector 模型.gguf"));
        parameters.AdditionalProperties.Add("n_gpu_layers", 32);
        parameters.AdditionalProperties.Add("no-webui", true);
        ServerLaunchSpec spec = files.Build(parameters);
        List<string> expected =
        [
            "--host", "::", "--port", "63000", "--api-key", TestKey,
            "--ssl-key-file", files.GetPath("certificates/server key.pem"),
            "--ssl-cert-file", files.GetPath("certificates/server 模型.pem"), "--log-verbosity", "5"
        ];
        expected.AddRange(router
            ? ["--models-preset", files.GetPath("models/presets.ini"), "--models-max", "0"]
            : ["--model", files.GetPath("models/my model.gguf"), "--mmproj", files.GetPath("models/projector 模型.gguf")]);
        expected.AddRange([
            "--ctx-size", "0", "--temp", "0.7", "--top-p", "0.9", "--top-k", "40", "--min-p", "0.1",
            "--presence-penalty", "-0.5", "--repeat-penalty", "1.1", "--frequency-penalty", "-0.25",
            "--n-gpu-layers", "32", "--no-webui"
        ]);

        CollectionAssert.AreEqual(expected, spec.Arguments.ToArray());
        Assert.AreEqual(TestKey, spec.ApiKey);
        Assert.AreSame(trust, spec.ServerTrust);
        Assert.AreSame(output, spec.Output);
        Assert.IsNull(spec.OutputBufferCapacity);
        Assert.AreEqual(Timeout.InfiniteTimeSpan, spec.StartupTimeout);
        Assert.AreEqual(new Uri("https://server.example:63000/"), spec.BaseUri);
        Assert.AreEqual("::1", spec.ConnectionAddress.ToString());
        Assert.AreEqual(63000, spec.Port);
        Assert.IsFalse(spec.ToString().Contains(TestKey, StringComparison.Ordinal));
        Assert.IsFalse(spec.ToString().Contains(files.WorkingDirectory, StringComparison.Ordinal));
        Assert.IsFalse(spec.ToString().Contains("--", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(8192)]
    public void BothModesEmitIdenticalExplicitContextAndSamplingTokens(int context)
    {
        using LaunchFiles files = new();
        List<string[]> tokens = [];
        foreach (bool router in new[] { false, true })
        {
            ServerParameters parameters = CreateParameters(router,
                ("ContextSize", context), ("Temperature", 0f), ("TopP", 1f), ("TopK", 0),
                ("MinP", 0f), ("PresencePenalty", 0f), ("RepeatPenalty", 1f), ("FrequencyPenalty", -1f));
            tokens.Add(files.Build(parameters).Arguments.SkipWhile(token => token != "--ctx-size").ToArray());
        }

        string[] expected =
        [
            "--ctx-size", context.ToString(CultureInfo.InvariantCulture), "--temp", "0", "--top-p", "1",
            "--top-k", "0", "--min-p", "0", "--presence-penalty", "0", "--repeat-penalty", "1", "--frequency-penalty", "-1"
        ];
        foreach (string[] vector in tokens)
        {
            CollectionAssert.AreEqual(expected, vector);
        }

        CollectionAssert.AreEqual(tokens[0], tokens[1]);
    }

    [TestMethod]
    public void BothModesOmitNullSamplingIndependently()
    {
        using LaunchFiles files = new();
        foreach (bool router in new[] { false, true })
        {
            ServerParameters parameters = CreateParameters(router, ("Temperature", null), ("TopP", 0f), ("TopK", null),
                ("MinP", null), ("PresencePenalty", -0.5f), ("RepeatPenalty", null), ("FrequencyPenalty", null));
            ServerLaunchSpec spec = files.Build(parameters);
            CollectionAssert.AreEqual(new[] { "--top-p", "0", "--presence-penalty", "-0.5" }, spec.Arguments.TakeLast(4).ToArray());
            foreach (string absent in new[] { "--temp", "--top-k", "--min-p", "--repeat-penalty", "--frequency-penalty" })
            {
                Assert.IsFalse(spec.Arguments.Contains(absent));
            }

            Assert.AreEqual(!router, spec.Arguments.Contains("--ctx-size"));
        }
    }

    private static ServerParameters CreateParameters(bool router, params (string Name, object? Value)[] settings)
    {
        ServerParameters parameters = router
            ? new RouterParameters { ModelsPreset = "models/presets.ini" }
            : new ModelParameters { Model = "models/my model.gguf" };
        foreach ((string Name, object? Value) setting in settings)
        {
            parameters.GetType().GetProperty(setting.Name)!.SetValue(parameters, setting.Value);
        }

        return parameters;
    }

    private sealed class LaunchFiles : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("LLamaServerClient-launch-");

        internal LaunchFiles()
        {
            foreach (string path in new[]
                     {
                         "tools/llama-server.exe", "tools/llama-server", "models/my model.gguf", "models/presets.ini",
                         "models/projector 模型.gguf", "certificates/server key.pem", "certificates/server 模型.pem"
                     })
            {
                this.WriteFile(path);
            }
        }

        internal string WorkingDirectory => this.directory.FullName;
        internal string Executable => this.GetPath(OperatingSystem.IsWindows() ? "tools/llama-server.exe" : "tools/llama-server");

        public void Dispose() => this.directory.Delete(recursive: true);

        internal string GetPath(string path) => Path.GetFullPath(path, this.WorkingDirectory);

        internal string WriteFile(string path, string contents = "test input")
        {
            string absolutePath = this.GetPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
            File.WriteAllText(absolutePath, contents);
            return absolutePath;
        }

        internal ServerLaunchSpec Build(ServerParameters parameters, bool? isWindows = null, IEnumerable<string>? searchDirectories = null)
            => ServerLaunchSpecBuilder.Build(parameters, this.WorkingDirectory, isWindows ?? OperatingSystem.IsWindows(),
                searchDirectories ?? [this.GetPath("tools")]);
    }
}