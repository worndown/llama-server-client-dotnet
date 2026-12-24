using System.Globalization;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;

namespace UnitTests;

public sealed partial class ServerLaunchSpecTests
{
    public static IEnumerable<object[]> ReservedOptions()
    {
        (string Name, string Property)[] names =
        [
            ("host", "Host"), ("port", "Port"), ("api-key", "ApiKey"), ("ssl-key-file", "SslKeyFile"),
            ("ssl-cert-file", "SslCertFile"), ("log-verbosity", "Verbosity"), ("verbosity", "Verbosity"),
            ("ctx-size", "ContextSize"), ("temp", "Temperature"), ("temperature", "Temperature"),
            ("top-p", "TopP"), ("top-k", "TopK"), ("min-p", "MinP"), ("presence-penalty", "PresencePenalty"),
            ("repeat-penalty", "RepeatPenalty"), ("frequency-penalty", "FrequencyPenalty"),
            ("model", "Model"), ("mmproj", "Projector"), ("models-preset", "ModelsPreset"), ("models-max", "ModelsMax")
        ];
        foreach (bool router in new[] { false, true })
        {
            foreach ((string Name, string Property) entry in names)
            {
                yield return [router, entry.Name, entry.Property];
                if (entry.Name.Contains('-'))
                {
                    yield return [router, entry.Name.Replace('-', '_'), entry.Property];
                }
            }
        }
    }

