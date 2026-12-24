using System.Diagnostics;
using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using LLamaServerClient.DTO;
using LLamaServerClient.Server.Process;
using LLamaServerClient.Transport;

namespace LLamaServerClient.Server;

public partial class LLamaServer
{
    private readonly Dictionary<Model, ModelLifecycle> lifecycle = new(ReferenceEqualityComparer.Instance);
    private ExceptionDispatchInfo? eventFailure;
    private long lifecycleSequence;
    private long registryRevision;
    private SseTiming timing = new();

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
    internal static Task<LLamaServer> ConnectAsync(
        Uri baseUri, HttpClient httpClient, SseTiming timing, CancellationToken cancellationToken = default)
    {
        LLamaServer server = new(baseUri, httClient: httpClient) { timing = timing };
        return ConnectInitializedAsync(server, cancellationToken);
    }

    /// <summary>
    /// Identifies transient HTTP, transport, cancellation, and deadline failures eligible for retry.
    /// </summary>
    private static bool IsRecoverable(Exception error)
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is ServerOwnershipException)
            {
                return false;
            }
        }

        return error switch
        {
            HttpRequestException { StatusCode: { } status } =>
                status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500,
            HttpRequestException or IOException or OperationCanceledException or TimeoutException => true,
            _ => false
        };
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
        Dictionary<string, BufferedLifecycle> unknownEvents = new(StringComparer.Ordinal);
        Channel<SseItem<string>> events = Channel.CreateUnbounded<SseItem<string>>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true
            });
        Task reader = ReadEventsAsync(connection, events.Writer, session.Token);

        // Subscribe before requesting a snapshot to close the initial enumeration gap.
        Reconciliation? snapshot = this.StartReconciliation(session.Token, reconcile ? deadline.Token : null, initialSubscription: !reconcile);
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

                    if (message is null)
                    {
                        continue;
                    }

                    switch (message.Event)
                    {
                        case "models_reload":
                            this.registryRevision++;
                            reconciliationRequested = true;
                            break;
                        case "model_remove":
                            this.registryRevision++;
                            unknownEvents.Remove(message.Model);
                            if (this.models.TryGetValue(message.Model, out Model? removed))
                            {
                                this.RemoveModel(message.Model, removed, refreshes);
                                this.PublishModelsChanged([], [removed]);
                            }

                            // Only in-flight snapshots need replacement after an explicit removal.
                            reconciliationRequested |= snapshot is not null;
                            break;
                        case "download_finished":
                        case "download_failed":
                            reconciliationRequested = true;
                            break;
                        default:
                            if (message.Data is { } data)
                            {
                                long sequence = ++this.lifecycleSequence;
                                if (this.models.TryGetValue(message.Model, out Model? model))
                                {
                                    this.ApplyLifecycle(model, data, refreshes, session.Token);
                                }
                                else
                                {
                                    unknownEvents[message.Model] = new BufferedLifecycle(sequence, data);
                                    reconciliationRequested = true;
                                }

                                if (data is LoadingDataDto { Progress: { } progress })
                                {
                                    this.PublishModelLoadingProgress(message.Model, progress);
                                }
                            }

                            break;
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
                    bool current = this.ApplySnapshot(snapshot, result, refreshes, unknownEvents, session.Token);
                    reconciliationRequested |= !current;
                    snapshot.Dispose();
                    snapshot = null;
                    if (reconcile && current)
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
                    snapshot = this.StartReconciliation(session.Token, reconcile ? deadline.Token : null);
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
    /// Applies lifecycle status immediately, initializing resident properties before completing loads.
    /// </summary>
    private void ApplyLifecycle(Model model, ModelEventDataDto data, List<RefreshWork> refreshes, CancellationToken token)
    {
        bool duplicateLoaded = !this.RouterMode && data is LoadedDataDto &&
                               model.Status == ModelStatus.Loaded && model.PropertiesInitialized;
        this.AdvanceLifecycle(model, refreshes);
        switch (data)
        {
            case LoadedDataDto loaded:
                if (!duplicateLoaded)
                {
                    model.SetModelStatus(ModelStatus.Loading);
                }

                model.UpdateLoadedModel(loaded);
                this.StartRefresh(model, refreshes, token);
                break;
            case LoadingDataDto:
                model.SetModelStatus(ModelStatus.Loading);
                break;
            case UnloadedDataDto:
                model.SetModelStatus(ModelStatus.Unloaded);
                break;
            case SleepingDataDto:
                model.SetModelStatus(ModelStatus.Sleeping);
                if (!model.PropertiesInitialized)
                {
                    this.StartRefresh(model, refreshes, token);
                }

                break;
            case DownloadingDataDto:
                model.SetModelStatus(ModelStatus.Downloading);
                break;
            case IncompleteDataDto:
                model.SetModelStatus(ModelStatus.Incomplete);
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
            if (this.IsCurrentRefresh(work))
            {
                work.Model.InitializeModelProperties(props);
            }
        }
        catch (Exception error)
        {
            if (!this.IsCurrentRefresh(work))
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
    /// Rejects refresh results for removed instances or superseded lifecycle generations.
    /// </summary>
    private bool IsCurrentRefresh(RefreshWork work) =>
        this.lifecycle.TryGetValue(work.Model, out ModelLifecycle? state) && state.Generation == work.Generation &&
        this.models.Values.Any(model => ReferenceEquals(model, work.Model));

    /// <summary>
    /// Reads a model snapshot with captured generations and a recovery deadline.
    /// </summary>
    private Reconciliation StartReconciliation(CancellationToken token, CancellationToken? attemptDeadline = null,
        bool initialSubscription = false)
    {
        CancellationTokenSource timeout = new(this.timing.AttemptTimeout, this.timing.TimeProvider);
        CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            token, attemptDeadline ?? timeout.Token);
        Dictionary<Model, long> generations = new(ReferenceEqualityComparer.Instance);
        foreach ((Model model, ModelLifecycle state) in this.lifecycle)
        {
            generations.Add(model, state.Generation);
        }

        return new Reconciliation(
            generations,
            this.registryRevision,
            this.lifecycleSequence,
            initialSubscription,
            timeout,
            cancellation,
            WithDeadlineAsync(
                () => this.client.SendAsync<ModelsResponseDto>(HttpMethod.Get, "models", cancellationToken: cancellation.Token),
                token,
                attemptDeadline ?? timeout.Token,
                "Model reconciliation timed out."));
    }

    /// <summary>
    /// Commits validated membership and reconciles models without overwriting newer events.
    /// </summary>
    private bool ApplySnapshot(
        Reconciliation snapshot,
        ModelsResponseDto result,
        List<RefreshWork> refreshes,
        Dictionary<string, BufferedLifecycle> unknownEvents,
        CancellationToken token)
    {
        Dictionary<string, ModelDto> listed = this.ValidateModelSnapshot(result);
        if (snapshot.RegistryRevision != this.registryRevision)
        {
            return false;
        }

        bool current = true;
        List<Model> added = [];
        List<Model> removed = [];
        foreach ((string id, Model model) in this.models.ToArray())
        {
            bool newerLifecycle = !snapshot.Generations.TryGetValue(model, out long generation) ||
                                  this.lifecycle[model].Generation != generation;
            if (!listed.ContainsKey(id))
            {
                if (newerLifecycle)
                {
                    // A fresh snapshot must confirm absence after the newer lifecycle event.
                    current = false;
                    continue;
                }

                this.RemoveModel(id, model, refreshes);
                removed.Add(model);
                continue;
            }

            if (!newerLifecycle)
            {
                this.ApplyListedModel(model, listed[id], refreshes, token, snapshot.InitialSubscription);
            }
        }

        foreach ((string id, ModelDto dto) in listed)
        {
            if (this.models.ContainsKey(id))
            {
                continue;
            }

            Model model = this.CreateModel(dto);
            this.models.Add(id, model);
            this.lifecycle.Add(model, new ModelLifecycle());

            // Loaded is published only after the existing property refresh succeeds.
            if (model.Status == ModelStatus.Loaded)
            {
                model.SetModelStatus(ModelStatus.Loading);
            }

            if (unknownEvents.TryGetValue(id, out BufferedLifecycle? buffered) &&
                buffered.Sequence > snapshot.LifecycleSequence)
            {
                this.ApplyLifecycle(model, buffered.Data, refreshes, token);
            }
            else
            {
                this.ApplyListedModel(model, dto, refreshes, token);
            }

            added.Add(model);
        }

        // Events predating this request are covered by its snapshot, including absent IDs.
        foreach ((string id, BufferedLifecycle buffered) in unknownEvents.ToArray())
        {
            if (this.models.ContainsKey(id) || buffered.Sequence <= snapshot.LifecycleSequence)
            {
                unknownEvents.Remove(id);
            }
        }

        this.PublishModelsChanged(added, removed);
        return current;
    }

    /// <summary>
    /// Applies listed metadata, publishing Sleeping immediately and refreshing resident properties as needed.
    /// </summary>
    private void ApplyListedModel(Model model, ModelDto dto, List<RefreshWork> refreshes, CancellationToken token,
        bool initialSubscription = false)
    {
        this.AdvanceLifecycle(model, refreshes);
        ModelStatus status = Model.ConvertStatus(dto.Status.Value);
        bool propertiesInitialized = model.PropertiesInitialized;

        // Status-less single-model listings can also omit modalities. Keep properties-derived capabilities ready.
        model.UpdateModelInfo(dto, preserveModalities: !this.RouterMode && !dto.HasStatus && propertiesInitialized);
        if (!this.RouterMode && !dto.HasStatus)
        {
            if (!(initialSubscription && propertiesInitialized && model.Status is ModelStatus.Loaded or ModelStatus.Sleeping))
            {
                model.SetModelStatus(ModelStatus.Loading);
                this.StartRefresh(model, refreshes, token);
            }

            return;
        }

        // Properties already initialized during connection need no duplicate startup refresh.
        // Later snapshots refresh retained loaded models as well as newly loaded models.
        if (status == ModelStatus.Loaded)
        {
            if (!(initialSubscription && propertiesInitialized))
            {
                model.SetModelStatus(ModelStatus.Loading);
                this.StartRefresh(model, refreshes, token);
            }
        }
        else if (status == ModelStatus.Sleeping)
        {
            model.SetModelStatus(ModelStatus.Sleeping);
            if (!propertiesInitialized)
            {
                this.StartRefresh(model, refreshes, token);
            }
        }
        else if (model.Status != status)
        {
            // Unchanged status must not signal an operation started after enumeration.
            model.SetModelStatus(status);
        }
    }

    /// <summary>
    /// Validates the complete registry snapshot and preserves single-model count requirements.
    /// </summary>
    private Dictionary<string, ModelDto> ValidateModelSnapshot(ModelsResponseDto result)
    {
        Dictionary<string, ModelDto> listed = ResponseValidation.ValidateModels(result);
        if (!this.RouterMode && listed.Count != 1)
        {
            string stage = this.processOwner is not null ? $" During model discovery at {this.BaseUri}." : "";
            throw new InvalidOperationException($"Single-model server must list exactly 1 model; actual count: {listed.Count}.{stage}");
        }

        return listed;
    }

    /// <summary>
    /// Permanently invalidates a removed instance and cancels its pending property work.
    /// </summary>
    private void RemoveModel(string id, Model model, List<RefreshWork> refreshes)
    {
        this.AdvanceLifecycle(model, refreshes);
        this.models.Remove(id);
        this.lifecycle.Remove(model);
        model.SetModelStatus(ModelStatus.Unknown);
        model.FailOperations(new InvalidOperationException($"Model '{model.Id}' is no longer listed by the server."));
    }

    /// <summary>
    /// Atomically publishes read-only membership for concurrent readers and shutdown.
    /// </summary>
    private void PublishModels() => Volatile.Write(ref this.modelSnapshot, Array.AsReadOnly(this.models.Values.ToArray()));

    /// <summary>
    /// Publishes committed membership before invoking subscribers outside locks.
    /// </summary>
    private void PublishModelsChanged(IReadOnlyList<Model> added, IReadOnlyList<Model> removed)
    {
        if (added.Count == 0 && removed.Count == 0)
        {
            return;
        }

        this.PublishModels();
        ModelsChangedEventArgs args = new(added, removed);
        if (this.ModelsChanged is not { } handlers)
        {
            return;
        }

        foreach (EventHandler<ModelsChangedEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception error)
            {
                Trace.TraceError("ModelsChanged subscriber failed: {0}", error);
            }
        }
    }

    /// <summary>
    /// Publishes live loading progress outside locks, isolating individual subscriber failures.
    /// </summary>
    private void PublishModelLoadingProgress(string modelId, LoadingProgressDto progress)
    {
        if (this.ModelLoadingProgress is not { } handlers)
        {
            return;
        }

        ModelLoadingProgressEventArgs args = new(
            modelId, progress.Stage, progress.Current, progress.Stages, progress.Value);
        foreach (EventHandler<ModelLoadingProgressEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception error)
            {
                Trace.TraceError("ModelLoadingProgress subscriber failed: {0}", error);
            }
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
    /// Holds the latest lifecycle event for an undiscovered ID and its arrival sequence.
    /// </summary>
    private sealed record BufferedLifecycle(long Sequence, ModelEventDataDto Data);

    /// <summary>
    /// Owns a property refresh and its cancellation sources for one model generation.
    /// </summary>
    /// <param name="Model">The model being refreshed.</param>
    /// <param name="Generation">The model generation when the refresh started.</param>
    /// <param name="Timeout">The property refresh deadline source.</param>
    /// <param name="Cancellation">The linked refresh cancellation source.</param>
    /// <param name="Task">The pending model properties response.</param>
    private sealed record RefreshWork(
        Model Model,
        long Generation,
        CancellationTokenSource Timeout,
        CancellationTokenSource Cancellation,
        Task<ModelPropsDto> Task) : IDisposable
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
    /// <param name="RegistryRevision">The registry event revision when the request started.</param>
    /// <param name="LifecycleSequence">The last lifecycle event sequence when the request started.</param>
    /// <param name="InitialSubscription">Whether this request closes the initial subscription gap.</param>
    /// <param name="Timeout">The reconciliation deadline source.</param>
    /// <param name="Cancellation">The linked request cancellation source.</param>
    /// <param name="Task">The pending model list response.</param>
    private sealed record Reconciliation(
        Dictionary<Model, long> Generations,
        long RegistryRevision,
        long LifecycleSequence,
        bool InitialSubscription,
        CancellationTokenSource Timeout,
        CancellationTokenSource Cancellation,
        Task<ModelsResponseDto> Task) : IDisposable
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