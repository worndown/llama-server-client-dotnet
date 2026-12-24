using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;

namespace UnitTests;

public sealed partial class ServerParametersTests
{
    public static IEnumerable<object?[]> ValidSettings()
    {
        (string Property, object?[] Values)[] cases =
        [
            ("Path", [null, "./bin", "./bin with spaces/伺服器"]),
            ("Host", ["127.0.0.1", "0.0.0.0", "255.255.255.255", "::1", "::", "2001:db8::1", "::ffff:127.0.0.1", "fe80::1%1"]),
            ("Port", [1, 65535]),
            ("ApiKey", [null, "test-key", "a", "key-._~+/=="]),
            ("Verbosity", [0, 5]),
            ("ContextSize", [0, int.MaxValue]),
            ("Temperature", [null, 0f, float.Epsilon, float.MaxValue]),
            ("TopP", [null, 0f, 1f]),
            ("TopK", [null, 0, int.MaxValue]),
            ("MinP", [null, 0f, 1f]),
            ("PresencePenalty", [null, 0f, float.MinValue, float.MaxValue]),
            ("RepeatPenalty", [null, 1f, float.BitIncrement(1f / float.MaxValue), float.MaxValue]),
            ("FrequencyPenalty", [null, 0f, float.MinValue, float.MaxValue]),
            ("StartupTimeout", [TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(uint.MaxValue - 1), Timeout.InfiniteTimeSpan]),
            ("OutputBufferCapacity", [null, 1, int.MaxValue])
        ];
        foreach ((string Property, object?[] Values) test in cases)
        {
            foreach (object? value in test.Values)
            {
                yield return [test.Property, value, false];
                yield return [test.Property, value, true];
            }
        }
    }

    public static IEnumerable<object?[]> InvalidSettings()
    {
        (string Property, object?[] Values, bool Numeric)[] cases =
        [
            ("Path", ["", " ", "\t\r\n", "bin\0secret"], false),
            ("Host", [null, "", " ", "localhost", "127.0.0.1:8080", "http://127.0.0.1", "127.1", "2130706433", "0x7f000001", "0177.0.0.1", "127.0.0.256", "127.0.0.1,::1", "[::1]", "::gg", " ::1", "::1\0"], false),
            ("Port", [int.MinValue, -1, 0, 65536, int.MaxValue], true),
            ("ApiKey", ["", " ", "secret one", "secret,other", "secret\tkey", "secret\r\nheader", "secret\0key", "secret\u007fkey", "secret\"key", "secret'key", "secret\u00a0key", "secret\\key", "secret;key", "secret=key", "=secret", "秘密"], false),
            ("SslKeyFile", ["", " ", "\t\r\n", "key\0secret"], false),
            ("SslCertFile", ["", " ", "\t\r\n", "cert\0secret"], false),
            ("Verbosity", [int.MinValue, -1, 6, int.MaxValue], true),
            ("ContextSize", [-1, int.MinValue], true),
            ("Temperature", [-float.Epsilon, float.MinValue], true),
            ("TopP", [-float.Epsilon, float.BitIncrement(1f)], true),
            ("TopK", [-1, int.MinValue], true),
            ("MinP", [-float.Epsilon, float.BitIncrement(1f)], true),
            ("RepeatPenalty", [-1f, 0f, -0f, float.Epsilon, float.BitDecrement(1f / float.MaxValue)], true),
            ("StartupTimeout", [
                TimeSpan.Zero, TimeSpan.FromTicks(-1), TimeSpan.FromMilliseconds(-2), TimeSpan.MinValue,
                TimeSpan.FromMilliseconds(uint.MaxValue - 1).Add(TimeSpan.FromTicks(1)), TimeSpan.MaxValue
            ], true),
            ("OutputBufferCapacity", [0, -1, int.MinValue], true)
        ];
        foreach ((string Property, object?[] Values, bool Numeric) test in cases)
        {
            foreach (object? value in test.Values)
            {
                yield return [test.Property, value, test.Numeric, false];
                yield return [test.Property, value, test.Numeric, true];
            }
        }

        foreach (string property in new[] { "Temperature", "TopP", "MinP", "PresencePenalty", "RepeatPenalty", "FrequencyPenalty" })
        {
            foreach (float value in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity })
            {
                yield return [property, value, true, false];
                yield return [property, value, true, true];
            }
        }

