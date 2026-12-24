using System.Runtime.Serialization;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Server;
using Microsoft.Extensions.AI;

namespace IntegrationTests;

[Flags]
public enum ChatFeature
{
    Text = 0,
    Tools = 1,
    ParallelCalls = 2,
    Reasoning = 4,
    Image = 8,
    Audio = 16,
    Video = 32,
    ReasoningHistory = 64,
    System = 128
}

[DataContract]
public sealed class ChatProfile
{
    [DataMember]
    [System.Text.Json.Serialization.JsonRequired]
    public string ModelId { get; set; } = "";

    [DataMember]
    [System.Text.Json.Serialization.JsonRequired]
    public ChatFeature[] RequiredFeatures { get; set; } = [];

    public Dictionary<string, JsonElement> NativeOptions { get; set; } = [];

    [DataMember]
    internal string? ConfigurationError { get; set; }

    // MSTest's data-contract serializer cannot preserve JsonElement values directly.
    [DataMember]
    private string NativeOptionsJson
    {
        get => JsonSerializer.Serialize(this.NativeOptions);
        set => this.NativeOptions = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(value) ?? [];
    }

    public override string ToString() => this.ModelId;
}

public static class ChatCases
{
    public static IEnumerable<object[]> Profiles()
        => ReadProfiles().SelectMany(profile => new[] { new object[] { profile, false }, [profile, true] });

    internal static ChatProfile[] ParseProfiles(string json)
    {
        JsonSerializerOptions options = new()
        {
            PropertyNameCaseInsensitive = true, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
            Converters =
            {
                new System.Text.Json.Serialization.JsonStringEnumConverter<ChatFeature>(allowIntegerValues: false)
            }
        };

        ChatProfile[] profiles = JsonSerializer.Deserialize<ChatProfile[]>(json, options) ??
                                 throw new JsonException("Profiles must be an array.");
        if (profiles.Length == 0 ||
            profiles.Any(p => p is null ||
                              string.IsNullOrWhiteSpace(p.ModelId) ||
                              p.RequiredFeatures is null ||
                              p.NativeOptions is null) ||
            profiles.Select(p => p.ModelId).Distinct(StringComparer.Ordinal).Count() != profiles.Length)
        {
            throw new JsonException("Profiles require unique, exact model IDs, a feature array, and an options object.");
        }

        using JsonDocument document = JsonDocument.Parse(json);
        foreach (JsonElement profile in document.RootElement.EnumerateArray())
        {
            if (profile.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != profile.EnumerateObject().Count())
            {
                throw new JsonException("Profile fields must not be duplicated.");
            }

            JsonElement features = profile.EnumerateObject().Single(p => p.Name.Equals("requiredFeatures", StringComparison.OrdinalIgnoreCase)).Value;
            if (features.EnumerateArray().Any(f => f.ValueKind != JsonValueKind.String || !Enum.GetNames<ChatFeature>().Contains(f.GetString(), StringComparer.OrdinalIgnoreCase)))
            {
                throw new JsonException("Declare individual feature names, not numbers or combined flags.");
            }
        }

        return profiles;
    }

    private static ChatProfile[] ReadProfiles()
    {
        string? path = Environment.GetEnvironmentVariable("LLAMA_SERVER_CHAT_PROFILES");
        if (string.IsNullOrWhiteSpace(path))
        {
            return [new ChatProfile { ModelId = Environment.GetEnvironmentVariable("LLAMA_SERVER_CHAT_MODEL") is { Length: > 0 } id ? id : "Qwen4-35B-A3B" }];
        }

        try
        {
            return ParseProfiles(File.ReadAllText(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            // A discovery exception can hide an entire matrix. Keep a failing test row instead.
            return [new ChatProfile { ModelId = "invalid-profile", ConfigurationError = $"Invalid LLAMA_SERVER_CHAT_PROFILES: {error.Message}" }];
        }
    }
}

public abstract class ChatLiveTests
{
    public TestContext TestContext { get; set; } = null!;

    protected async Task RunAsync(ChatProfile profile, bool streaming, ChatFeature features, Func<ChatRun, Task> test)
    {
        await using ChatRun run = new(profile, streaming, this.TestContext);
        try
        {
            await run.InitializeAsync(features);
            await test(run);
            this.TestContext.WriteLine($"COVERED: {profile.ModelId}; {this.TestContext.TestDisplayName}; streaming={streaming}; features={features}; requests={run.Rounds.Count}");
        }
        catch (Exception error)
        {
            this.TestContext.WriteLine(error.ToString());
            try
            {
                run.AttachDiagnostics(error);
            }
            catch (Exception diagnosticsError)
            {
                this.TestContext.WriteLine($"DIAGNOSTICS FAILED: {diagnosticsError}");
            }

            throw;
        }
    }
}

public sealed class ChatRun(ChatProfile profile, bool streaming, TestContext context) : IAsyncDisposable
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);
    private readonly ObservedTransport transport = new();
    private readonly CancellationTokenSource workflow = new(TimeSpan.FromSeconds(600));
    private HttpClient? http;
    private LLamaServer? server;
    public ChatCompletionModel Model { get; private set; } = null!;
    public bool Streaming => streaming;
    public CancellationToken Token => this.workflow.Token;
    public List<ChatRound> Rounds { get; } = [];
    public Tools.ToolLedger Ledger { get; } = new();

