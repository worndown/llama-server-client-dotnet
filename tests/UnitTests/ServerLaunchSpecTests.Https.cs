using System.Net;
using System.Security.Cryptography.X509Certificates;
using LLamaServerClient;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;

namespace UnitTests;

public sealed partial class ServerLaunchSpecTests
{
    public static IEnumerable<object[]> EndpointCases()
    {
        (string Host, int Port, string Endpoint, string Address)[] cases =
        [
            ("127.0.0.1", 62888, "http://127.0.0.1:62888/", "127.0.0.1"),
            ("192.0.2.1", 62889, "http://192.0.2.1:62889/", "192.0.2.1"),
            ("::1", 62888, "http://[::1]:62888/", "::1"),
            ("2001:db8::1", 80, "http://[2001:db8::1]/", "2001:db8::1"),
            ("0.0.0.0", 65535, "http://127.0.0.1:65535/", "127.0.0.1"),
            ("::", 1, "http://[::1]:1/", "::1")
        ];
        foreach (bool router in new[] { false, true })
        {
            foreach ((string Host, int Port, string Endpoint, string Address) item in cases)
            {
                yield return [router, item.Host, item.Port, item.Endpoint, item.Address];
            }
        }
    }

    [TestMethod]
    [DynamicData(nameof(EndpointCases))]
    public void EndpointUsesTheEffectiveIpAndPreservesTheBindAddress(bool router, string host, int port, string endpoint, string address)
    {
        using LaunchFiles files = new();
        ServerLaunchSpec spec = files.Build(CreateParameters(router, ("Host", host), ("Port", port)));

        Assert.AreEqual(new Uri(endpoint), spec.BaseUri);
        Assert.AreEqual(IPAddress.Parse(address), spec.ConnectionAddress);
        Assert.AreEqual(port, spec.Port);
        CollectionAssert.AreEqual(new[] { "--host", host, "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            spec.Arguments.Take(4).ToArray());
        Assert.IsTrue(spec.BaseUri.AbsolutePath.EndsWith('/'));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void HttpsCarriesTrustAndUsesDnsIdentityOnlyForTheClientUri(bool router)
    {
        using LaunchFiles files = new();
        using X509Certificate2 certificate = TestCertificates.CreateServer();
        ServerCertificateTrust trust = ServerCertificateTrust.FromSelfSignedCertificate(certificate);
        foreach (string host in new[] { "127.0.0.1", "::1", "0.0.0.0", "::" })
        {
            foreach (string? name in new[] { null, "server.example" })
            {
                ServerParameters parameters = CreateParameters(router, ("Host", host), ("Port", 62889),
                    ("SslKeyFile", "certificates/server key.pem"), ("SslCertFile", files.GetPath("certificates/server 模型.pem")),
                    ("TlsServerName", name), ("ServerTrust", trust));
                parameters.AdditionalProperties.Add("api_prefix", "/api/v1/");
                ServerLaunchSpec spec = files.Build(parameters);

                Assert.AreEqual("https", spec.BaseUri.Scheme);
                Assert.AreEqual(name ?? (spec.ConnectionAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                    ? "[" + spec.ConnectionAddress + "]"
                    : spec.ConnectionAddress.ToString()), spec.BaseUri.Host);
                Assert.AreEqual("/api/v1/", spec.BaseUri.AbsolutePath);
                Assert.AreEqual(host, spec.Arguments[1]);
                Assert.AreEqual(IPAddress.Parse(host is "0.0.0.0" ? "127.0.0.1" : host is "::" ? "::1" : host), spec.ConnectionAddress);
                Assert.AreSame(trust, spec.ServerTrust);
                CollectionAssert.AreEqual(new[]
                {
                    "--ssl-key-file", files.GetPath("certificates/server key.pem"),
                    "--ssl-cert-file", files.GetPath("certificates/server 模型.pem")
                }, spec.Arguments.Skip(4).Take(4).ToArray());
                Assert.AreEqual(1, spec.Arguments.Count(token => token == "--ssl-key-file"));
                Assert.AreEqual(1, spec.Arguments.Count(token => token == "--ssl-cert-file"));
                CollectionAssert.AreEqual(new[] { "--api-prefix", "/api/v1" }, spec.Arguments.TakeLast(2).ToArray());
                Assert.IsFalse(spec.Arguments.Contains("--tls-server-name"));
                Assert.IsFalse(spec.Arguments.Contains("--server-trust"));
                Assert.IsFalse(spec.Arguments.Contains("server.example"));
            }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MissingPemFilesAreReportedBeforeLaunchWithoutLoadingPrivateKeys(bool router)
    {
        using LaunchFiles files = new();
        foreach (string property in new[] { "SslKeyFile", "SslCertFile" })
        {
            ServerParameters parameters = CreateParameters(router, ("SslKeyFile", "certificates/server key.pem"),
                ("SslCertFile", "certificates/server 模型.pem"), (property, "missing.pem"), ("ApiKey", TestKey));
            FileNotFoundException error = Assert.ThrowsExactly<FileNotFoundException>(() => files.Build(parameters));
            StringAssert.Contains(error.Message, property);
            Assert.AreEqual(files.GetPath("missing.pem"), error.FileName);
            AssertSafeDiagnostic(error);
        }

        // Plain fixture text is sufficient: private-key parsing belongs to llama-server.
        ServerLaunchSpec spec = files.Build(CreateParameters(router, ("SslKeyFile", "certificates/server key.pem"),
            ("SslCertFile", "certificates/server 模型.pem")));
        Assert.AreEqual("https", spec.BaseUri.Scheme);
        Assert.IsNull(spec.ServerTrust);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PemOptionsAndUnderscoreAliasesCannotOverrideTypedHttpsPaths(bool router)
    {
        using LaunchFiles files = new();
        foreach (string name in new[] { "ssl-key-file", "ssl-cert-file", "ssl_key_file", "ssl_cert_file" })
        {
            ServerParameters parameters = CreateParameters(router, ("SslKeyFile", "certificates/server key.pem"),
                ("SslCertFile", "certificates/server 模型.pem"), ("ApiKey", TestKey));
            parameters.AdditionalProperties.Add(name, "override.pem");
            ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => files.Build(parameters));
            Assert.AreEqual($"AdditionalProperties[{name}]", error.ParamName);
            StringAssert.Contains(error.Message, name.Contains("key", StringComparison.Ordinal) ? "SslKeyFile" : "SslCertFile");
            AssertSafeDiagnostic(error);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PrefixIsOneLiteralPathWithExactlyOneTrailingUriSlash(bool router)
    {
        using LaunchFiles files = new();
        foreach ((string Input, string Option, string Path) item in new[]
                 {
                     (Input: "/", Option: "", Path: "/"), (Input: "/api", Option: "/api", Path: "/api/"),
                     (Input: "/api/v1///", Option: "/api/v1", Path: "/api/v1/"),
                     (Input: "/café 模型", Option: "/café 模型", Path: "/caf%C3%A9%20%E6%A8%A1%E5%9E%8B/")
                 })
        {
            ServerParameters parameters = CreateParameters(router);
            parameters.AdditionalProperties.Add("api-prefix", item.Input);
            ServerLaunchSpec spec = files.Build(parameters);
            Assert.AreEqual(item.Path, spec.BaseUri.AbsolutePath);
            CollectionAssert.AreEqual(new[] { "--api-prefix", item.Option }, spec.Arguments.TakeLast(2).ToArray());
            Assert.AreEqual(item.Input, parameters.AdditionalProperties["api-prefix"]);
            Assert.AreEqual(spec.BaseUri.AbsoluteUri + "models", new Uri(spec.BaseUri, "models").AbsoluteUri);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void InvalidPrefixesAreRejectedBeforeExecutableResolution(bool router)
    {
        object?[] prefixes =
        [
            null, true, 1, new[] { "/api" }, "", "relative", "https://example/api", "//example/api",
            "/api?query", "/api#fragment", "/api\\path", "/api\0", "/api\n", "/./api", "/api/../v1",
            "/api/%2e%2e/v1", "/%2E/api", "/api/%2f..", "/api/%5c..", "/api/%00", "/api/%0a",
            "/api/%", "/api/%2", "/api/%zz"
        ];
        foreach (object? prefix in prefixes)
        {
            ServerParameters parameters = CreateParameters(router, ("ApiKey", TestKey));
            parameters.AdditionalProperties.Add("api-prefix", prefix!);
            ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => ServerLaunchSpecBuilder.Build(parameters,
                Path.GetTempPath(), OperatingSystem.IsWindows(), []));
            Assert.AreEqual("AdditionalProperties[api-prefix]", error.ParamName);
            AssertSafeDiagnostic(error);
        }
    }
}