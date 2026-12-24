using LLamaServerClient.Transport;

namespace LLamaServerClient.Server;

/// <summary>
/// Coordinates private construction and publication without launching a native server.
/// </summary>
internal sealed class ServerLifetimeTestHooks
{
    internal Func<Uri, RestClient>? CreateClient { get; init; }
    internal SseTiming? Timing { get; init; }
    internal Action<LLamaServer>? Constructed { get; init; }
    internal Action<LLamaServer>? BeforePublication { get; init; }
}