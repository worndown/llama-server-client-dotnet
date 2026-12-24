using System.Diagnostics;
using System.Runtime.ExceptionServices;
using LLamaServerClient.Server.Process;

namespace LLamaServerClient.Server;

public partial class LLamaServer
{
    private readonly IServerProcess? processOwner;
    private Task processObservationTask = Task.CompletedTask;
    private ShutdownReason? shutdownReason;

    /// <summary>
    /// Transfers a spawned child's cleanup to a private client before initializing it.
    /// </summary>
    internal static async Task<LLamaServer> CreateOwnedAsync(
        ConnectionParameters parameters,
        IServerProcess processOwner,
        CancellationToken cancellationToken = default,
        CancellationToken deadlineToken = default,
        ServerLifetimeTestHooks? hooks = null)
    {
        LLamaServer? server = null;
        try
        {
            // The local guard owns rollback until construction succeeds. ConnectAsync never uses this path.
            server = new LLamaServer(parameters, processOwner, hooks?.CreateClient);
            if (hooks?.Timing is { } timing)
            {
                server.timing = timing;
            }

            Task<int> exit = processOwner.Exit;
            Task<Exception> failure = processOwner.Failure;
            using CancellationTokenSource startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadlineToken);
            Task? initialization = null;
            try
            {
                hooks?.Constructed?.Invoke(server);
                server.ThrowIfOwnedStartupFailed(exit, failure, cancellationToken, deadlineToken);
                initialization = server.InitializeAsync(startup.Token);
                await Task.WhenAny(initialization, exit, failure).ConfigureAwait(false);
                server.ThrowIfOwnedStartupFailed(exit, failure, cancellationToken, deadlineToken);
                await initialization.ConfigureAwait(false);
                hooks?.BeforePublication?.Invoke(server);
                server.PublishOwnedLifetime(exit, failure, cancellationToken, deadlineToken);
                return server;
            }
            catch (Exception error)
            {
                // Capture the initiating cause before rollback can change the child's exit signals.
                ExceptionDispatchInfo cause;
                try
                {
                    server.ThrowIfOwnedStartupFailed(exit, failure, cancellationToken, deadlineToken);
                    cause = ExceptionDispatchInfo.Capture(error);
                }
                catch (Exception startupError)
                {
                    cause = ExceptionDispatchInfo.Capture(startupError);
                }

                Task cancellation = startup.CancelAsync();
                await OwnedServerProcess.ObserveCompletionAsync(
                    Task.WhenAll(cancellation, initialization ?? Task.CompletedTask), "startup interruption", processOwner.ChildId).ConfigureAwait(false);
                cause.Throw();
                throw;
            }
        }
        catch
        {
            // Initialization has finished assigning EventProcessingTask before shared shutdown begins.
            if (server is not null)
            {
                await server.CleanupFailedInitializationAsync().ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            if (server is null)
            {
                try
                {
                    await processOwner.StopAsync(rollback: true).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    Trace.TraceError("Server construction rollback failed; child: {0}, error type: {1}.", processOwner.ChildId, error.GetType().Name);
                }
            }
        }
    }

    /// <summary>
    /// Returns safe startup diagnostics from retained process signals, including a zero exit code.
    /// </summary>
    private static Exception? GetProcessFailure(Task<int> exit, Task<Exception> failure, string stage, Uri baseUri)
    {
        if (failure.IsCompletedSuccessfully)
        {
            return failure.Result;
        }

        if (failure.IsCompleted)
        {
            _ = failure.Exception;
            return new IOException($"Server process failure observation failed during {stage} at {baseUri}.");
        }

        if (exit.IsCompletedSuccessfully)
        {
            return new InvalidOperationException($"Server process exited with code {exit.Result} during {stage} at {baseUri}.");
        }

        if (exit.IsCompleted)
        {
            _ = exit.Exception;
            return new InvalidOperationException($"Server process exit observation failed during {stage} at {baseUri}.");
        }

        return null;
    }

    /// <summary>
    /// Checks startup causes in order, without allowing rollback to replace the initiating failure.
    /// </summary>
    private void ThrowIfOwnedStartupFailed(
        Task<int> exit, Task<Exception> failure, CancellationToken cancellationToken, CancellationToken deadlineToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (deadlineToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Server startup timed out during initialization at {this.BaseUri}.");
        }

        if (this.lifetimeToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(LLamaServer));
        }

        if (GetProcessFailure(exit, failure, "initialization", this.BaseUri) is { } error)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }

        if (!this.processOwner!.IsAlive)
        {
            throw new InvalidOperationException($"Server process is no longer alive during initialization at {this.BaseUri}.");
        }
    }

    /// <summary>
    /// Defines publication under the lifetime lock and watches the same signals used during startup.
    /// </summary>
    private void PublishOwnedLifetime(
        Task<int> exit, Task<Exception> failure, CancellationToken cancellationToken, CancellationToken deadlineToken)
    {
        this.ThrowIfOwnedStartupFailed(exit, failure, cancellationToken, deadlineToken);
        lock (this.lifetimeLock)
        {
            // Only retained completions and managed state are inspected under the lock, never process I/O.
            cancellationToken.ThrowIfCancellationRequested();
            if (deadlineToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Server startup timed out during publication at {this.BaseUri}.");
            }

            if (this.shutdownTask is not null)
            {
                throw new ObjectDisposedException(nameof(LLamaServer));
            }

            if (GetProcessFailure(exit, failure, "publication", this.BaseUri) is { } error)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }

            this.processObservationTask = Task.Run(() => this.ObserveProcessLifetimeAsync(exit, failure));
        }
    }

    /// <summary>
    /// Schedules shared shutdown on unexpected exit or pipe failure, without joining itself.
    /// </summary>
    private async Task ObserveProcessLifetimeAsync(Task<int> exit, Task<Exception> failure)
    {
        try
        {
            await Task.WhenAny(exit, failure).WaitAsync(this.lifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (this.lifetimeToken.IsCancellationRequested)
        {
            return;
        }

        if (this.lifetimeToken.IsCancellationRequested)
        {
            return;
        }

        bool pipeFailure = failure.IsCompleted;
        Trace.TraceError("Server process failed; stage: runtime {0}, child: {1}, exit code: {2}.",
            pipeFailure ? "pipe or observation" : "exit", this.processOwner!.ChildId,
            exit.IsCompletedSuccessfully ? exit.Result.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown");

        // Observe signal faults as well as result-bearing failure signals.
        _ = exit.Exception;
        _ = failure.Exception;
        _ = this.ObserveShutdownAsync(this.BeginShutdown(pipeFailure ? ShutdownReason.ProcessFailure : ShutdownReason.ProcessExit));
    }

    /// <summary>
    /// Records the first reason for the shared shutdown sequence.
    /// </summary>
    private enum ShutdownReason
    {
        Disposal,
        FailedInitialization,
        ProcessExit,
        ProcessFailure
    }
}