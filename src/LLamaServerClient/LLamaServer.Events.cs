using System.Diagnostics;
using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

public partial class LLamaServer
{
    private readonly Dictionary<Model, ModelLifecycle> lifecycle = new();
    private SseTiming timing = new();
    private ExceptionDispatchInfo? eventFailure;
    
    /// <summary>
    /// The terminal event-processing failure, or null while processing remains available.
    /// </summary>
    internal Exception? EventFailure => this.eventFailure?.SourceException;

    /// <summary>
    /// The supervised event-processing task awaited during shutdown.
    /// </summary>
    internal Task EventProcessingTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Connects with a supplied HTTP client and recovery timing configuration.
    /// </summary>
    internal static async Task<LLamaServer> ConnectAsync(
        Uri baseUri, HttpClient httpClient, SseTiming timing, CancellationToken cancellationToken = default)
    {
        LLamaServer server = new(baseUri, httClient: httpClient) { timing = timing };
        try
        {
            await server.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.CleanupFailedInitializationAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Retries recoverable event failures and propagates terminal failures to model operations.
    /// </summary>
    private async Task SuperviseModelEventsAsync(ServerEventConnection initialConnection, CancellationToken token)
    {
        int attempts = 0;
        ExceptionDispatchInfo? lastDisconnect = null;
        ServerEventConnection? connection = initialConnection;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                bool reconnect = connection is null;
                if (reconnect && attempts == this.timing.RetryDelays.Count)
                {
                    lastDisconnect!.Throw();
                }

                using CancellationTokenSource deadline = new(this.timing.AttemptTimeout, this.timing.TimeProvider);
                using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
                long? healthySince = null;
                long stoppedAt = 0;

                try
                {
                    if (reconnect)
                    {
                        // The delay is outside the establishment/reconciliation deadline.
                        deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                        await Task.Delay(this.timing.RetryDelays[attempts++], this.timing.TimeProvider, token).ConfigureAwait(false);
                        deadline.CancelAfter(this.timing.AttemptTimeout);
                        connection = await WithDeadlineAsync(
                            () => this.client.OpenServerEventsAsync(HttpMethod.Get, "models/sse", cancellationToken: attempt.Token),
                            token, deadline.Token, "SSE connection establishment timed out.").ConfigureAwait(false);
                    }

                    await this.RunEventSessionAsync(
                        connection!,
                        reconnect,
                        deadline,
                        token,
                        () => healthySince = this.timing.TimeProvider.GetTimestamp(),
                        () => stoppedAt = this.timing.TimeProvider.GetTimestamp()).ConfigureAwait(false);
                }
                catch (Exception error) when (!token.IsCancellationRequested && IsRecoverable(error))
                {
                    lastDisconnect = ExceptionDispatchInfo.Capture(error);
                    Trace.TraceError("SSE disconnected: {0}", error);
                    if (healthySince is { } started &&
                        this.timing.TimeProvider.GetElapsedTime(started, stoppedAt) >= this.timing.HealthyPeriod)
                    {
                        attempts = 0;
                    }
                }
                finally
                {
                    connection?.Dispose();
                    connection = null;
                    this.InvalidateModelStates();
                }
            }
        }
        catch (Exception error) when (token.IsCancellationRequested &&
            error is OperationCanceledException or HttpRequestException or IOException or ObjectDisposedException)
        {
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Unexpected cleanup failures belong to the shared shutdown task.
            throw;
        }
        catch (Exception error)
        {
            this.eventFailure = ExceptionDispatchInfo.Capture(error);
            Trace.TraceError("SSE processing terminated: {0}", this.EventFailure);
            foreach (Model model in this.models.Values)
            {
                model.FailOperations(this.eventFailure);
            }
        }
        finally
        {
            connection?.Dispose();
        }
    }

