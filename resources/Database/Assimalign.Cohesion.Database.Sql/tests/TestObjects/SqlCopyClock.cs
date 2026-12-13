using System;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.Tests;

// One COPY runs at a time on a server session. Count each distinct wait so tests can
// withhold credit until the server has reached the limit, independent of scheduling.
internal sealed class SqlCopyClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _windows = new(0);
    private TimeSpan _now;
    private Deadline? _deadline;

    internal Task WaitForWindowAsync(CancellationToken cancellationToken) => _windows.WaitAsync(cancellationToken);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            if (_deadline is not null || period != Timeout.InfiniteTimeSpan)
            {
                throw new InvalidOperationException("Expected one live, one-shot COPY deadline.");
            }
            _deadline = new Deadline(this, _now + dueTime, callback, state);
            _windows.Release();
            return _deadline;
        }
    }

    internal void Advance(TimeSpan amount)
    {
        Deadline? expired;
        lock (_gate)
        {
            _now += amount;
            if (_deadline is null || _deadline.Due > _now) { return; }
            expired = _deadline;
            _deadline = null;
        }
        expired.Fire();
    }

    private sealed class Deadline : ITimer
    {
        private readonly SqlCopyClock _clock;
        private readonly TimerCallback _callback;
        private readonly object? _state;

        internal Deadline(SqlCopyClock clock, TimeSpan due, TimerCallback callback, object? state)
        {
            _clock = clock;
            Due = due;
            _callback = callback;
            _state = state;
        }

        internal TimeSpan Due { get; }
        internal void Fire() => _callback(_state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose()
        {
            lock (_clock._gate)
            {
                if (_clock._deadline == this) { _clock._deadline = null; }
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }
}
