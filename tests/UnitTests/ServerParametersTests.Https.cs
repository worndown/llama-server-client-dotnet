using System.Security.Cryptography.X509Certificates;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;

namespace UnitTests;

public sealed partial class ServerParametersTests
{
    public static IEnumerable<object[]> InvalidTlsNames()
    {
        string[] names =
        [
            "", " ", "localhost ", "localhost\0", "https://localhost", "localhost:62888", "localhost/path", "localhost?query",
            "localhost#fragment", "user@localhost", "127.0.0.1", "::1", "[::1]", "*.example", "-server.example",
            "server-.example", "server_name.example", "server..example", ".example", ".", new string('a', 64) + ".example",
            string.Join('.', Enumerable.Repeat(new string('a', 63), 4))
        ];
        foreach (string name in names)
        {
            yield return [name, false];
            yield return [name, true];
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void BothModesAcceptPairedHttpsPathsWithOptionalTrustAndDnsIdentity(bool router)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServer();
        ServerCertificateTrust?[] policies =
        [
            null,
            ServerCertificateTrust.FromSelfSignedCertificate(certificate),
            ServerCertificateTrust.FromCertificateAuthority(certificate)
        ];
        foreach (ServerCertificateTrust? trust in policies)
        {
            foreach (string? name in new[]
                     {
                         null, "localhost", "server.example", "server-1.example.", "münchen.example",
                         new string('a', 63) + ".example",
                         string.Join('.', new string('a', 63), new string('b', 63), new string('c', 63), new string('d', 61))
                     })
            {
                ServerParameters parameters = router
                    ? new RouterParameters
                    {
                        ModelsPreset = "presets.ini", Host = "::1", SslKeyFile = "./certificates/server key.pem",
                        SslCertFile = "./certificates/server 模型.pem", ServerTrust = trust, TlsServerName = name
                    }
                    : new ModelParameters
                    {
                        Model = "chat.gguf", Host = "::1", SslKeyFile = "./certificates/server key.pem",
                        SslCertFile = "./certificates/server 模型.pem", ServerTrust = trust, TlsServerName = name
                    };

                ServerParametersValidator.Validate(parameters);

                Assert.AreEqual("::1", parameters.Host);
                Assert.AreEqual("./certificates/server key.pem", parameters.SslKeyFile);
                Assert.AreEqual("./certificates/server 模型.pem", parameters.SslCertFile);
                Assert.AreSame(trust, parameters.ServerTrust);
                Assert.AreEqual(name, parameters.TlsServerName);
            }
        }
    }

    [TestMethod]
    [DataRow(false, "SslKeyFile", "SslCertFile")]
    [DataRow(false, "SslCertFile", "SslKeyFile")]
    [DataRow(true, "SslKeyFile", "SslCertFile")]
    [DataRow(true, "SslCertFile", "SslKeyFile")]
    public void BothModesRejectIncompletePemPairs(bool router, string suppliedProperty, string missingProperty)
    {
        ServerParameters parameters = CreateParameters(router, suppliedProperty, "server.pem");

        ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => ServerParametersValidator.Validate(parameters));

        Assert.AreEqual(missingProperty, error.ParamName);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void BothModesRejectTrustAndDnsIdentityOnHttp(bool router)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServer();
        ServerParameters trustedHttp = CreateParameters(router, nameof(ServerParameters.ServerTrust),
            ServerCertificateTrust.FromSelfSignedCertificate(certificate));
        ServerParameters namedHttp = CreateParameters(router, nameof(ServerParameters.TlsServerName), "localhost");

        Assert.AreEqual("ServerTrust", Assert.ThrowsExactly<ArgumentException>(() => ServerParametersValidator.Validate(trustedHttp)).ParamName);
        Assert.AreEqual("TlsServerName", Assert.ThrowsExactly<ArgumentException>(() => ServerParametersValidator.Validate(namedHttp)).ParamName);
    }

    [TestMethod]
    [DynamicData(nameof(InvalidTlsNames))]
    public void BothModesRejectInvalidDnsIdentities(string name, bool router)
    {
        ServerParameters parameters = router
            ? new RouterParameters { ModelsPreset = "presets.ini", SslKeyFile = "key.pem", SslCertFile = "cert.pem", TlsServerName = name }
            : new ModelParameters { Model = "chat.gguf", SslKeyFile = "key.pem", SslCertFile = "cert.pem", TlsServerName = name };

        Assert.AreEqual("TlsServerName", Assert.ThrowsExactly<ArgumentException>(() => ServerParametersValidator.Validate(parameters)).ParamName);
    }
}