using System.Collections;
using System.Diagnostics;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;

namespace UnitTests;

public sealed partial class ServerLaunchSpecTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void SearchUsesOnlyThePlatformExecutableInPathOrder(bool router, bool isWindows)
    {
        using LaunchFiles files = new();
        string name = isWindows ? "llama-server.exe" : "llama-server";
        files.WriteFile("first/" + name);
        files.WriteFile("second/" + name);
        files.WriteFile("ignored/" + (isWindows ? "llama-server" : "llama-server.exe"));
        files.WriteFile("ignored/llama-server.cmd");
        files.WriteFile(name);
        ServerParameters parameters = CreateParameters(router);
        ServerLaunchSpec spec = files.Build(parameters, isWindows, ["", "missing", "ignored", "first", "second"]);

        Assert.AreEqual(files.GetPath("first/" + name), spec.Executable);
        Assert.AreEqual(files.GetPath("second/" + name), files.Build(parameters, isWindows, ["second", "first"]).Executable);
        Assert.ThrowsExactly<FileNotFoundException>(() => files.Build(parameters, isWindows, ["", "ignored", "missing"]));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ExplicitDirectoryTakesPrecedenceAndNeverFallsBack(bool router)
    {
        using LaunchFiles files = new();
        ServerParameters explicitDirectory = CreateParameters(router, ("Path", "tools"));
        Assert.AreEqual(files.Executable, files.Build(explicitDirectory, searchDirectories: ["missing"]).Executable);
        Assert.AreEqual(files.Executable, files.Build(CreateParameters(router, ("Path", files.GetPath("tools")))).Executable);

        ServerParameters missingDirectory = CreateParameters(router, ("Path", "missing"));
        Assert.ThrowsExactly<DirectoryNotFoundException>(() => files.Build(missingDirectory));
        ServerParameters fileDirectory = CreateParameters(router, ("Path", "models/my model.gguf"));
        Assert.ThrowsExactly<DirectoryNotFoundException>(() => files.Build(fileDirectory));
        Directory.CreateDirectory(files.GetPath("empty"));
        ServerParameters emptyDirectory = CreateParameters(router, ("Path", "empty"));
        Assert.ThrowsExactly<FileNotFoundException>(() => files.Build(emptyDirectory));
    }

    [TestMethod]
    public void WindowsPathEntriesCanContainQuotedDirectoriesWithSpaces()
    {
        using LaunchFiles files = new();
        string executable = files.WriteFile("native tools/llama-server.exe");
        ServerLaunchSpec spec = files.Build(CreateParameters(false), isWindows: true,
            searchDirectories: ["\"" + files.GetPath("native tools") + "\""]);

        Assert.AreEqual(executable, spec.Executable);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RequiredAndOptionalInputFilesMustExist(bool router)
    {
        using LaunchFiles files = new();
        string property = router ? "ModelsPreset" : "Model";
        foreach (string input in new[] { "missing/input", "models" })
        {
            ServerParameters parameters = CreateParameters(router, (property, input), ("ApiKey", TestKey));
            FileNotFoundException error = Assert.ThrowsExactly<FileNotFoundException>(() => files.Build(parameters));
            StringAssert.Contains(error.Message, property);
            Assert.AreEqual(files.GetPath(input), error.FileName);
            AssertSafeDiagnostic(error);
        }

        if (!router)
        {
            FileNotFoundException error = Assert.ThrowsExactly<FileNotFoundException>(() => files.Build(
                CreateParameters(false, ("Projector", "missing/projector.gguf"))));
            StringAssert.Contains(error.Message, "Projector");
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PathsUseTheCapturedDirectoryAndPreserveInputContents(bool router)
    {
        using LaunchFiles files = new();
        string originalDirectory = Directory.GetCurrentDirectory();
        string input = files.WriteFile("models/模型 café file." + (router ? "ini" : "gguf"),
            "[model]\nmodel=relative/my model.gguf\n");
        string property = router ? "ModelsPreset" : "Model";
        string relativePath = Path.GetRelativePath(files.WorkingDirectory, input);
        ServerParameters parameters = CreateParameters(router, (property, relativePath), ("Path", "tools"));
        ServerLaunchSpec spec = files.Build(parameters);

        Assert.AreEqual(files.WorkingDirectory, spec.WorkingDirectory);
        Assert.AreEqual(originalDirectory, Directory.GetCurrentDirectory());
        Assert.AreEqual(relativePath, parameters.GetType().GetProperty(property)!.GetValue(parameters));
        Assert.AreEqual("tools", parameters.Path);
        Assert.IsTrue(spec.Arguments.Contains(input));
        Assert.AreEqual("[model]\nmodel=relative/my model.gguf\n", File.ReadAllText(input));
        Assert.AreEqual(input, files.Build(CreateParameters(router, (property, input))).Arguments
            .SkipWhile(token => token != (router ? "--models-preset" : "--model")).Skip(1).First());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SnapshotOwnsTokensAndIsUnaffectedByLaterDictionaryOrNestedArrayEdits(bool router)
    {
        using LaunchFiles files = new();
        string[] group = ["2", "8"];
        string[][] repeated = [["part A.gguf"], ["part B.gguf"]];
        ServerParameters parameters = CreateParameters(router);
        parameters.AdditionalProperties.Add("range", group);
        parameters.AdditionalProperties.Add("shard", repeated);
        parameters.AdditionalProperties.Add("metrics", true);
        ServerLaunchSpec spec = files.Build(parameters);
        string[] originalTokens = spec.Arguments.ToArray();
        CollectionAssert.AreEqual(new[] { "2", "8" }, group);
        Assert.AreEqual("part A.gguf", repeated[0][0]);
        Assert.AreEqual("part B.gguf", repeated[1][0]);
        CollectionAssert.AreEqual(new[] { "range", "shard", "metrics" }, parameters.AdditionalProperties.Keys.ToArray());

        group[0] = "changed";
        repeated[0][0] = "changed";
        repeated[1] = ["changed"];
        parameters.AdditionalProperties.Clear();
        parameters.AdditionalProperties.Add("new-option", true);
        CollectionAssert.AreEqual(originalTokens, spec.Arguments.ToArray());
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<string>)spec.Arguments)[0] = "changed");
        Assert.IsFalse(spec.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Any(field => typeof(ServerParameters).IsAssignableFrom(field.FieldType)));
    }

    [TestMethod]
    public void DefaultBuilderCapturesTheApplicationDirectoryWithoutChangingItsEnvironment()
    {
        using LaunchFiles files = new();
        string originalDirectory = Directory.GetCurrentDirectory();
        Dictionary<string, string?> originalEnvironment = ReadEnvironment();
        ServerParameters parameters = CreateParameters(false, ("Path", files.GetPath("tools")),
            ("Model", files.GetPath("models/my model.gguf")));

        ServerLaunchSpec spec = ServerLaunchSpecBuilder.Build(parameters);

        Assert.AreEqual(originalDirectory, spec.WorkingDirectory);
        Assert.AreEqual(originalDirectory, Directory.GetCurrentDirectory());
        Assert.AreEqual(files.Executable, spec.Executable);
        CollectionAssert.AreEquivalent(originalEnvironment.ToArray(), ReadEnvironment().ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void StartInfoUsesArgumentListWithoutQuotingOrAShell(bool router)
    {
        using LaunchFiles files = new();
        Dictionary<string, string?> originalEnvironment = ReadEnvironment();
        ServerParameters parameters = CreateParameters(router);
        parameters.AdditionalProperties.Add("literal", "  模型 café \"quotes\" 'quotes' & | ; $() ` <> ");
        ServerLaunchSpec spec = files.Build(parameters);
        ProcessStartInfo startInfo = spec.CreateStartInfo();

        Assert.AreEqual(spec.Executable, startInfo.FileName);
        Assert.AreEqual(spec.WorkingDirectory, startInfo.WorkingDirectory);
        Assert.IsFalse(startInfo.UseShellExecute);
        Assert.AreEqual("", startInfo.Arguments);
        CollectionAssert.AreEqual(spec.Arguments.ToArray(), startInfo.ArgumentList.ToArray());
        CollectionAssert.AreEquivalent(spec.FilterEnvironment(originalEnvironment).ToArray(), startInfo.Environment.ToArray());
        startInfo.ArgumentList.Clear();
        startInfo.Environment.Clear();
        Assert.IsTrue(spec.Arguments.Count > 0);
        CollectionAssert.AreEquivalent(originalEnvironment.ToArray(), ReadEnvironment().ToArray());
    }

    [TestMethod]
    public void TypedValidationAndMissingWorkingDirectoryFailSynchronously()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => ServerLaunchSpecBuilder.Build(null!));
        using LaunchFiles files = new();
        Assert.AreEqual("Port", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => files.Build(
            CreateParameters(false, ("Port", 0)))).ParamName);
        Assert.ThrowsExactly<DirectoryNotFoundException>(() => ServerLaunchSpecBuilder.Build(CreateParameters(true),
            files.GetPath("missing"), OperatingSystem.IsWindows(), []));
    }

    private static Dictionary<string, string?> ReadEnvironment()
        => Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value, StringComparer.Ordinal);
}