        foreach (object? value in new object?[] { null, "", " ", "\t\r\n", "model\0secret" })
        {
            yield return ["Model", value, false, false];
            yield return ["ModelsPreset", value, false, true];
        }

        foreach (string value in new[] { "", " ", "\t\r\n", "projector\0secret" })
        {
            yield return ["Projector", value, false, false];
        }

        yield return ["ModelsMax", -1, true, true];
        yield return ["ModelsMax", int.MinValue, true, true];
    }

    [TestMethod]
    public void NullParameterObjectIsRejected()
    {
        Assert.AreEqual("parameters", Assert.ThrowsExactly<ArgumentNullException>(() => ServerParametersValidator.Validate(null!)).ParamName);
    }

    [TestMethod]
    [DynamicData(nameof(ValidSettings))]
    public void BothModesAcceptSharedBoundaries(string propertyName, object? value, bool router)
    {
        ServerParameters parameters = CreateParameters(router, propertyName, value);

        ServerParametersValidator.Validate(parameters);

        Assert.AreEqual(value, parameters.GetType().GetProperty(propertyName)!.GetValue(parameters));
    }

    [TestMethod]
    [DynamicData(nameof(InvalidSettings))]
    public void BothModesRejectInvalidSettingsWithSafePropertyIdentification(string propertyName, object? value, bool numeric, bool router)
    {
        ServerParameters parameters = CreateParameters(router, propertyName, value);
        ArgumentException error = numeric
            ? Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ServerParametersValidator.Validate(parameters))
            : Assert.ThrowsExactly<ArgumentException>(() => ServerParametersValidator.Validate(parameters));

        Assert.AreEqual(propertyName, error.ParamName);
        if (propertyName == nameof(ServerParameters.ApiKey))
        {
            Assert.IsFalse(error is ArgumentOutOfRangeException);
            if (value is string key && !string.IsNullOrWhiteSpace(key))
            {
                Assert.IsFalse(error.ToString().Contains(key, StringComparison.Ordinal));
            }
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(int.MaxValue)]
    public void RouterAcceptsUnlimitedAndPositiveModelLimits(int modelsMax)
    {
        RouterParameters parameters = new() { ModelsPreset = "presets.ini", ModelsMax = modelsMax };

        ServerParametersValidator.Validate(parameters);

        Assert.AreEqual(modelsMax, parameters.ModelsMax);
    }

    [TestMethod]
    public void ValidationLeavesFilesystemAndModelContentsToLaterPhases()
    {
        ModelParameters model = new() { Model = "./missing model 模型.gguf", Projector = "./missing projector.gguf", Path = "./missing bin" };
        RouterParameters router = new() { ModelsPreset = "./missing presets.ini", Path = "./missing bin" };

        ServerParametersValidator.Validate(model);
        ServerParametersValidator.Validate(router);

        Assert.AreEqual("./missing model 模型.gguf", model.Model);
        Assert.AreEqual("./missing projector.gguf", model.Projector);
        Assert.AreEqual("./missing presets.ini", router.ModelsPreset);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SettingsDoNotGenerateCredentialBearingStringRepresentations(bool router)
    {
        const string key = "private-test-credential";
        ServerParameters parameters = CreateParameters(router, nameof(ServerParameters.ApiKey), key);

        Assert.IsFalse(parameters.ToString()!.Contains(key, StringComparison.Ordinal));
        ServerParametersValidator.Validate(parameters);
    }
}