using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.Chat;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatRequestFoundationTests
{
    [TestMethod]
    public void FactoryAdditionalAndTypedOptionsHaveTheSpecifiedPrecedence()
    {
        using PayloadContext context = new();
        JsonObject raw = JsonNode.Parse("""
                                        {
                                          "temperature": 1, "top_p": 1, "top_k": 1, "frequency_penalty": 1, "presence_penalty": 1,
                                          "seed": 1, "stop": ["raw"], "max_completion_tokens": 1, "native": "raw", "raw_only": 7
                                        }
                                        """)!.AsObject();
        string original = raw.ToJsonString();
        int invocations = 0;
        ChatOptions options = new()
        {
            RawRepresentationFactory = client =>
            {
                Assert.AreSame(context.Model, client);
                invocations++;
                return raw;
            },
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["temperature"] = 2, ["top_p"] = 2, ["top_k"] = 2,
                ["frequency_penalty"] = 2, ["presence_penalty"] = 2,
                ["seed"] = 2, ["stop"] = new[] { "additional" }, ["max_completion_tokens"] = 2,
                ["native"] = "additional", ["additional_only"] = 8
            },
            Temperature = 0.25f, TopP = 0.75f, TopK = 3, FrequencyPenalty = -0.5f,
            PresencePenalty = 0.5f, Seed = 3, StopSequences = ["typed"], MaxOutputTokens = 3
        };

        ChatCompletionRequestBuilder builder = new(context.Model, [new ChatMessage(ChatRole.User, "text")], options, false);
        JsonObject payload = builder.Build(ModelModalities.Text);

        AssertPayload("""
                      {
                        "model": "test-model", "stream": false, "messages": [{ "role": "user", "content": "text" }],
                        "temperature": 0.25, "top_p": 0.75, "top_k": 3, "frequency_penalty": -0.5,
                        "presence_penalty": 0.5, "seed": 3, "stop": ["typed"], "max_completion_tokens": 3,
                        "native": "additional", "raw_only": 7, "additional_only": 8
                      }
                      """, payload);
        Assert.AreEqual(original, raw.ToJsonString());
        Assert.AreEqual(2, options.AdditionalProperties["temperature"]);
        Assert.AreEqual(2, options.AdditionalProperties["max_completion_tokens"]);
        Assert.IsTrue(JsonNode.DeepEquals(payload, builder.Build(ModelModalities.Text)));
        Assert.AreEqual(1, invocations);
    }

    [TestMethod]
    public void UnsetTypedOptionsPreserveNativeFieldsAndExplicitNulls()
    {
        using PayloadContext context = new();
        ChatOptions options = new()
        {
            RawRepresentationFactory = _ => JsonNode.Parse("""
                                                           {
                                                             "temperature": 1, "top_p": 0.75, "top_k": 40,
                                                             "frequency_penalty": 0.25, "presence_penalty": 0.5, "seed": 123,
                                                             "stop": ["raw"], "max_completion_tokens": 5, "native": "raw"
                                                           }
                                                           """),
            AdditionalProperties = new AdditionalPropertiesDictionary { ["temperature"] = 0.25, ["native"] = null, ["additional"] = true }
        };

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], options);

        AssertPayload("""
                      {
                        "model": "test-model", "stream": false, "messages": [{ "role": "user", "content": "text" }],
                        "temperature": 0.25, "top_p": 0.75, "top_k": 40,
                        "frequency_penalty": 0.25, "presence_penalty": 0.5, "seed": 123,
                        "stop": ["raw"], "max_completion_tokens": 5, "native": null, "additional": true
                      }
                      """, payload);
    }

    [TestMethod]
    public void NullFactoryResultStartsWithAnEmptyObject()
    {
        using PayloadContext context = new();
        ChatOptions options = new()
        {
            RawRepresentationFactory = _ => null, AdditionalProperties = new AdditionalPropertiesDictionary { ["native"] = true }
        };

        AssertPayload("""
                      {
                        "model": "test-model", "stream": false, "messages": [{ "role": "user", "content": "text" }],
                        "native": true
                      }
                      """, context.Build([new ChatMessage(ChatRole.User, "text")], options));
    }

    [TestMethod]
    public void NativeJsonElementsAndSchemasAreCopiedBeforeSourceDocumentDisposal()
    {
        using PayloadContext context = new();
        JsonObject raw = JsonNode.Parse("""
                                        { "response_format": { "type": "json_schema", "json_schema": {
                                            "name": "schema", "schema": { "type": "object", "properties": { "value": { "type": "string" } } }
                                        } } }
                                        """)!.AsObject();
        string original = raw.ToJsonString();
        ChatCompletionRequestBuilder builder;
        using (JsonDocument document = JsonDocument.Parse("""{ "native_name": ["first", { "second": true }] }"""))
        {
            ChatOptions options = new()
            {
                RawRepresentationFactory = _ => raw,
                AdditionalProperties = new AdditionalPropertiesDictionary { ["native"] = document.RootElement }
            };
            builder = new ChatCompletionRequestBuilder(context.Model, [new ChatMessage(ChatRole.User, "text")], options, false);
        }

        JsonObject payload = builder.Build(ModelModalities.Text);

        AssertPayload("""
                      {
                        "model": "test-model", "stream": false, "messages": [{ "role": "user", "content": "text" }],
                        "native": { "native_name": ["first", { "second": true }] },
                        "response_format": { "type": "json_schema", "json_schema": {
                            "name": "schema", "schema": { "type": "object", "properties": { "value": { "type": "string" } } }
                        } }
                      }
                      """, payload);
        payload["response_format"]!["json_schema"]!["schema"]!["properties"]!["value"]!["type"] = "integer";
        Assert.AreEqual(original, raw.ToJsonString());
        Assert.AreEqual("string", builder.Build(ModelModalities.Text)["response_format"]!["json_schema"]!["schema"]!["properties"]!["value"]!["type"]!.GetValue<string>());
    }

    [TestMethod]
    [DataRow("array")]
    [DataRow("value")]
    [DataRow("element")]
    [DataRow("dictionary")]
    [DataRow("object")]
    public void NonObjectFactoryRepresentationsAreRejected(string kind)
    {
        using PayloadContext context = new();
        object raw = kind switch
        {
            "array" => new JsonArray(),
            "value" => JsonValue.Create("value")!,
            "element" => JsonSerializer.SerializeToElement(new { native = true }),
            "dictionary" => new Dictionary<string, object?>(),
            "object" => new object(),
            _ => throw new AssertFailedException("Unsupported test representation.")
        };

        Assert.ThrowsExactly<NotSupportedException>(() => context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { RawRepresentationFactory = _ => raw }));
        Assert.AreEqual(0, context.Requests);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TypedTokenLimitRemovesCompetingAliasesFromEveryNativeSource(bool typed)
    {
        using PayloadContext context = new();
        JsonObject raw = new() { ["n_predict"] = 11, ["max_tokens"] = 12, ["max_completion_tokens"] = 13 };
        ChatOptions options = new()
        {
            RawRepresentationFactory = _ => raw,
            AdditionalProperties = new AdditionalPropertiesDictionary { ["n_predict"] = 21, ["max_tokens"] = 22, ["max_completion_tokens"] = 23 },
            MaxOutputTokens = typed ? 31 : null
        };

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], options);

        Assert.AreEqual(typed ? 31 : 23, payload["max_completion_tokens"]!.GetValue<int>());
        Assert.AreEqual(!typed, payload.ContainsKey("n_predict"));
        Assert.AreEqual(!typed, payload.ContainsKey("max_tokens"));
        if (!typed)
        {
            Assert.AreEqual(21, payload["n_predict"]!.GetValue<int>());
            Assert.AreEqual(22, payload["max_tokens"]!.GetValue<int>());
        }

        AssertPayload("""{ "n_predict": 11, "max_tokens": 12, "max_completion_tokens": 13 }""", raw);
        Assert.AreEqual(21, options.AdditionalProperties["n_predict"]);
        Assert.AreEqual(22, options.AdditionalProperties["max_tokens"]);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("other-model")]
    [DataRow("TEST-MODEL")]
    public void TypedModelIdMustMatchOrdinally(string id)
    {
        using PayloadContext context = new();

        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.User, "text")], new ChatOptions { ModelId = id }));
    }

    [TestMethod]
    [DataRow("model", "\"other-model\"")]
    [DataRow("model", "\"TEST-MODEL\"")]
    [DataRow("model", "\"\"")]
    [DataRow("model", "null")]
    [DataRow("model", "1")]
    [DataRow("messages", "[]")]
    [DataRow("messages", "null")]
    [DataRow("stream", "true")]
    [DataRow("stream", "\"false\"")]
    [DataRow("stream", "0")]
    [DataRow("stream", "null")]
    [DataRow("n", "0")]
    [DataRow("n", "2")]
    [DataRow("n", "-1")]
    [DataRow("n", "1.0")]
    [DataRow("n", "\"1\"")]
    [DataRow("n", "null")]
    [DataRow("n", "true")]
    [DataRow("n", "[]")]
    [DataRow("n", "{}")]
    [DataRow("n_cmpl", "0")]
    [DataRow("n_cmpl", "2")]
    [DataRow("n_cmpl", "-1")]
    [DataRow("n_cmpl", "1.0")]
    [DataRow("n_cmpl", "\"1\"")]
    [DataRow("n_cmpl", "null")]
    [DataRow("n_cmpl", "false")]
    [DataRow("n_cmpl", "[]")]
    [DataRow("n_cmpl", "{}")]
    public void NativeProtectedFieldConflictsAreRejectedInRawAndAdditionalSources(string field, string json)
    {
        using PayloadContext context = new();
        JsonObject raw = new() { [field] = JsonNode.Parse(json) };
        string original = raw.ToJsonString();

        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { RawRepresentationFactory = _ => raw }));
        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { AdditionalProperties = new AdditionalPropertiesDictionary { [field] = JsonNode.Parse(json) } }));
        Assert.AreEqual(original, raw.ToJsonString());
        Assert.AreEqual(0, context.Requests);
    }

    [TestMethod]
    [DataRow("model", "\"other-model\"", "\"test-model\"")]
    [DataRow("stream", "true", "false")]
    [DataRow("n", "2", "1")]
    [DataRow("n_cmpl", "2", "1")]
    public void AdditionalOptionsCannotHideRawProtectedFieldConflicts(string field, string rawValue, string additionalValue)
    {
        using PayloadContext context = new();
        ChatOptions options = new()
        {
            ModelId = context.Model.Id,
            RawRepresentationFactory = _ => new JsonObject { [field] = JsonNode.Parse(rawValue) },
            AdditionalProperties = new AdditionalPropertiesDictionary { [field] = JsonNode.Parse(additionalValue) }
        };

        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.User, "text")], options));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MatchingProtectedOptionsAndOneChoiceCountsAreAccepted(bool streaming)
    {
        using PayloadContext context = new();
        ChatOptions options = new()
        {
            ModelId = context.Model.Id,
            RawRepresentationFactory = _ => new JsonObject
            {
                ["model"] = context.Model.Id, ["stream"] = streaming, ["n"] = 1, ["n_cmpl"] = 1
            },
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["model"] = context.Model.Id, ["stream"] = streaming, ["n"] = 1L, ["n_cmpl"] = 1U
            }
        };

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], options, streaming);

        string expected = streaming
            ? """
              {
                "model": "test-model", "stream": true, "n": 1, "n_cmpl": 1,
                "messages": [{ "role": "user", "content": "text" }], "stream_options": { "include_usage": true }
              }
              """
            : """
              {
                "model": "test-model", "stream": false, "n": 1, "n_cmpl": 1,
                "messages": [{ "role": "user", "content": "text" }]
              }
              """;
        AssertPayload(expected, payload);
    }

    [TestMethod]
    public void StreamingMethodRejectsFalseStreamOverrides()
    {
        using PayloadContext context = new();

        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { RawRepresentationFactory = _ => new JsonObject { ["stream"] = false } }, true));
        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["stream"] = false } }, true));
    }

    [TestMethod]
    [DataRow("conversation")]
    [DataRow("empty-conversation")]
    [DataRow("continuation")]
    [DataRow("empty-continuation")]
    [DataRow("background")]
    public void UnsupportedTypedOptionsAreRejectedWithoutChangingInput(string kind)
    {
        using PayloadContext context = new();
        ChatOptions options = new();
        switch (kind)
        {
            case "conversation": options.ConversationId = "conversation"; break;
            case "empty-conversation": options.ConversationId = ""; break;
            case "continuation": options.ContinuationToken = ResponseContinuationToken.FromBytes(new byte[] { 1 }); break;
            case "empty-continuation": options.ContinuationToken = ResponseContinuationToken.FromBytes(ReadOnlyMemory<byte>.Empty); break;
            case "background": options.AllowBackgroundResponses = true; break;
            default: throw new AssertFailedException("Unsupported test options.");
        }

        ChatOptions original = options.Clone();
        Assert.ThrowsExactly<NotSupportedException>(() => context.Build([new ChatMessage(ChatRole.User, "text")], options));
        Assert.AreEqual(original.ConversationId, options.ConversationId);
        Assert.AreEqual(original.ContinuationToken, options.ContinuationToken);
        Assert.AreEqual(original.AllowBackgroundResponses, options.AllowBackgroundResponses);
        Assert.AreEqual(original.AllowMultipleToolCalls, options.AllowMultipleToolCalls);
        Assert.AreSame(original.ResponseFormat, options.ResponseFormat);
        Assert.AreSame(original.ToolMode, options.ToolMode);
        Assert.AreEqual(original.Tools?.Count, options.Tools?.Count);
        Assert.AreEqual(original.Reasoning?.Effort, options.Reasoning?.Effort);
        Assert.AreEqual(0, context.Requests);
    }

    [TestMethod]
    public void ExplicitlyDisablingBackgroundResponsesIsAcceptedAndOmitted()
    {
        using PayloadContext context = new();

        AssertPayload("""
                      { "model": "test-model", "stream": false, "messages": [{ "role": "user", "content": "text" }] }
                      """, context.Build([new ChatMessage(ChatRole.User, "text")], new ChatOptions { AllowBackgroundResponses = false }));
    }

    [TestMethod]
    public void StreamingDefaultsEnableUsageWithoutOpeningAnHttpConnection()
    {
        using PayloadContext context = new();

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], streaming: true);

        AssertPayload("""
                      {
                        "model": "test-model", "stream": true, "messages": [{ "role": "user", "content": "text" }],
                        "stream_options": { "include_usage": true }
                      }
                      """, payload);
        Assert.AreEqual(0, context.Requests);
    }

    [TestMethod]
    [DataRow("{}", true)]
    [DataRow("null", true)]
    [DataRow("{\"include_usage\":false,\"other\":7}", false)]
    [DataRow("{\"include_usage\":true,\"other\":7}", true)]
    [DataRow("{\"other\":7}", true)]
    public void StreamingPreservesExplicitUsageAndOtherNativeStreamOptions(string json, bool includeUsage)
    {
        using PayloadContext context = new();
        JsonObject raw = new() { ["stream_options"] = JsonNode.Parse(json) };
        string original = raw.ToJsonString();

        JsonObject fromRaw = context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { RawRepresentationFactory = _ => raw }, true);
        JsonObject fromAdditional = context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["stream_options"] = JsonNode.Parse(json) } }, true);

        JsonObject streamOptions = fromRaw["stream_options"]!.AsObject();
        Assert.AreEqual(includeUsage, streamOptions["include_usage"]!.GetValue<bool>());
        if (json.Contains("other", StringComparison.Ordinal))
        {
            Assert.AreEqual(7, streamOptions["other"]!.GetValue<int>());
        }

        Assert.IsTrue(JsonNode.DeepEquals(fromRaw, fromAdditional));
        Assert.AreEqual(original, raw.ToJsonString());
        Assert.AreEqual(0, context.Requests);
    }

    [TestMethod]
    public void AdditionalStreamOptionsOverrideRawOptionsAndRemainUnchanged()
    {
        using PayloadContext context = new();
        JsonObject raw = JsonNode.Parse("""{ "stream_options": { "include_usage": true, "raw": 1 } }""")!.AsObject();
        Dictionary<string, object?> native = new() { ["include_usage"] = false, ["other"] = new[] { 2 } };
        ChatOptions options = new()
        {
            RawRepresentationFactory = _ => raw, AdditionalProperties = new AdditionalPropertiesDictionary { ["stream_options"] = native }
        };

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], options, true);

        AssertPayload("""
                      {
                        "model": "test-model", "stream": true, "messages": [{ "role": "user", "content": "text" }],
                        "stream_options": { "include_usage": false, "other": [2] }
                      }
                      """, payload);
        AssertPayload("""{ "stream_options": { "include_usage": true, "raw": 1 } }""", raw);
        Assert.AreEqual(false, native["include_usage"]);
        CollectionAssert.AreEqual(new[] { 2 }, (int[])native["other"]!);
    }

    [TestMethod]
    [DataRow("[]")]
    [DataRow("false")]
    [DataRow("\"options\"")]
    [DataRow("{\"include_usage\":null}")]
    [DataRow("{\"include_usage\":\"false\"}")]
    [DataRow("{\"include_usage\":0}")]
    public void StreamingRejectsMalformedKnownStreamOptions(string json)
    {
        using PayloadContext context = new();

        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["stream_options"] = JsonNode.Parse(json) } }, true));
        Assert.AreEqual(0, context.Requests);
    }

    [TestMethod]
    public void NonstreamingDoesNotIntroduceUsageDefaultsIntoNativeStreamOptions()
    {
        using PayloadContext context = new();

        AssertPayload("""
                      {
                        "model": "test-model", "stream": false, "messages": [{ "role": "user", "content": "text" }],
                        "stream_options": { "other": 7 }
                      }
                      """, context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["stream_options"] = new JsonObject { ["other"] = 7 } } }));
    }
}