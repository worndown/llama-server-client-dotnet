using LLamaServerClient.Server.Process;
using LLamaServerClient.Transport;

namespace LLamaServerClient.Server.Launch;

/// <summary>
/// Supplies controlled process, transport and timing boundaries without changing public startup settings.
/// </summary>
internal sealed class ServerStartupTestHooks
{
    internal Func<ServerLaunchSpec, Task<IServerProcess>>? CreateProcess { get; init; }
    internal Func<ServerLaunchSpec, IServerProcess, RestClient>? CreateClient { get; init; }
    internal Action<ServerLaunchSpec>? CheckBind { get; init; }
    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    internal SseTiming? EventTiming { get; init; }
    internal Action<LLamaServer>? BeforePublication { get; init; }
}