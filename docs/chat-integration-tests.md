# Live chat integration coverage

SDK correctness is verified by deterministic unit tests using controlled HTTP and SSE responses, plus the offline `ChatHarness` tests for profiles, fixture extraction, local tool execution and per-round snapshots under middleware mutation. These checks verify the client contract independently of generated-answer accuracy.

The integration project also provides an optional `ChatSmoke` tier (30 rows per profile) and a `ChatSmokeExtended` matrix (150 rows per profile). Both tiers exercise a configured endpoint in streaming and nonstreaming modes. They compare actual HTTP requests and responses with SDK inputs and outputs. They do not grade answer accuracy, wording, recall, media recognition, generated arguments, or the model's choice and ordering of tools. Streaming-specific cases identify their narrower scope.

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

Inference has a 120-second deadline, model connection/loading has 300 seconds, and workflows have 600 seconds with at most six underlying model requests. Tests use temperature zero and seed 12345, leaving output length to the server unless a profile supplies a limit. Native profile options are applied over native defaults, followed by typed options. Reasoning effort uses the lowest recognized advertised level; reasoning scenarios exclude `none`. These settings do not make generated answers a reliable test oracle.

## Fixtures and media overrides

All files under `tests/IntegrationTests/Fixtures` are copied into test output. `manifest.json` records MIME types and source metadata. These facts describe the fixtures; live responses are not required to reproduce them:

| Fixture | Source metadata |
|---|---|
| `red.png`, `blue.png` | Main colors and supplied image order. |
| `parrot.jpg` | Bird/parrot with blue and yellow plumage. |
| `speech.wav` | Speech containing “old beer”, “heat”, “cold dip” and “pickle”. |
| `video.mp4` | Snowy mountain and surrounding trees. |
| `document.pdf` | Declaration of Independence, July 4, 1776 and its equality statement. |
| `inventory.csv` | Quoted comma/quotes, identifier `CSV-KITE-47`, quantity × price total 42. |
| `record.json`, `note.txt` | Distinct identifiers, Unicode and nullable values. |

`LLAMA_SERVER_CHAT_IMAGE` and `LLAMA_SERVER_CHAT_AUDIO` optionally override the smoke fixture paths. Audio retains `LLAMA_SERVER_TEST_AUDIO` as a fallback alias, also used when the primary value is blank. Overrides must be valid media with a supported extension; their semantic content is not asserted. Missing or empty files fail. `VideoInput` always uses the supplied `Fixtures/video.mp4`, ignoring `LLAMA_SERVER_CHAT_VIDEO` and `LLAMA_SERVER_TEST_VIDEO` path overrides. The extended cases always use supplied bytes unless they explicitly exercise URI references.

HTTP(S) and file references require `LLAMA_SERVER_CHAT_IMAGE_URI`, `LLAMA_SERVER_CHAT_AUDIO_URI` or `LLAMA_SERVER_CHAT_VIDEO_URI` pointing to the corresponding fixture accessible to the server. No local file URI is invented for a remote server. Each scheme is a separate coverage row; absent URI configuration or a URI for the other scheme is reported as an omission. Embedded bytes and data-URI references need no external URI configuration.

PdfPig extracts document text locally with a layout-aware extractor; tests verify the known date and content and send an excerpt of at most 8,000 characters as `TextContent`. Positive CSV, JSON and plain-text workflows also send text. Raw PDF, CSV, JSON, plain-text and generic binary `DataContent`/`UriContent` deliberately assert the documented `NotSupportedException` contract, followed by successful inference on the same model.

## Coverage and diagnostics

Smoke covers text and returned assistant history, reasoning preservation, parameterized/parameterless tool history, distinct parallel call IDs with reversed results, JSON object/schema request options, PNG/JPEG/multiple images, audio/video inputs, early stream disposal and explicitly disabled streaming usage. Tool history is constructed by the test, including deterministic local results, so the model does not have to choose or execute a particular workflow.

Extended covers system roles/Instructions, multiple text parts, bounded history and all four consecutive-turn mode combinations; tool-choice request options and test-owned complex/optional arguments; nested schema requests and schemas after tool results; reasoning suppression/history/preferences; media-only/history/interleaving, mixed modalities, media with tool history and URI schemes; extracted document text in requests; active/queued cancellation through method/enumeration tokens, repeated/concurrent enumeration, concurrent requests, disposal and recovery after validation/server/corrupt-media failures. Agent planning and recognition accuracy are outside SDK coverage.

Exact Unicode, JSON escaping, LF/CRLF and whitespace preservation are verified by unit tests with stubbed responses in both streaming and nonstreaming modes. These checks run without depending on a live model copying a string correctly.

`ChatToolsAndJsonTests.SameFunctionCallsAndResultAssociation` runs entirely offline, with reversed grouped results and sequential calls in both streaming and nonstreaming modes. It verifies distinct IDs for repeated calls to the same function, original arguments, each result's `tool_call_id` and content, caller-supplied order, intermediate and final conversation payloads, and tool/response-format options. Its controlled final response deliberately contains swapped sums: the SDK must return that text unchanged. The test does not require inference to reconstruct a correct answer and is not part of the live profile matrix.

`ChatToolsAndJsonTests.DistinctParallelCallsPreserveResultsAndArbitraryFinalText` replaces the model-dependent parallel-call workflow with controlled HTTP/SSE responses. It checks two distinct parameterless functions, original call IDs, manual results in reverse order, middleware invocation counts and serialized result association in both modes. Final responses include the reported natural-language date, deliberately incorrect facts and an unrelated answer; each must be returned unchanged.

The live transport captures each actual chat request. Assertions verify roles, text, history order, call IDs and arguments, expanded tool results, media bytes/URIs, tool definitions, tool choices and response schemas against caller inputs. Responses are checked for identity, role, timestamps, finish reason and owned raw JSON, comparing text and reasoning with the wire rather than a desired answer. Malformed generated argument JSON remains inspectable on the call's exception. Usage is compared with wire input/output/total/cached fields, without fixed totals, mandatory cache hits or timing thresholds. Stream checks reconstruct wire text/reasoning in order, separate message and response metadata and match complete calls to raw fragments without assuming chunk size. Middleware execution and failure handling are verified with controlled responses in `ChatInteroperabilityTests`.

TRX captures `COVERED`, `OMITTED` and `FAILED` results by endpoint profile, row and streaming mode. Every failed/inconclusive live row attaches a `chat-*.json` file with configuration, server metadata, conversation history, actual requests, the tool ledger, raw responses/updates and per-round usage. Preserve the TRX and its attachments for debugging SDK requests and responses. Inconclusive rows are omissions, never passes; live smoke results are separate from deterministic SDK acceptance.

The current response reader does not populate `UsageDetails.ReasoningTokenCount`. Wire `completion_tokens_details.reasoning_tokens` is retained separately in raw diagnostics; it is not asserted as semantic reasoning usage. Server errors and corrupt media must be followed by recovery on the same model. A disposed server cannot recover, so disposal cases verify rejection on its old model and successful inference through a new owner without changing residency. Server lifecycle disruption and artificial SSE fragmentation remain covered by unit tests.

## Verification

Run the unit suite and offline chat harness for SDK acceptance, and build the integration project. Run the optional live tiers separately when checking the configured endpoint. Test-result artifacts under `tests/IntegrationTests/TestResults` are local request/response diagnostics and are ignored by Git.
