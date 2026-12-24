# Phase 1 · Define the startup API and parameter types

[Plan](server-start-plan.md) · Previous [HTTPS and certificate trust](server-start-00-https.md) · Next [Executable and arguments](server-start-02-command-line.md)

**Outcome** — Application code can describe either supported launch with a typed object. All defaults, argument names and validation rules have a single definition. This phase requires no native executable.

## 1. Define the public API

Add `ServerParameters.cs`, `ModelParameters.cs` and `RouterParameters.cs` in `src/LLamaServerClient`, using the existing `LLamaServerClient` namespace and XML documentation. Use an abstract base and sealed concrete classes. Specify these signatures now and implement them in [phase 5](server-start-05-startup.md) when the full lifecycle is available. Avoid public methods that throw placeholders.

```csharp
public static Task<LLamaServer> StartAsync(
    ModelParameters parameters, CancellationToken cancellationToken = default);

public static Task<LLamaServer> StartAsync(
    RouterParameters parameters, CancellationToken cancellationToken = default);
```

Both overloads delegate to one private implementation. Concrete parameter types make the mandatory input visible in IntelliSense and prevent mixing a model and a preset. Use `required string` with `init` for the two mandatory paths. Still check null and blank input at runtime. Preserve the explicit `ConnectAsync` overloads defined in [phase 0](server-start-00-https.md).

## 2. Implement the property contract

Declare the common properties once on `ServerParameters`. Both sealed classes inherit them directly, so callers can set `Temperature` or `TopP` alongside the required file path in the same initializer. Keep each mode's required inputs on its concrete type.

```csharp
public abstract class ServerParameters
{
    public string? Path { get; init; }
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 62888;
    public string? ApiKey { get; init; }
    public string? SslKeyFile { get; init; }
    public string? SslCertFile { get; init; }
    public string? TlsServerName { get; init; }
    public ServerCertificateTrust? ServerTrust { get; init; }
    public int Verbosity { get; init; } = 3;

    private readonly int? contextSize;
    internal bool HasExplicitContextSize => contextSize.HasValue;
    public int ContextSize
    {
        get => contextSize ?? 0;
        init => contextSize = value;
    }

    public float? Temperature { get; init; }
    public float? TopP { get; init; }
    public int? TopK { get; init; }
    public float? MinP { get; init; }
    public float? PresencePenalty { get; init; }
    public float? RepeatPenalty { get; init; }
    public float? FrequencyPenalty { get; init; }

    public Dictionary<string, object> AdditionalProperties { get; } = [];
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromMinutes(5);
    public Action<ServerOutputLine>? Output { get; init; }
    public int? OutputBufferCapacity { get; init; } = 1024;
}

public sealed class ModelParameters : ServerParameters
{
    public required string Model { get; init; }
    public string? Projector { get; init; }
}

public sealed class RouterParameters : ServerParameters
{
    public required string ModelsPreset { get; init; }
    public int ModelsMax { get; init; } = 1;
}
```

Document each inherited property on the base class, including its effect in router mode. Keep the startup API flat. A new sampling option shared by both modes gets one declaration, one validation rule and one CLI mapping. Defaults below belong to the SDK regardless of the installed llama-server build.

### ServerParameters

