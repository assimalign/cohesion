using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class ReadinessTimeProvider : TimeProvider
{
    private readonly Channel<ReadinessTimer> _timers = Channel.CreateUnbounded<ReadinessTimer>();
    private long _timestamp;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ReadinessTimer(callback, state, dueTime);
        _timers.Writer.TryWrite(timer);
        return timer;
    }

    internal Task<ReadinessTimer> NextTimerAsync()
        => _timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    internal async Task<TimeSpan> AdvanceToNextTimerAsync()
    {
        var timer = await NextTimerAsync();
        Interlocked.Add(ref _timestamp, timer.Delay.Ticks);
        timer.Fire();
        return timer.Delay;
    }

    internal sealed class ReadinessTimer : ITimer
    {
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private readonly TimeSpan _delay;

        internal ReadinessTimer(TimerCallback callback, object? state, TimeSpan delay)
        {
            _callback = callback;
            _state = state;
            _delay = delay;
        }

        internal TimeSpan Delay => _delay;

        internal void Fire() => _callback(_state);

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
