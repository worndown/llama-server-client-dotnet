namespace LLamaServerClient;

/// <summary>
/// Internal clock and deadlines for deterministic recovery tests.
/// </summary>
internal sealed class SseTiming
{
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan RefreshTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan HealthyPeriod { get; init; } = TimeSpan.FromSeconds(30);
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
    [
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4)
    ];
}
