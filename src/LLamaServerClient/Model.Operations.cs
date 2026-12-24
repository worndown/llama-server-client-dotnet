using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using LLamaServerClient.Transport;

namespace LLamaServerClient;

public abstract partial class Model
{
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>
    /// Captures a terminal failure and fails active, queued, and future operations.
    /// </summary>
    internal void FailOperations(Exception failure) => this.FailOperations(ExceptionDispatchInfo.Capture(failure));

    /// <summary>
    /// Retains the first terminal failure and cancels all operations.
    /// </summary>
    internal void FailOperations(ExceptionDispatchInfo failure)
    {
        lock (this.statusLock)
        {
            this.terminalFailure ??= failure;
            this.terminalFailureCancellation.Cancel();
        }
    }

    /// <summary>
    /// Fails an incomplete operation, optionally limiting the failure to a target status.
    /// </summary>
    internal void FailPendingOperation(Exception failure, ModelStatus? target = null)
    {
        lock (this.statusLock)
        {
            if (this.operation is { } current && !current.Completion.Task.IsCompleted &&
                (target is null || current.Target == target))
            {
                current.Failure ??= ExceptionDispatchInfo.Capture(failure);
                current.FailureCancellation.Cancel();
            }
        }
    }

    /// <summary>
    /// Cancels the pending completion using the server lifetime token.
    /// </summary>
    internal void CancelPendingOperation()
    {
        lock (this.statusLock)
        {
            this.operation?.Completion.TrySetCanceled(this.lifetimeToken);
        }
    }

    /// <summary>
    /// Serializes a request with lifecycle operations and captures current resident input properties.
    /// </summary>
    /// <param name="request">The request to run with captured modalities, media marker, and linked cancellation.</param>
    /// <param name="callerToken">The caller's cancellation token.</param>
    /// <typeparam name="TResponse">The request result type.</typeparam>
    /// <returns>The validated request result.</returns>
    internal async Task<TResponse> RunRequestAsync<TResponse>(
        Func<ModelModalities, string, CancellationToken, Task<TResponse>> request, CancellationToken callerToken)
    {
        this.CheckRequestStart(callerToken);

        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            callerToken, this.lifetimeToken, this.terminalFailureCancellation.Token);
        bool acquired = false;
        try
        {
            await this.gate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            acquired = true;
            (ModelModalities inputModalities, string mediaMarker) = this.CaptureRequestProperties(cancellation.Token);

            TResponse response = await request(inputModalities, mediaMarker, cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            this.lifetimeToken.ThrowIfCancellationRequested();
            return response;
        }
        catch (Exception error)
        {
            this.NormalizeRequestFailure(error, callerToken);
            throw;
        }
        finally
        {
            if (acquired)
            {
                this.gate.Release();
            }
        }
    }

