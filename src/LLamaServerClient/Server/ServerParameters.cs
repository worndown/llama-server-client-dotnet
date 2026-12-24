namespace LLamaServerClient.Server;

/// <summary>
/// Contains the settings shared by single-model and router launches of a local llama-server.
/// </summary>
/// <remarks>
/// Finish editing settings and additional properties before requesting a launch.
/// Startup takes a synchronous snapshot; later edits cannot affect a launch in progress.
/// Unspecified sampling settings retain the server defaults or each router preset's values.
/// Startup validates these settings before launching a child process.
/// Launches remove inherited LLAMA_, LLAMACPP_, GGML_ and MTMD_ variables, HF_TOKEN and the
/// AIP_MODE, AIP_HTTP_PORT, AIP_HEALTH_ROUTE and AIP_PREDICT_ROUTE overrides from the child only.
/// Supply desired native options explicitly. Unrelated variables and the application environment are preserved.
/// </remarks>
public abstract class ServerParameters
{
    private readonly int? contextSize;

    /// <summary>
    /// Gets the executable directory, or null to search the platform's PATH for llama-server.
    /// </summary>
    /// <remarks>
    /// Relative directories resolve against the application working directory captured at startup.
    /// An explicit directory never falls back to PATH. Search uses llama-server.exe on Windows and
    /// llama-server on Unix, without an implicit current-directory search or shell-script fallback.
    /// </remarks>
    public string? Path { get; init; }

    /// <summary>
    /// Gets the local IPv4 or IPv6 bind address sent as --host. Defaults to 127.0.0.1.
    /// </summary>
    /// <remarks>
    /// Use one IP literal. An unspecified address exposes the listener beyond loopback;
    /// the SDK connects to loopback for 0.0.0.0 or ::. Local bindability is checked during startup.
    /// </remarks>
    public string Host { get; init; } = "127.0.0.1";

    /// <summary>
    /// Gets the fixed port sent as --port, from 1 through 65535. Defaults to 62888.
    /// </summary>
    public int Port { get; init; } = 62888;

    /// <summary>
    /// Gets the optional single bearer credential sent as --api-key and used by SDK requests.
    /// </summary>
    /// <remarks>
    /// Null adds no SDK credential. A supplied key must be a nonempty bearer token without
    /// whitespace, controls, quotes or commas. Tokens use ASCII letters, digits and -._~+/, with
    /// optional trailing = padding. OS process listings can expose command-line arguments.
    /// </remarks>
    public string? ApiKey { get; init; }

    /// <summary>
    /// Gets the server PEM private key path sent as --ssl-key-file, or null for HTTP.
    /// </summary>
    /// <remarks>Requires <see cref="SslCertFile"/>. llama-server loads the private key.</remarks>
    public string? SslKeyFile { get; init; }

    /// <summary>
    /// Gets the server PEM certificate path sent as --ssl-cert-file, or null for HTTP.
    /// </summary>
    /// <remarks>Requires <see cref="SslKeyFile"/>. Supplying both paths selects HTTPS.</remarks>
    public string? SslCertFile { get; init; }

    /// <summary>
    /// Gets the optional DNS identity for the HTTPS client URI, without a scheme, port or path.
    /// </summary>
    /// <remarks>
    /// Requires both PEM paths. Null uses the effective connection IP for TLS identity validation.
    /// This setting does not change the bind address in <see cref="Host"/>.
    /// </remarks>
    public string? TlsServerName { get; init; }

    /// <summary>
    /// Gets the HTTPS certificate trust policy, or null to use system trust.
    /// </summary>
    /// <remarks>Requires both PEM paths. TLS server trust and API-key authentication are independent.</remarks>
    public ServerCertificateTrust? ServerTrust { get; init; }

    /// <summary>
    /// Gets the integer sent as --log-verbosity, from 0 through 5. Defaults to 3.
    /// </summary>
    public int Verbosity { get; init; } = 3;

    /// <summary>
    /// Gets the nonnegative context size sent as --ctx-size. Defaults to zero for full model context.
    /// </summary>
    /// <remarks>
    /// A single-model launch always sends this value. A router omits the option when this
    /// property is not assigned, preserving each preset's context. Explicitly assigning zero
    /// requests full context for every worker; a positive value overrides every preset.
    /// </remarks>
    public int ContextSize
    {
        get => this.contextSize ?? 0;
        init => this.contextSize = value;
    }

