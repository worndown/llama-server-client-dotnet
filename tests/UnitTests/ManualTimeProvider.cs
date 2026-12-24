namespace UnitTests;

internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly Lock sync = new();
    private readonly List<ManualTimer> timers = [];
    private long ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public int ActiveTimers
    {
        get
        {
            lock (this.sync)
            {
                return this.timers.Count(timer => timer.Due is not null);
            }
        }
    }

    public TimeSpan? NextDelay
    {
        get
        {
            lock (this.sync)
            {
                long? next = this.timers.Where(timer => timer.Due is not null).Select(timer => timer.Due).Min();
                return next is { } value ? TimeSpan.FromTicks(value - this.ticks) : null;
            }
        }
    }

    public override long GetTimestamp()
    {
        lock (this.sync)
        {
            return this.ticks;
        }
    }

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(this.GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (this.sync)
        {
            ManualTimer timer = new(this, callback, state);
            this.timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }
    }

    public void Advance(TimeSpan elapsed)
    {
        List<ManualTimer> due;
        lock (this.sync)
        {
            this.ticks += elapsed.Ticks;
            due = this.timers.Where(timer => timer.Due <= this.ticks).ToList();
            foreach (ManualTimer timer in due)
            {
                timer.Due = timer.Period == Timeout.InfiniteTimeSpan ? null : this.ticks + timer.Period.Ticks;
            }
        }

        foreach (ManualTimer timer in due)
        {
            timer.Callback(timer.State);
        }
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;
        public object? State { get; } = state;
        public long? Due { get; set; }
        public TimeSpan Period { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.sync)
            {
                this.Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner.ticks + dueTime.Ticks;
                this.Period = period;
                return true;
            }
        }

        public void Dispose()
        {
            lock (owner.sync)
            {
                owner.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            this.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}