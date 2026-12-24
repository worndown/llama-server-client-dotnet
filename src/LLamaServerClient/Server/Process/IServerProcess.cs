namespace LLamaServerClient.Server.Process;

/// <summary>
/// Exposes retained lifecycle signals without exposing an operating-system process handle.
/// </summary>
internal interface IServerProcess
{
    int ChildId { get; }
    Task<int> Exit { get; }
    Task<Exception> Failure { get; }
    bool IsAlive { get; }
    bool IsStopping { get; }
    int? ExitCode => this.Exit.IsCompletedSuccessfully ? this.Exit.Result : null;
    Task StopAsync(bool rollback = false);
}