    /// <summary>
    /// Identifies transient HTTP, transport, cancellation, and deadline failures eligible for retry.
    /// </summary>
    private static bool IsRecoverable(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } =>
            status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500,
        HttpRequestException or IOException or OperationCanceledException or TimeoutException => true,
        _ => false
    };

    // Only this loop applies lifecycle changes, snapshots and refresh results.
    // The reader and HTTP tasks run concurrently and are all awaited on shutdown.
    /// <summary>
    /// Processes one event session, applying lifecycle events, reconciliation, and refresh results in order.
    /// </summary>
    private async Task RunEventSessionAsync(
        ServerEventConnection connection,
        bool reconcile,
        CancellationTokenSource deadline,
        CancellationToken token,
        Action ready,
        Action stopped)
    {
        using CancellationTokenSource session = CancellationTokenSource.CreateLinkedTokenSource(token);
        
        List<RefreshWork> refreshes = [];
        Reconciliation? snapshot = reconcile ? this.StartReconciliation(session.Token, deadline.Token) : null;
        Channel<SseItem<string>> events = Channel.CreateUnbounded<SseItem<string>>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true
            });
        Task reader = ReadEventsAsync(connection, events.Writer, session.Token);
        Task<bool> available = events.Reader.WaitToReadAsync(session.Token).AsTask();
        bool reconciliationRequested = false;
        if (!reconcile)
        {
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            ready();
        }

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                while (events.Reader.TryRead(out SseItem<string> item))
                {
                    ModelEventDto? message;
                    try
                    {
                        message = JsonSerializer.Deserialize<ModelEventDto>(item.Data);
                    }
                    catch (JsonException error)
                    {
                        Trace.TraceError("Malformed model event: {0}", error);
                        reconciliationRequested = true;
                        continue;
                    }

                    if (message is not null && this.models.TryGetValue(message.Model, out Model? model))
                    {
                        this.ApplyLifecycle(model, message.Data, refreshes, session.Token);
                    }
                }

                if (reader.IsCompleted)
                {
                    await reader.ConfigureAwait(false);
                    throw new IOException("The SSE stream ended.");
                }

                if (snapshot is { Task.IsCompleted: true })
                {
                    ModelsResponseDto result = await snapshot.Task.ConfigureAwait(false);
                    this.ApplySnapshot(snapshot, result, refreshes, session.Token);
                    snapshot.Dispose();
                    snapshot = null;
                    if (reconcile)
                    {
                        reconcile = false;
                        deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                        ready();
                    }
                }

                for (int i = refreshes.Count - 1; i >= 0; i--)
                {
                    RefreshWork work = refreshes[i];
                    if (work.Task.IsCompleted)
                    {
                        await this.CompleteRefreshAsync(work).ConfigureAwait(false);
                        work.Dispose();
                        refreshes.RemoveAt(i);
                    }
                }

                if (reconciliationRequested && snapshot is null)
                {
                    reconciliationRequested = false;
                    snapshot = this.StartReconciliation(session.Token);
                }

                if (available.IsCompleted)
                {
                    await available.ConfigureAwait(false);
                    available = events.Reader.WaitToReadAsync(session.Token).AsTask();
                }

                List<Task> pending = [reader, available];
                if (snapshot is not null)
                {
                    pending.Add(snapshot.Task);
                }

                pending.AddRange(refreshes.Select(work => work.Task));
                await Task.WhenAny(pending).ConfigureAwait(false);
            }
        }
        finally
        {
            stopped();

            // Invalidate before observing canceled work; no stale result can publish Loaded.
            this.InvalidateModelStates();

            try
            {
                await session.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    connection.Dispose();
                }
                finally
                {
                    await ObserveStoppedTaskAsync(reader).ConfigureAwait(false);
                    await ObserveStoppedTaskAsync(available).ConfigureAwait(false);
                    if (snapshot is not null)
                    {
                        await ObserveStoppedTaskAsync(snapshot.Task).ConfigureAwait(false);
                        snapshot.Dispose();
                    }

                    foreach (RefreshWork work in refreshes)
                    {
                        await ObserveStoppedTaskAsync(work.Task).ConfigureAwait(false);
                        work.Dispose();
                    }
                }
            }
        }
    }

    /// <summary>
    /// Reads events into the session channel and completes the writer when reading stops.
    /// </summary>
    private static async Task ReadEventsAsync(ServerEventConnection connection, ChannelWriter<SseItem<string>> writer, CancellationToken token)
    {
        try
        {
            await foreach (SseItem<string> item in connection.ReadAsync(token).ConfigureAwait(false))
            {
                writer.TryWrite(item);
            }
        }
        finally
        {
            writer.TryComplete();
        }
    }

    /// <summary>
    /// Invalidates refresh generations and marks all model states unknown after a session ends.
    /// </summary>
    private void InvalidateModelStates()
    {
        foreach ((Model model, ModelLifecycle state) in this.lifecycle)
        {
            state.Generation++;
            model.SetModelStatus(ModelStatus.Unknown);
        }
    }

    /// <summary>
    /// Applies a lifecycle event, refreshing properties before publishing loaded status.
    /// </summary>
    private void ApplyLifecycle(Model model, ModelEventDataDto data, List<RefreshWork> refreshes, CancellationToken token)
    {
        this.AdvanceLifecycle(model, refreshes);
        switch (data)
        {
            case LoadedDataDto loaded:
                model.SetModelStatus(ModelStatus.Loading);
                model.UpdateLoadedModel(loaded);
                this.StartRefresh(model, refreshes, token);
                break;
            case LoadingDataDto loading:
                model.SetModelStatus(ModelStatus.Loading);
                // TODO: expose structured progress (issue #18).
                if (loading.Progress is { Current: { } current, Value: { } fraction })
                {
                    Console.WriteLine($"{model.Id}: {current} {fraction:P1}");
                }
                else if (loading.Progress is { Stage: { } stage })
                {
                    Console.WriteLine($"{model.Id}: starting stage {stage}");
                }

                break;
            case UnloadedDataDto:
                model.SetModelStatus(ModelStatus.Unloaded);
                break;
            default:
                model.SetModelStatus(ModelStatus.Unknown);
                break;
        }
    }

    /// <summary>
    /// Advances the model generation and cancels superseded property refreshes.
    /// </summary>
    private void AdvanceLifecycle(Model model, List<RefreshWork> refreshes)
    {
        this.lifecycle[model].Generation++;
        foreach (RefreshWork work in refreshes.Where(work => ReferenceEquals(work.Model, model)))
        {
            work.Cancellation.Cancel();
        }
    }

    /// <summary>
    /// Starts a property refresh tied to the current model generation and refresh deadline.
    /// </summary>
    private void StartRefresh(Model model, List<RefreshWork> refreshes, CancellationToken token)
    {
        CancellationTokenSource timeout = new(this.timing.RefreshTimeout, this.timing.TimeProvider);
        CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        refreshes.Add(
            new RefreshWork(
                model,
                this.lifecycle[model].Generation,
                timeout,
                cancellation,
                WithDeadlineAsync(() => model.ReadModelPropsAsync(cancellation.Token), token, timeout.Token,
                    $"Property refresh for model '{model.Id}' timed out.")));
    }

    /// <summary>
    /// Applies a current refresh or fails the pending load; ignores superseded results.
    /// </summary>
    private async Task CompleteRefreshAsync(RefreshWork work)
    {
        try
        {
            ModelPropsDto props = await work.Task.ConfigureAwait(false);
            if (this.lifecycle[work.Model].Generation == work.Generation)
            {
                work.Model.UpdateModelProperties(props);
                work.Model.SetModelStatus(ModelStatus.Loaded);
            }
        }
        catch (Exception error)
        {
            if (this.lifecycle[work.Model].Generation != work.Generation)
            {
                return;
            }

            Trace.TraceError("Property refresh failed for '{0}': {1}", work.Model.Id, error);
            work.Model.SetModelStatus(ModelStatus.Unknown);
            work.Model.FailPendingOperation(
                error,
                ModelStatus.Loaded);
        }
    }

    /// <summary>
    /// Reads a model snapshot with captured generations and a recovery deadline.
    /// </summary>
    private Reconciliation StartReconciliation(CancellationToken token, CancellationToken? attemptDeadline = null)
    {
        CancellationTokenSource timeout = new(this.timing.AttemptTimeout, this.timing.TimeProvider);
        CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            token, attemptDeadline ?? timeout.Token);
        Dictionary<Model, long> generations = this.lifecycle.ToDictionary(pair => pair.Key, pair => pair.Value.Generation);
        return new Reconciliation(
            generations,
            timeout,
            cancellation,
            WithDeadlineAsync(
                () => this.client.SendAsync<ModelsResponseDto>(HttpMethod.Get, "models", cancellationToken: cancellation.Token),
                token,
                attemptDeadline ?? timeout.Token,
                "Model reconciliation timed out."));
    }

    /// <summary>
    /// Reconciles known models whose generations have not changed since the snapshot began.
    /// </summary>
    private void ApplySnapshot(
        Reconciliation snapshot,
        ModelsResponseDto result,
        List<RefreshWork> refreshes,
        CancellationToken token)
    {
        Dictionary<string, ModelDto> listed = ResponseValidation.ValidateModels(result);
        foreach ((string id, Model model) in this.models)
        {
            if (this.lifecycle[model].Generation != snapshot.Generations[model])
            {
                continue;
            }

            this.AdvanceLifecycle(model, refreshes);
            if (!listed.TryGetValue(id, out ModelDto? dto))
            {
                model.SetModelStatus(ModelStatus.Unknown);
                model.FailPendingOperation(new InvalidOperationException($"Model '{model.Id}' is no longer listed by the server."));
                continue;
            }

            ModelStatus status = Model.ConvertStatus(dto.Status.Value);
            if (status == ModelStatus.Loaded)
            {
                model.SetModelStatus(ModelStatus.Loading);
                model.UpdateModelInfo(dto);
                this.StartRefresh(model, refreshes, token);
            }
            else
            {
                model.UpdateModelInfo(dto);
                model.SetModelStatus(status);
            }
        }
    }

    /// <summary>
    /// Converts library deadline cancellation to a timeout while preserving caller cancellation.
    /// </summary>
    private static async Task<T> WithDeadlineAsync<T>(Func<Task<T>> operation, CancellationToken token,
        CancellationToken deadline, string message)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException(message, error);
        }
    }

    /// <summary>
    /// Awaits stopped session work, ignoring cancellation and tracing other failures.
    /// </summary>
    private static async Task ObserveStoppedTaskAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Trace.TraceError("Stopped SSE work failed: {0}", error);
        }
    }

    /// <summary>
    /// Tracks the generation used to reject stale model updates.
    /// </summary>
    private sealed class ModelLifecycle
    {
        /// <summary>
        /// The current lifecycle generation.
        /// </summary>
        public long Generation { get; set; }
    }

    /// <summary>
    /// Owns a property refresh and its cancellation sources for one model generation.
    /// </summary>
    /// <param name="Model">The model being refreshed.</param>
    /// <param name="Generation">The model generation when the refresh started.</param>
    /// <param name="Timeout">The property refresh deadline source.</param>
    /// <param name="Cancellation">The linked refresh cancellation source.</param>
    /// <param name="Task">The pending model properties response.</param>
    private sealed record RefreshWork(Model Model, long Generation, CancellationTokenSource Timeout,
        CancellationTokenSource Cancellation, Task<ModelPropsDto> Task) : IDisposable
    {
        /// <summary>
        /// Disposes the refresh cancellation sources after work has stopped.
        /// </summary>
        public void Dispose()
        {
            this.Cancellation.Dispose();
            this.Timeout.Dispose();
        }
    }

    /// <summary>
    /// Owns a model snapshot request, captured generations, and cancellation sources.
    /// </summary>
    /// <param name="Generations">The model generations when reconciliation started.</param>
    /// <param name="Timeout">The reconciliation deadline source.</param>
    /// <param name="Cancellation">The linked request cancellation source.</param>
    /// <param name="Task">The pending model list response.</param>
    private sealed record Reconciliation(Dictionary<Model, long> Generations, CancellationTokenSource Timeout,
        CancellationTokenSource Cancellation, Task<ModelsResponseDto> Task) : IDisposable
    {
        /// <summary>
        /// Disposes the snapshot cancellation sources after work has stopped.
        /// </summary>
        public void Dispose()
        {
            this.Cancellation.Dispose();
            this.Timeout.Dispose();
        }
    }
}
