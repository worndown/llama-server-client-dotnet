using System.Diagnostics;
using System.Net;

namespace LLamaServerClient;

/// <summary>
/// Captures one validated launch without retaining the caller's mutable settings.
/// </summary>
internal sealed class ServerLaunchSpec
{
    internal ServerLaunchSpec(string executable, string workingDirectory, IEnumerable<string> arguments,
        ServerLaunchMode mode, IPAddress connectionAddress, int port, Uri baseUri,
        ServerCertificateTrust? serverTrust, string? apiKey, TimeSpan startupTimeout,
        Action<ServerOutputLine>? output, int? outputBufferCapacity, bool isWindows)
    {
        this.Executable = executable;
        this.WorkingDirectory = workingDirectory;
        this.Arguments = Array.AsReadOnly(arguments.ToArray());
        this.Mode = mode;
        this.ConnectionAddress = connectionAddress;
        this.Port = port;
        this.BaseUri = baseUri;
        this.ServerTrust = serverTrust;
        this.ApiKey = apiKey;
        this.StartupTimeout = startupTimeout;
        this.Output = output;
        this.OutputBufferCapacity = outputBufferCapacity;
        this.IsWindows = isWindows;
    }

    internal string Executable { get; }
    internal string WorkingDirectory { get; }
    internal IReadOnlyList<string> Arguments { get; }
    internal ServerLaunchMode Mode { get; }
    internal IPAddress ConnectionAddress { get; }
    internal int Port { get; }
    internal Uri BaseUri { get; }
    internal ServerCertificateTrust? ServerTrust { get; }
    internal string? ApiKey { get; }
    internal TimeSpan StartupTimeout { get; }
    internal Action<ServerOutputLine>? Output { get; }
    internal int? OutputBufferCapacity { get; }
    private bool IsWindows { get; }

    /// <summary>
    /// Copies inherited settings while removing native overrides from the child environment only.
    /// </summary>
    internal Dictionary<string, string?> FilterEnvironment(IEnumerable<KeyValuePair<string, string?>> environment)
        => ServerLaunchEnvironment.Filter(environment, this.IsWindows);

    /// <summary>
    /// Prepares individual argument tokens and an isolated child environment without starting a process.
    /// </summary>
    internal ProcessStartInfo CreateStartInfo()
    {
        ProcessStartInfo startInfo = new(this.Executable)
        {
            WorkingDirectory = this.WorkingDirectory,
            UseShellExecute = false
        };
        foreach (string argument in this.Arguments) { startInfo.ArgumentList.Add(argument); }
        Dictionary<string, string?> environment = this.FilterEnvironment(startInfo.Environment);
        startInfo.Environment.Clear();
        foreach (var entry in environment) { startInfo.Environment.Add(entry); }
        return startInfo;
    }

    // Arguments, credentials and native output must never appear in SDK diagnostics.
    public override string ToString() => $"ServerLaunchSpec ({this.Mode})";
}

internal enum ServerLaunchMode
{
    Model,
    Router
}
