using System.Diagnostics;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LLamaServerClient.Server;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
public sealed class HttpsTransportTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task OwnedFactoryRetainsRoutingAndRevocationAndOwnsItsResources(bool pinLeaf, bool existingChainPolicy)
    {
        using X509Certificate2 certificate = TestCertificates.CreateAuthority();
        ServerCertificateTrust trust = pinLeaf ? ServerCertificateTrust.FromSelfSignedCertificate(certificate) : ServerCertificateTrust.FromCertificateAuthority(certificate);
        SocketsHttpHandler handler = new() { UseProxy = false };
        handler.ConnectCallback = (_, _) => throw new AssertFailedException("No socket should be opened.");
        if (existingChainPolicy)
        {
            handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy { RevocationMode = X509RevocationMode.Online };
        }
        else
        {
            handler.SslOptions.CertificateRevocationCheckMode = X509RevocationMode.Online;
        }

        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        RestClient client = RestClient.CreateOwned(new Uri("https://localhost/"), null, trust, handler);
        using (client)
        {
            X509ChainPolicy? policy = handler.SslOptions.CertificateChainPolicy;
            Assert.IsNotNull(policy);
            Assert.AreEqual(X509ChainTrustMode.CustomRootTrust, policy.TrustMode);
            Assert.AreEqual(X509RevocationMode.Online, policy.RevocationMode);
            Assert.AreEqual(X509VerificationFlags.NoFlag, policy.VerificationFlags);
            Assert.AreEqual(1, policy.CustomTrustStore.Count);
            Assert.IsFalse(policy.CustomTrustStore[0].HasPrivateKey);
            Assert.AreEqual(certificate.Thumbprint, policy.CustomTrustStore[0].Thumbprint);
            Assert.AreEqual("1.3.6.1.5.5.7.3.1", policy.ApplicationPolicy[0].Value);
            Assert.IsFalse(handler.AllowAutoRedirect);
            Assert.IsFalse(handler.UseProxy);
            Assert.IsNotNull(handler.ConnectCallback);
            if (pinLeaf)
            {
                Assert.IsNotNull(handler.SslOptions.RemoteCertificateValidationCallback);
                Assert.IsFalse(handler.SslOptions.RemoteCertificateValidationCallback(this, certificate, null, SslPolicyErrors.RemoteCertificateNameMismatch));
                Assert.IsTrue(handler.SslOptions.RemoteCertificateValidationCallback(this, certificate, null, SslPolicyErrors.None));
            }
            else
            {
                Assert.IsNull(handler.SslOptions.RemoteCertificateValidationCallback);
            }
        }

        Assert.AreEqual(IntPtr.Zero, handler.SslOptions.CertificateChainPolicy!.CustomTrustStore[0].Handle);
        await AssertDisposedHandlerAsync(handler);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SystemTrustUsesDefaultTlsValidation(bool previousValidation)
    {
        SocketsHttpHandler handler = new();
        if (previousValidation)
        {
            handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.Online
            };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        }

        using (RestClient client = RestClient.CreateOwned(new Uri("https://localhost/"), null, null, handler))
        {
            Assert.IsNull(handler.SslOptions.CertificateChainPolicy);
            Assert.IsNull(handler.SslOptions.RemoteCertificateValidationCallback);
            Assert.AreEqual(previousValidation ? X509RevocationMode.Online : X509RevocationMode.NoCheck,
                handler.SslOptions.CertificateRevocationCheckMode);
            Assert.IsFalse(handler.AllowAutoRedirect);
        }

        await AssertDisposedHandlerAsync(handler);
    }

    [TestMethod]
    [DataRow("validation")]
    [DataRow("configuration")]
    public async Task OwnedFactoryCleansUpConstructionFailures(string stage)
    {
        using X509Certificate2 certificate = TestCertificates.CreateAuthority();
        SocketsHttpHandler handler = new();
        if (stage == "configuration")
        {
            handler.Dispose();
        }

        Uri uri = new(stage == "validation" ? "http://localhost/" : "https://localhost/");
        Func<RestClient> create = () => RestClient.CreateOwned(uri, null, ServerCertificateTrust.FromCertificateAuthority(certificate), handler);
        if (stage == "validation")
        {
            Assert.ThrowsExactly<ArgumentException>(create);
        }
        else
        {
            Assert.ThrowsExactly<ObjectDisposedException>(create);
        }

        await AssertDisposedHandlerAsync(handler);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task TlsFailureAndSseDiagnosticsExcludeSecretsAndCertificateContents()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServer();
        using RSA key = certificate.GetRSAPrivateKey()!;
        string privateKey = key.ExportPkcs8PrivateKeyPem();
        using StringWriter output = new();
        using TextWriterTraceListener listener = new(output);
        Trace.Listeners.Add(listener);
        try
        {
            await using LoopbackHttpsServer endpoint = new(certificate) { ApiKey = "secret-api-key" };
            ConnectionParameters parameters = new() { BaseUri = endpoint.BaseUri, ApiKey = endpoint.ApiKey };
            HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
                LLamaServer.ConnectAsync(parameters).WaitAsync(Watchdog));
            ServerCertificateTrust trust = ServerCertificateTrust.FromSelfSignedCertificate(certificate);
            await using LLamaServer server = await LLamaServer.ConnectAsync(new ConnectionParameters
            {
                BaseUri = endpoint.BaseUri,
                ApiKey = endpoint.ApiKey,
                ServerTrust = trust
            }).WaitAsync(Watchdog);
            endpoint.CloseFirstEventConnection.SetResult();
            await endpoint.SecondEventRequest.Task.WaitAsync(Watchdog);
            listener.Flush();
            string diagnostics = output + error.ToString() + parameters + trust;
            Assert.IsTrue(output.ToString().Contains("SSE disconnected:", StringComparison.Ordinal));
            Assert.IsFalse(diagnostics.Contains(endpoint.ApiKey, StringComparison.Ordinal));
            Assert.IsFalse(diagnostics.Contains(Convert.ToBase64String(certificate.RawData), StringComparison.Ordinal));
            Assert.IsFalse(diagnostics.Contains(certificate.ExportCertificatePem(), StringComparison.Ordinal));
            Assert.IsFalse(diagnostics.Contains(privateKey, StringComparison.Ordinal));
            Assert.IsFalse(diagnostics.Contains("BEGIN PRIVATE KEY", StringComparison.Ordinal));
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    }

    private static async Task AssertDisposedHandlerAsync(SocketsHttpHandler handler)
    {
        using HttpMessageInvoker invoker = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, "https://localhost/");
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => invoker.SendAsync(request, CancellationToken.None));
    }
}