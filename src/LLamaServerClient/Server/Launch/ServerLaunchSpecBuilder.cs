using System.Globalization;
using System.Net;

namespace LLamaServerClient.Server.Launch;

/// <summary>
/// Resolves files and argument tokens synchronously, independently of process creation and HTTP.
/// </summary>
internal static class ServerLaunchSpecBuilder
{
    internal static ServerLaunchSpec Build(ServerParameters parameters)
    {
        string workingDirectory = Directory.GetCurrentDirectory();
        bool isWindows = OperatingSystem.IsWindows();
        string[] searchDirectories = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return Build(parameters, workingDirectory, isWindows, searchDirectories);
    }

    // Explicit inputs let resolver tests run in parallel without changing global settings.
    internal static ServerLaunchSpec Build(ServerParameters parameters, string workingDirectory,
        bool isWindows, IEnumerable<string> searchDirectories)
    {
        ServerParametersValidator.Validate(parameters);
        string[] extraArguments = ServerLaunchOptions.BuildAdditionalArguments(parameters, out string apiPrefix, out ServerModelKind? modelKind);
        workingDirectory = Path.GetFullPath(workingDirectory);
        if (!Directory.Exists(workingDirectory))
        {
            throw new DirectoryNotFoundException("The application working directory does not exist.");
        }

        string executable = ResolveExecutable(parameters.Path, workingDirectory, isWindows, searchDirectories);
        List<string> arguments = [];
        Add(arguments, nameof(parameters.Host), parameters.Host);
        Add(arguments, nameof(parameters.Port), parameters.Port);
        if (parameters.ApiKey is not null)
        {
            Add(arguments, nameof(parameters.ApiKey), parameters.ApiKey);
        }

        if (parameters.SslKeyFile is not null)
        {
            Add(arguments, nameof(parameters.SslKeyFile), ResolveFile(parameters.SslKeyFile, workingDirectory, nameof(parameters.SslKeyFile)));
            Add(arguments, nameof(parameters.SslCertFile), ResolveFile(parameters.SslCertFile!, workingDirectory, nameof(parameters.SslCertFile)));
        }

        Add(arguments, nameof(parameters.Verbosity), parameters.Verbosity);
        ServerLaunchMode mode;
        switch (parameters)
        {
            case ModelParameters model:
                mode = ServerLaunchMode.Model;
                Add(arguments, nameof(model.Model), ResolveFile(model.Model, workingDirectory, nameof(model.Model)));
                if (model.Projector is not null)
                {
                    Add(arguments, nameof(model.Projector), ResolveFile(model.Projector, workingDirectory, nameof(model.Projector)));
                }

                break;
            case RouterParameters router:
                mode = ServerLaunchMode.Router;
                Add(arguments, nameof(router.ModelsPreset), ResolveFile(router.ModelsPreset, workingDirectory, nameof(router.ModelsPreset)));
                Add(arguments, nameof(router.ModelsMax), router.ModelsMax);
                break;
            default:
                throw new ArgumentException("Use ModelParameters or RouterParameters for a launch.", nameof(parameters));
        }

        if (mode == ServerLaunchMode.Model || parameters.HasExplicitContextSize)
        {
            Add(arguments, nameof(parameters.ContextSize), parameters.ContextSize);
        }

        AddSampling(arguments, parameters);
        arguments.AddRange(extraArguments);

        IPAddress bindAddress = IPAddress.Parse(parameters.Host);
        IPAddress connectionAddress = bindAddress.Equals(IPAddress.Any) ? IPAddress.Loopback
            : bindAddress.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback : bindAddress;
        Uri baseUri = new UriBuilder
        {
            Scheme = parameters.SslKeyFile is null ? Uri.UriSchemeHttp : Uri.UriSchemeHttps,
            Host = parameters.TlsServerName ?? connectionAddress.ToString(),
            Port = parameters.Port,
            Path = apiPrefix + "/"
        }.Uri;
        return new ServerLaunchSpec(executable, workingDirectory, arguments, mode, bindAddress, connectionAddress,
            parameters.Port, baseUri, parameters.ServerTrust, parameters.ApiKey, parameters.StartupTimeout,
            parameters.Output, parameters.OutputBufferCapacity, isWindows, modelKind);
    }

    private static void AddSampling(List<string> arguments, ServerParameters parameters)
    {
        if (parameters.Temperature is { } temperature)
        {
            Add(arguments, nameof(parameters.Temperature), temperature);
        }

        if (parameters.TopP is { } topP)
        {
            Add(arguments, nameof(parameters.TopP), topP);
        }

        if (parameters.TopK is { } topK)
        {
            Add(arguments, nameof(parameters.TopK), topK);
        }

        if (parameters.MinP is { } minP)
        {
            Add(arguments, nameof(parameters.MinP), minP);
        }

        if (parameters.PresencePenalty is { } presencePenalty)
        {
            Add(arguments, nameof(parameters.PresencePenalty), presencePenalty);
        }

        if (parameters.RepeatPenalty is { } repeatPenalty)
        {
            Add(arguments, nameof(parameters.RepeatPenalty), repeatPenalty);
        }

        if (parameters.FrequencyPenalty is { } frequencyPenalty)
        {
            Add(arguments, nameof(parameters.FrequencyPenalty), frequencyPenalty);
        }
    }

    private static void Add(List<string> arguments, string propertyName, string value)
    {
        arguments.Add("--" + ServerLaunchOptions.GetName(propertyName));
        arguments.Add(value);
    }

    private static void Add(List<string> arguments, string propertyName, int value)
        => Add(arguments, propertyName, value.ToString(CultureInfo.InvariantCulture));

    private static void Add(List<string> arguments, string propertyName, float value)
        => Add(arguments, propertyName, value.ToString("R", CultureInfo.InvariantCulture));

    private static string ResolveExecutable(string? directory, string workingDirectory, bool isWindows,
        IEnumerable<string> searchDirectories)
    {
        string name = isWindows ? "llama-server.exe" : "llama-server";
        if (directory is not null)
        {
            string absoluteDirectory = Path.GetFullPath(directory, workingDirectory);
            if (!Directory.Exists(absoluteDirectory))
            {
                throw new DirectoryNotFoundException("Path must name an existing executable directory.");
            }

            return ResolveFile(Path.Combine(absoluteDirectory, name), workingDirectory, nameof(ServerParameters.Path));
        }

        foreach (string entry in searchDirectories)
        {
            string searchDirectory = isWindows ? entry.Trim('"') : entry;
            if (searchDirectory.Length == 0)
            {
                continue;
            }

            string candidate = Path.GetFullPath(Path.Combine(searchDirectory, name), workingDirectory);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException($"The {name} executable was not found on PATH.");
    }

    private static string ResolveFile(string path, string workingDirectory, string propertyName)
    {
        string absolutePath = Path.GetFullPath(path, workingDirectory);
        if (!File.Exists(absolutePath))
        {
            throw new FileNotFoundException($"{propertyName} must name an existing file.", absolutePath);
        }

        return absolutePath;
    }
}