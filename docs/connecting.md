# Connect to an existing server

Use a running llama-server without taking ownership of its process. You need a
.NET 10 application with `LLamaServer.Client`, an HTTP or HTTPS endpoint, and an
API key if the host requires one. Connections support Windows, Linux, and macOS.
The native host must expose model discovery, properties, and model events as
well as the inference endpoints you intend to use.

## Connect to an endpoint

Replace `http://localhost:8080/` with the server's base URI, including any API
path prefix. The URI must be absolute and contain no embedded username or
password. This complete example lists the models available from that host:

<!-- example: connecting-uri -->
```csharp
using LLamaServerClient;
using LLamaServerClient.Server;

await using LLamaServer server = await LLamaServer.ConnectAsync(
    new Uri("http://localhost:8080/"));
foreach (Model model in server.Models)
    Console.WriteLine($"{model.Id}: {model.Status}");
```

Connection initializes properties for loaded and sleeping models before
returning. Router models can still be unloaded; [load the selected model](models.md)
explicitly before inference. Keep the server client alive while using adapters.
Disposing this connection cancels client work and releases resources owned by
the library. It does not stop the externally hosted server.

## Supply authentication

The application decides where its credentials come from. This complete example
reads an application-supplied environment variable and passes it explicitly;
replace the endpoint as needed. A null API key adds no library bearer credential.

<!-- example: connecting-key -->
```csharp
using LLamaServerClient.Server;

string? apiKey = Environment.GetEnvironmentVariable("LLAMA_SERVER_API_KEY");
using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
await using LLamaServer server = await LLamaServer.ConnectAsync(
    new ConnectionParameters
    {
        BaseUri = new Uri("http://localhost:8080/"),
        ApiKey = apiKey
    }, timeout.Token);
Console.WriteLine(server.BuildInfo);
```

## Trust a private certificate

HTTPS uses system trust by default. For a self-signed server, obtain its public
certificate through a trusted channel and save it as `server.pem` or a DER file.
Replace the HTTPS endpoint with the hostname covered by that certificate.

<!-- example: connecting-certificate -->
```csharp
using System.Security.Cryptography.X509Certificates;
using LLamaServerClient.Server;

using X509Certificate2 certificate =
    X509CertificateLoader.LoadCertificateFromFile("server.pem");
await using LLamaServer server = await LLamaServer.ConnectAsync(
    new ConnectionParameters
    {
        BaseUri = new Uri("https://localhost:62888/"),
        ServerTrust = ServerCertificateTrust.FromSelfSignedCertificate(certificate)
    });
Console.WriteLine(server.BaseUri);
```

For a private CA, load its public root and use `FromCertificateAuthority` instead.
Trust policies retain validity and hostname checks; self-signed trust also
requires an exact certificate match. They copy the public certificate and do not
modify system trust. Authentication and TLS trust are independent.

## Supply an HttpClient

Configure a custom client yourself when you need a proxy, mutual TLS, or other
transport settings. It remains caller-owned, with its settings preserved. Dispose
the server before disposing the client. `ServerTrust` requires HTTPS and cannot
be combined with a custom `HttpClient`.

<!-- example: connecting-http-client -->
```csharp
using LLamaServerClient.Server;

using HttpClient http = new() { Timeout = TimeSpan.FromMinutes(2) };
await using LLamaServer server = await LLamaServer.ConnectAsync(
    new ConnectionParameters
    {
        BaseUri = new Uri("http://localhost:8080/"),
        HttpClient = http
    });
Console.WriteLine(server.Models.Count);
```

## Update older examples

The parameterless `ConnectAsync()` was removed. Read `LLAMA_SERVER_ENDPOINT`
and `LLAMA_SERVER_API_KEY` in your application if you use those settings, then
pass a URI and key, or `ConnectionParameters`. The URI overload's custom client
named argument is `httClient`. Pass cancellation tokens to later operations
separately; a completed connection token does not control server lifetime.

[README](../README.md) · [Startup](server-start.md) · [Models](models.md) · [Troubleshooting](troubleshooting.md)
