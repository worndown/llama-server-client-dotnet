# Phase 2 · Resolve the executable and build the command line

[Plan](server-start-plan.md) · Previous [Public contract](server-start-01-parameters.md) · Next [Child process and output](server-start-03-process.md)

**Outcome** — For either parameter type, produce a validated, private launch description containing the absolute executable, working directory, individual argument tokens, expected mode, local socket destination, client URI, certificate trust, credential, timeout, output callback and buffer capacity. Building this description starts nothing.

## 1. Take one snapshot

Add an internal `ServerLaunchSpec` and a small builder in `src/LLamaServerClient`. Construct the snapshot synchronously at the start of each call, before the first possible suspension. Copy mutable dictionary and array values into owned tokens. Keep no reference to the caller's settings after building. Document that callers must finish editing settings before invoking the method. Later edits cannot affect a launch in progress.

Use a normal class with a safe diagnostic representation. Do not log its fields wholesale. Keep the conversion independent of `Process.Start` and HTTP. Give the resolver test inputs for working directory, platform and search path so tests can run in parallel without changing the test runner's environment.

## 2. Resolve paths and endpoint

1. Capture the application working directory once. Resolve relative executable directories, `Model`, `Projector` and `ModelsPreset` against it. Set the same directory as the child's working directory. Paths inside the INI are interpreted by llama-server relative to its working directory. Keep the INI unchanged.
2. Use `llama-server.exe` on Windows and `llama-server` on Unix. If `Path` is present, require a directory and use only its candidate. For null, search the platform's `PATH` in order for the executable. Avoid an implicit current-directory search or shell scripts selected through `PATHEXT`. Use the resolved absolute filename. Surface a missing directory, missing file or OS launch error distinctly. No fallback when an explicit directory fails.
3. Validate existence of the mandatory files and any supplied projector. Let the child diagnose invalid GGUF contents and preset syntax. Preserve spaces and Unicode. Never change global directory or environment settings.
4. Build the endpoint with `UriBuilder` and a trailing slash. Preserve the bind address on the command line. For `0.0.0.0` connect to `127.0.0.1`, and for `::` connect to `::1`. Format IPv6 correctly. Check local bindability in phase 5. An unspecified bind address exposes the listener beyond loopback, so keep loopback as the default.
5. Use HTTP by default. For a supplied `SslKeyFile` and `SslCertFile` pair, resolve both paths against the captured working directory, verify both files exist and select HTTPS. Leave private-key loading to llama-server. Preserve the effective IP and port separately from `BaseUri`, which uses `TlsServerName` when supplied. Carry the [phase 0 trust policy](server-start-00-https.md) into the snapshot.
6. Default to the root path. Accept `api-prefix` in extras as a single string containing an absolute path. Send the prefix without a trailing slash to llama-server and add a single trailing slash in `BaseUri` for relative requests. Reject authority, query, fragment and traversal components.

## 3. Translate options once

Build the argument list from a single `ServerParameters` input using the [phase 1 mappings](server-start-01-parameters.md). Use [ProcessStartInfo.ArgumentList](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.processstartinfo.argumentlist?view=net-10.0) with one token per option or value. Do not build a command string, invoke a shell, pre-quote paths or concatenate an option and its value.

1. Emit `Host`, `Port`, optional `ApiKey`, the optional `--ssl-key-file` and `--ssl-cert-file` pair, then `Verbosity` from the base class. Pass each absolute PEM path once. `TlsServerName` and `ServerTrust` configure the client only.
2. Branch once on the concrete type to emit `Model` and optional `Projector`, or `ModelsPreset` and `ModelsMax`.
3. Emit `ContextSize` for a single model and whenever `HasExplicitContextSize` is true for a router.
4. Call one sampling helper accepting `ServerParameters`. In declaration order, emit every non-null sampling value exactly once using invariant formatting. Use the same helper for both modes. For example, `Temperature = 0f` and `TopK = 0` produce `["--temp", "0", "--top-k", "0"]`. Leaving both unset produces no sampling tokens for them.
5. Append validated `AdditionalProperties` in snapshot order. Resolve collisions against the shared mapping and its aliases before emitting any extras.

