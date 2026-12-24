using System.Text.Json;
using Microsoft.Extensions.AI;

namespace IntegrationTests;

public sealed partial class ChatCompletionExtendedTests
{
    public static IEnumerable<object[]> CancellationCases() => Variants("method-active", "method-queued", "enumeration-active", "enumeration-queued");
    public static IEnumerable<object[]> EnumerationCases() => Variants("repeated", "concurrent");
    public static IEnumerable<object[]> FailureCases() => Variants("validation", "server-error", "corrupt-image", "corrupt-audio", "corrupt-video");
    public static IEnumerable<object[]> DisposalCases() => Variants("model-client", "server-idle", "server-active");

    [TestMethod]
    [DynamicData(nameof(CancellationCases))]
    public Task ActiveAndQueuedCancellationReleasesGate(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
            {
                bool enumerationToken = variant.StartsWith("enumeration", StringComparison.Ordinal);
                bool queued = variant.EndsWith("queued", StringComparison.Ordinal);
                if (enumerationToken && !streaming)
                {
                    Assert.Inconclusive("OMITTED: Enumeration cancellation applies only to streaming.");
                }

                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                timeout.CancelAfter(ChatRun.RequestTimeout);
                using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                IAsyncEnumerator<ChatResponseUpdate>? holder = null;

                try
                {
                    if (queued)
                    {
                        holder = run.Model.GetStreamingResponseAsync(
                            [new ChatMessage(ChatRole.User, "Count from 1 to 100, one number per line.")],
                            run.Options(),
                            timeout.Token).GetAsyncEnumerator();
                        Assert.IsTrue(await holder.MoveNextAsync());
                    }

                    ChatRound round = run.BeginRound(
                        [new ChatMessage(ChatRole.User, "Count from 1 to 200, one number per line.")],
                        run.Options(),
                        streaming);
                    Task? started = !queued && !streaming ? run.ObserveNextRequestAsync() : null;
                    if (streaming)
                    {
                        await using IAsyncEnumerator<ChatResponseUpdate> iterator = run.Model.GetStreamingResponseAsync(round.Messages, round.Options,
                            enumerationToken ? timeout.Token : cancellation.Token).GetAsyncEnumerator(enumerationToken ? cancellation.Token : timeout.Token);
                        if (!queued)
                        {
                            Assert.IsTrue(await iterator.MoveNextAsync());
                            round.Updates.Add(iterator.Current);
                        }

                        Task<bool> next = iterator.MoveNextAsync().AsTask();
                        if (queued)
                        {
                            Assert.IsFalse(next.IsCompleted, "The held stream must queue the other request.");
                        }

                        cancellation.Cancel();

                        // Buffered updates can arrive after cancellation. Drain until the caller's cancellation wins.
                        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                        {
                            if (await next)
                            {
                                round.Updates.Add(iterator.Current);
                            }

                            while (await iterator.MoveNextAsync())
                            {
                                round.Updates.Add(iterator.Current);
                            }
                        });
                    }
                    else
                    {
                        Task<ChatResponse> pending = run.Model.GetResponseAsync(round.Messages, round.Options, cancellation.Token);
                        if (queued)
                        {
                            Assert.IsFalse(pending.IsCompleted);
                        }
                        else
                        {
                            await started!.WaitAsync(timeout.Token);
                        }

                        cancellation.Cancel();
                        await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending);
                    }
                }
                finally
                {
                    if (holder is not null)
                    {
                        await holder.DisposeAsync();
                    }
                }