| Property | C# type | Default | CLI option | Contract |
| --- | --- | --- | --- | --- |
| `Path` | `string?` | `null` | None | Directory containing the executable. Null searches `PATH`. |
| `Host` | `string` | `"127.0.0.1"` | `--host` | One local IPv4 or IPv6 bind address. |
| `Port` | `int` | `62888` | `--port` | Fixed port from 1 through 65535. |
| `ApiKey` | `string?` | `null` | `--api-key` | Optional single key for the child and SDK bearer authentication. |
| `SslKeyFile` | `string?` | `null` | `--ssl-key-file` | Server PEM private key path. Requires `SslCertFile`. |
| `SslCertFile` | `string?` | `null` | `--ssl-cert-file` | Server PEM certificate path. Requires `SslKeyFile`. |
| `TlsServerName` | `string?` | `null` | None | Optional DNS identity for the HTTPS URI. Defaults to the effective connection IP. |
| `ServerTrust` | `ServerCertificateTrust?` | `null` | None | Explicit private CA or self-signed certificate trust. Defaults to system trust. |
| `Verbosity` | `int` | `3` | `--log-verbosity` | Integer from 0 through 5 inclusive. |
| `ContextSize` | `int` | `0` | `--ctx-size` | Nonnegative. Preserve whether the caller set it, as described below. |
| `Temperature` | `float?` | `null` | `--temp` | Finite and nonnegative. Zero requests greedy sampling. |
| `TopP` | `float?` | `null` | `--top-p` | Finite, 0 through 1 inclusive. |
| `TopK` | `int?` | `null` | `--top-k` | Nonnegative. Zero disables top-k. |
| `MinP` | `float?` | `null` | `--min-p` | Finite, 0 through 1 inclusive. |
| `PresencePenalty` | `float?` | `null` | `--presence-penalty` | Finite, including negative values. |
| `RepeatPenalty` | `float?` | `null` | `--repeat-penalty` | Finite and positive with a finite single-precision reciprocal. |
| `FrequencyPenalty` | `float?` | `null` | `--frequency-penalty` | Finite, including negative values. |
| `AdditionalProperties` | `Dictionary<string, object>` | `[]` | One entry per extra option | Fresh dictionary per instance. See [phase 2](server-start-02-command-line.md). |
| `StartupTimeout` | `TimeSpan` | `TimeSpan.FromMinutes(5)` | None | SDK deadline for launch, readiness and initialization. |
| `Output` | `Action<ServerOutputLine>?` | `null` | None | Optional callback installed before launch and retained through shutdown. |
| `OutputBufferCapacity` | `int?` | `1024` | None | Positive maximum number of queued notifications. Null opts into unbounded buffering. |

### Sampling defaults and overrides

Keep [SamplingSettings](../src/LLamaServerClient/SamplingSettings.cs) for effective values read back through `Model.SamplingSettings`. Its non-nullable numbers cannot represent an omitted launch option. Use the corresponding nullable types on `ServerParameters` so the caller can override individual settings without supplying a complete sampling configuration.

| Caller input | Single model | Router |
| --- | --- | --- |
| `Temperature` omitted or `null` | Use the server's default | Keep each preset's temperature or its fallback default |
| `Temperature = 0.7f` | Set the model's default to `0.7` | Override the temperature for every worker, leaving other preset values intact |
| `Temperature = 0f` | Request greedy sampling | Request greedy sampling for every worker |

Apply the same omission rule independently to all seven sampling properties. Preserve explicit zero wherever the property allows it.

### Mode-specific properties

| Declaring class | Property | C# type | Default | CLI option | Contract |
| --- | --- | --- | --- | --- | --- |
| `ModelParameters` | `Model` | `required string` | Required | `--model` | Local GGUF file. |
| `ModelParameters` | `Projector` | `string?` | `null` | `--mmproj` | Optional local multimodal projector GGUF. |
| `RouterParameters` | `ModelsPreset` | `required string` | Required | `--models-preset` | Local INI preset file. A router starts without a model selector. |
| `RouterParameters` | `ModelsMax` | `int` | `1` | `--models-max` | Maximum number of simultaneously loaded models. Zero means unlimited. |

### Context precedence

In llama.cpp `common/arg.cpp`, an explicit `--ctx-size 0` disables automatic context reduction during fitting. In `tools/server/server-models.cpp`, router arguments take priority over entries in the preset. Always emitting zero would override a preset's own context size. Use `HasExplicitContextSize` to distinguish omission from assignment while keeping the public default at zero.

| Caller input | Single model | Router |
| --- | --- | --- |
| Property omitted | Emit `--ctx-size 0` for the requested model default | Omit the option so each preset can choose its own context |
| `ContextSize = 0` | Emit `--ctx-size 0` | Emit `--ctx-size 0` for all workers |
| `ContextSize = 8192` | Emit `--ctx-size 8192` | Emit `--ctx-size 8192` for all workers |

Document this distinction on the property and in the examples. Other non-nullable CLI defaults, including `ModelsMax`, are always sent.

These parameter objects demonstrate context precedence. The first router keeps each preset's context size while overriding its temperature. The second explicitly requests full model context for every worker. A single-model launch requests full context when `ContextSize` is omitted.

