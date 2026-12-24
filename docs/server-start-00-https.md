# Phase 0 · HTTPS and certificate trust

[Plan](server-start-plan.md) · [Windows HTTPS prerequisites](server-start-prerequisites.md) · Next [Public contract and settings](server-start-01-parameters.md)

**Outcome** — Applications can connect to an existing HTTPS endpoint using system trust, a private certificate authority (CA) or a specific self-signed server certificate. Verify the connection API and transport independently of process management. Both `StartAsync` overloads will reuse this transport in [phase 5](server-start-05-startup.md).

## 1. What llama-server supports

In llama.cpp revision `7b923e60a`, the certificate authenticates the **server** to the SDK. An optional API key authenticates requests independently. The following paths are relative to the supplied llama.cpp checkout.

| Source | Behavior relevant to the SDK |
| --- | --- |
| `tools/server/README.md` and `common/arg.cpp` | `--ssl-cert-file` takes a PEM certificate file and `--ssl-key-file` takes a PEM private key file. The build instructions describe OpenSSL 3. |
| `tools/server/server-http.cpp`, lines 248–265 and 348–389 | The HTTPS listener requires both files. An incomplete pair can select plain HTTP. A build without SSL support rejects a complete pair. API-key validation runs separately. |
| `vendor/cpp-httplib/httplib.h`, line 3543 and `httplib.cpp`, lines 15049–15079 | The library enables client-certificate verification when given a client CA file or directory. llama-server passes only its own certificate and key. |
| `tools/server/server-models.cpp`, `ROUTER_RESERVED_ARGS` | The router owns the TLS listener and removes the SSL arguments from worker presets. |

Applications connecting through a reverse proxy that requires mutual TLS can supply a configured `HttpClient`. Native mutual TLS, certificate generation by the SDK, automatic certificate installation and certificate rotation are outside this plan.

## 2. Make connection settings explicit

Remove `ConnectAsync(CancellationToken cancellationToken = default)` from [LLamaServer.cs](../src/LLamaServerClient/LLamaServer.cs). This is a breaking change for callers that omit the endpoint. Keep the existing URI overload, including its named arguments, and add the parameter-object overload.

```csharp
public static Task<LLamaServer> ConnectAsync(
    Uri baseUri,
    string? apiKey = null,
    HttpClient? httClient = null,
    CancellationToken cancellationToken = default);

public static Task<LLamaServer> ConnectAsync(
    ConnectionParameters parameters,
    CancellationToken cancellationToken = default);
```

```csharp
public sealed class ConnectionParameters
{
    public required Uri BaseUri { get; init; }
    public string? ApiKey { get; init; }
    public ServerCertificateTrust? ServerTrust { get; init; }
    public HttpClient? HttpClient { get; init; }
}
```

Add a sealed, immutable `ServerCertificateTrust` with a private constructor and two public factories.

```csharp
public static ServerCertificateTrust FromCertificateAuthority(
    X509Certificate2 certificate);

public static ServerCertificateTrust FromSelfSignedCertificate(
    X509Certificate2 certificate);
```

Capture an independent copy of the public certificate's DER bytes at factory invocation. The caller keeps ownership of the input certificate and can dispose it immediately. Never copy its private key. Keep credentials and certificate contents out of diagnostics and generated string representations.

Both connection overloads share URI normalization, initialization, cancellation and cleanup. Preserve existing validation for absolute HTTP or HTTPS endpoints without user information. Reject null required inputs, `ServerTrust` on HTTP and simultaneous `ServerTrust` and `HttpClient` before sending a request. Use the SDK's existing argument exception conventions. A null API key supplies no SDK bearer credential.

Applications choose how to obtain the endpoint and key. Update the [README](../README.md) to explain the migration alongside the existing URI example and remove the obsolete environment validation test. Integration test harnesses can continue reading `LLAMA_SERVER_ENDPOINT` and `LLAMA_SERVER_API_KEY` themselves.

### Connect to a self-signed endpoint

The application supplies `apiKey` and `cancellationToken` in both examples. The [.NET certificate loader](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.x509certificates.x509certificateloader.loadcertificatefromfile?view=net-10.0) accepts a public PEM or DER certificate.

