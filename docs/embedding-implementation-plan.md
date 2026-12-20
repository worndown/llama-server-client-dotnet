# Add `EmbeddingModel.EmbedAsync`

## Summary

Implement the native POST `/embedding` endpoint in four phases. Support single text inputs, batches, and mixed text/media inputs. Preserve the server's nested vectors for both pooled and per-token embeddings.

Use the selected defaults: callers explicitly load the model, compose media through ordered typed parts, and share the existing per-model semaphore with load/unload operations.

## Public API

```csharp
Task<EmbeddingResponse> EmbedAsync(
    EmbeddingRequest request,
    CancellationToken cancellationToken = default);

Task<EmbeddingResponse> EmbedAsync(
    string content,
    CancellationToken cancellationToken = default);

Task<EmbeddingResponse> EmbedAsync(
    IEnumerable<string> contents,
    CancellationToken cancellationToken = default);
```

The convenience overloads delegate to the request-based method.

| Type | Contract |
|---|---|
| `EmbeddingRequest` | Constructor accepts `IEnumerable<EmbeddingContent>` and snapshots it into read-only `Contents`. Optional `int? Normalization` maps to `embd_normalize`. |
| `EmbeddingContent` | Immutable input created through `Text(string)` or `FromParts(params EmbeddingPart[])`. Each content produces one embedding result. |
| `EmbeddingPart` | Closed, immutable hierarchy with factories `Text(string)`, `Image(ReadOnlyMemory<byte>)`, `Audio(ReadOnlyMemory<byte>)`, and `Video(ReadOnlyMemory<byte>)`. Media factories copy supplied bytes. |
| `EmbeddingResponse` | Read-only `Results`, ordered by input index. |
| `EmbeddingResult` | `int Index` and `IReadOnlyList<ReadOnlyMemory<float>> Vectors`. Pooled output contains one vector; unpooled output retains every returned vector. |

Example:

```csharp
await model.LoadAsync(cancellationToken);

var request = new EmbeddingRequest([
    EmbeddingContent.Text("The quick brown fox"),
    EmbeddingContent.FromParts(EmbeddingPart.Image(firstImage)),
    EmbeddingContent.FromParts(EmbeddingPart.Image(secondImage))
]);

EmbeddingResponse response =
    await model.EmbedAsync(request, cancellationToken);
```

## Implementation phases

### Phase 1 - Introduce content and result contracts

- Add the public types above in `LLamaServerClient`, keeping server JSON DTOs internal.
- Require at least one content. Reject null contents/parts, empty part collections, empty text-only content, and empty media payloads. Preserve whitespace and supplied text exactly.
- Permit text-only, media-only, and mixed contents. Concatenate text-only parts without inserting separators.
- Expose no input overloads accepting arbitrary objects, numbers, or token-ID arrays.
- Accept normalization values `-1`, `0`, `1`, `2`, and integers greater than `2`; reject values below `-1`.

### Phase 2 - Build and validate the native payload

- Always populate `model` from `EmbeddingModel.Id`.
- Serialize one content as a scalar `content`; serialize multiple contents as an array.
- Serialize text-only content as a JSON string.
- Serialize content containing media as `{ "prompt_string": ..., "multimodal_data": [...] }`.
- Construct the prompt from ordered parts, inserting the current `Model.MediaMarker` once per media part. Encode each media payload as raw base64 in the same order.
- Validate every used modality against current `InputModalities`. Unsupported modalities throw `NotSupportedException` before HTTP.
- Require a nonempty current marker for media. Reject literal occurrences of that marker in multimodal text parts, preventing unmatched placeholders.
- Omit unspecified normalization so the server retains its configured default. Leave normalization and media decoding to the server.

### Phase 3 - Integrate transport and model lifetime

- Extend `Model` with an internal request runner using its existing semaphore, lifetime cancellation, and terminal-failure handling. Preserve the lifecycle state machine.
- After acquiring the semaphore, require `Loaded` or `Sleeping` with properties initialized for the current residency; otherwise throw `InvalidOperationException`.
- Capture readiness, input modalities, and marker together under the existing status lock before preparing the payload.
- Send POST `"embedding"` through `RestClient`, preserving authentication, endpoint resolution, and HTTP error details.
- Await the HTTP response directly. Sleeping models may wake through server inference; model status continues to follow existing events.
- Deserialize an internal DTO array and return independent response snapshots. Require one result per input, unique indices covering `0..N-1`, nonempty vectors, finite floats, and consistent vector dimensions. Invalid responses throw `JsonException`.
- Preserve all vectors without client-side pooling, truncation, or normalization.
- Maintain existing cancellation semantics: caller cancellation takes precedence; removal and terminal failures retain their original exceptions; shutdown cancels active requests. Release the semaphore in `finally`.

### Phase 4 - Verify and document

- Add focused unit tests using the existing HTTP handler and controlled event infrastructure.
- Update README examples and XML documentation for single text, text batches, mixed media, explicit loading, normalization, and nested results.
- Run the unit suite and library build. Add integration smoke coverage that uses explicitly configured embedding models without downloading models automatically.

## Validation and assumptions

- **Wire format:** Verify the three supplied request shapes, exact JSON names, model routing, base64 round trips, and marker/media ordering. A request created before a property refresh must use the marker current at execution.
- **Invalid inputs:** Verify empty requests, null entries, empty payloads, unsupported modalities, unready models, and unmatched literal markers fail before sending.
- **Responses:** Verify pooled and per-token outputs, input ordering, malformed JSON, missing/duplicate indices, incorrect counts, invalid vectors, and preservation of float values.
- **Lifecycle:** Verify serialization with embedding/load/unload calls, queued and active cancellation, disposal, model removal, terminal failures, and subsequent semaphore reuse.
- **Integration:** Verify text batches and mixed media against configured models; exercise pooling disabled where available.
- Default normalization is omitted, normally resulting in server L2 normalization. Pooling remains a server setting. Files, streams, URLs, and pre-encoded base64 are outside this initial API; callers supply media bytes.
- Baseline verification at planning time: all **535 existing unit tests pass**, and tracked files remain unchanged.