    public static IEnumerable<object?[]> InvalidExtraOptions()
    {
        (string Name, object? Value)[] options =
        [
            ("", true), ("-metrics", true), ("--metrics", true), ("metrics-", true), ("a--b", true),
            ("a__b", true), ("_metrics", true), ("Metrics", true), ("métrics", true), ("a b", true),
            ("a\tb", true), ("a\nb", true), ("a\0b", true), ("a=b", true), ("a.b", true), ("a/b", true),
            ("value", null), ("value", "value-secret\0"), ("value", float.NaN), ("value", float.PositiveInfinity),
            ("value", float.NegativeInfinity), ("value", double.NaN), ("value", double.PositiveInfinity),
            ("value", double.NegativeInfinity), ("value", DateTime.UnixEpoch),
            ("value", 'x'), ("value", new[] { 1, 2 }), ("value", new object[] { "a" }),
            ("value", Array.Empty<string>()), ("value", new string[] { null! }), ("value", new[] { "value-secret\0" }),
            ("value", Array.Empty<string[]>()), ("value", new[] { Array.Empty<string>() }),
            ("value", new string[][] { null! }), ("value", new[] { new string[] { "valid", null! } }),
            ("value", new[] { new[] { "valid" }, new[] { "value-secret\0" } })
        ];
        foreach (bool router in new[] { false, true })
        {
            foreach ((string Name, object? Value) option in options)
            {
                yield return [router, option.Name, option.Value];
            }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ExtraOptionsPreserveSwitchesLiteralValuesGroupsAndInsertionOrder(bool router)
    {
        using LaunchFiles files = new();
        ServerParameters parameters = CreateParameters(router);
        parameters.AdditionalProperties.Add("metrics", true);
        parameters.AdditionalProperties.Add("disabled-switch", false);
        parameters.AdditionalProperties.Add("reasoning", "off");
        parameters.AdditionalProperties.Add("n-gpu-layers", 32);
        parameters.AdditionalProperties.Add("control-vector-layer-range", new[] { "2", "8" });
        parameters.AdditionalProperties.Add("shard", new[] { new[] { "part A.gguf" }, new[] { "part B.gguf", "模型.gguf" } });
        parameters.AdditionalProperties.Add("future_option", "  café 🌍 \"quoted\" 'literal' & | ; $() ` <> ");
        parameters.AdditionalProperties.Add("empty", "");
        parameters.AdditionalProperties.Add("literal-boolean", "false");
        parameters.AdditionalProperties.Add("path", "static web content");
        parameters.AdditionalProperties.Add("empty-group-value", new[] { "" });
        ServerLaunchSpec spec = files.Build(parameters);
        string[] expected =
        [
            "--metrics", "--reasoning", "off", "--n-gpu-layers", "32", "--control-vector-layer-range", "2", "8",
            "--shard", "part A.gguf", "--shard", "part B.gguf", "模型.gguf", "--future-option",
            "  café 🌍 \"quoted\" 'literal' & | ; $() ` <> ", "--empty", "", "--literal-boolean", "false",
            "--path", "static web content", "--empty-group-value", ""
        ];

        CollectionAssert.AreEqual(expected, spec.Arguments.SkipWhile(token => token != "--metrics").ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NumericExtrasUseInvariantRoundTripFormatting(bool router)
    {
        using LaunchFiles files = new();
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            ServerParameters parameters = CreateParameters(router, ("Temperature", 0.12345679f), ("ContextSize", 8192));
            object[] numbers =
            [
                (sbyte)-128, byte.MaxValue, short.MinValue, ushort.MaxValue, int.MinValue, uint.MaxValue,
                long.MinValue, ulong.MaxValue, nint.MinValue, nuint.MaxValue, 0.12345679f, 0.12345678901234566d, 123.45m
            ];
            List<string> expected = [];
            for (int i = 0; i < numbers.Length; i++)
            {
                parameters.AdditionalProperties.Add($"number-{i}", numbers[i]);
                expected.Add($"--number-{i}");
                expected.Add(numbers[i] switch
                {
                    float number => number.ToString("R", CultureInfo.InvariantCulture),
                    double number => number.ToString("R", CultureInfo.InvariantCulture),
                    _ => ((IFormattable)numbers[i]).ToString(null, CultureInfo.InvariantCulture)
                });
            }

            ServerLaunchSpec spec = files.Build(parameters);
            CollectionAssert.AreEqual(expected.ToArray(), spec.Arguments.SkipWhile(token => token != "--number-0").ToArray());
            int temperature = spec.Arguments.ToList().IndexOf("--temp");
            Assert.AreEqual("0.12345679", spec.Arguments[temperature + 1]);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [TestMethod]
    [DynamicData(nameof(ReservedOptions))]
    public void TypedNamesAndAliasesAreReservedEvenWhenUnset(bool router, string name, string property)
    {
        ServerParameters parameters = CreateParameters(router, ("ApiKey", TestKey));
        parameters.AdditionalProperties.Add(name, false);
        ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => ServerLaunchSpecBuilder.Build(parameters,
            Path.GetTempPath(), OperatingSystem.IsWindows(), []));

        Assert.AreEqual($"AdditionalProperties[{name}]", error.ParamName);
        StringAssert.Contains(error.Message, property);
        AssertSafeDiagnostic(error);
    }

    [TestMethod]
    [DynamicData(nameof(InvalidExtraOptions))]
    public void InvalidExtraOptionsFailBeforeExecutableResolution(bool router, string name, object? value)
    {
        ServerParameters parameters = CreateParameters(router, ("ApiKey", TestKey));
        parameters.AdditionalProperties.Add(name, value!);
        ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => ServerLaunchSpecBuilder.Build(parameters,
            Path.GetTempPath(), OperatingSystem.IsWindows(), []));

        Assert.AreEqual($"AdditionalProperties[{name}]", error.ParamName);
        AssertSafeDiagnostic(error);
        Assert.IsFalse(error.ToString().Contains("value-secret", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UnsupportedObjectsAreRejectedWithoutCallingToString(bool router)
    {
        using LaunchFiles files = new();
        ServerParameters parameters = CreateParameters(router, ("ApiKey", TestKey));
        parameters.AdditionalProperties.Add("value", new UnstringifiableValue());

        ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => files.Build(parameters));

        Assert.AreEqual("AdditionalProperties[value]", error.ParamName);
        AssertSafeDiagnostic(error);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DuplicateNormalizedNamesAreRejectedEvenWhenOmitted(bool router)
    {
        using LaunchFiles files = new();
        ServerParameters parameters = CreateParameters(router, ("ApiKey", TestKey));
        parameters.AdditionalProperties.Add("future-option", false);
        parameters.AdditionalProperties.Add("future_option", true);

        ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => files.Build(parameters));

        Assert.AreEqual("AdditionalProperties[future_option]", error.ParamName);
        AssertSafeDiagnostic(error);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PrimarySelectorsAndSharedPortAreRejectedInBothModes(bool router)
    {
        foreach (string name in new[] { "reuse-port", "model-url", "hf-repo", "docker-repo", "reuse_port", "model_url", "hf_repo", "docker_repo" })
        {
            ServerParameters parameters = CreateParameters(router, ("ApiKey", TestKey));
            parameters.AdditionalProperties.Add(name, "value-secret");
            ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => ServerLaunchSpecBuilder.Build(parameters,
                Path.GetTempPath(), OperatingSystem.IsWindows(), []));
            Assert.AreEqual($"AdditionalProperties[{name}]", error.ParamName);
            AssertSafeDiagnostic(error);
        }
    }

    [TestMethod]
    public void RouterOptionsAreAcceptedOnlyWithARouterPreset()
    {
        using LaunchFiles files = new();
        foreach (string name in new[] { "models-dir", "models-autoload", "no-models-autoload", "models-memory-margin", "service-sock" })
        {
            ServerParameters model = CreateParameters(false);
            model.AdditionalProperties.Add(name, true);
            Assert.AreEqual($"AdditionalProperties[{name}]", Assert.ThrowsExactly<ArgumentException>(() => files.Build(model)).ParamName);
            ServerParameters router = CreateParameters(true);
            router.AdditionalProperties.Add(name, true);
            Assert.AreEqual("--" + name, files.Build(router).Arguments.Last());
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ApiKeyFileRequiresAnExplicitCredentialWithoutReadingTheFile(bool router)
    {
        using LaunchFiles files = new();
        ServerParameters omitted = CreateParameters(router);
        omitted.AdditionalProperties.Add("api-key-file", "does-not-exist.secret");
        ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => files.Build(omitted));
        Assert.AreEqual("AdditionalProperties[api-key-file]", error.ParamName);
        StringAssert.Contains(error.Message, "ApiKey");
        ServerParameters keyed = CreateParameters(router, ("ApiKey", TestKey));
        keyed.AdditionalProperties.Add("api_key_file", "does-not-exist.secret");
        ServerLaunchSpec spec = files.Build(keyed);
        CollectionAssert.AreEqual(new[] { "--api-key-file", "does-not-exist.secret" }, spec.Arguments.TakeLast(2).ToArray());
        Assert.AreEqual(TestKey, spec.ApiKey);
        AssertSafeDiagnostic(error);
    }

    private static void AssertSafeDiagnostic(Exception error)
        => Assert.IsFalse(error.ToString().Contains(TestKey, StringComparison.Ordinal));

    private sealed class UnstringifiableValue
    {
        public override string ToString() => throw new AssertFailedException("Arbitrary object stringification is forbidden.");
    }
}