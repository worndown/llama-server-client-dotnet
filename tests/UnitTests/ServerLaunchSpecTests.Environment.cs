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
    public void EnvironmentFilteringRemovesNativeOverridesAndPreservesUnrelatedSettings(bool router, bool isWindows)
    {
        using LaunchFiles files = new();
        Dictionary<string, string?> parent = new(StringComparer.Ordinal)
        {
            ["LLAMA_SERVER_ENDPOINT"] = "https://foreign.example:1234/wrong/",
            ["LLAMA_SERVER_API_KEY"] = "inherited-secret",
            ["LLAMA_ARG_HOST"] = "192.0.2.1",
            ["LLAMA_ARG_PORT"] = "1234",
            ["LLAMA_ARG_MODEL"] = "other.gguf",
            ["LLAMA_ARG_MODELS_PRESET"] = "other.ini",
            ["LLAMA_ARG_OFFLINE"] = "1",
            ["LLAMA_API_KEY"] = "native-secret",
            ["LLAMA_UNKNOWN_FUTURE"] = "override",
            ["LLAMACPP_UNKNOWN_FUTURE"] = "override",
            ["GGML_UNKNOWN_FUTURE"] = "override",
            ["MTMD_UNKNOWN_FUTURE"] = "override",
            ["HF_TOKEN"] = "hf-secret",
            ["AIP_MODE"] = "PREDICTION",
            ["AIP_HTTP_PORT"] = "1234",
            ["AIP_HEALTH_ROUTE"] = "/wrong-health",
            ["AIP_PREDICT_ROUTE"] = "/wrong-predict",
            ["PATH"] = "native tools",
            ["LD_LIBRARY_PATH"] = "shared libraries",
            ["DYLD_LIBRARY_PATH"] = "shared libraries",
            ["CUDA_VISIBLE_DEVICES"] = "0",
            ["UNRELATED"] = "preserved",
            ["NULL_VALUE"] = null,
            ["LLAMACPP"] = "preserved",
            ["GGML"] = "preserved",
            ["MTMD"] = "preserved",
            ["MY_LLAMA_SETTING"] = "preserved"
        };
        KeyValuePair<string, string?>[] originalParent = parent.ToArray();
        Dictionary<string, string?> applicationEnvironment = ReadEnvironment();
        foreach (string? key in new[] { null, TestKey })
        {
            ServerParameters parameters = CreateParameters(router, ("ApiKey", key));
            ServerLaunchSpec spec = files.Build(parameters, isWindows);
            Dictionary<string, string?> filtered = spec.FilterEnvironment(parent);
            string[] preserved =
            [
                "PATH", "LD_LIBRARY_PATH", "DYLD_LIBRARY_PATH", "CUDA_VISIBLE_DEVICES", "UNRELATED",
                "NULL_VALUE", "LLAMACPP", "GGML", "MTMD", "MY_LLAMA_SETTING"
            ];

            CollectionAssert.AreEquivalent(preserved, filtered.Keys.ToArray());
            foreach (string name in preserved)
            {
                Assert.AreEqual(parent[name], filtered[name]);
            }

            CollectionAssert.AreEqual(originalParent, parent.ToArray());
            Assert.AreEqual(new Uri("http://127.0.0.1:62888/"), spec.BaseUri);
            Assert.AreEqual(key, spec.ApiKey);
            Assert.AreEqual(key is not null, spec.Arguments.Contains("--api-key"));
            Assert.IsFalse(spec.Arguments.Contains("inherited-secret"));
            Assert.IsFalse(spec.Arguments.Contains("native-secret"));
            Assert.IsFalse(spec.ToString().Contains("inherited-secret", StringComparison.Ordinal));
            filtered["UNRELATED"] = "changed";
            Assert.AreEqual("preserved", parent["UNRELATED"]);
        }

        CollectionAssert.AreEquivalent(applicationEnvironment.ToArray(), ReadEnvironment().ToArray());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void EnvironmentNameCasingFollowsTheSelectedPlatform(bool router, bool isWindows)
    {
        using LaunchFiles files = new();
        string[] names =
        [
            "llama_arg_port", "LlAmA_server_api_key", "llamacpp_future", "ggml_future", "mtmd_future",
            "hf_token", "aip_mode", "aip_http_port", "aip_health_route", "aip_predict_route"
        ];
        Dictionary<string, string?> parent = names.ToDictionary(name => name, _ => (string?)"override", StringComparer.Ordinal);
        parent.Add("Path", "preserved");
        ServerLaunchSpec spec = files.Build(CreateParameters(router), isWindows);
        Dictionary<string, string?> filtered = spec.FilterEnvironment(parent);

        Assert.AreEqual(isWindows ? 1 : names.Length + 1, filtered.Count);
        foreach (string name in names)
        {
            Assert.AreEqual(!isWindows, filtered.ContainsKey(name));
        }

        Assert.AreEqual("preserved", filtered["Path"]);
        Assert.AreEqual(isWindows, filtered.ContainsKey("PATH"));
        Assert.AreEqual(names.Length + 1, parent.Count);
    }
}