namespace LLamaServerClient.Server;

/// <summary>
/// Configures the clock, deadlines, and delays used for SSE recovery.
/// </summary>
internal sealed class SseTiming
{
    /// <summary>
    /// The clock used for deadlines, retry delays, and healthy-session timing.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// The deadline for reconnecting and reconciling model states.
    /// </summary>
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The deadline for each loaded-model property refresh.
    /// </summary>
    public TimeSpan RefreshTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The healthy session duration required to reset the retry count.
    /// </summary>
    public TimeSpan HealthyPeriod { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The delay before each recovery attempt; the count limits retries.
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
    [
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4)
    ];
}