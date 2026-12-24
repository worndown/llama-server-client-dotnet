using System.Diagnostics;

namespace LLamaServerClient.Server.Process;

/// <summary>
/// Allows offline tests to inject setup, read and termination failures without exposing the child.
/// </summary>
internal sealed class ServerProcessTestHooks
{
    internal Action<OwnedServerProcess>? Created { get; init; }
    internal Action<ProcessStartInfo>? ConfigureStartInfo { get; init; }
    internal Action<int>? AfterStart { get; init; }
    internal Func<StreamReader, Memory<char>, CancellationToken, ValueTask<int>>? Read { get; init; }
    internal Action<bool>? BeforeKill { get; init; }
    internal Func<bool>? Signal { get; init; }
    internal TimeSpan GraceTimeout { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan ExitTimeout { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan PipeTimeout { get; init; } = TimeSpan.FromSeconds(2);
    internal TimeSpan DispatchTimeout { get; init; } = TimeSpan.FromSeconds(2);
}