# Live chat integration coverage

SDK correctness is verified by deterministic unit tests using controlled HTTP and SSE responses, plus the offline `ChatHarness` tests for profiles, fixture extraction, local tool execution and per-round snapshots under middleware mutation. These checks verify the client contract independently of generated-answer accuracy.

The integration project also provides an optional `ChatSmoke` tier (32 rows per profile) and a `ChatSmokeExtended` matrix (166 rows per profile). Both tiers exercise a configured endpoint in streaming and nonstreaming modes. Their generated-content assertions are end-to-end smoke checks, not SDK conformance criteria. Streaming-specific cases identify their narrower scope.

```powershell
dotnet build tests/IntegrationTests/IntegrationTests.csproj
dotnet test tests/UnitTests/UnitTests.csproj
dotnet test tests/IntegrationTests/IntegrationTests.csproj --filter "TestCategory=ChatHarness"
dotnet test tests/IntegrationTests/IntegrationTests.csproj --filter "TestCategory=ChatSmoke" --logger "trx;LogFileName=chat-smoke.trx"
dotnet test tests/IntegrationTests/IntegrationTests.csproj --filter "TestCategory=ChatSmokeExtended" --logger "trx;LogFileName=chat-extended.trx"
```

Run the tiers sequentially. Each class uses `[DoNotParallelize]`; each row creates an independent conversation, server client and tool ledger. Concurrent operations are created explicitly inside lifetime tests. Loading an installed model is allowed, with residency subsequently left under server control. Tests do not download, register or unload models. Production APIs and library dependencies are unchanged.

## Configuration and model profiles

Set `LLAMA_SERVER_ENDPOINT` to a running server URI and optionally set `LLAMA_SERVER_API_KEY`. Missing endpoint configuration makes live tests inconclusive. A configured unreachable endpoint fails; it is never treated as omitted coverage.

Without `LLAMA_SERVER_CHAT_PROFILES`, `LLAMA_SERVER_CHAT_MODEL` selects an exact installed chat model ID, defaulting to `Qwen4-35B-A3B`. With profiles, set `LLAMA_SERVER_CHAT_PROFILES` to a UTF-8 JSON file containing an array:

```json
[
  {
    "modelId": "Qwen4-35B-A3B",
    "requiredFeatures": ["Tools", "ParallelCalls", "Reasoning", "Image"],
    "nativeOptions": { "top_k": 40 }
  },
  {
    "modelId": "your-installed-audio-video-model",
    "requiredFeatures": ["Audio", "Video"],
    "nativeOptions": {}
  }
]
```

Replace example IDs and native options with ones supported by your installed models. Options are passed through to the native chat endpoint; do not disable thinking in a profile that requires reasoning. A text-only profile can use an empty feature array. IDs are compared ordinally and must be unique. Unknown fields, malformed files, unknown/combined feature names, empty arrays, missing IDs and unavailable or wrong-kind models fail rather than hiding the matrix at discovery.

Feature names are `Text`, `Tools`, `ParallelCalls`, `Reasoning`, `ReasoningHistory`, `System`, `Image`, `Audio` and `Video`. Server metadata selects applicable live scenarios. Declared features are checked against that metadata; undeclared features also run when advertised. Inapplicable undeclared scenarios are explicitly inconclusive, with `OMITTED` diagnostics, even when media fixture overrides are configured. Media overrides only select fixture paths. These settings configure smoke-test prerequisites; they do not grade models.

Inference has a 120-second deadline, model connection/loading has 300 seconds, and workflows have 600 seconds with at most six underlying model requests and two consecutive tool errors. Tests use temperature zero, seed 12345 and bounded output (512 tokens normally; 2048 for reasoning). Native profile options are applied over native defaults, followed by typed options. Set native reasoning preferences appropriate to the selected template. Reasoning effort is selected from advertised low/medium/high/xhigh efforts where possible.

## Fixtures and media overrides

All files under `tests/IntegrationTests/Fixtures` are copied into test output. `manifest.json` records MIME types and expected facts. The supplied files remain unchanged:

| Fixture | Expected facts |
|---|---|
| `red.png`, `blue.png` | Main colors and supplied image order. |
| `parrot.jpg` | Bird/parrot with blue and yellow plumage. |
| `speech.wav` | At least three normalized anchors among “old beer”, “heat”, “cold dip” and “pickle”. |
| `video.mp4` | Snowy mountain/peak and surrounding trees/forest. Mount Hood is metadata, not a recognition requirement. |
| `document.pdf` | Declaration of Independence, July 4, 1776 and its equality statement. |
| `inventory.csv` | Quoted comma/quotes, identifier `CSV-KITE-47`, quantity × price total 42. |
| `record.json`, `note.txt` | Distinct identifiers, Unicode and nullable values. |

