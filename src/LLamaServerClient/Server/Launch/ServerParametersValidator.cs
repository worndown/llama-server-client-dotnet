using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace LLamaServerClient.Server.Launch;

/// <summary>
/// Validates typed launch settings before snapshot creation performs filesystem or OS work.
/// </summary>
internal static class ServerParametersValidator
{
    internal static void Validate(ServerParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        ValidatePath(parameters.Path, nameof(parameters.Path));
        if (!IsIpLiteral(parameters.Host))
        {
            throw new ArgumentException("Host must be one IPv4 or IPv6 address literal.", nameof(parameters.Host));
        }

        if (parameters.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters.Port), parameters.Port, "Port must be between 1 and 65535, inclusive.");
        }

        ValidateApiKey(parameters.ApiKey);
        ValidatePath(parameters.SslKeyFile, nameof(parameters.SslKeyFile));
        ValidatePath(parameters.SslCertFile, nameof(parameters.SslCertFile));
        if (parameters.SslKeyFile is not null && parameters.SslCertFile is null)
        {
            throw new ArgumentException("Both PEM paths are required for HTTPS.", nameof(parameters.SslCertFile));
        }

        if (parameters.SslCertFile is not null && parameters.SslKeyFile is null)
        {
            throw new ArgumentException("Both PEM paths are required for HTTPS.", nameof(parameters.SslKeyFile));
        }

        if (parameters.ServerTrust is not null && parameters.SslKeyFile is null)
        {
            throw new ArgumentException("ServerTrust requires both HTTPS PEM paths.", nameof(parameters.ServerTrust));
        }

        if (parameters.TlsServerName is not null &&
            (parameters.SslKeyFile is null || !IsDnsName(parameters.TlsServerName)))
        {
            throw new ArgumentException("TlsServerName requires HTTPS and a DNS hostname without a scheme, port or path.", nameof(parameters.TlsServerName));
        }

        if (parameters.Verbosity is < 0 or > 5)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters.Verbosity), parameters.Verbosity, "Verbosity must be between 0 and 5, inclusive.");
        }

        ValidateNonnegative(parameters.ContextSize, nameof(parameters.ContextSize));
        ValidateNonnegative(parameters.TopK, nameof(parameters.TopK));
        ValidateSampling(parameters.Temperature, nameof(parameters.Temperature), minimum: 0);
        ValidateSampling(parameters.TopP, nameof(parameters.TopP), minimum: 0, maximum: 1);
        ValidateSampling(parameters.MinP, nameof(parameters.MinP), minimum: 0, maximum: 1);
        ValidateSampling(parameters.PresencePenalty, nameof(parameters.PresencePenalty));
        ValidateSampling(parameters.RepeatPenalty, nameof(parameters.RepeatPenalty), minimum: 0);
        if (parameters.RepeatPenalty is { } repeatPenalty && !float.IsFinite(1f / repeatPenalty))
        {
            throw new ArgumentOutOfRangeException(nameof(parameters.RepeatPenalty), repeatPenalty, "RepeatPenalty must be positive with a finite single-precision reciprocal.");
        }

        ValidateSampling(parameters.FrequencyPenalty, nameof(parameters.FrequencyPenalty));
        if (parameters.StartupTimeout != Timeout.InfiniteTimeSpan &&
            (parameters.StartupTimeout <= TimeSpan.Zero || parameters.StartupTimeout > TimeSpan.FromMilliseconds(uint.MaxValue - 1)))
        {
            throw new ArgumentOutOfRangeException(nameof(parameters.StartupTimeout), parameters.StartupTimeout, "StartupTimeout must be positive and within the supported timer range, or infinite.");
        }

        if (parameters.OutputBufferCapacity is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters.OutputBufferCapacity), parameters.OutputBufferCapacity, "OutputBufferCapacity must be positive or null for unbounded buffering.");
        }

        switch (parameters)
        {
            case ModelParameters model:
                ValidatePath(model.Model, nameof(model.Model), required: true);
                ValidatePath(model.Projector, nameof(model.Projector));
                break;
            case RouterParameters router:
                ValidatePath(router.ModelsPreset, nameof(router.ModelsPreset), required: true);
                ValidateNonnegative(router.ModelsMax, nameof(router.ModelsMax));
                break;
            default:
                throw new ArgumentException("Use ModelParameters or RouterParameters for a launch.", nameof(parameters));
        }
    }

    private static void ValidatePath(string? value, string propertyName, bool required = false)
    {
        if ((required || value is not null) && (string.IsNullOrWhiteSpace(value) || value.Contains('\0')))
        {
            throw new ArgumentException("A supplied path must be nonblank and contain no NUL characters.", propertyName);
        }
    }

    private static void ValidateApiKey(string? value)
    {
        if (value is null)
        {
            return;
        }

        bool hasToken = false;
        bool padding = false;
        foreach (char character in value)
        {
            if (character == '=' && hasToken)
            {
                padding = true;
            }
            else if (!padding && (char.IsAsciiLetterOrDigit(character) || character is '-' or '.' or '_' or '~' or '+' or '/'))
            {
                hasToken = true;
            }
            else
            {
                throw new ArgumentException("ApiKey must be one nonempty bearer token without whitespace, controls, quotes or commas.", nameof(ServerParameters.ApiKey));
            }
        }

        if (!hasToken)
        {
            throw new ArgumentException("ApiKey must be one nonempty bearer token.", nameof(ServerParameters.ApiKey));
        }
    }

    private static void ValidateNonnegative(int? value, string propertyName)
    {
        if (value is < 0)
        {
            throw new ArgumentOutOfRangeException(propertyName, value, "The value must be nonnegative.");
        }
    }

    private static void ValidateSampling(float? value, string propertyName, float? minimum = null, float? maximum = null)
    {
        if (value is { } number && (!float.IsFinite(number) || number < minimum || number > maximum))
        {
            throw new ArgumentOutOfRangeException(propertyName, number, "The sampling value must be finite and within the property's supported range.");
        }
    }

    private static bool IsIpLiteral(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
            value.Contains('[') || value.Contains(']') || !IPAddress.TryParse(value, out IPAddress? address))
        {
            return false;
        }

        // IPAddress also accepts legacy IPv4 forms such as 127.1, hexadecimal and octal.
        return address.AddressFamily == AddressFamily.InterNetworkV6 || address.ToString() == value;
    }

    private static bool IsDnsName(string value)
    {
        string ascii;
        try
        {
            ascii = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(value);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (Uri.CheckHostName(ascii) != UriHostNameType.Dns)
        {
            return false;
        }

        string name = ascii.EndsWith('.') ? ascii[..^1] : ascii;
        if (name.Length is 0 or > 253)
        {
            return false;
        }

        return name.Split('.').All(label => label.Length is > 0 and <= 63 &&
                                            char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1]) &&
                                            label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'));
    }
}