namespace LLamaServerClient.Server.Launch;

/// <summary>
/// Isolates native options without changing the application environment.
/// </summary>
internal static class ServerLaunchEnvironment
{
    private static readonly string[] Prefixes = ["LLAMA_", "LLAMACPP_", "GGML_", "MTMD_"];
    private static readonly string[] Names = ["HF_TOKEN", "AIP_MODE", "AIP_HTTP_PORT", "AIP_HEALTH_ROUTE", "AIP_PREDICT_ROUTE"];

    internal static Dictionary<string, string?> Filter(IEnumerable<KeyValuePair<string, string?>> environment, bool isWindows)
    {
        StringComparison comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        Dictionary<string, string?> filtered = new(isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (KeyValuePair<string, string?> entry in environment)
        {
            if (!Prefixes.Any(prefix => entry.Key.StartsWith(prefix, comparison)) &&
                !Names.Any(name => entry.Key.Equals(name, comparison)))
            {
                filtered.Add(entry.Key, entry.Value);
            }
        }

        return filtered;
    }
}