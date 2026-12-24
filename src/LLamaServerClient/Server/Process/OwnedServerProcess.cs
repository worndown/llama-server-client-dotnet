using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using LLamaServerClient.Server.Launch;
using LLamaServerClient.Server.Output;

namespace LLamaServerClient.Server.Process;

/// <summary>
/// Owns exactly one launched child, its independent exit signal and both redirected pipes.
/// </summary>
internal sealed class OwnedServerProcess : IServerProcess
{
    private readonly CancellationTokenSource exitCancellation = new();
    private readonly TaskCompletionSource<Exception> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ServerProcessTestHooks hooks;
    private readonly ServerOutputDispatcher output;
    private readonly System.Diagnostics.Process process;
    private readonly Lock processLock = new();
    private readonly CancellationTokenSource readCancellation = new();
    private readonly TaskCompletionSource setup = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock stopLock = new();
    private int disposed;
    private Task<int> exit = Task.FromResult(0);
    private ServerProcessSignal? signal;
    private bool started;
    private Task stderr = Task.CompletedTask;
    private StreamReader? stderrReader;
    private Task stdout = Task.CompletedTask;
    private StreamReader? stdoutReader;
    private Task? stopTask;

    private OwnedServerProcess(ProcessStartInfo startInfo, ServerLaunchSpec spec, ServerProcessTestHooks hooks)
    {
        this.process = new System.Diagnostics.Process { StartInfo = startInfo };
        this.hooks = hooks;
        this.output = new ServerOutputDispatcher(spec.Output, spec.OutputBufferCapacity);
    }

    internal long DroppedOutputCount => this.output.DroppedCount;
    internal long CallbackFailureCount => this.output.CallbackFailureCount;
    internal int PendingOutputCount => this.output.PendingCount;
    internal Task OutputCompletion => this.output.Completion;

    public int ChildId { get; private set; }
    public Task<int> Exit => this.exit;
    public Task<Exception> Failure => this.failure.Task;

    public bool IsStopping
    {
        get
        {
            lock (this.stopLock)
            {
                return this.stopTask is not null;
            }
        }
    }

    public bool IsAlive
    {
        get
        {
            lock (this.processLock)
            {
                return this.started && this.disposed == 0 && !this.process.HasExited;
            }
        }
    }

    public int? ExitCode
    {
        get
        {
            lock (this.processLock)
            {
                return this.started && this.disposed == 0 && this.process.HasExited ? this.process.ExitCode
                    : this.exit.IsCompletedSuccessfully ? this.exit.Result : null;
            }
        }
    }

    /// <summary>
    /// Marks shutdown intentional and publishes one cleanup task before doing process I/O.
    /// </summary>
    public Task StopAsync(bool rollback = false)
    {
        lock (this.stopLock)
        {
            return this.stopTask ??= Task.Run(() => this.StopCoreAsync(rollback));
        }
    }

    /// <summary>
    /// Starts pipe readers immediately and rolls back every failure after a successful spawn.
    /// </summary>
    internal static async Task<OwnedServerProcess> StartAsync(ServerLaunchSpec spec, ServerProcessTestHooks? hooks = null)
    {
        hooks ??= new ServerProcessTestHooks();
        ProcessStartInfo startInfo = spec.CreateStartInfo();
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.RedirectStandardInput = true;
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        startInfo.StandardErrorEncoding = Encoding.UTF8;
        hooks.ConfigureStartInfo?.Invoke(startInfo);
        Dictionary<string, string?> environment = spec.FilterEnvironment(startInfo.Environment);
        startInfo.Environment.Clear();
        foreach (KeyValuePair<string, string?> entry in environment)
        {
            startInfo.Environment.Add(entry);
        }

        OwnedServerProcess owner = new(startInfo, spec, hooks);
        try
        {
            try
            {
                hooks.Created?.Invoke(owner);
                if (!owner.process.Start())
                {
                    throw new InvalidOperationException("Server process launch failed.");
                }

                owner.started = true;
                owner.ChildId = owner.process.Id;
                owner.exit = owner.ObserveExitAsync();
                owner.stdoutReader = owner.process.StandardOutput;
                owner.stderrReader = owner.process.StandardError;
                owner.stdout = Task.Run(() => owner.ReadPipeAsync(owner.stdoutReader, ServerOutputStream.StandardOutput));
                owner.stderr = Task.Run(() => owner.ReadPipeAsync(owner.stderrReader, ServerOutputStream.StandardError));
                owner.process.StandardInput.Close();
                owner.signal = ServerProcessSignal.TryAcquire(owner.process);
                hooks.AfterStart?.Invoke(owner.ChildId);
            }
            finally
            {
                owner.setup.TrySetResult();
            }

            return owner;
        }
        catch
        {
            await ObserveCompletionAsync(owner.StopAsync(rollback: true), "launch rollback", owner.ChildId).ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task ObserveCompletionAsync(Task task, string stage, int childId = 0)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            Trace.TraceError("Server process cleanup observation failed; stage: {0}, child: {1}.", stage, childId);
        }
    }

    private static void CloseReader(StreamReader? reader, List<Exception> errors)
    {
        try
        {
            reader?.Dispose();
        }
        catch (Exception error)
        {
            errors.Add(new IOException("Server process read-end cleanup failed.", error));
        }
    }