```csharp
using LLamaServerClient;

ModelParameters model = new()
{
    Model = "./models/chat.gguf",
    Temperature = 0.7f
};

RouterParameters presetContext = new()
{
    ModelsPreset = "./models/presets.ini",
    Temperature = 0.7f
};

RouterParameters fullContext = new()
{
    ModelsPreset = "./models/presets.ini",
    ContextSize = 0,
    Temperature = 0.7f
};
```

Phase 1 implements the parameter and output types. The `StartAsync` signatures above remain the contract for phase 5; no factory placeholders are exposed.

## 3. Define output and validation behavior

Add a public `ServerOutputStream` enum with `StandardOutput` and `StandardError`, plus an immutable `ServerOutputLine` carrying `ServerOutputStream Stream`, `string Text` and `bool IsPartial`. The latter marks fragments of exceptionally long lines. A consumer can route the two streams to different loggers. [Phase 3](server-start-03-process.md) specifies delivery, ordering and slow consumers. Do not expose a mutable `Process` or use the SDK model progress event for console text.

During snapshot creation, run one common validator accepting `ServerParameters`. Check the shared ranges above before validating the two properties specific to the concrete type. Avoid validating model internals, GPU limits or parsing the preset in managed code.

- Reject blank supplied paths, embedded NUL characters, malformed IP literals, negative `ModelsMax` and out-of-range numbers. Resolve filesystem and local bind errors in phases 2 and 5.
- Require both PEM paths together for HTTPS. Reject `ServerTrust` or `TlsServerName` without the pair. Accept only a DNS hostname for `TlsServerName`, with no scheme, port or path. Use `Host` for the bind IP.
- Allow a null key. For a supplied key require a single nonempty bearer credential suitable for one HTTP header and one CLI value. Reject whitespace, controls, quotes and commas. The native argument parser treats commas as a list. Keep key values out of exception messages and `ActualValue`.
- Accept a positive timeout within the supported timer range or `Timeout.InfiniteTimeSpan` for caller-controlled cancellation. Document that llama-server's `--timeout` has a different purpose.
- Use `ArgumentNullException` for a null parameter object, `ArgumentException` for invalid text or incompatible settings, and `ArgumentOutOfRangeException` for numeric limits. Identify the offending property or key. Avoid automatically generated string representations containing credentials.

## Success criteria

- [x] New `ServerParametersTests` in [UnitTests](../tests/UnitTests/UnitTests.csproj) instantiate both modes, check every default in the tables, require the correct path for each type and demonstrate that dictionaries are independent.
- [x] Both concrete initializers accept all eight inherited context and sampling properties. Tests read the assigned values through a `ServerParameters` reference, verify each property's `DeclaringType` is `ServerParameters` and run the same boundary cases for both modes.
- [x] Tests distinguish an omitted router context from explicitly assigned zero. They exercise null versus zero sampling, valid negative penalties, unlimited models, IPv6 and all inclusive boundaries.
- [x] Table-driven invalid inputs include null or blank required strings, multiple keys, nonfinite floats, invalid ports and timeouts, nonpositive buffer capacity and invalid verbosity. Each fails with the documented exception and safe parameter identification.
- [x] Both modes cover default HTTP, paired HTTPS paths, optional trust and DNS identity, incomplete pairs, invalid names and TLS options on HTTP. The library builds with its existing nullable and XML documentation settings. Phase 0 connection tests pass without a native process.

Verification uses [ServerParametersTests](../tests/UnitTests/ServerParametersTests.cs), its [validation matrix](../tests/UnitTests/ServerParametersTests.Validation.cs) and its [HTTPS cases](../tests/UnitTests/ServerParametersTests.Https.cs). The internal `ServerParametersValidator` checks common settings once before checking mode-specific inputs. Filesystem resolution, extra-option validation and argument generation remain in phase 2; no executable, model file or native process is needed for this phase.

Run the phase 1 matrix with `dotnet test tests/UnitTests/UnitTests.csproj --filter "FullyQualifiedName~ServerParametersTests"`. Acceptance also uses `dotnet build src/LLamaServerClient/LLamaServerClient.csproj`, the full unit suite with `dotnet test tests/UnitTests/UnitTests.csproj` (including phase 0 connection and real TLS handshake tests), and the offline integration harness with `dotnet test tests/IntegrationTests/IntegrationTests.csproj --filter "TestCategory=ChatHarness"`.
