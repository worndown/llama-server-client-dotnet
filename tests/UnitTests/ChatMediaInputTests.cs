using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Transport;
using Microsoft.Extensions.AI;

namespace UnitTests;

[TestClass]
[TestCategory("ChatMediaInput")]
public sealed partial class ChatMediaInputTests
{
    private const ModelModalities AllInputs = ModelModalities.Text | ModelModalities.Image | ModelModalities.Audio | ModelModalities.Video;

    private const string TextResponse = """
                                        {"id":"chat-id","model":"test-model","created":1735689600,"choices":[
                                          {"index":0,"message":{"role":"assistant","content":"answer"},"finish_reason":"stop"}]}
                                        """;

    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [TestMethod]
    [DataRow("image/png", "image_url", ModelModalities.Image)]
    [DataRow("IMAGE/JPEG", "image_url", ModelModalities.Image)]
    [DataRow("audio/wav", "input_audio", ModelModalities.Audio)]
    [DataRow("AuDiO/x-custom", "input_audio", ModelModalities.Audio)]
    [DataRow("video/mp4", "input_video", ModelModalities.Video)]
    [DataRow("ViDeO/webm", "input_video", ModelModalities.Video)]
    public void EmbeddedMediaOnlyPayloadMapsMimeTopLevelTypesExactly(string mime, string type, ModelModalities modality)
    {
        using Context context = new();
        byte[] bytes = [0, 1, 2, 253, 254, 255];
        DataContent media = new(bytes, mime) { Name = "ignored-name.bin" };

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, [media])], modalities: modality);

        string field = modality == ModelModalities.Image ? "url" : "data";
        string value = modality == ModelModalities.Image ? $"data:{mime};base64,AAEC/f7/" : "AAEC/f7/";
        AssertJson($$$"""
                      {"model":"test-model","stream":false,"messages":[{"role":"user","content":[
                        {"type":"{{{type}}}","{{{type}}}":{"{{{field}}}":"{{{value}}}"}}]}]}
                      """, payload);
        CollectionAssert.AreEqual(new byte[] { 0, 1, 2, 253, 254, 255 }, bytes);
        Assert.AreEqual("ignored-name.bin", media.Name);
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    [DataRow("data:image/png;base64,AAEC/f7/", null, "image_url", "data:image/png;base64,AAEC/f7/")]
    [DataRow("data:image/png;base64,AAEC/f7/", "image/jpeg", "image_url", "data:image/jpeg;base64,AAEC/f7/")]
    [DataRow("data:image/png,ABC%20%2B", null, "image_url", "data:image/png;base64,QUJDICs=")]
    [DataRow("data:audio/wav;base64,AAEC/f7/", null, "input_audio", "AAEC/f7/")]
    [DataRow("data:audio/wav,ABC%20%2B", null, "input_audio", "QUJDICs=")]
    [DataRow("data:video/mp4;base64,AAEC/f7/", null, "input_video", "AAEC/f7/")]
    [DataRow("data:video/mp4,ABC%20%2B", null, "input_video", "QUJDICs=")]
    public void DataUriInputsPreserveDecodedBytesAndHonorExplicitMime(string uri, string? mime, string type, string expected)
    {
        using Context context = new();
        DataContent content = new(uri, mime);
        byte[] original = content.Data.ToArray();

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, [content])]);

        string field = type == "image_url" ? "url" : "data";
        AssertJson($$$"""
                      [{"role":"user","content":[{"type":"{{{type}}}","{{{type}}}":{"{{{field}}}":"{{{expected}}}"}}]}]
                      """, payload["messages"]!);
        string base64 = type == "image_url" ? expected[(expected.IndexOf(',') + 1)..] : expected;
        CollectionAssert.AreEqual(original, Convert.FromBase64String(base64));
    }

    [TestMethod]
    [DataRow("image/png", "image_url")]
    [DataRow("audio/wav", "input_audio")]
    [DataRow("video/mp4", "input_video")]
    public void EmbeddedMemorySlicesPreserveEveryByte(string mime, string type)
    {
        using Context context = new();
        byte[] bytes = Enumerable.Range(0, 258).Select(value => (byte)(value - 1)).ToArray();
        DataContent content = new(bytes.AsMemory(1, 256), mime);

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, [content])]);

        JsonNode media = payload["messages"]![0]!["content"]![0]![type]!;
        string value = media[type == "image_url" ? "url" : "data"]!.GetValue<string>();
        string base64 = type == "image_url" ? value[(value.IndexOf(',') + 1)..] : value;
        CollectionAssert.AreEqual(Enumerable.Range(0, 256).Select(value => (byte)value).ToArray(), Convert.FromBase64String(base64));
        Assert.AreEqual(1, media.AsObject().Count);
    }

    [TestMethod]
    [DataRow("image/png", "image_url")]
    [DataRow("AuDiO/wav", "input_audio")]
    [DataRow("VIDEO/mp4", "input_video")]
    public async Task UriVariantsAreSentUnchangedWithoutDownloadingOrLoadingFiles(string mime, string type)
    {
        using Context context = new();
        string[] uris =
        [
            "http://media.invalid:80/folder/../clip%2fpart?token=A%2bB#fragment",
            "HTTPS://MEDIA.invalid:443/media%20item?X=%2F&Y=+",
            $"data:{mime};base64,AAEC/f7/",
            $"DATA:{mime},ABC%20%2B",
            "file:///Z:/nonexistent-chat-media/item%20name?query=1#fragment"
        ];
        foreach (string uri in uris)
        {
            ChatResponse response = await context.Model.GetResponseAsync(
                [new ChatMessage(ChatRole.User, [new UriContent(uri, mime)])]).WaitAsync(Watchdog);

            Assert.AreEqual("answer", response.Text);
            AssertJson($$$"""
                          {"model":"test-model","stream":false,"messages":[{"role":"user","content":[
                            {"type":"{{{type}}}","{{{type}}}":{"url":"{{{uri}}}"}}]}]}
                          """, context.Payload);
        }

        Assert.AreEqual(uris.Length, context.RequestCount);
    }

    [TestMethod]
    public async Task FileUriDoesNotReadAnExclusivelyLockedClientFile()
    {
        using Context context = new();
        string path = Path.GetTempFileName();
        try
        {
            using FileStream locked = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            locked.Write(new byte[] { 1, 2, 3 });
            string uri = new Uri(path).AbsoluteUri;

            await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, [new UriContent(uri, "image/png")])]).WaitAsync(Watchdog);

            Assert.AreEqual(uri, context.Payload["messages"]![0]!["content"]![0]!["image_url"]!["url"]!.GetValue<string>());
            Assert.AreEqual(1, context.RequestCount);
            Assert.AreEqual(3L, locked.Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task UriReferencesDoNotConnectToAMediaHttpServer()
    {
        using Context context = new();
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using CancellationTokenSource cancellation = new();
        int connections = 0;
        Task mediaServer = ServeMediaAsync();
        try
        {
            string uri = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/media";

            await context.Model.GetResponseAsync([
                new ChatMessage(ChatRole.User, [
                    new UriContent(uri, "image/png"), new UriContent(uri, "audio/wav"), new UriContent(uri, "video/mp4")
                ])
            ]).WaitAsync(Watchdog);

            Assert.AreEqual(0, Volatile.Read(ref connections));
            Assert.IsFalse(listener.Pending());
            Assert.AreEqual(1, context.RequestCount);
        }
        finally
        {
            cancellation.Cancel();
            await mediaServer.WaitAsync(Watchdog);
        }

        async Task ServeMediaAsync()
        {
            try
            {
                while (true)
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync(cancellation.Token);
                    Interlocked.Increment(ref connections);
                    await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Length: 3\r\nConnection: close\r\n\r\nABC"), cancellation.Token);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
        }
    }

    [TestMethod]
    public void MixedMessagesPreserveMediaOrderAndCoalesceAdjacentTextWithoutSeparators()
    {
        using Context context = new();
        ChatMessage message = new(ChatRole.User, [
            new TextContent(" before "), new TextContent(""), new TextContent("\n"),
            new DataContent(new byte[] { 1 }, "image/png"),
            new UriContent("https://media.invalid/audio", "audio/wav"),
            new TextContent("between"), new TextContent("\tmore"),
            new DataContent(new byte[] { 2 }, "video/mp4"),
            new TextContent(""),
            new DataContent(new byte[] { 3 }, "image/jpeg"),
            new TextContent(" tail\0"), new TextContent("end")
        ]) { AuthorName = "café 🌍" };

        JsonObject payload = context.Build([
            new ChatMessage(ChatRole.System, "instructions"), message,
            new ChatMessage(ChatRole.Assistant, [new TextContent("scalar"), new TextContent(" text")])
        ]);

        AssertJson("""
                   [{"role":"system","content":"instructions"},
                    {"role":"user","name":"café 🌍","content":[
                      {"type":"text","text":" before \n"},
                      {"type":"image_url","image_url":{"url":"data:image/png;base64,AQ=="}},
                      {"type":"input_audio","input_audio":{"url":"https://media.invalid/audio"}},
                      {"type":"text","text":"between\tmore"},
                      {"type":"input_video","input_video":{"data":"Ag=="}},
                      {"type":"text","text":""},
                      {"type":"image_url","image_url":{"url":"data:image/jpeg;base64,Aw=="}},
                      {"type":"text","text":" tail\u0000end"}]},
                    {"role":"assistant","content":"scalar text"}]
                   """, payload["messages"]!);
        Assert.HasCount(12, message.Contents);
    }

    [TestMethod]
    [DataRow(false, "low")]
    [DataRow(false, "high")]
    [DataRow(false, "auto")]
    [DataRow(false, null)]
    [DataRow(true, "low")]
    [DataRow(true, "high")]
    [DataRow(true, "auto")]
    [DataRow(true, null)]
    public void ImageDetailIsPreservedOnlyWhenSupplied(bool reference, string? detail)
    {
        using Context context = new();
        AIContent content = reference
            ? new UriContent("https://media.invalid/image", "image/png")
            : new DataContent(new byte[] { 1 }, "image/png");
        content.AdditionalProperties = new AdditionalPropertiesDictionary { ["detail"] = detail, ["unrelated"] = "ignored" };

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, [content])]);

        string url = reference ? "https://media.invalid/image" : "data:image/png;base64,AQ==";
        AssertJson($$$"""
                      [{"role":"user","content":[{"type":"image_url","image_url":{"url":"{{{url}}}","detail":{{{JsonSerializer.Serialize(detail)}}}}}]}]
                      """, payload["messages"]!);
    }

    private static void AssertJson(string expected, JsonNode actual)
        => Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"Unexpected payload: {actual.ToJsonString()}");

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Context : IDisposable
    {
        private readonly RestClient client;
        private readonly HttpClient httpClient;
        private readonly CancellationTokenSource lifetime = new(Watchdog);
        private int requestCount;

        public Context()
        {
            this.httpClient = new HttpClient(new TestHttpMessageHandler(async (request, token) =>
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual("localhost", request.RequestUri!.Host);
                Assert.IsTrue(request.RequestUri.AbsolutePath is "/v1/chat/completions" or "/models/load");
                this.Payload = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject();
                Interlocked.Increment(ref this.requestCount);
                return await this.Respond(request.RequestUri.AbsolutePath, token);
            }));
            this.client = new RestClient(new Uri("http://localhost/"), null, this.httpClient);
            this.Model = new ChatCompletionModel("test-model", this.client, this.lifetime.Token);
            this.Model.InitializeModelProperties(new ModelPropsDto { Modalities = new ModalitiesDto { Vision = true, Audio = true, Video = true } });
        }

        public ChatCompletionModel Model { get; }
        public JsonObject Payload { get; private set; } = new();
        public int RequestCount => Volatile.Read(ref this.requestCount);

        public Func<string, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }
            = (path, _) => Task.FromResult(Json(path == "/v1/chat/completions"
                ? TextResponse
                : "{\"success\":true}"));

        public void Dispose()
        {
            this.lifetime.Cancel();
            this.lifetime.Dispose();
            this.client.Dispose();
            this.httpClient.Dispose();
        }

        public JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions? options = null, bool streaming = false, ModelModalities modalities = AllInputs)
            => new ChatCompletionRequestBuilder(this.Model, messages, options, streaming).Build(modalities);
    }
}