    public async ValueTask DisposeAsync()
    {
        this.workflow.Cancel();
        if (this.server is not null)
        {
            await this.server.DisposeAsync();
        }

        this.http?.Dispose();
        this.transport.Dispose();
        this.workflow.Dispose();
    }

    public async Task InitializeAsync(ChatFeature features)
    {
        Assert.IsNull(profile.ConfigurationError, profile.ConfigurationError);
        string? endpoint = Environment.GetEnvironmentVariable("LLAMA_SERVER_ENDPOINT");
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            Assert.Inconclusive("OMITTED: Set LLAMA_SERVER_ENDPOINT for live chat coverage.");
        }

        Assert.IsTrue(Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https", "Invalid LLAMA_SERVER_ENDPOINT.");
        ChatFixtures.ValidateManifest();
        using CancellationTokenSource loading = CancellationTokenSource.CreateLinkedTokenSource(this.Token);
        loading.CancelAfter(TimeSpan.FromSeconds(300));
        this.http = new HttpClient(this.transport) { Timeout = Timeout.InfiniteTimeSpan };
        this.server = await LLamaServer.ConnectAsync(uri!, Environment.GetEnvironmentVariable("LLAMA_SERVER_API_KEY"), this.http, loading.Token);
        Model? selected = this.server.Models.SingleOrDefault(m => m.Id == profile.ModelId);
        Assert.IsNotNull(selected, $"Configured model '{profile.ModelId}' is unavailable.");
        Assert.IsInstanceOfType<ChatCompletionModel>(selected, $"'{profile.ModelId}' is not a chat model.");
        this.Model = (ChatCompletionModel)selected;
        Assert.IsTrue(this.Model.Status is ModelStatus.Loaded or ModelStatus.Sleeping or ModelStatus.Unloaded or ModelStatus.Loading,
            $"'{this.Model.Id}' must be installed and available; status={this.Model.Status}.");
        if (this.Model.Status is not (ModelStatus.Loaded or ModelStatus.Sleeping))
        {
            await this.Model.LoadAsync(loading.Token);
        }

        Assert.IsTrue(this.Model.InputModalities.HasFlag(ModelModalities.Text) && this.Model.OutputModalities.HasFlag(ModelModalities.Text));
        context.WriteLine($"PROFILE: {this.Model.Id}; input={this.Model.InputModalities}; capabilities={this.Model.Capabilities}; reasoningEfforts={string.Join(',', this.Model.ReasoningEfforts)}; required={string.Join(',', profile.RequiredFeatures)}");
        foreach (ChatFeature required in profile.RequiredFeatures)
        {
            Assert.IsTrue(this.Supports(required), $"Declared feature {required} is incompatible with current metadata for '{this.Model.Id}'.");
        }

        foreach (ChatFeature feature in Enum.GetValues<ChatFeature>().Where(f => f != ChatFeature.Text && features.HasFlag(f)))
        {
            if (!this.Supports(feature))
            {
                if (profile.RequiredFeatures.Contains(feature))
                {
                    Assert.Fail($"Configured {feature} is incompatible with '{this.Model.Id}'.");
                }

                Assert.Inconclusive($"OMITTED: '{this.Model.Id}' does not advertise {feature}. Required features never skip.");
            }
        }
    }

    public ChatOptions Options(bool reasoning = false)
        => CreateOptions(profile, this.Model, reasoning);

