using System.Globalization;

namespace LLamaServerClient.Server.Launch;

/// <summary>
/// Defines typed CLI mappings and validates additional options before file resolution or launch.
/// </summary>
internal static class ServerLaunchOptions
{
    // The first name is emitted; every name is reserved in both launch modes.
    private static readonly Dictionary<string, string[]> TypedOptions = new(StringComparer.Ordinal)
    {
        [nameof(ServerParameters.Host)] = ["host"],
        [nameof(ServerParameters.Port)] = ["port"],
        [nameof(ServerParameters.ApiKey)] = ["api-key"],
        [nameof(ServerParameters.SslKeyFile)] = ["ssl-key-file"],
        [nameof(ServerParameters.SslCertFile)] = ["ssl-cert-file"],
        [nameof(ServerParameters.Verbosity)] = ["log-verbosity", "verbosity"],
        [nameof(ServerParameters.ContextSize)] = ["ctx-size"],
        [nameof(ServerParameters.Temperature)] = ["temp", "temperature"],
        [nameof(ServerParameters.TopP)] = ["top-p"],
        [nameof(ServerParameters.TopK)] = ["top-k"],
        [nameof(ServerParameters.MinP)] = ["min-p"],
        [nameof(ServerParameters.PresencePenalty)] = ["presence-penalty"],
        [nameof(ServerParameters.RepeatPenalty)] = ["repeat-penalty"],
        [nameof(ServerParameters.FrequencyPenalty)] = ["frequency-penalty"],
        [nameof(ModelParameters.Model)] = ["model"],
        [nameof(ModelParameters.Projector)] = ["mmproj"],
        [nameof(RouterParameters.ModelsPreset)] = ["models-preset"],
        [nameof(RouterParameters.ModelsMax)] = ["models-max"]
    };

    private static readonly Dictionary<string, string> ReservedProperties = TypedOptions
        .SelectMany(entry => entry.Value.Select(name => KeyValuePair.Create(name, entry.Key)))
        .ToDictionary(StringComparer.Ordinal);

    private static readonly HashSet<string> IncompatibleOptions = ["reuse-port", "model-url", "hf-repo", "docker-repo"];
    private static readonly HashSet<string> RouterOptions = ["models-dir", "models-autoload", "no-models-autoload", "models-memory-margin", "service-sock"];

    internal static string GetName(string propertyName) => TypedOptions[propertyName][0];

    internal static string[] BuildAdditionalArguments(ServerParameters parameters, out string apiPrefix, out ServerModelKind? modelKind)
    {
        List<string> arguments = [];
        HashSet<string> names = new(StringComparer.Ordinal);
        apiPrefix = "";
        modelKind = null;
        foreach (KeyValuePair<string, object> entry in parameters.AdditionalProperties.ToArray())
        {
            string name = NormalizeName(entry.Key);
            if (entry.Value is not false)
            {
                if (name is "rerank" or "reranking")
                {
                    modelKind = ServerModelKind.Reranking;
                }
                else if (name is "embedding" or "embeddings" && modelKind != ServerModelKind.Reranking)
                {
                    modelKind = ServerModelKind.Embedding;
                }
            }

            if (!names.Add(name))
            {
                throw InvalidOption(entry.Key, "Duplicate normalized option name.");
            }

            if (ReservedProperties.TryGetValue(name, out string? property))
            {
                throw InvalidOption(entry.Key, $"This option is reserved by {property}; set the typed property instead.");
            }

            if (IncompatibleOptions.Contains(name) || (parameters is ModelParameters && RouterOptions.Contains(name)))
            {
                throw InvalidOption(entry.Key, "This option is incompatible with the owned launch mode.");
            }

            if (name == "api-key-file" && parameters.ApiKey is null)
            {
                throw InvalidOption(entry.Key, "ApiKey is required when supplying api-key-file; the SDK does not read credentials from a file.");
            }

            if (name == "api-prefix")
            {
                apiPrefix = ValidatePrefix(entry.Value, entry.Key);
                arguments.Add("--api-prefix");
                arguments.Add(apiPrefix);
            }
            else
            {
                AddValue(arguments, name, entry.Value, entry.Key);
            }
        }

        return arguments.ToArray();
    }

    private static string NormalizeName(string key)
    {
        string name = key.Replace('_', '-');
        if (name.Length == 0 || name[0] == '-' || name[^1] == '-' || name.Contains("--", StringComparison.Ordinal) ||
            name.Any(character => character is not (>= 'a' and <= 'z') and not (>= '0' and <= '9') and not '-'))
        {
            throw InvalidOption(key, "Option names require lowercase ASCII letters, digits and internal hyphens, without leading dashes.");
        }

        return name;
    }

    private static void AddValue(List<string> arguments, string name, object? value, string key)
    {
        string option = "--" + name;
        switch (value)
        {
            case bool enabled:
                if (enabled)
                {
                    arguments.Add(option);
                }

                break;
            case string[] group:
                AddGroup(arguments, option, group, key);
                break;
            case string[][] groups:
                if (groups.Length == 0)
                {
                    throw InvalidOption(key, "Repeated options require at least one nonempty group.");
                }

                foreach (string[] group in groups)
                {
                    AddGroup(arguments, option, group, key);
                }

                break;
            default:
                arguments.Add(option);
                arguments.Add(FormatValue(value, key));
                break;
        }
    }

    private static void AddGroup(List<string> arguments, string option, string[]? group, string key)
    {
        if (group is null || group.Length == 0)
        {
            throw InvalidOption(key, "Option groups must be nonempty and contain no null entries.");
        }

        arguments.Add(option);
        foreach (string value in group)
        {
            arguments.Add(FormatValue(value, key));
        }
    }

    private static string FormatValue(object? value, string key)
    {
        return value switch
        {
            string text when !text.Contains('\0') => text,
            sbyte or byte or short or ushort or int or uint or long or ulong or nint or nuint => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
            float number when float.IsFinite(number) => number.ToString("R", CultureInfo.InvariantCulture),
            double number when double.IsFinite(number) => number.ToString("R", CultureInfo.InvariantCulture),
            decimal number => number.ToString(CultureInfo.InvariantCulture),
            _ => throw InvalidOption(key, "Values must be nonnull strings without NUL, integral primitives, finite numbers, booleans or string groups.")
        };
    }

    private static string ValidatePrefix(object? value, string key)
    {
        if (value is not string path || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) ||
            path.Any(character => char.IsControl(character) || character is '\\' or '?' or '#'))
        {
            throw InvalidOption(key, "api-prefix must be one absolute path without an authority, query, fragment or traversal.");
        }

        foreach (string segment in path.Split('/'))
        {
            for (int i = 0; i < segment.Length; i++)
            {
                if (segment[i] != '%')
                {
                    continue;
                }

                if (i + 2 >= segment.Length || !Uri.IsHexDigit(segment[i + 1]) || !Uri.IsHexDigit(segment[i + 2]))
                {
                    throw InvalidOption(key, "api-prefix contains an invalid escape.");
                }

                i += 2;
            }

            string decoded = Uri.UnescapeDataString(segment);
            if (decoded is "." or ".." || decoded.Any(character => char.IsControl(character) || character is '/' or '\\'))
            {
                throw InvalidOption(key, "api-prefix must not contain traversal or encoded separators.");
            }
        }

        return path.TrimEnd('/');
    }

    private static ArgumentException InvalidOption(string key, string message)
        => new(message, $"AdditionalProperties[{key}]");
}