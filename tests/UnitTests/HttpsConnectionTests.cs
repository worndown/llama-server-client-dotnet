using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Server;
using LLamaServerClient.Transport;
using Microsoft.Extensions.AI;

namespace UnitTests;

[TestClass]
public sealed class HttpsConnectionTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [TestMethod]
    [DataRow(false, "localhost")]
    [DataRow(true, "localhost")]
    [DataRow(false, "127.0.0.1")]
    [DataRow(true, "127.0.0.1")]
    public async Task ExplicitTrustValidatesDnsAndIpIdentities(bool privateAuthority, string host)
    {
        using X509Certificate2 authority = TestCertificates.CreateAuthority();
        using X509Certificate2 certificate = TestCertificates.CreateServer(privateAuthority ? authority : null, host);
        ServerCertificateTrust trust = Trust(privateAuthority, authority, certificate);
        await using LoopbackHttpsServer endpoint = new(certificate, host);
        await using LLamaServer server = await ConnectAsync(endpoint, trust);

        Assert.AreEqual(endpoint.BaseUri, server.BaseUri);
        Assert.AreEqual("loopback", server.BuildInfo);
        Assert.AreEqual(ModelStatus.Loaded, server.Models.Single().Status);
        Assert.IsTrue((await server.CheckHealthAsync().WaitAsync(Watchdog)).Success);
        Assert.IsTrue(endpoint.Requests.All(request => request.Authorization is null));
    }

    [TestMethod]
    [DataRow("untrusted")]
    [DataRow("wrong_ca")]
    [DataRow("same_subject")]
    public async Task UntrustedCertificatesFailBeforeSendingCredentials(string scenario)
    {
        using X509Certificate2 authority = TestCertificates.CreateAuthority();
        using X509Certificate2 otherAuthority = TestCertificates.CreateAuthority();
        using X509Certificate2 certificate = TestCertificates.CreateServer(scenario == "wrong_ca" ? authority : null);
        using X509Certificate2 otherCertificate = TestCertificates.CreateServer();
        ServerCertificateTrust? trust = scenario switch
        {
            "wrong_ca" => ServerCertificateTrust.FromCertificateAuthority(otherAuthority),
            "same_subject" => ServerCertificateTrust.FromSelfSignedCertificate(otherCertificate),
            _ => null
        };
        await using LoopbackHttpsServer endpoint = new(certificate);
        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => ConnectAsync(endpoint, trust, "secret-key"));

        Assert.AreEqual(HttpRequestError.SecureConnectionError, error.HttpRequestError);
        Assert.IsNotNull(error.InnerException);
        Assert.IsNull(error.StatusCode);
        Assert.AreEqual(1, endpoint.Handshakes);
        Assert.IsEmpty(endpoint.Requests);
        Assert.IsFalse(error.ToString().Contains("secret-key", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false, "expired")]
    [DataRow(true, "expired")]
    [DataRow(false, "future")]
    [DataRow(true, "future")]
    [DataRow(false, "wrong_name")]
    [DataRow(true, "wrong_name")]
    [DataRow(false, "wrong_usage")]
    [DataRow(true, "wrong_usage")]
    public async Task ExplicitTrustPreservesTlsPolicyValidation(bool privateAuthority, string scenario)
    {
        using X509Certificate2 authority = TestCertificates.CreateAuthority();
        using X509Certificate2 certificate = TestCertificates.CreateServer(
            privateAuthority ? authority : null,
            host: scenario == "wrong_name" ? "other.example" : "localhost",
            validity: scenario,
            serverAuthentication: scenario != "wrong_usage");
        await using LoopbackHttpsServer endpoint = new(certificate);
        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => ConnectAsync(endpoint, Trust(privateAuthority, authority, certificate), "secret-key"));

        Assert.AreEqual(HttpRequestError.SecureConnectionError, error.HttpRequestError);
        Assert.IsEmpty(endpoint.Requests);
        Assert.AreEqual(1, endpoint.Handshakes);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("valid-key")]
    [DataRow("invalid-key")]
    public async Task BearerAuthenticationRemainsIndependentOfTls(string? key)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServer();
        await using LoopbackHttpsServer endpoint = new(certificate) { ApiKey = "valid-key" };
        ServerCertificateTrust trust = ServerCertificateTrust.FromSelfSignedCertificate(certificate);
        if (key == "valid-key")
        {
            await using LLamaServer server = await ConnectAsync(endpoint, trust, key);
            Assert.IsTrue((await server.CheckHealthAsync().WaitAsync(Watchdog)).Success);
            Assert.IsTrue(endpoint.Requests.All(request => request.Authorization == "Bearer valid-key"));
        }
        else
        {
            HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => ConnectAsync(endpoint, trust, key));
            Assert.AreEqual(HttpStatusCode.Unauthorized, error.StatusCode);
            Assert.AreEqual(key is null ? null : $"Bearer {key}", endpoint.Requests.Single().Authorization);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StreamingAndSseReconnectUseTheSameTrust(bool privateAuthority)
    {
        using X509Certificate2 authority = TestCertificates.CreateAuthority();
        using X509Certificate2 certificate = TestCertificates.CreateServer(privateAuthority ? authority : null);
        ServerCertificateTrust trust = Trust(privateAuthority, authority, certificate);
        await using LoopbackHttpsServer endpoint = new(certificate) { ApiKey = "valid-key" };
        await using LLamaServer server = await ConnectAsync(endpoint, trust, "valid-key");
        endpoint.CloseFirstEventConnection.SetResult();
        await endpoint.SecondEventRequest.Task.WaitAsync(Watchdog);

        ChatCompletionModel model = server.Models.OfType<ChatCompletionModel>().Single();
        using CancellationTokenSource ready = new(Watchdog);
        while (model.Status != ModelStatus.Loaded || !model.PropertiesInitialized)
        {
            await Task.Delay(10, ready.Token);
        }

        ChatResponse response = await model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hello")])
            .ToChatResponseAsync().WaitAsync(Watchdog);

        Assert.AreEqual("Hello", response.Text);
        Assert.AreEqual(ChatFinishReason.Stop, response.FinishReason);
        Assert.IsNull(server.EventFailure);
        using JsonDocument request = JsonDocument.Parse(endpoint.Requests.Single(item => item.Target == "/v1/chat/completions").Body);
        Assert.IsTrue(request.RootElement.GetProperty("stream").GetBoolean());
        Assert.AreEqual(2, endpoint.Requests.Count(request => request.Target == "/models/sse"));
        Assert.IsTrue(endpoint.Handshakes >= 7);
        Assert.IsTrue(endpoint.Requests.All(request => request.Authorization == "Bearer valid-key"));
    }

    [TestMethod]
    public async Task SelfSignedTrustRejectsAnotherLeafInAnOtherwiseValidChain()
    {
        using X509Certificate2 authority = TestCertificates.CreateAuthority();
        using X509Certificate2 certificate = TestCertificates.CreateServer(authority);
        await using LoopbackHttpsServer endpoint = new(certificate);
        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => ConnectAsync(
            endpoint, ServerCertificateTrust.FromSelfSignedCertificate(authority), "secret-key"));
        Assert.AreEqual(HttpRequestError.SecureConnectionError, error.HttpRequestError);
        Assert.IsEmpty(endpoint.Requests);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TrustOutlivesTheOriginalCertificateAndCopiesNoPrivateKey(bool privateAuthority)
    {
        using X509Certificate2 authority = TestCertificates.CreateAuthority();
        using X509Certificate2 certificate = TestCertificates.CreateServer(privateAuthority ? authority : null);
        X509Certificate2 original = X509CertificateLoader.LoadPkcs12((privateAuthority ? authority : certificate).Export(X509ContentType.Pkcs12), null);
        Assert.IsTrue(original.HasPrivateKey);
        ServerCertificateTrust trust = Trust(privateAuthority, original, original);
        original.Dispose();
        using X509Certificate2 copy = trust.CreateCertificate();
        Assert.IsFalse(copy.HasPrivateKey);
        Assert.IsFalse(trust.ToString()!.Contains(Convert.ToBase64String(copy.RawData), StringComparison.Ordinal));
        await using LoopbackHttpsServer endpoint = new(certificate);
        await using LLamaServer server = await ConnectAsync(endpoint, trust);
        Assert.IsTrue((await server.CheckHealthAsync().WaitAsync(Watchdog)).Success);
    }

    [TestMethod]
    [DataRow("https://other.example/props")]
    [DataRow("http://localhost/props")]
    public async Task SdkHttpsTransportDoesNotFollowRedirects(string location)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServer();
        await using LoopbackHttpsServer endpoint = new(certificate)
        {
            Respond = _ => new LoopbackHttpsServer.Response("{}", 302, Location: location)
        };
        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => ConnectAsync(
            endpoint, ServerCertificateTrust.FromSelfSignedCertificate(certificate), "secret-key"));
        Assert.AreEqual(HttpStatusCode.Found, error.StatusCode);
        Assert.HasCount(1, endpoint.Requests);
    }

    [TestMethod]
    [DataRow("failure")]
    [DataRow("cancellation")]
    [DataRow("active_cancellation")]
    [DataRow("disposal")]
    public async Task OwnedTransportAndCertificateAreReleased(string scenario)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServer();
        await using LoopbackHttpsServer endpoint = new(certificate);
        if (scenario == "failure")
        {
            endpoint.Respond = _ => new LoopbackHttpsServer.Response("{}", 500);
        }

        if (scenario == "active_cancellation")
        {
            endpoint.WithholdResponses = true;
        }

        using CancellationTokenSource cancellation = new();
        if (scenario == "cancellation")
        {
            cancellation.Cancel();
        }

        // Capture the SDK-created resources before running the same initialization and cleanup
        // path as the public factories, including failure before the event supervisor starts.
        LLamaServer server = (LLamaServer)typeof(LLamaServer).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(ConnectionParameters)], null)!.Invoke(
            [new ConnectionParameters { BaseUri = endpoint.BaseUri, ServerTrust = ServerCertificateTrust.FromSelfSignedCertificate(certificate) }]);
        RestClient client = (RestClient)Field(server, "client");
        HttpClient httpClient = (HttpClient)Field(client, "httpClient");
        X509Certificate2 ownedCertificate = (X509Certificate2)Field(client, "trustCertificate");
        Task<LLamaServer> connecting = (Task<LLamaServer>)typeof(LLamaServer).GetMethod(
            "ConnectInitializedAsync", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [server, cancellation.Token])!;
        if (scenario == "failure")
        {
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => connecting.WaitAsync(Watchdog));
        }
        else if (scenario == "cancellation")
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => connecting.WaitAsync(Watchdog));
        }
        else if (scenario == "active_cancellation")
        {
            await endpoint.FirstRequest.Task.WaitAsync(Watchdog);
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => connecting.WaitAsync(Watchdog));
            await endpoint.RequestConnectionClosed.Task.WaitAsync(Watchdog);
        }
        else
        {
            Assert.AreSame(server, await connecting.WaitAsync(Watchdog));
            await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
            await endpoint.EventConnectionClosed.Task.WaitAsync(Watchdog);
        }

        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => httpClient.GetAsync(endpoint.BaseUri));
        Assert.AreEqual(IntPtr.Zero, ownedCertificate.Handle);
    }

    [TestMethod]
    public async Task WithheldResponseConnectionSignalsClosureAfterTcpReset()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServer();
        await using LoopbackHttpsServer endpoint = new(certificate) { WithholdResponses = true };
        using CancellationTokenSource timeout = new(Watchdog);
        using TcpClient connection = new(AddressFamily.InterNetwork);
        await connection.ConnectAsync(IPAddress.Loopback, endpoint.BaseUri.Port, timeout.Token);
        await using SslStream stream = new(connection.GetStream(), leaveInnerStreamOpen: true);
        X509ChainPolicy policy = new()
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck
        };
        policy.CustomTrustStore.Add(certificate);
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            CertificateChainPolicy = policy
        }, timeout.Token);
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /props HTTP/1.1\r\nHost: localhost\r\n\r\n"), timeout.Token);
        await stream.FlushAsync(timeout.Token);
        await endpoint.FirstRequest.Task.WaitAsync(Watchdog);

        // Close TCP before disposing SslStream to reset the socket without a TLS close_notify.
        connection.LingerState = new LingerOption(true, 0);
        connection.Dispose();

        await endpoint.RequestConnectionClosed.Task.WaitAsync(Watchdog);
        // TLS implementations can surface a TCP reset as EOF instead of an exception.
        // Closure must be signaled either way; any recorded error must describe the reset.
        if (endpoint.ConnectionErrors.TryDequeue(out Exception? error))
        {
            Assert.IsInstanceOfType<IOException>(error);
            Assert.IsInstanceOfType<SocketException>(error.InnerException);
            Assert.IsTrue(((SocketException)error.InnerException).SocketErrorCode is
                SocketError.ConnectionReset or SocketError.ConnectionAborted);
        }

        Assert.IsEmpty(endpoint.ConnectionErrors);
    }

    private static object Field(object instance, string name)
        => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static ServerCertificateTrust Trust(bool privateAuthority, X509Certificate2 authority, X509Certificate2 certificate)
        => privateAuthority ? ServerCertificateTrust.FromCertificateAuthority(authority) : ServerCertificateTrust.FromSelfSignedCertificate(certificate);

    private static Task<LLamaServer> ConnectAsync(LoopbackHttpsServer endpoint, ServerCertificateTrust? trust, string? key = null)
        => LLamaServer.ConnectAsync(new ConnectionParameters { BaseUri = endpoint.BaseUri, ApiKey = key, ServerTrust = trust }).WaitAsync(Watchdog);
}