    public async Task<ChatResponse> InferAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, bool? useStreaming = null)
    {
        Assert.IsTrue(this.Rounds.Count < 6, "A workflow must not exceed six underlying model requests.");
        using CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(this.Token);
        request.CancelAfter(RequestTimeout);
        return await this.RecordAsync(this.Model, messages, options ?? this.Options(), useStreaming ?? streaming, request.Token);
    }

    public async Task RecoverAsync()
    {
        await this.InferAsync([new ChatMessage(ChatRole.User, "Hello.")]);
    }

    public void AttachDiagnostics(Exception error)
    {
        string directory = context.TestResultsDirectory ?? Path.GetTempPath();
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"chat-{Guid.NewGuid():N}.json");
        var diagnostic = new
        {
            test = context.TestDisplayName, profile, streaming, error = error.ToString(), model = this.Model is null
                ? null
                : new
                {
                    this.Model.Id, this.Model.Status, this.Model.Capabilities, this.Model.InputModalities,
                    this.Model.OutputModalities,
                    this.Model.ReasoningEfforts
                },
            ledger = this.Ledger.Entries, rounds = this.Rounds.Select(r => new
            {
                r.Streaming, r.Request, options = r.Options is null
                    ? null
                    : new
                    {
                        r.Options.MaxOutputTokens, r.Options.Temperature, r.Options.Seed, r.Options.Instructions, toolMode = r.Options.ToolMode?.ToString(), r.Options.AllowMultipleToolCalls, r.Options.AdditionalProperties,
                        reasoningEffort = r.Options.Reasoning?.Effort?.ToString(), reasoningOutput = r.Options.Reasoning?.Output?.ToString(),
                        tools = r.Options.Tools?.OfType<AIFunctionDeclaration>().Select(t => new { t.Name, t.JsonSchema })
                    },
                history = r.Messages.Select(m => new { role = m.Role.Value, m.Text, contents = m.Contents.Select(Describe) }),
                raw = r.Response?.RawRepresentation, usage = r.Usage,
                updates = r.Updates.Select(u => new { u.ResponseId, u.MessageId, u.RawRepresentation })
            }),
            reasoningUsageLimitation = "ReasoningTokenCount is not populated; inspect completion_tokens_details.reasoning_tokens in wire usage."
        };
        File.WriteAllText(path, JsonSerializer.Serialize(diagnostic, new JsonSerializerOptions { WriteIndented = true }));
        context.AddResultFile(path);
        context.WriteLine($"{(error is AssertInconclusiveException ? "OMITTED" : "FAILED")}: {profile.ModelId}; {context.TestDisplayName}; {error.Message}; diagnostics={path}");
    }

    public Task DisposeServerAsync() => this.server!.DisposeAsync().AsTask();

    public Task ObserveNextRequestAsync() => this.transport.ObserveNextRequestAsync();

    public ChatRound BeginRound(IEnumerable<ChatMessage> messages, ChatOptions options, bool isStreaming)
    {
        Assert.IsTrue(this.Rounds.Count < 6);
        ChatRound round = new(messages.ToList(), options, isStreaming);
        this.Rounds.Add(round);
        this.transport.Round.Value = round;
        return round;
    }

    internal static ChatOptions CreateOptions(ChatProfile profile, ChatCompletionModel? model, bool reasoning = false)
    {
        // Let the server control output length; request and workflow timeouts bound live tests.
        ChatOptions options = new() { Temperature = 0, Seed = 12345, AdditionalProperties = new AdditionalPropertiesDictionary() };
        if (!reasoning)
        {
            options.AdditionalProperties["reasoning_budget_tokens"] = 0;
        }

        foreach (KeyValuePair<string, JsonElement> pair in profile.NativeOptions)
        {
            options.AdditionalProperties[pair.Key] = pair.Value.Clone();
        }

        ReasoningEffort? effort = null;
        if (model?.Capabilities.HasFlag(ModelCapabilities.ReasoningEffort) == true &&
            !options.AdditionalProperties.ContainsKey("reasoning_effort"))
        {
            // Metadata order is not an effort ranking. Reasoning coverage requires a nonzero effort.
            (string Name, ReasoningEffort Effort)[] levels =
            [
                ("none", ReasoningEffort.None), ("low", ReasoningEffort.Low), ("medium", ReasoningEffort.Medium),
                ("high", ReasoningEffort.High), ("xhigh", ReasoningEffort.ExtraHigh)
            ];
            effort = levels.Where(level => (!reasoning || level.Effort != ReasoningEffort.None) && model.ReasoningEfforts.Contains(level.Name))
                .Select(level => (ReasoningEffort?)level.Effort).FirstOrDefault();
        }

        if (reasoning || effort is not null)
        {
            options.Reasoning = new ReasoningOptions { Effort = effort, Output = reasoning ? ReasoningOutput.Full : null };
        }

        return options;
    }

    internal async Task<ChatResponse> RecordAsync(IChatClient client, IEnumerable<ChatMessage> messages, ChatOptions? options, bool useStreaming, CancellationToken token)
    {
        Assert.IsTrue(this.Rounds.Count < 6, "A workflow must not exceed six underlying model requests.");
        using CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(token, this.Token);
        request.CancelAfter(RequestTimeout);
        token = request.Token;
        ChatRound round = new(messages.ToList(), options, useStreaming);
        this.Rounds.Add(round);
        this.transport.Round.Value = round;
        ChatResponse response;
        if (useStreaming)
        {
            await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(round.Messages, options, token))
            {
                round.Updates.Add(update);
            }

            response = round.Updates.ToChatResponse();
        }
        else
        {
            response = await client.GetResponseAsync(round.Messages, options, token);
        }

        round.Response = response;
        if (useStreaming)
        {
            ChatAssertions.Stream(round.Updates, response, options);
        }

        ChatAssertions.Request(round, this.Model.Id);
        ChatAssertions.Response(response, this.Model.Id, options, requireUsage: !useStreaming || ChatAssertions.UsageEnabled(options));
        return response;
    }

    private static object Describe(AIContent content) => content switch
    {
        TextContent text => new { type = "text", text.Text }, TextReasoningContent reasoning => new { type = "reasoning", reasoning.Text },
        FunctionCallContent call => new { type = "call", call.CallId, call.Name, call.Arguments, error = call.Exception?.Message },
        FunctionResultContent result => new { type = "result", result.CallId, result.Result },
        DataContent data => new { type = "data", data.MediaType, length = data.Data.Length },
        UriContent uri => new { type = "uri", uri.MediaType, uri = uri.Uri.ToString() }, _ => new { type = content.GetType().Name }
    };

    private bool Supports(ChatFeature feature) => feature switch
    {
        ChatFeature.Tools => this.Model.Capabilities.HasFlag(ModelCapabilities.Tools | ModelCapabilities.ToolCalls),
        ChatFeature.ParallelCalls => this.Supports(ChatFeature.Tools) && this.Model.Capabilities.HasFlag(ModelCapabilities.ParallelToolCalls),
        ChatFeature.Reasoning => this.Model.Capabilities.HasFlag(ModelCapabilities.ReasoningEffort),
        ChatFeature.ReasoningHistory => this.Supports(ChatFeature.Reasoning) && this.Model.Capabilities.HasFlag(ModelCapabilities.PreserveReasoning),
        ChatFeature.System => this.Model.Capabilities.HasFlag(ModelCapabilities.SystemRole),
        ChatFeature.Image => this.Model.InputModalities.HasFlag(ModelModalities.Image),
        ChatFeature.Audio => this.Model.InputModalities.HasFlag(ModelModalities.Audio),
        ChatFeature.Video => this.Model.InputModalities.HasFlag(ModelModalities.Video),
        _ => true
    };

    private sealed class ObservedTransport() : DelegatingHandler(new SocketsHttpHandler())
    {
        private TaskCompletionSource? started;
        public AsyncLocal<ChatRound?> Round { get; } = new();

        public Task ObserveNextRequestAsync()
        {
            TaskCompletionSource signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.IsNull(Interlocked.CompareExchange(ref this.started, signal, null), "Only one request observer may be pending.");
            return signal.Task;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
            {
                if (this.Round.Value is { } round)
                {
                    round.Request = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken));
                }

                Interlocked.Exchange(ref this.started, null)?.TrySetResult();
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}