For example, with a working directory of `/app` these are the expected token arrays for the minimum inputs. The executable is separate.

```json
[
  "--host", "127.0.0.1", "--port", "62888", "--log-verbosity", "3",
  "--model", "/app/models/my model.gguf", "--ctx-size", "0"
]
```

```json
[
  "--host", "127.0.0.1", "--port", "62888", "--log-verbosity", "3",
  "--models-preset", "/app/models/presets.ini", "--models-max", "1"
]
```

When supplied, `ApiKey` produces `--api-key` and one value. The SDK uses that same value for requests to the child. Explain in the public docs that OS process listings can expose command-line arguments. Never include the full command, environment, bearer headers or unfiltered native output in SDK diagnostics.

### AdditionalProperties

Accept long option names without dashes at the start. Normalize underscores to hyphens as `common/arg.cpp` does. Require lowercase ASCII letters, digits and internal hyphens with a nonempty first and last segment. Reject leading dashes, whitespace, `=`, empty names and control characters. Prefix a valid name with `--` exactly once. Allow previously unknown long names so new llama.cpp options can be used without an SDK update.

| Value in C# | Result for the given key |
| --- | --- |
| `["metrics"] = true` | Emit `--metrics` alone |
| `["metrics"] = false` | Omit the switch. To request a negative flag, use e.g. `["no-webui"] = true`. |
| `["reasoning"] = "off"` | Emit `--reasoning` and the literal `off`. Strings are never split. |
| `["n-gpu-layers"] = 32` | Emit `--n-gpu-layers` and `32` |
| `["control-vector-layer-range"] = new[] { "2", "8" }` | Emit the option once, followed by two value tokens |
| `["shard"] = new[] { new[] { "part A.gguf" }, new[] { "part B.gguf" } }` | Repeat the option for each group, preserving order |

- Accept strings, integral primitives, finite `float` and `double`, and `decimal`. Use invariant formatting and round-trip precision for floating-point values. Preserve an empty string as a token. Use strings for options that need a literal boolean or a comma-separated list.
- Use `string[]` for one group of values and `string[][]` for repeated groups. Reject empty groups, null entries, embedded NUL, unsupported types and arbitrary object stringification. Validate before spawning. Callers supply the arity and semantics of unknown options. Treat extra arguments as trusted application configuration.
- Reject duplicate normalized keys and names reserved by the typed contract in **either** mode, including `verbosity` and `temperature` aliases. The error identifies the appropriate property. Reserve these names even when a typed value is null. The SDK's `Path` has no CLI flag, so an extra `path` remains valid for static web content.
- Reject options that invalidate ownership or the selected launch mode, including `reuse-port`, alternate primary selectors `model-url`, `hf-repo` and `docker-repo`, and router-only options in model mode. Support compatible options such as `models-dir` alongside a router preset. A caller supplying `api-key-file` must also supply a typed `ApiKey` for the SDK to use. Never guess a credential by reading a secret file.
- Keep a small table of reserved names and aliases with tests. When promoting an extra to a typed property later, update this table, the mapping, examples and compatibility notes together.

## 4. Isolate inherited settings

Both `StartAsync` overloads derive the client URI and optional API key solely from the launch snapshot. An omitted `ApiKey` stays null. Never fall back to `LLAMA_SERVER_ENDPOINT` or `LLAMA_SERVER_API_KEY`. Applications that use environment variables can read them before calling the SDK and pass the values explicitly.

Before starting either a model or a router, filter only the child's `ProcessStartInfo.Environment`. Never modify the application environment, even temporarily. Remove entries entirely, since llama.cpp checks some variables for presence alone.