```csharp
using LLamaServerClient;
using System.Security.Cryptography.X509Certificates;

using X509Certificate2 certificate =
    X509CertificateLoader.LoadCertificateFromFile("server.pem");

await using LLamaServer server = await LLamaServer.ConnectAsync(
    new ConnectionParameters
    {
        BaseUri = new Uri("https://localhost:62888/"),
        ServerTrust = ServerCertificateTrust.FromSelfSignedCertificate(certificate),
        ApiKey = apiKey
    },
    cancellationToken);
```

For a private CA, load its public root certificate and use `FromCertificateAuthority`. Omit `ServerTrust` to use the operating system's trust store with an SDK-created client.

## 3. Configure one transport per connection

Centralize SDK-owned transport construction in [RestClient.cs](../src/LLamaServerClient/RestClient.cs). Configure `SocketsHttpHandler.SslOptions` before the first request. Use [.NET custom certificate trust](https://learn.microsoft.com/en-us/dotnet/core/extensions/sslstream-best-practices#custom-certificate-trust) with `X509ChainPolicy` and `CustomRootTrust` scoped to that handler.

| Configuration | Validation |
| --- | --- |
| SDK transport, `ServerTrust = null` | Use normal system certificate validation. |
| `FromCertificateAuthority` | Trust only valid chains ending at the supplied private CA. |
| `FromSelfSignedCertificate` | Use the supplied self-signed certificate as the sole trust anchor. Require successful TLS policy validation and an exact DER match with the presented leaf. |
| Caller-supplied `HttpClient` | Leave transport settings, certificate validation and disposal with the caller. |

- Preserve hostname or IP matching, certificate validity, server authentication usage and the handler's revocation policy. When creating a custom chain policy, carry over the handler's revocation mode. Never bypass validation, fall back to system trust after custom validation fails or change a machine or user trust store.
- Disable automatic redirects for SDK-created HTTPS transports. For owned launches also disable proxies and redirects on HTTP. Leave the supplied-client path unchanged.
- Use one transport for health checks, discovery, model operations, inference, streaming and SSE reconnection. Apply the same trust policy to every new connection. Keep bearer headers scoped to requests for the configured origin.
- Fail initialization immediately on a TLS validation error. Preserve the transport exception and distinguish it from HTTP 401. Never retry over HTTP. Preserve the public `CheckHealthAsync` result contract and the existing bounded SSE recovery policy.
- Dispose SDK-created HTTP clients, handlers and owned certificate objects on construction failure, failed initialization and normal shutdown. Do not let an SDK-created client passed through an internal factory be mistaken for a caller-owned client.

## 4. Reuse the policy for owned starts

Add these optional properties to [ServerParameters](server-start-01-parameters.md) in phase 1. Each defaults to `null` and applies to both launch modes.

| Property | Type | Purpose |
| --- | --- | --- |
| `SslKeyFile` | `string?` | Server PEM private key path for `--ssl-key-file` |
| `SslCertFile` | `string?` | Server PEM certificate path for `--ssl-cert-file` |
| `TlsServerName` | `string?` | DNS identity used by the client for HTTPS |
| `ServerTrust` | `ServerCertificateTrust?` | Client trust policy for the server |

### Start a server with a self-signed certificate

```csharp
using LLamaServerClient;
using System.Security.Cryptography.X509Certificates;

using X509Certificate2 certificate =
    X509CertificateLoader.LoadCertificateFromFile("./certificates/server.pem");

await using LLamaServer server = await LLamaServer.StartAsync(
    new ModelParameters
    {
        Model = "./models/chat.gguf",
        SslKeyFile = "./certificates/server-key.pem",
        SslCertFile = "./certificates/server.pem",
        TlsServerName = "localhost",
        ServerTrust = ServerCertificateTrust.FromSelfSignedCertificate(certificate),
        ApiKey = apiKey
    },
    cancellationToken);
```

1. Validate the two PEM paths as a pair. Resolve them to absolute paths and check existence before launch. Leave private-key parsing and key matching to llama-server. Reserve both normalized CLI names in [phase 2](server-start-02-command-line.md).
2. Select HTTPS when both paths are set and HTTP when both are absent. Reject `TlsServerName` or `ServerTrust` without HTTPS. Supplying the server certificate path alone never establishes client trust.
3. Use `TlsServerName` as the HTTPS URI hostname when supplied. Otherwise validate against the effective IP, including the loopback mapping for wildcard binds. The certificate must cover that name or IP. Keep the local socket destination separate from the URI authority.
4. In [phase 5](server-start-05-startup.md), use `ConnectCallback` to connect directly to that local IP and port and verify child ownership before handing the stream to the TLS handler. Never resolve the optional name to select the socket destination. Keep the URI host for [SNI and identity validation](https://learn.microsoft.com/en-us/dotnet/core/extensions/httpclient-sni). Preserve native host restrictions.
5. Keep private-key material out of the SDK and release owned transport resources through the [shared shutdown path](server-start-04-lifetime.md). A failed TLS startup must roll back the child.

## 5. Verification

For phase 0, use `CertificateRequest` to create temporary certificates and an in-process loopback HTTPS server. Exercise real handshakes without a native executable, a model, external services or changes to system trust. Use controlled handlers for request and ownership tests.

| Scenario | Expected result |
| --- | --- |
| Matching private CA, matching self-signed certificate, DNS and IP identities | Both explicit trust modes succeed with the appropriate identity. |
| Untrusted self-signed certificate, wrong CA or different certificate with the same subject | Validation fails before HTTP credentials are sent. |
| Expired, not yet valid, wrong name or unsuitable authentication usage | Validation fails even with explicit trust. |
| HTTPS with and without an API key, then an invalid key on a protected request | TLS and bearer authentication work independently. HTTP 401 remains visible. |
| HTTP with custom trust, or supplied client with custom trust | Argument validation fails before network activity. |
| Streaming inference and a forced SSE reconnect | The same trust policy applies to all new connections. |
| Failed initialization, cancellation and disposal | SDK-owned resources are released. Supplied clients remain usable. Disposing the original certificate after creating trust has no effect. |

In phases 1–5, cover incomplete and missing PEM files, extra-option collisions, wildcard binds, prefixes, distinct DNS and socket destinations, TLS failure rollback and prevention of plaintext fallback. In [phase 6](server-start-06-verification.md), exercise both real launch modes and a build without SSL support.

**Live build prerequisite** — At planning time, the supplied `build` and `build-none` CMake caches had `LLAMA_OPENSSL=ON` but could not locate OpenSSL. Their generated projects lacked `CPPHTTPLIB_OPENSSL_SUPPORT`. Verify the selected binary with a real HTTPS handshake. Use a TLS-enabled build for positive coverage and a confirmed non-TLS build for the rejection case.

## Success criteria

- [x] Both explicit connection overloads compile. The SDK no longer reads connection settings from the environment. The README and XML documentation explain migration and client ownership.
- [x] The offline HTTPS matrix and existing connection, health, streaming, SSE recovery and disposal tests pass. No credentials, private keys or certificate contents appear in SDK diagnostics.
- [x] The transport can be reused by the startup phases without depending on a running child. Live acceptance remains part of phase 6.

Verification uses [HttpsConnectionTests](../tests/UnitTests/HttpsConnectionTests.cs), [HttpsTransportTests](../tests/UnitTests/HttpsTransportTests.cs) and [ConnectionParametersTests](../tests/UnitTests/ConnectionParametersTests.cs). The loopback fixture creates temporary certificates, performs real TLS handshakes and serves discovery, health, streaming inference and SSE reconnects. It requires no llama-server, model, external service or trust-store changes. `RestClient.CreateOwned` applies the same trust policy to a preconfigured SDK-owned handler for later startup routing and retains ownership through cleanup.

Run the phase 0 matrix with `dotnet test tests/UnitTests/UnitTests.csproj --filter "FullyQualifiedName~HttpsConnectionTests|FullyQualifiedName~HttpsTransportTests|FullyQualifiedName~ConnectionParametersTests"`. The full unit suite and offline integration harness are verified with `dotnet test tests/UnitTests/UnitTests.csproj` and `dotnet test tests/IntegrationTests/IntegrationTests.csproj --filter "TestCategory=ChatHarness"`.