                await run.RecoverAsync();
            });

    [TestMethod]
    [DynamicData(nameof(EnumerationCases))]
    public Task RepeatedAndConcurrentEnumerationsAreIndependent(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
            {
                if (!streaming)
                {
                    Assert.Inconclusive("OMITTED: Repeated enumeration applies only to streaming.");
                }

                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                timeout.CancelAfter(ChatRun.RequestTimeout);
                List<ChatMessage> messages = [new(ChatRole.User, "What is 2 + 2? Reply with the number only.")];
                ChatOptions options = run.Options();
                IAsyncEnumerable<ChatResponseUpdate> enumerable = run.Model.GetStreamingResponseAsync(messages, options, timeout.Token);

                async Task<ChatResponse> ReadAsync()
                {
                    ChatRound round = run.BeginRound(messages, options, true);
                    await foreach (ChatResponseUpdate update in enumerable.WithCancellation(timeout.Token))
                    {
                        round.Updates.Add(update);
                    }

                    round.Response = round.Updates.ToChatResponse();
                    ChatAssertions.Stream(round.Updates, round.Response, options);
                    ChatAssertions.Request(round, run.Model.Id);
                    ChatAssertions.Response(round.Response, run.Model.Id, options);
                    return round.Response;
                }

                ChatResponse[] responses;
                if (variant == "concurrent")
                {
                    responses = await Task.WhenAll(ReadAsync(), ReadAsync());
                }
                else
                {
                    responses = [await ReadAsync(), await ReadAsync()];
                }

                Assert.AreNotSame(responses[0].Messages[0], responses[1].Messages[0]);
                string before = JsonSerializer.Serialize(run.Rounds[0].Updates[0].RawRepresentation);
                await run.RecoverAsync();
                Assert.AreEqual(before, JsonSerializer.Serialize(run.Rounds[0].Updates[0].RawRepresentation));
            });

    [TestMethod]
    [DynamicData(nameof(ChatCases.Profiles), typeof(ChatCases))]
    public Task ConcurrentRequestsKeepIndependentConversations(ChatProfile profile, bool streaming)
        =>
            this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
            {
                Task<ChatResponse> first = run.InferAsync([new ChatMessage(ChatRole.User, "Return only CONCURRENT-CEDAR-14.")]);
                Task<ChatResponse> second = run.InferAsync([new ChatMessage(ChatRole.User, "Return only CONCURRENT-BIRCH-27.")]);
                ChatResponse[] responses = await Task.WhenAll(first, second);
                Assert.AreNotSame(responses[0].Messages[0], responses[1].Messages[0]);
                await run.RecoverAsync();
            });

    [TestMethod]
    [DynamicData(nameof(FailureCases))]
    public Task ValidationServerAndMediaFailuresAllowAnotherRequest(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, FeaturesForMedia(variant), async run =>
            {
                ChatOptions options = run.Options();
                List<ChatMessage> messages = [new(ChatRole.User, "What is 2 + 2?")];
                if (variant == "validation")
                {
                    options.ModelId = run.Model.Id + "-wrong";
                }
                else if (variant == "server-error")
                {
                    options.AdditionalProperties!["grammar"] = "root ::= [unterminated";
                }
                else
                {
                    string mime = variant.Contains("image", StringComparison.Ordinal)
                        ? "image/png"
                        : variant.Contains("audio", StringComparison.Ordinal)
                            ? "audio/wav"
                            : "video/mp4";
                    messages =
                    [
                        new ChatMessage(ChatRole.User,
                        [
                            new TextContent("Describe this media."),
                            new DataContent(new byte[] { 0, 1, 2, 3, 4 }, mime)
                        ])
                    ];
                }

                ChatRound round = run.BeginRound(messages, options, streaming);

                async Task RequestAsync()
                {
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                    timeout.CancelAfter(ChatRun.RequestTimeout);
                    if (streaming)
                    {
                        await foreach (ChatResponseUpdate update in run.Model.GetStreamingResponseAsync(messages, options, timeout.Token))
                        {
                            round.Updates.Add(update);
                        }
                    }
                    else
                    {
                        round.Response = await run.Model.GetResponseAsync(messages, options, timeout.Token);
                    }
                }

                if (variant == "validation")
                {
                    await Assert.ThrowsAsync<ArgumentException>(RequestAsync);
                }
                else
                {
                    HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(RequestAsync);
                    Assert.IsFalse(string.IsNullOrWhiteSpace(error.Message));
                    if (!streaming)
                    {
                        Assert.IsNotNull(error.StatusCode);
                    }
                }

                await run.RecoverAsync();
            });

    [TestMethod]
    [DynamicData(nameof(DisposalCases))]
    public Task ClientAndServerDisposalRespectOwnership(ChatProfile profile, bool streaming, string variant)
        =>
            this.RunAsync(profile, streaming, ChatFeature.Text, async run =>
            {
                if (variant == "model-client")
                {
                    run.Model.Dispose();
                    run.Model.Dispose();
                    await run.RecoverAsync();
                    return;
                }

                using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                timeout.CancelAfter(ChatRun.RequestTimeout);
                if (variant == "server-active")
                {
                    List<ChatMessage> messages = [new(ChatRole.User, "Count from 1 to 200, one number per line.")];
                    ChatOptions options = run.Options();
                    if (streaming)
                    {
                        await using IAsyncEnumerator<ChatResponseUpdate> iterator = run.Model.GetStreamingResponseAsync(messages, options, timeout.Token).GetAsyncEnumerator();
                        Assert.IsTrue(await iterator.MoveNextAsync());
                        await run.DisposeServerAsync();
                        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                        {
                            while (await iterator.MoveNextAsync())
                            {
                            }
                        });
                    }
                    else
                    {
                        Task started = run.ObserveNextRequestAsync();
                        Task<ChatResponse> pending = run.Model.GetResponseAsync(messages, options, timeout.Token);
                        await started.WaitAsync(timeout.Token);
                        await run.DisposeServerAsync();
                        await Assert.ThrowsAsync<OperationCanceledException>(async () => await pending);
                    }
                }
                else
                {
                    await run.RecoverAsync();
                    await run.DisposeServerAsync();
                }

                await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                {
                    if (streaming)
                    {
                        await foreach (ChatResponseUpdate _ in run.Model.GetStreamingResponseAsync(
                                           [new ChatMessage(ChatRole.User, "Hello")],
                                           run.Options(),
                                           timeout.Token))
                        {
                        }
                    }
                    else
                    {
                        await run.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "Hello")], run.Options(), timeout.Token);
                    }
                });

                // A disposed owner cannot recover; verify a new connection without changing model residency.
                await using ChatRun next = new(profile, streaming, this.TestContext);
                await next.InitializeAsync(ChatFeature.Text);
                await next.RecoverAsync();
            });
}