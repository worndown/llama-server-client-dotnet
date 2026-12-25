# Build, test, and maintain examples

Build from the repository root with a stable SDK selected by
[global.json](../global.json).

## Run offline checks

These checks need no installed native models or running server:

```powershell
dotnet build llama-server-client.slnx --configuration Release
pwsh -File .github/scripts/validate-docs.ps1
dotnet test tests/UnitTests/UnitTests.csproj --configuration Release --no-build
dotnet test tests/IntegrationTests/IntegrationTests.csproj --configuration Release --no-build --filter "TestCategory=ChatHarness"
```

An unfiltered unit run includes native process fixtures. To reproduce the
[PR](../.github/workflows/ci.yml) and [release](../.github/workflows/publish.yml)
test selection, use `--filter "TestCategory!=ServerProcessFixture"`. CI builds and
stages that fixture but excludes tests that execute it. It validates documentation
and runs the selected unit tests on Windows, Linux, and macOS; Linux also packs
the library. Live integration suites are separate from CI.

Windows wildcard binding tests are skipped unless
`LLAMA_SERVER_TEST_WILDCARD_BIND=1`; Linux runs them subject to IPv6 availability.
To select them, use `--filter "TestCategory=WildcardNetworkBinding"`. For an opted-in
Windows run, a temporary inbound TCP firewall rule may be needed for the staged
`tests/UnitTests/bin/Release/net10.0/ServerProcessFixture/launcher/llama-server.exe`,
restricted to `127.0.0.1,::1`. Remove that rule after testing. Ordinary Windows
unit runs need no firewall changes.

For that optional Windows run, use a PowerShell session with permission to manage
firewall rules, and remove the temporary rule afterward:

```powershell
$launcher = (Resolve-Path 'tests/UnitTests/bin/Release/net10.0/ServerProcessFixture/launcher/llama-server.exe').Path
$rule = New-NetFirewallRule -Name ('LLamaServerClient-Wildcard-' + [guid]::NewGuid()) `
    -DisplayName 'LLamaServerClient wildcard fixture' -Direction Inbound -Action Allow `
    -Program $launcher -Protocol TCP -RemoteAddress 127.0.0.1,::1 -Profile Any
$previousWildcardOptIn = $env:LLAMA_SERVER_TEST_WILDCARD_BIND
try {
    $env:LLAMA_SERVER_TEST_WILDCARD_BIND = '1'
    dotnet test tests/UnitTests/UnitTests.csproj --configuration Release --no-build --filter "TestCategory=WildcardNetworkBinding"
}
finally {
    $env:LLAMA_SERVER_TEST_WILDCARD_BIND = $previousWildcardOptIn
    Remove-NetFirewallRule -Name $rule.Name
}
```

## Configure live tests

Use installed models; the tests do not download or register them. Set the endpoint
and optional API key in your environment. These sample paths and IDs are placeholders:

```powershell
$env:LLAMA_SERVER_ENDPOINT = 'http://localhost:8080/'
$env:LLAMA_SERVER_CHAT_MODEL = 'local-chat'
$env:LLAMA_SERVER_START_MODEL = 'D:\Models\chat.gguf'
$env:LLAMA_SERVER_START_DIR = 'C:\llama'
dotnet test tests/IntegrationTests/IntegrationTests.csproj --configuration Release --no-build --filter "TestCategory=ServerStartLive|TestCategory=ChatSmoke|TestCategory=ChatSmokeExtended|TestCategory=EmbeddingSmoke|TestCategory=RerankingSmoke"
```

| Settings | Coverage |
|---|---|
| `LLAMA_SERVER_ENDPOINT`, optional `LLAMA_SERVER_API_KEY` | External connection and inference. |
| `LLAMA_SERVER_START_MODEL`, optional `LLAMA_SERVER_START_DIR` | Managed model/router startup, inference, shutdown. Omit directory to use `PATH`. |
| `LLAMA_SERVER_START_PROJECTOR`, `LLAMA_SERVER_START_NO_TLS_DIR` | Optional matching projector and confirmed non-TLS build rows. |
| `LLAMA_SERVER_CHAT_PROFILES` | JSON profiles with exact IDs, `requiredFeatures`, and optional `nativeOptions`. Otherwise `LLAMA_SERVER_CHAT_MODEL` defaults to `Qwen4-35B-A3B`. |
| `LLAMA_SERVER_CHAT_IMAGE`, `LLAMA_SERVER_CHAT_AUDIO` | Smoke media paths; audio also accepts `LLAMA_SERVER_TEST_AUDIO`. Video uses the checked-in fixture. |
| `LLAMA_SERVER_EMBEDDING_MODEL`, `LLAMA_SERVER_UNPOOLED_EMBEDDING_MODEL` | Pooled text/interface and unpooled native embeddings. |
| `LLAMA_SERVER_MULTIMODAL_EMBEDDING_MODEL` | Multimodal embeddings, with `LLAMA_SERVER_TEST_IMAGE`, `LLAMA_SERVER_TEST_AUDIO`, or `LLAMA_SERVER_TEST_VIDEO` fixture paths. |
| `LLAMA_SERVER_RERANKING_MODEL`, `LLAMA_SERVER_MULTIMODAL_RERANKING_MODEL` | Text/image reranking with checked-in image fixtures. |

For example, save this as a profiles JSON file and point
`LLAMA_SERVER_CHAT_PROFILES` at it. Declare only features your model supports:

```json
[{"modelId":"local-chat","requiredFeatures":["Tools"],"nativeOptions":{}}]
```

Missing configuration and inapplicable undeclared scenarios are reported as
inconclusive/skipped. Configured missing files, unavailable models, or incompatible
declared features fail. Tests check response shapes and workflow behavior without
requiring fixed wording or scores. Loading may change residency on the external host.
Give chat workers enough context for the supplied media; video fixtures can exceed
8,192 input tokens, depending on the model and projector.

## Maintain Markdown examples

Markdown is the source of truth. Every C# fence has a stable `example:` HTML
comment. A complete program includes its own imports and setup. A continuation's
`setup:` comment names one complete example on the same page, with a visible
instruction linking to that setup. The validator compiles the setup alone and
each setup-plus-continuation as separate `net10.0` console programs outside the
friend-test assemblies, using the built library and only declared dependencies.

Declare extra packages with `package: Name@Version` comments and installation
commands on the guide. Generated projects are ignored under `artifacts/docs-validation/generated`.
The validator also checks local links, heading anchors, and IDs. README length is
an editorial choice rather than a build requirement. When changing the validator,
run `pwsh -File .github/scripts/validate-docs.ps1 -SelfTest` to confirm that
intentionally missing imports, undeclared variables, and broken links are rejected.
These self-tests are optional and are not part of routine CI or release checks.
For live example acceptance, replace documented paths, endpoints, and IDs in the
extracted `Program.cs`, build its project, and run it from a directory containing
the documented inputs. Report omitted scenarios explicitly.

[README](../README.md) · [Getting started](getting-started.md) · [Troubleshooting](troubleshooting.md) · [Releasing](releasing.md)