- Remove every inherited name beginning with `LLAMA_`, `LLAMACPP_`, `GGML_` or `MTMD_`, including names unknown to the SDK. This covers both connection variables, all `LLAMA_ARG_*` options, `LLAMA_API_KEY`, router role markers, cache overrides and backend settings. Match names case-insensitively on Windows and case-sensitively on Unix.
- Remove `HF_TOKEN`, which supplies the native `--hf-token` option. Also remove `AIP_MODE`, `AIP_HTTP_PORT`, `AIP_HEALTH_ROUTE` and `AIP_PREDICT_ROUTE`. The target build's `tools/server/server-http.cpp` can override the requested port and routes in prediction mode. Recheck these exceptions when updating the supported build.
- Preserve unrelated variables, including `PATH`, shared-library search paths and platform controls such as `CUDA_VISIBLE_DEVICES`. The router can still set its own worker variables after launch.

Supply desired options through typed properties, `AdditionalProperties` or a router preset. For example, applications that require offline mode must set `AdditionalProperties = { ["offline"] = true }` explicitly because the child no longer inherits `LLAMA_ARG_OFFLINE`.

The target build can also read machine and user `config.ini` files. Do not edit those files. Validate actual readiness and role in phase 5 and mention conflicting native configuration when reporting a mismatch.

## Success criteria

- [x] `ServerLaunchSpecTests` compare complete token arrays for both minimum examples and fully populated objects, including projector, key, zero context override, all seven sampling flags, and unlimited router capacity. No mode leaks options into the other.
- [x] Paired tests use identical context and sampling values on `ModelParameters` and `RouterParameters` and compare the resulting context and sampling tokens. Verify identical explicit values, omitted nulls, preserved zeroes and rejection of `temp` and `temperature` collisions in both modes. With context omitted, only the single-model launch emits `--ctx-size 0`.
- [x] Extra-option tests cover every row above, unknown options, nulls, collisions and aliases, malformed keys, numeric culture, literal quotes, spaces, Unicode and shell metacharacters. All negative cases fail before process creation. Diagnostics omit a test key.
- [x] Temporary-directory tests cover search order, missing executable or input, explicit-directory precedence, platform naming, preserved working directory and later mutation of nested arrays. Parent environment and original settings remain unchanged.
- [x] URI tests cover defaults, nondefault ports, IPv4, IPv6, both wildcards, prefixes and paired TLS options. Verify that a DNS identity affects only the client URI host. Both modes cover missing PEM files, exact path tokens and collisions with `ssl-key-file`, `ssl-cert-file` and their underscore spellings.
- [x] For both modes, filter a synthetic environment containing the two connection variables, conflicting native settings, an unknown name under each prefix and the named exceptions above. Verify removal, platform casing, preservation of unrelated entries and an unchanged source. Conflicting values cannot change the URI, supply an omitted key or replace an explicit key.

Verification uses [ServerLaunchSpecTests](../tests/UnitTests/ServerLaunchSpecTests.cs), its [extra-option matrix](../tests/UnitTests/ServerLaunchSpecTests.Options.cs), [path and snapshot tests](../tests/UnitTests/ServerLaunchSpecTests.Paths.cs), [URI and HTTPS cases](../tests/UnitTests/ServerLaunchSpecTests.Https.cs) and [environment cases](../tests/UnitTests/ServerLaunchSpecTests.Environment.cs). Temporary files need only exist; no native executable is run, no model or preset contents are parsed and no network connection is made. Platform naming and environment casing are tested through explicit inputs on the test host.

The internal `ServerLaunchSpecBuilder` validates typed settings once, copies extras into owned tokens and resolves paths against one captured working directory. `ServerLaunchOptions` defines the shared CLI mapping and reserved aliases. `ServerLaunchSpec.CreateStartInfo` transfers tokens to `ProcessStartInfo.ArgumentList` with shell execution disabled and applies `ServerLaunchEnvironment` to the child's environment. Its diagnostic representation contains only the expected mode. Process creation, stream capture and shutdown remain in phase 3; the public factories remain in phase 5.

Run the phase 2 matrix with `dotnet test tests/UnitTests/UnitTests.csproj --filter "FullyQualifiedName~ServerLaunchSpecTests"`. Acceptance also uses `dotnet build src/LLamaServerClient/LLamaServerClient.csproj`, the full unit suite with `dotnet test tests/UnitTests/UnitTests.csproj` and the offline integration harness with `dotnet test tests/IntegrationTests/IntegrationTests.csproj --filter "TestCategory=ChatHarness"`.