public sealed class ChatRound(List<ChatMessage> messages, ChatOptions? options, bool streaming)
{
    private ChatResponse? response;
    public List<ChatMessage> Messages { get; } = messages;
    public ChatOptions? Options { get; } = options?.Clone();
    public bool Streaming { get; } = streaming;
    public List<ChatResponseUpdate> Updates { get; } = [];
    public JsonElement? Request { get; set; }
    public UsageDetails? Usage { get; private set; }

    public ChatResponse? Response
    {
        get => this.response;
        set
        {
            // Function invocation middleware mutates returned responses and usage while aggregating.
            // Keep a separate round snapshot before returning the original object to middleware.
            this.Usage = value?.Usage is null
                ? null
                : JsonSerializer.Deserialize<UsageDetails>(JsonSerializer.Serialize(value.Usage));
            this.response = value is null
                ? null
                : new ChatResponse(value.Messages.Select(message => message.Clone()).ToList())
                {
                    ResponseId = value.ResponseId,
                    ModelId = value.ModelId,
                    CreatedAt = value.CreatedAt,
                    FinishReason = value.FinishReason,
                    RawRepresentation = value.RawRepresentation,
                    AdditionalProperties = value.AdditionalProperties,
                    Usage = this.Usage
                };
        }
    }
}