`LLAMA_SERVER_CHAT_IMAGE` and `LLAMA_SERVER_CHAT_AUDIO` optionally override the smoke fixture paths. Audio retains `LLAMA_SERVER_TEST_AUDIO` as a fallback alias, also used when the primary value is blank. Overrides must preserve the fixture's expected semantic facts; use the supplied files for reproducible acceptance. Missing or empty files fail. `SnowyMountainVideo` always uses the supplied `Fixtures/video.mp4`, ignoring `LLAMA_SERVER_CHAT_VIDEO` and `LLAMA_SERVER_TEST_VIDEO` path overrides. The extended cases always use supplied bytes unless they explicitly exercise URI references.

HTTP(S) and file references require `LLAMA_SERVER_CHAT_IMAGE_URI`, `LLAMA_SERVER_CHAT_AUDIO_URI` or `LLAMA_SERVER_CHAT_VIDEO_URI` pointing to the corresponding fixture accessible to the server. No local file URI is invented for a remote server. Each scheme is a separate coverage row; absent URI configuration or a URI for the other scheme is reported as an omission. Embedded bytes and data-URI references need no external URI configuration.

PdfPig extracts document text locally with a layout-aware extractor; tests verify the known date and content and send an excerpt of at most 8,000 characters as `TextContent`. Positive CSV, JSON and plain-text workflows also send text. Raw PDF, CSV, JSON, plain-text and generic binary `DataContent`/`UriContent` deliberately assert the documented `NotSupportedException` contract, followed by successful inference on the same model.

## Coverage and diagnostics

Smoke covers text and returned assistant history, separate reasoning, parameterized/parameterless tools, actual parallel calls, one middleware round trip, JSON object/schema output, PNG/JPEG/multiple images, transcription, video description, early stream disposal and explicitly disabled streaming usage.

Extended covers system roles/Instructions, multiple text parts, bounded history and all four consecutive-turn mode combinations; tool modes and complex/optional arguments; manual and middleware date/location/weather, search/retrieval, empty results and recovery workflows; nested schemas and schema final answers after tools; reasoning suppression/history/preferences; media-only/history/interleaving, mixed modalities, media-derived tool arguments and URI schemes; document extraction; active/queued cancellation through method/enumeration tokens, repeated/concurrent enumeration, concurrent requests, disposal and recovery after validation/server/corrupt-media failures.

Exact Unicode, JSON escaping, LF/CRLF and whitespace preservation are verified by unit tests with stubbed responses in both streaming and nonstreaming modes. These checks run without depending on a live model copying a string correctly.

`ChatToolsAndJsonTests.SameFunctionCallsAndResultAssociation` runs entirely offline, with reversed grouped results and sequential calls in both streaming and nonstreaming modes. It verifies distinct IDs for repeated calls to the same function, original arguments, each result's `tool_call_id` and content, caller-supplied order, intermediate and final conversation payloads, and tool/response-format options. Its controlled final response deliberately contains swapped sums: the SDK must return that text unchanged. The test does not require inference to reconstruct a correct answer and is not part of the live profile matrix.

Tools are entirely local: a fixed clock/location, known weather/search results, calculation, complex echo, document retrieval, media recording and a deliberately failing lookup. Every invocation records its call ID, arguments, result/error and order. Weather must use the returned clock and location, in either independent-call order. Final answers include tool-derived facts or distinctive receipts, and invocation counts are asserted. Media recording schemas use string fields for supplied sources and null fields for absent sources; the tests still verify the inferred media facts and actual argument types.

Each underlying middleware request is asserted independently; aggregate usage is checked against the sum of rounds without assuming one response ID or one assistant message for the workflow. Response checks cover identity, role, timestamps, finish reason, usable content and owned raw JSON. Usage is compared with wire input/output/total/cached fields, without fixed totals, mandatory cache hits or timing thresholds. Stream checks reconstruct text/reasoning in order, separate message and response metadata, require one finish event and emit complete calls once, matching arguments to raw fragments without assuming chunk size.

TRX captures `COVERED`, `OMITTED` and `FAILED` results by endpoint profile, row and streaming mode. Every failed/inconclusive live row attaches a `chat-*.json` file with configuration, server metadata, conversation history, the tool ledger, raw responses/updates and per-round usage. Preserve the TRX and its attachments for debugging SDK requests and responses. There are no automatic semantic retries. Inconclusive rows are omissions, never passes; live smoke results are separate from deterministic SDK acceptance.

The current response reader does not populate `UsageDetails.ReasoningTokenCount`. Wire `completion_tokens_details.reasoning_tokens` is retained separately in raw diagnostics; it is not asserted as semantic reasoning usage. Server errors and corrupt media must be followed by recovery on the same model. A disposed server cannot recover, so disposal cases verify rejection on its old model and successful inference through a new owner without changing residency. Server lifecycle disruption and artificial SSE fragmentation remain covered by unit tests.

## Verification

Run the unit suite and offline chat harness for SDK acceptance, and build the integration project. Run the optional live tiers separately when checking the configured endpoint. Test-result artifacts under `tests/IntegrationTests/TestResults` are local request/response diagnostics and are ignored by Git.