    /// <summary>
    /// Serializes a stream with requests and lifecycle operations until its inner enumerator is disposed.
    /// </summary>
    /// <param name="request">The stream factory receiving captured modalities, media marker, and linked cancellation.</param>
    /// <param name="callerToken">The method and async enumeration cancellation token.</param>
    /// <typeparam name="TResponse">The streamed result type.</typeparam>
    /// <returns>A lazy stream holding the model gate throughout enumeration and cleanup.</returns>
    /// <remarks>Method and enumeration tokens are combined by the async iterator before linking server lifetime and terminal failure.</remarks>
    internal async IAsyncEnumerable<TResponse> RunStreamingRequestAsync<TResponse>(
        Func<ModelModalities, string, CancellationToken, IAsyncEnumerable<TResponse>> request,
        [EnumeratorCancellation] CancellationToken callerToken = default)
    {
        this.CheckRequestStart(callerToken);
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            callerToken, this.lifetimeToken, this.terminalFailureCancellation.Token);
        bool acquired = false;
        IAsyncEnumerator<TResponse>? enumerator = null;
        try
        {
            try
            {
                await this.gate.WaitAsync(cancellation.Token).ConfigureAwait(false);
                acquired = true;
                (ModelModalities inputModalities, string mediaMarker) = this.CaptureRequestProperties(cancellation.Token);
                enumerator = request(inputModalities, mediaMarker, cancellation.Token).GetAsyncEnumerator(cancellation.Token);
            }
            catch (Exception error)
            {
                this.NormalizeRequestFailure(error, callerToken);
                throw;
            }

            while (true)
            {
                bool hasNext;
                TResponse response;
                try
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    this.lifetimeToken.ThrowIfCancellationRequested();
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    cancellation.Token.ThrowIfCancellationRequested();
                    this.lifetimeToken.ThrowIfCancellationRequested();
                    response = hasNext ? enumerator.Current : default!;
                }
                catch (Exception error)
                {
                    this.NormalizeRequestFailure(error, callerToken);
                    throw;
                }

                if (!hasNext)
                {
                    yield break;
                }

                yield return response;
            }
        }
        finally
        {
            try
            {
                if (enumerator is not null)
                {
                    try
                    {
                        await enumerator.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        this.NormalizeRequestFailure(error, callerToken);
                        throw;
                    }
                }
            }
            finally
            {
                if (acquired)
                {
                    this.gate.Release();
                }
            }
        }
    }

    /// <summary>
    /// Accepts resident models for loading and stopped models for unloading.
    /// </summary>
    private static bool IsOperationComplete(ModelStatus target, ModelStatus result) => target == ModelStatus.Loaded
        ? result is ModelStatus.Loaded or ModelStatus.Sleeping
        : result is ModelStatus.Unloaded or ModelStatus.Incomplete;

    /// <summary>
    /// Applies caller cancellation, disposal, and terminal failure precedence before starting work.
    /// </summary>
    private void CheckRequestStart(CancellationToken callerToken)
    {
        callerToken.ThrowIfCancellationRequested();
        if (this.lifetimeToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(Server.LLamaServer));
        }

        lock (this.statusLock)
        {
            this.terminalFailure?.Throw();
        }
    }

    /// <summary>
    /// Checks current residency and captures input properties after acquiring the model gate.
    /// </summary>
    private (ModelModalities InputModalities, string MediaMarker) CaptureRequestProperties(CancellationToken token)
    {
        lock (this.statusLock)
        {
            token.ThrowIfCancellationRequested();

            // CancelAsync can release the active waiter before linked-token callbacks run.
            this.lifetimeToken.ThrowIfCancellationRequested();
            if (this.status is not (ModelStatus.Loaded or ModelStatus.Sleeping) || !this.propertiesInitialized)
            {
                throw new InvalidOperationException($"Model '{this.Id}' must be Loaded or Sleeping with initialized properties before sending a request.");
            }

            return (this.InputModalities, this.MediaMarker);
        }
    }

    /// <summary>
    /// Preserves caller cancellation and terminal failures and translates shutdown transport failures.
    /// </summary>
    private void NormalizeRequestFailure(Exception error, CancellationToken callerToken, OperationRegistration? registration = null)
    {
        if (error is OperationCanceledException)
        {
            callerToken.ThrowIfCancellationRequested();
        }

        lock (this.statusLock)
        {
            if ((this.terminalFailure ?? registration?.Failure) is { } failure)
            {
                callerToken.ThrowIfCancellationRequested();
                failure.Throw();
            }
        }

        if (this.lifetimeToken.IsCancellationRequested &&
            error is HttpRequestException or IOException or ObjectDisposedException)
        {
            callerToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException("The server is shutting down.", error, this.lifetimeToken);
        }
    }

    /// <summary>
    /// Serializes a load or unload request and awaits the target status with linked cancellation.
    /// </summary>
    private async Task RunOperationAsync(ModelStatus target, CancellationToken callerToken)
    {
        this.CheckRequestStart(callerToken);

        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            callerToken, this.lifetimeToken, this.terminalFailureCancellation.Token);
        OperationRegistration? registration = null;
        bool acquired = false;

        try
        {
            await this.gate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            acquired = true;
            lock (this.statusLock)
            {
                cancellation.Token.ThrowIfCancellationRequested();

                // CancelAsync can release the active waiter before linked-token callbacks run.
                this.lifetimeToken.ThrowIfCancellationRequested();
                registration = new OperationRegistration(target);
                this.operation = registration;
            }

            using CancellationTokenSource requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellation.Token, registration.FailureCancellation.Token);
            CancellationToken token = requestCancellation.Token;
            bool load = target == ModelStatus.Loaded;

            Response<JsonElement> response = await this.Client.SendWithResponseAsync<JsonElement>(
                    HttpMethod.Post,
                    load ? "models/load" : "models/unload",
                    new { model = this.Id },
                    ensureSuccess: true,
                    token,
                    tolerateError: (code, error)
                        => !load &&
                           code == HttpStatusCode.BadRequest &&
                           error is { Code: 400 } &&
                           string.Equals(error.Message, "model is not running", StringComparison.OrdinalIgnoreCase))
                .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            this.lifetimeToken.ThrowIfCancellationRequested();

            if ((int)response.Status is >= 200 and <= 299)
            {
                string operationName = load ? "loading" : "unloading";
                if (response.Value.ValueKind != JsonValueKind.Object ||
                    !response.Value.TryGetProperty("success", out JsonElement value) ||
                    value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new JsonException($"Response for {operationName} model '{this.Id}' must be an object containing boolean 'success'.");
                }

                if (!value.GetBoolean())
                {
                    throw new InvalidOperationException($"Server reported success: false when {operationName} model '{this.Id}'.");
                }

                lock (this.statusLock)
                {
                    if (!registration.Completion.Task.IsCompleted &&
                        ((IsOperationComplete(target, this.status) &&
                          (this.status != ModelStatus.Sleeping || this.propertiesInitialized)) ||
                         this.status == ModelStatus.Incomplete))
                    {
                        registration.Completion.TrySetResult(this.status);
                    }
                }

                ModelStatus result = await registration.Completion.Task.WaitAsync(token).ConfigureAwait(false);

                // Sleeping was property-ready when signaled; later transitions cannot change the first result.
                if (!IsOperationComplete(target, result))
                {
                    throw new InvalidOperationException($"Error {operationName} model '{this.Id}': expected {target}, received {result}.");
                }

                return;
            }
        }
        catch (Exception error)
        {
            this.NormalizeRequestFailure(error, callerToken, registration);
            throw;
        }
        finally
        {
            lock (this.statusLock)
            {
                if (ReferenceEquals(this.operation, registration))
                {
                    this.operation = null;
                }

                registration?.FailureCancellation.Dispose();
            }

            if (acquired)
            {
                this.gate.Release();
            }
        }
    }

    /// <summary>
    /// Tracks the target, completion, and failure of one model operation.
    /// </summary>
    /// <param name="target">The status expected when the operation completes.</param>
    private sealed class OperationRegistration(ModelStatus target)
    {
        /// <summary>
        /// The status required for successful completion.
        /// </summary>
        public ModelStatus Target { get; } = target;

        /// <summary>
        /// The first completion signaled by a resident or stopped transition.
        /// </summary>
        public TaskCompletionSource<ModelStatus> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// The cancellation source used to interrupt a failed operation.
        /// </summary>
        public CancellationTokenSource FailureCancellation { get; } = new();

        /// <summary>
        /// The first operation failure, preserved for rethrowing.
        /// </summary>
        public ExceptionDispatchInfo? Failure { get; set; }
    }
}