public static class ChatAssertions
{
    public static void Request(ChatRound round, string modelId)
    {
        Assert.IsNotNull(round.Request, "The actual HTTP request must be captured.");
        JsonElement request = round.Request.Value;
        Assert.AreEqual(modelId, request.GetProperty("model").GetString());
        Assert.AreEqual(round.Streaming, request.GetProperty("stream").GetBoolean());
        JsonElement[] wire = request.GetProperty("messages").EnumerateArray().ToArray();
        int index = 0;
        if (!string.IsNullOrEmpty(round.Options?.Instructions))
        {
            Assert.AreEqual("system", wire[index].GetProperty("role").GetString());
            Assert.AreEqual(round.Options.Instructions, wire[index++].GetProperty("content").GetString());
        }

        foreach (ChatMessage message in round.Messages)
        {
            FunctionResultContent[] results = message.Contents.OfType<FunctionResultContent>().ToArray();
            if (results.Length != 0)
            {
                foreach (FunctionResultContent result in results)
                {
                    JsonElement item = wire[index++];
                    Assert.AreEqual("tool", item.GetProperty("role").GetString());
                    Assert.AreEqual(result.CallId, item.GetProperty("tool_call_id").GetString());
                    string actual = item.GetProperty("content").GetString()!;
                    if (result.Result is null or string)
                    {
                        Assert.AreEqual(result.Result as string ?? "", actual);
                    }
                    else
                    {
                        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(result.Result), JsonSerializer.Deserialize<JsonElement>(actual)));
                    }
                }

                continue;
            }

            JsonElement sent = wire[index++];
            Assert.AreEqual(message.Role.Value, sent.GetProperty("role").GetString());
            AIContent[] contents = message.Contents.Where(c => c is TextContent or DataContent or UriContent).ToArray();
            JsonElement content = sent.GetProperty("content");
            if (contents.All(c => c is TextContent))
            {
                Assert.AreEqual(string.Concat(contents.Cast<TextContent>().Select(c => c.Text)), content.GetString());
            }
            else
            {
                JsonElement[] parts = content.EnumerateArray().ToArray();
                int part = 0;
                for (int c = 0; c < contents.Length; c++)
                {
                    JsonElement actual = parts[part++];
                    if (contents[c] is TextContent)
                    {
                        List<string?> text = [];
                        do
                        {
                            text.Add(((TextContent)contents[c++]).Text);
                        } while (c < contents.Length && contents[c] is TextContent);

                        c--;
                        Assert.AreEqual("text", actual.GetProperty("type").GetString());
                        Assert.AreEqual(string.Concat(text), actual.GetProperty("text").GetString());
                    }
                    else
                    {
                        string mime = contents[c] is DataContent data ? data.MediaType : ((UriContent)contents[c]).MediaType;
                        string type = mime.Split('/')[0].ToLowerInvariant()
                            switch
                            {
                                "image" => "image_url",
                                "audio" => "input_audio",
                                _ => "input_video"
                            };
                        Assert.AreEqual(type, actual.GetProperty("type").GetString());
                        JsonElement media = actual.GetProperty(type);

                        if (contents[c] is UriContent uri)
                        {
                            Assert.AreEqual(uri.Uri.OriginalString, media.GetProperty("url").GetString());
                        }
                        else
                        {
                            string base64 = Convert.ToBase64String(((DataContent)contents[c]).Data.Span);
                            Assert.AreEqual(
                                type == "image_url"
                                    ? $"data:{mime};base64,{base64}"
                                    : base64,
                                media.GetProperty(type == "image_url" ? "url" : "data").GetString());
                        }
                    }
                }

                Assert.AreEqual(part, parts.Length);
            }

            FunctionCallContent[] calls = message.Contents.OfType<FunctionCallContent>().ToArray();
            JsonElement[] wireCalls = sent.TryGetProperty(
                "tool_calls",
                out JsonElement toolCalls)
                ? toolCalls.EnumerateArray().ToArray()
                : [];
            Assert.AreEqual(calls.Length, wireCalls.Length);

