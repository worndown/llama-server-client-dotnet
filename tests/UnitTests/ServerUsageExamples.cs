using System.Security.Cryptography.X509Certificates;
using LLamaServerClient;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;

namespace UnitTests;

/// <summary>
/// Compiles the README and HTTPS usage examples against the public API. These methods never run in the offline suite.
/// </summary>
internal static class ServerUsageExamples
{
    internal static async Task StartModelAsync(CancellationToken cancellationToken)
    {
        await using LLamaServer server = await LLamaServer.StartAsync(
            new ModelParameters
            {
                Model = "./models/chat.gguf",
                ContextSize = 8192,
                Temperature = 0.7f,
                Output = line => Console.WriteLine($"[{line.Stream}] {line.Text}"),
                AdditionalProperties = { ["n-gpu-layers"] = 32, ["no-webui"] = true }
            },
            cancellationToken);

        Model model = server.Models.Single();
        Console.WriteLine($"{model.Id} is {model.Status} at {server.BaseUri}");
    }

    internal static async Task StartRouterAsync(CancellationToken cancellationToken)
    {
        await using LLamaServer router = await LLamaServer.StartAsync(
            new RouterParameters
            {
                Path = "./bin",
                Port = 62889,
                ModelsPreset = "./models/presets.ini",
                ModelsMax = 1,
                Temperature = 0.7f,
                StartupTimeout = TimeSpan.FromMinutes(10)
            },
            cancellationToken);

        Model selected = router.Models.Single(m => m.Id == "local-chat");
        await selected.LoadAsync(cancellationToken);
    }

    internal static async Task ConnectAsync()
    {
        await using LLamaServer server = await LLamaServer.ConnectAsync(
            new Uri("http://localhost:8080/"));

        server.ModelsChanged += (_, change) =>
        {
            foreach (Model added in change.AddedModels)
            {
                Console.WriteLine($"Added: {added.Id}");
            }

            foreach (Model removed in change.RemovedModels)
            {
                Console.WriteLine($"Removed: {removed.Id}");
            }
        };

        foreach (Model model in server.Models)
        {
            Console.WriteLine($"{model.Id}: {model.Status}");
        }

        CheckHealthResult health = await server.CheckHealthAsync();
        Console.WriteLine(health.Success ? "Healthy" : health.Message);
    }

    internal static async Task ConnectHttpsAsync(string apiKey, CancellationToken cancellationToken)
    {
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
    }

    internal static async Task StartHttpsAsync(string apiKey, CancellationToken cancellationToken)
    {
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
    }

    internal static async Task StopAtHostShutdownAsync(LLamaServer server)
    {
        server.Dispose();
        await server.DisposeAsync();
    }
}