    internal bool HasExplicitContextSize => this.contextSize.HasValue;

    /// <summary>
    /// Gets the finite, nonnegative temperature sent as --temp, or null to preserve defaults.
    /// </summary>
    /// <remarks>Zero requests greedy sampling. A supplied value overrides every router worker's preset.</remarks>
    public float? Temperature { get; init; }

    /// <summary>
    /// Gets the finite nucleus probability sent as --top-p, from 0 through 1, or null to preserve defaults.
    /// </summary>
    /// <remarks>A supplied value overrides every router worker's preset.</remarks>
    public float? TopP { get; init; }

    /// <summary>
    /// Gets the nonnegative candidate limit sent as --top-k, or null to preserve defaults.
    /// </summary>
    /// <remarks>Zero disables top-k. A supplied value overrides every router worker's preset.</remarks>
    public int? TopK { get; init; }

    /// <summary>
    /// Gets the finite relative probability sent as --min-p, from 0 through 1, or null to preserve defaults.
    /// </summary>
    /// <remarks>A supplied value overrides every router worker's preset.</remarks>
    public float? MinP { get; init; }

    /// <summary>
    /// Gets the finite penalty sent as --presence-penalty, or null to preserve defaults.
    /// </summary>
    /// <remarks>Negative values are allowed. A supplied value overrides every router worker's preset.</remarks>
    public float? PresencePenalty { get; init; }

    /// <summary>
    /// Gets the finite, positive penalty sent as --repeat-penalty, or null to preserve defaults.
    /// </summary>
    /// <remarks>
    /// Its single-precision reciprocal must also be finite.
    /// A supplied value overrides every router worker's preset.
    /// </remarks>
    public float? RepeatPenalty { get; init; }

    /// <summary>
    /// Gets the finite penalty sent as --frequency-penalty, or null to preserve defaults.
    /// </summary>
    /// <remarks>Negative values are allowed. A supplied value overrides every router worker's preset.</remarks>
    public float? FrequencyPenalty { get; init; }

    /// <summary>
    /// Gets this instance's dictionary of additional long command-line options, without leading dashes.
    /// </summary>
    /// <remarks>
    /// Extra options remain separate from typed settings so conflicts can be rejected before launch.
    /// Finish editing this dictionary and any array values before requesting a launch.
    /// Names use lowercase ASCII letters, digits and internal hyphens; underscores become hyphens.
    /// Values may be strings, integral primitives, finite floating-point numbers, decimals or booleans.
    /// True emits a switch and false omits it. A string array supplies one nonempty group of tokens;
    /// a jagged string array repeats the option for each nonempty group. Strings are never split or quoted.
    /// Nulls, NUL characters, conflicting typed options and incompatible launch modes are rejected.
    /// Unknown options are trusted application configuration; the caller supplies their arity and semantics.
    /// api-prefix accepts one absolute path without authority, query, fragment or traversal components.
    /// api-key-file requires an explicit <see cref="ApiKey"/>; the SDK never reads that secret file.
    /// </remarks>
    public Dictionary<string, object> AdditionalProperties { get; } = [];

    /// <summary>
    /// Gets the SDK deadline for launch, readiness and initialization. Defaults to five minutes.
    /// </summary>
    /// <remarks>
    /// Accepts a positive duration up to 4,294,967,294 milliseconds, or
    /// <see cref="Timeout.InfiniteTimeSpan"/> to rely on caller cancellation.
    /// llama-server's --timeout controls HTTP requests and has a different purpose.
    /// </remarks>
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets the optional console output callback installed before launch and retained through shutdown.
    /// </summary>
    /// <remarks>
    /// Callbacks run serially on a background dispatcher without a captured UI context.
    /// Return promptly and marshal UI access yourself. Callback exceptions are isolated.
    /// Null discards output; the SDK does not echo it automatically. Raw output can contain sensitive data.
    /// </remarks>
    public Action<ServerOutputLine>? Output { get; init; }

    /// <summary>
    /// Gets the positive maximum number of queued output notifications. Defaults to 1024.
    /// </summary>
    /// <remarks>
    /// A full queue discards incoming notifications and reports loss counts without blocking the child.
    /// Null selects unbounded buffering, which can consume unbounded memory for a slow consumer.
    /// Shutdown bounds the dispatcher wait to two seconds; a running callback can finish later.
    /// </remarks>
    public int? OutputBufferCapacity { get; init; } = 1024;
}