            for (int c = 0; c < calls.Length; c++)
            {
                Assert.AreEqual(calls[c].CallId, wireCalls[c].GetProperty("id").GetString());
                Assert.AreEqual(calls[c].Name, wireCalls[c].GetProperty("function").GetProperty("name").GetString());
                Assert.IsTrue(
                    JsonElement.DeepEquals(JsonSerializer.SerializeToElement(calls[c].Arguments),
                        JsonSerializer.Deserialize<JsonElement>(wireCalls[c].GetProperty("function").GetProperty("arguments").GetString()!)));
            }

            TextReasoningContent[] reasoning = message.Contents.OfType<TextReasoningContent>().ToArray();
            if (reasoning.Length != 0)
            {
                Assert.AreEqual(
                    string.Concat(reasoning.Select(c => c.Text)),
                    sent.GetProperty("reasoning_content").GetString());
            }
        }

        Assert.AreEqual(index, wire.Length, "Message order and count must be preserved.");
        if (round.Options?.AllowMultipleToolCalls is { } multiple)
        {
            Assert.AreEqual(multiple, request.GetProperty("parallel_tool_calls").GetBoolean());
        }

        if (round.Options?.Tools is { } tools)
        {
            JsonElement[] definitions = request.GetProperty("tools").EnumerateArray().ToArray();
            Assert.AreEqual(tools.Count, definitions.Length);
            for (int t = 0; t < tools.Count; t++)
            {
                AIFunctionDeclaration function = (AIFunctionDeclaration)tools[t];
                JsonElement definition = definitions[t].GetProperty("function");
                Assert.AreEqual(function.Name, definition.GetProperty("name").GetString());
                Assert.IsTrue(JsonElement.DeepEquals(function.JsonSchema, definition.GetProperty("parameters")));
            }
        }

        switch (round.Options?.ToolMode)
        {
            case AutoChatToolMode:
                Assert.AreEqual("auto", request.GetProperty("tool_choice").GetString());
                break;
            case NoneChatToolMode:
                Assert.AreEqual("none", request.GetProperty("tool_choice").GetString());
                break;
            case RequiredChatToolMode required:
                JsonElement choice = request.GetProperty("tool_choice");
                if (required.RequiredFunctionName is null)
                {
                    Assert.AreEqual("required", choice.GetString());
                }
                else
                {
                    Assert.AreEqual("function", choice.GetProperty("type").GetString());
                    Assert.AreEqual(required.RequiredFunctionName, choice.GetProperty("function").GetProperty("name").GetString());
                }

                break;
        }

        if (round.Options?.ResponseFormat is ChatResponseFormatJson format)
        {
            JsonElement sent = request.GetProperty("response_format");
            Assert.AreEqual(format.Schema is null ? "json_object" : "json_schema", sent.GetProperty("type").GetString());
            if (format.Schema is { } schema)
            {
                Assert.IsTrue(JsonElement.DeepEquals(schema, sent.GetProperty("json_schema").GetProperty("schema")));
            }
        }
    }

    public static bool UsageEnabled(ChatOptions? options)
    {
        if (options?.AdditionalProperties?.TryGetValue("stream_options", out object? value) != true || value is null)
        {
            return true;
        }

        JsonElement raw = JsonSerializer.SerializeToElement(value);
        return !raw.TryGetProperty("include_usage", out JsonElement enabled) || enabled.GetBoolean();
    }

    public static void Response(ChatResponse response, string modelId, ChatOptions? options = null, bool requireUsage = true)
    {
        Assert.AreEqual(modelId, response.ModelId);
        Assert.IsFalse(string.IsNullOrWhiteSpace(response.ResponseId));
        Assert.IsNotNull(response.CreatedAt);
        Assert.IsNotNull(response.FinishReason);
        Assert.HasCount(1, response.Messages);
        ChatMessage message = response.Messages[0];
        Assert.AreEqual(ChatRole.Assistant, message.Role);
        Assert.AreEqual(response.ResponseId, message.MessageId);
        Assert.IsNotNull(message.CreatedAt);
        if (requireUsage)
        {
            Assert.IsNotNull(response.Usage);
        }

        if (response.Usage is { } usage)
        {
            Assert.IsTrue(usage.InputTokenCount is null or >= 0);
            Assert.IsTrue(usage.OutputTokenCount is null or >= 0);
            Assert.IsTrue(usage.TotalTokenCount is null or >= 0);
            Assert.IsTrue(usage.CachedInputTokenCount is null or >= 0);
            Assert.IsNull(usage.ReasoningTokenCount, "The current reader leaves this unset; wire statistics are retained in diagnostics.");
        }

        if (response.RawRepresentation is JsonElement raw)
        {
            Assert.AreEqual(response.ResponseId, raw.GetProperty("id").GetString());
            Assert.AreEqual(response.ModelId, raw.GetProperty("model").GetString());
            Assert.AreEqual(response.CreatedAt, DateTimeOffset.FromUnixTimeSeconds(raw.GetProperty("created").GetInt64()));
            Assert.AreEqual(raw.GetProperty("choices")[0].GetProperty("finish_reason").GetString(), response.FinishReason?.Value);
            if (raw.TryGetProperty("usage", out JsonElement wire) && wire.ValueKind == JsonValueKind.Object)
            {
                Usage(response.Usage!, wire);
            }
        }

        if (response.AdditionalProperties?.TryGetValue("timings", out object? timings) == true)
        {
            Finite(JsonSerializer.SerializeToElement(timings));
        }

        if (message.RawRepresentation is JsonElement rawMessage)
        {
            Assert.AreEqual("assistant", rawMessage.GetProperty("role").GetString());
            if (rawMessage.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.String)
            {
                Assert.AreEqual(content.GetString(), response.Text);
            }

            string reasoning = rawMessage.TryGetProperty("reasoning_content", out JsonElement thought) &&
                               thought.ValueKind == JsonValueKind.String
                ? thought.GetString()!
                : "";
            Assert.AreEqual(
                options?.Reasoning?.Output == ReasoningOutput.None ? "" : reasoning,
                string.Concat(message.Contents.OfType<TextReasoningContent>().Select(c => c.Text)));

            int wireCalls = rawMessage.TryGetProperty("tool_calls", out JsonElement tools) &&
                            tools.ValueKind == JsonValueKind.Array
                ? tools.GetArrayLength()
                : 0;
            Assert.AreEqual(wireCalls, message.Contents.OfType<FunctionCallContent>().Count());
        }

        foreach (FunctionCallContent call in message.Contents.OfType<FunctionCallContent>())
        {
            Call(call);
        }
    }

    public static JsonElement Call(FunctionCallContent call)
    {
        Assert.IsFalse(string.IsNullOrWhiteSpace(call.CallId));
        Assert.IsFalse(string.IsNullOrWhiteSpace(call.Name));
        Assert.IsInstanceOfType<JsonElement>(call.RawRepresentation);
        JsonElement raw = (JsonElement)call.RawRepresentation;
        Assert.AreEqual(call.CallId, raw.GetProperty("id").GetString());
        Assert.AreEqual(call.Name, raw.GetProperty("function").GetProperty("name").GetString());
        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(raw.GetProperty("function").GetProperty("arguments").GetString()!);
        }
        catch (JsonException)
        {
            Assert.IsInstanceOfType<JsonException>(call.Exception);
            Assert.IsNull(call.Arguments);
            return default;
        }

        using JsonDocument owned = document;

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            Assert.IsInstanceOfType<JsonException>(call.Exception);
            Assert.IsNull(call.Arguments);
            return default;
        }

        Assert.IsNull(call.Exception, call.Exception?.ToString());
        Assert.IsNotNull(call.Arguments);
        JsonElement arguments = JsonSerializer.SerializeToElement(call.Arguments);
        Assert.IsTrue(JsonElement.DeepEquals(arguments, document.RootElement));
        return arguments;
    }

    public static void Usage(UsageDetails usage, JsonElement wire)
    {
        Assert.AreEqual(Count(wire, "prompt_tokens"), usage.InputTokenCount);
        Assert.AreEqual(Count(wire, "completion_tokens"), usage.OutputTokenCount);
        Assert.AreEqual(Count(wire, "total_tokens"), usage.TotalTokenCount);
        Assert.AreEqual(wire.TryGetProperty("prompt_tokens_details", out JsonElement details) &&
                        details.ValueKind == JsonValueKind.Object
            ? Count(details, "cached_tokens")
            : null, usage.CachedInputTokenCount);
    }

    public static void Stream(List<ChatResponseUpdate> updates, ChatResponse response, ChatOptions? options)
    {
        Assert.IsTrue(updates.Count > 0);
        Assert.IsTrue(updates.All(u => u.ResponseId == response.ResponseId && u.ModelId == response.ModelId && u.CreatedAt is not null));
        Assert.AreEqual(1, updates.Count(u => u.FinishReason is not null));
        Assert.AreEqual(string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(c => c.Text)), response.Text);
        Assert.AreEqual(
            string.Concat(updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>().Select(c => c.Text)),
            string.Concat(response.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Select(c => c.Text)));
        JsonElement[] deltas = updates.Where(u => u.MessageId is not null)
            .Select(u => ((JsonElement)u.RawRepresentation!).GetProperty("choices")[0].GetProperty("delta")).ToArray();
        Assert.AreEqual(
            string.Concat(deltas.Where(d => d.TryGetProperty("content", out JsonElement c) &&
                                            c.ValueKind == JsonValueKind.String).Select(d => d.GetProperty("content").GetString())),
            response.Text);
        string wireReasoning = string.Concat(
            deltas.Where(d => d.TryGetProperty("reasoning_content", out JsonElement r) &&
                              r.ValueKind == JsonValueKind.String).Select(d => d.GetProperty("reasoning_content").GetString()));
        Assert.AreEqual(
            options?.Reasoning?.Output == ReasoningOutput.None ? "" : wireReasoning,
            string.Concat(response.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>().Select(c => c.Text)));

        foreach (ChatResponseUpdate update in updates)
        {
            Assert.IsInstanceOfType<JsonElement>(update.RawRepresentation);
            JsonElement raw = (JsonElement)update.RawRepresentation;
            Assert.AreEqual(update.ResponseId, raw.GetProperty("id").GetString());
            if (update.MessageId is null)
            {
                Assert.IsNull(update.Role);
                Assert.IsNull(update.FinishReason);
                Assert.IsTrue(update.Contents.All(c => c is UsageContent));
                Assert.IsFalse(update.AdditionalProperties?.ContainsKey("reasoning_content") == true);
            }
            else
            {
                Assert.AreEqual(response.ResponseId, update.MessageId);
                Assert.IsTrue(update.Role is null || update.Role == ChatRole.Assistant);
                Assert.IsFalse(update.Contents.OfType<UsageContent>().Any());
                Assert.IsFalse(update.AdditionalProperties?.ContainsKey("timings") == true);
            }

            foreach (UsageContent usage in update.Contents.OfType<UsageContent>())
            {
                Usage(usage.Details, raw.GetProperty("usage"));
            }
        }

        UsageContent[] usages = updates.SelectMany(u => u.Contents).OfType<UsageContent>().ToArray();
        Assert.HasCount(UsageEnabled(options) ? 1 : 0, usages);
        if (usages.Length == 1)
        {
            Assert.IsNotNull(response.Usage);
            Assert.AreEqual(usages[0].Details.InputTokenCount, response.Usage.InputTokenCount);
            Assert.AreEqual(usages[0].Details.OutputTokenCount, response.Usage.OutputTokenCount);
            Assert.AreEqual(usages[0].Details.TotalTokenCount, response.Usage.TotalTokenCount);
            Assert.AreEqual(usages[0].Details.CachedInputTokenCount, response.Usage.CachedInputTokenCount);
        }

        FunctionCallContent[] calls = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().ToArray();
        Assert.AreEqual(calls.Length, response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Count());

        // Only message updates carry fragments; metadata updates may share the same raw envelope.
        Dictionary<int, string> fragments = [];

        foreach (ChatResponseUpdate update in updates.Where(u => u.MessageId is not null))
        {
            JsonElement choice = ((JsonElement)update.RawRepresentation!).GetProperty("choices")[0];
            if (!choice.GetProperty("delta").TryGetProperty("tool_calls", out JsonElement tools) || tools.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (JsonElement tool in tools.EnumerateArray())
            {
                int index = tool.GetProperty("index").GetInt32();
                if (tool.TryGetProperty("function", out JsonElement function) &&
                    function.TryGetProperty("arguments", out JsonElement arguments) && arguments.ValueKind == JsonValueKind.String)
                {
                    fragments[index] = fragments.GetValueOrDefault(index, "") + arguments.GetString();
                }
            }
        }

        foreach (FunctionCallContent call in calls)
        {
            Assert.IsTrue(updates.Single(u => u.Contents.Contains(call)).FinishReason is not null, "Only complete calls may be emitted.");
            JsonElement raw = (JsonElement)call.RawRepresentation!;
            Assert.AreEqual(fragments[raw.GetProperty("index").GetInt32()], raw.GetProperty("function").GetProperty("arguments").GetString());
        }
    }

    private static long? Count(JsonElement wire, string name) =>
        wire.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null ? value.GetInt64() : null;

    private static void Finite(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            Assert.IsTrue(value.TryGetDouble(out double number) && double.IsFinite(number) && number >= 0);
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in value.EnumerateObject())
            {
                Finite(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
            {
                Finite(item);
            }
        }
    }
}