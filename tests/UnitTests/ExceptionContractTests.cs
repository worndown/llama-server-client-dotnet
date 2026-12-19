using System.Net;
using System.Text.Json;
using LLamaServerClient;

namespace UnitTests;

[TestClass]
public sealed class ExceptionContractTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow("ordinary")]
    [DataRow("load")]
    [DataRow("unload")]
    [DataRow("sse")]
    public async Task HttpErrorsKeepActualStatusRegardlessOfBody(string operation)
    {
        string[] bodies =
        [
            "", "{", "null", "[]", "{}", "{\"error\":null}",
            "{\"error\":{\"code\":400,\"message\":\"model is not running\"}}",
            "{\"error\":{\"code\":\"400\",\"message\":42}}",
            "{\"error\":{\"code\":999,\"message\":\"server detail\"}}"
        ];
        foreach (string body in bodies)
        {
            using HttpClient httpClient = new(new TestHttpMessageHandler((_, _) => Task.FromResult(
                Json(body, HttpStatusCode.ServiceUnavailable))));
            using RestClient client = new(new Uri("http://localhost/"), null, httpClient);
            Model model = new ChatCompletionModel("test-model", client);
            Func<Task> action = operation switch
            {
                "load" => () => model.LoadAsync(),
                "unload" => () => model.UnloadAsync(),
                "sse" => async () => { using ServerEventConnection connection = await client.OpenServerEventsAsync(HttpMethod.Get, "models/sse"); },
                _ => async () => { using JsonDocument document = await client.SendAsync(HttpMethod.Get, "props"); }
            };
            HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => action().WaitAsync(Watchdog));
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, error.StatusCode, body);
            if (body.Contains("server detail"))
            {
                StringAssert.Contains(error.Message, "999");
                StringAssert.Contains(error.Message, "server detail");
            }
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task BothOperationsRejectUnusableSuccessResponses(bool load)
    {
        foreach (string body in new[] { "", "{", "null", "[]", "42", "{}", "{\"success\":null}", "{\"success\":1}", "{\"success\":\"true\"}" })
        {
            using HttpClient httpClient = new(new TestHttpMessageHandler((_, _) => Task.FromResult(Json(body))));
            using RestClient client = new(new Uri("http://localhost/"), null, httpClient);
            Model model = new ChatCompletionModel("test-model", client);
            // Early completion must not bypass validation.
            model.SetModelStatus(load ? ModelStatus.Loaded : ModelStatus.Unloaded);
            await Assert.ThrowsExactlyAsync<JsonException>(() => (load ? model.LoadAsync() : model.UnloadAsync()).WaitAsync(Watchdog));
        }
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest, "{\"error\":{\"code\":401,\"message\":\"model is not running\"}}")]
    [DataRow(HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"model is not running\"}}")]
    [DataRow(HttpStatusCode.BadRequest, "{\"error\":{\"code\":400,\"message\":\"model is not running \"}}")]
    [DataRow(HttpStatusCode.BadRequest, "{\"error\":{\"code\":400,\"message\":null}}")]
    [DataRow(HttpStatusCode.InternalServerError, "{\"error\":{\"code\":400,\"message\":\"model is not running\"}}")]
    public async Task UnloadExemptionRequiresExactHttpStatusCodeAndMessage(HttpStatusCode status, string body)
    {
        using HttpClient httpClient = new(new TestHttpMessageHandler((_, _) => Task.FromResult(Json(body, status))));
        using RestClient client = new(new Uri("http://localhost/"), null, httpClient);
        Model model = new ChatCompletionModel("test-model", client);
        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => model.UnloadAsync());
        Assert.AreEqual(status, error.StatusCode);
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{}")]
    [DataRow("{\"data\":null}")]
    [DataRow("{\"data\":[null]}")]
    [DataRow("{\"data\":[{}]}")]
    [DataRow("{\"data\":[{\"id\":null}]}")]
    [DataRow("{\"data\":[{\"id\":\" \"}]}")]
    [DataRow("{\"data\":[{\"id\":42}]}")]
    [DataRow("{\"data\":[{\"id\":\"alpha\"},{\"id\":\"alpha\"}]}")]
    [DataRow("{\"data\":[{\"id\":\"alpha\",\"status\":null}]}")]
    [DataRow("{\"data\":[{\"id\":\"alpha\",\"status\":{\"args\":null}}]}")]
    [DataRow("{\"data\":[{\"id\":\"alpha\",\"status\":{\"value\":null}}]}")]
    [DataRow("{\"data\":[{\"id\":\"alpha\",\"architecture\":null}]}")]
    [DataRow("{\"data\":[{\"id\":\"alpha\",\"architecture\":{\"input_modalities\":null}}]}")]
    [DataRow("{\"data\":[{\"id\":\"alpha\",\"architecture\":{\"output_modalities\":[null]}}]}")]
    public async Task InvalidModelResponsesProduceJsonExceptions(string body)
    {
        using HttpClient httpClient = ConnectionClient(body);
        await Assert.ThrowsExactlyAsync<JsonException>(() => LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: httpClient));
    }

    [TestMethod]
    [DataRow("{\"default_generation_settings\":null}")]
    [DataRow("{\"default_generation_settings\":{\"params\":null}}")]
    [DataRow("{\"default_generation_settings\":{\"params\":{\"samplers\":null}}}")]
    [DataRow("{\"default_generation_settings\":{\"params\":{\"samplers\":[null]}}}")]
    [DataRow("{\"chat_template_caps\":null}")]
    [DataRow("{\"chat_template_caps\":{\"reasoning_effort_levels\":null}}")]
    [DataRow("{\"modalities\":null}")]
    [DataRow("{\"media_marker\":null}")]
    [DataRow("{\"model_ftype\":null}")]
    public async Task NullPropertyMembersProduceContextualJsonExceptions(string body)
    {
        using HttpClient httpClient = ConnectionClient("{\"data\":[{\"id\":\"alpha\",\"status\":{\"value\":\"loaded\"}}]}", properties: body);
        JsonException error = await Assert.ThrowsExactlyAsync<JsonException>(() => LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: httpClient));
        StringAssert.Contains(error.Message, "Properties for 'alpha'");
    }

    [TestMethod]
    [DataRow("[]")]
    [DataRow("42")]
    [DataRow("{\"role\":null}")]
    [DataRow("{\"build_info\":false}")]
    public async Task InvalidServerPropertiesProduceJsonExceptions(string body)
    {
        using HttpClient httpClient = ConnectionClient("{\"data\":[]}", serverProperties: body);
        await Assert.ThrowsExactlyAsync<JsonException>(() => LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: httpClient));
    }

    [TestMethod]
    [DataRow("{\"data\":[]}")]
    [DataRow("{\"data\":[{\"id\":\"alpha\"},{\"id\":\"beta\"}]}")]
    public async Task InvalidSingleModelCardinalityDescribesState(string body)
    {
        using HttpClient httpClient = ConnectionClient(body, serverProperties: "{}");
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: httpClient));
        StringAssert.Contains(error.Message, "exactly 1 model");
    }

    [TestMethod]
    public async Task UnfamiliarModalitiesKeepRecognizedFlagsAndOptionalDefaults()
    {
        using ControlledEventStream events = new();
        using HttpClient httpClient = ConnectionClient("{\"data\":[{\"id\":\"alpha\",\"architecture\":{\"input_modalities\":[\"text\",\"future\",\"image\",\"128\"],\"output_modalities\":[\"future\",\"audio\"]}}]}", events: events);
        await using LLamaServer server = await LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: httpClient);
        Assert.AreEqual(ModelModalities.Text | ModelModalities.Image, server.Models[0].InputModalities);
        Assert.AreEqual(ModelModalities.Audio, server.Models[0].OutputModalities);
        Assert.AreEqual(ModelStatus.Unknown, server.Models[0].Status);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("relative")]
    [DataRow("ftp://localhost/")]
    [DataRow("http://user@localhost/")]
    public async Task InvalidExplicitEndpointsNamePublicParameter(string? endpoint)
    {
        Uri? uri = endpoint is null ? null : new Uri(endpoint, UriKind.RelativeOrAbsolute);
        ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(() => LLamaServer.ConnectAsync(uri!));
        Assert.AreEqual("baseUri", error.ParamName);
        Assert.AreEqual(endpoint is null ? typeof(ArgumentNullException) : typeof(ArgumentException), error.GetType());
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("relative")]
    [DataRow("ftp://localhost/")]
    [DataRow("http://user@localhost/")]
    public void InvalidEnvironmentConfigurationNamesSetting(string? endpoint)
    {
        string? original = Environment.GetEnvironmentVariable("LLAMA_SERVER_ENDPOINT");
        try
        {
            Environment.SetEnvironmentVariable("LLAMA_SERVER_ENDPOINT", endpoint);
            InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() => LLamaServer.ConnectAsync());
            StringAssert.Contains(error.Message, "LLAMA_SERVER_ENDPOINT");
        }
        finally
        {
            Environment.SetEnvironmentVariable("LLAMA_SERVER_ENDPOINT", original);
        }
    }

    private static HttpClient ConnectionClient(string models, string properties = "{}", string serverProperties = "{\"role\":\"router\"}", ControlledEventStream? events = null)
        => new(new TestHttpMessageHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/models" => Json(models),
            "/props" => Json(request.RequestUri.Query.Length == 0 ? serverProperties : properties),
            "/models/sse" when events is not null => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(events) },
            _ => throw new AssertFailedException($"Unexpected request: {request.RequestUri}")
        })));

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body) };
}