    private async Task<int> ObserveExitAsync()
    {
        try
        {
            await this.process.WaitForExitAsync(this.exitCancellation.Token).ConfigureAwait(false);
            return this.process.ExitCode;
        }
        catch (Exception error)
        {
            if (!this.exitCancellation.IsCancellationRequested)
            {
                this.ReportFailure("exit observation", error);
            }

            throw;
        }
    }

    private async Task ReadPipeAsync(StreamReader reader, ServerOutputStream stream)
    {
        try
        {
            await ServerOutputReader.ReadAsync(reader, stream, this.output, this.readCancellation.Token, this.hooks.Read).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (!this.readCancellation.IsCancellationRequested)
            {
                this.ReportFailure("pipe read", error);
            }
        }
    }

    private void ReportFailure(string stage, Exception error)
    {
        // Only the error type is diagnostic metadata. A reader or callback can contain raw secrets.
        IOException safeError = new($"Server process {stage} failed for child {this.ChildId} ({error.GetType().Name}).");
        if (this.failure.TrySetResult(safeError))
        {
            Trace.TraceError("Server process failure; stage: {0}, child: {1}.", stage, this.ChildId);
            _ = ObserveCompletionAsync(this.StopAsync(rollback: true), "failure cleanup", this.ChildId);
        }
    }

    private async Task StopCoreAsync(bool rollback)
    {
        await this.setup.Task.ConfigureAwait(false);
        List<Exception> errors = [];
        try
        {
            if (this.IsAlive)
            {
                bool signaled = false;
                if (!rollback)
                {
                    try
                    {
                        signaled = this.hooks.Signal?.Invoke() ?? this.signal?.TryTerminate() ?? false;
                    }
                    catch (Exception error)
                    {
                        errors.Add(this.CleanupError("graceful signal", error));
                    }
                }

                if (signaled)
                {
                    try
                    {
                        await this.exit.WaitAsync(this.hooks.GraceTimeout).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                    }
                    catch (Exception error)
                    {
                        errors.Add(this.CleanupError("graceful exit", error));
                    }
                }

                if (this.IsAlive)
                {
                    this.Kill(errors);
                }

                try
                {
                    await this.exit.WaitAsync(this.hooks.ExitTimeout).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    errors.Add(this.CleanupError("exit confirmation", error));
                }
            }
            else if (this.started)
            {
                try
                {
                    await this.exit.WaitAsync(this.hooks.ExitTimeout).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    errors.Add(this.CleanupError("exit confirmation", error));
                }
            }
        }
        catch (Exception error)
        {
            errors.Add(this.CleanupError("termination", error));
        }
        finally
        {
            Task pipes = Task.WhenAll(this.stdout, this.stderr);
            try
            {
                await pipes.WaitAsync(this.hooks.PipeTimeout).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                errors.Add(this.CleanupError("pipe drain", error));
                Trace.TraceWarning("Server process pipe cleanup incomplete; child: {0}.", this.ChildId);
            }

            this.Cleanup(this.readCancellation.Cancel, "reader cancellation", errors);
            CloseReader(this.stdoutReader, errors);
            CloseReader(this.stderrReader, errors);
            _ = ObserveCompletionAsync(pipes, "pipe completion", this.ChildId);
            this.Cleanup(this.exitCancellation.Cancel, "exit cancellation", errors);
            await ObserveCompletionAsync(this.exit, "exit completion", this.ChildId).ConfigureAwait(false);
            this.Cleanup(() => this.signal?.Dispose(), "signal disposal", errors);
            lock (this.processLock)
            {
                this.disposed = 1;
                this.Cleanup(this.process.Dispose, "handle disposal", errors);
            }

            this.Cleanup(this.readCancellation.Dispose, "reader token disposal", errors);
            this.Cleanup(this.exitCancellation.Dispose, "exit token disposal", errors);
            try
            {
                await this.output.CompleteAsync(this.hooks.DispatchTimeout).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                errors.Add(this.CleanupError("output completion", error));
            }
        }

        if (this.failure.Task.IsCompletedSuccessfully)
        {
            errors.Add(this.failure.Task.Result);
        }

        if (errors.Count == 1)
        {
            throw errors[0];
        }

        if (errors.Count > 1)
        {
            throw new AggregateException("Server process cleanup failed.", errors);
        }
    }

    private void Kill(List<Exception> errors)
    {
        try
        {
            this.hooks.BeforeKill?.Invoke(true);
            this.process.Kill(entireProcessTree: true);
            return;
        }
        catch (Exception error)
        {
            if (!this.IsAlive && error is InvalidOperationException or Win32Exception)
            {
                return;
            }

            errors.Add(this.CleanupError("tree termination", error));
        }

        // A partial tree failure must not prevent a separate attempt to stop the retained root.
        if (!this.IsAlive)
        {
            return;
        }

        try
        {
            this.hooks.BeforeKill?.Invoke(false);
            this.process.Kill();
        }
        catch (Exception error)
        {
            if (this.IsAlive)
            {
                errors.Add(this.CleanupError("root termination", error));
            }
        }
    }

    private IOException CleanupError(string stage, Exception error)
        => new($"Server process cleanup failed at {stage} for child {this.ChildId}.", error);

    private void Cleanup(Action action, string stage, List<Exception> errors)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            errors.Add(this.CleanupError(stage, error));
        }
    }
}