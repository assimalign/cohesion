using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// The one permit of a storage's write admission. A client that is running may take it before clients that wait,
/// a bounded number of times.
/// </summary>
/// <remarks>
/// Most holds are shorter than the time a waiting client needs to wake. A gate that gives every release to the
/// longest waiter leaves the permit unused while that client wakes, so that several writers get less done than one.
/// Here a release frees the permit and clients that run take it. The first waiter counts the releases that passed
/// it. After <see cref="_turn"/> of them, or once they took <see cref="_patience"/>, the release gives it the permit,
/// whether it has woken or not. Waiters keep their order among each other, so every waiter's turn comes after a
/// bounded number of holds.
/// </remarks>
[DebuggerDisplay("ApplyGate")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class ApplyGate
{
    // The state of a waiter. Queued: asleep. Woken: about to run. Arrived: runs and watches the permit.
    // Given: holds the permit. Only the monitor's owner leaves Queued and sets Given; the waiter itself arrives.
    private const int queued = 0, woken = 1, arrived = 2, given = 3;

    // Which clients that come go to sleep at once instead of watching the permit. A woken waiter needs a thread,
    // and with every thread of the pool in use one of those clients has to give up its own.
    private const int nobody = 0, one = 1, everybody = 2;

    // The end of a wait without a timeout, as a time of the stopwatch.
    internal const long Endless = long.MaxValue;

    private readonly Lock _sync = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private readonly int _watchers;
    private readonly long _patience;
    private readonly int _turn;
    private int _held;
    // The number of waiters. A client that queues publishes it before it looks at the permit, and a release frees
    // the permit before it looks here, so one of the two always sees the other.
    private int _waiting;
    private int _watching;
    private int _givesWay;
    private long _entered;
    private long _lastHold;

    /// <summary>
    /// Creates the gate of a storage. With one core nobody watches the permit, and every release gives it to the first waiter.
    /// </summary>
    internal ApplyGate()
        : this(Math.Min(2, Environment.ProcessorCount / 2), TimeSpan.FromMicroseconds(Environment.ProcessorCount == 1 ? 0 : 200), turn: 6)
    {
    }

    /// <summary>
    /// Creates a gate with limits of its own.
    /// </summary>
    /// <param name="watchers">The number of clients that may watch the permit while it is held, before they queue.</param>
    /// <param name="patience">The longest time a client watches the permit, and the longest time the holds may take that pass the first waiter.</param>
    /// <param name="turn">The number of releases that may pass the first waiter.</param>
    internal ApplyGate(int watchers, TimeSpan patience, int turn)
    {
        _watchers = watchers;
        _patience = Ticks(patience);
        _turn = turn;
    }

    // For tests: the clients in the line, and those that watch the permit without sleeping.
    internal int WaitingCount => Volatile.Read(ref _waiting);
    internal int WatchingCount => Volatile.Read(ref _watching);
    internal bool IsHeld => Volatile.Read(ref _held) != 0;

    /// <summary>
    /// Takes the permit if it is free, whoever waits for it.
    /// </summary>
    internal bool TryEnter()
    {
        if (!TryTake()) { return false; }
        Entered();
        return true;
    }

    /// <summary>
    /// Takes the permit, waiting for it on the caller's thread.
    /// </summary>
    /// <param name="timeout">The longest wait. <see cref="Timeout.InfiniteTimeSpan"/> waits without an end, and zero does not wait.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>True when the caller holds the permit, false when the time was over first.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative or too long.</exception>
    /// <exception cref="OperationCanceledException">The wait was canceled before a release gave the caller the permit.</exception>
    internal bool Wait(TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, Timeout.InfiniteTimeSpan);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, TimeSpan.FromMilliseconds(int.MaxValue));
        cancellationToken.ThrowIfCancellationRequested();
        if (TryEnter()) { return true; }
        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan) { return false; }
        long end = timeout == Timeout.InfiniteTimeSpan ? Endless : Stopwatch.GetTimestamp() + Ticks(timeout);
        if (!Watch(null, end, cancellationToken))
        {
            var waiter = new Waiter();
            while (Enqueue(waiter))
            {
                TimeSpan left = end == Endless ? timeout : TimeSpan.FromSeconds(Math.Max(0, end - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);
                try
                {
                    if (!waiter.Wake.Task.Wait(left, cancellationToken))
                    {
                        if (Withdraw(waiter)) { return false; }
                        break;
                    }
                }
                catch (Exception exception)
                {
                    // An interrupted thread as well as a canceled wait: a waiter that stayed in the line would get the permit and keep it.
                    if (GivesUp(waiter, exception)) { throw; }
                    break;
                }

                if (Arrive(waiter, end, cancellationToken)) { break; }
            }
        }

        Entered();
        return true;
    }

    /// <summary>
    /// Takes the permit. A client that finds it held watches it for a moment on the caller's thread before it sleeps.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>A task that completes when the caller holds the permit.</returns>
    /// <exception cref="OperationCanceledException">The wait was canceled before a release gave the caller the permit.</exception>
    internal Task WaitAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) { return Task.FromCanceled(cancellationToken); }
        if (TryEnter()) { return Task.CompletedTask; }
        if (!Watch(null, Endless, cancellationToken)) { return WaitQueuedAsync(cancellationToken); }
        Entered();
        return Task.CompletedTask;
    }

    private async Task WaitQueuedAsync(CancellationToken cancellationToken)
    {
        var waiter = new Waiter();
        while (Enqueue(waiter))
        {
            try
            {
                await waiter.Wake.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // Any exception, because a waiter that stayed in the line would get the permit and keep it.
                bool givesUp = GivesUp(waiter, exception);
                // The thread that canceled runs this. It may hold the permit or a lock that the caller needs next.
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                if (givesUp) { throw; }
                break;
            }

            if (Arrive(waiter, Endless, cancellationToken)) { break; }
        }

        Entered();
    }

    /// <summary>
    /// Gives the permit to the first waiter when it has its turn, and frees it otherwise. Only the holder calls it.
    /// </summary>
    internal void Release()
    {
        Debug.Assert(IsHeld, "Only the holder of the permit releases it.");
        long now = Stopwatch.GetTimestamp();
        Volatile.Write(ref _lastHold, now - _entered);
        TaskCompletionSource? wake = null;
        if (Volatile.Read(ref _waiting) == 0)
        {
            Interlocked.Exchange(ref _held, 0);
            if (Volatile.Read(ref _waiting) == 0) { return; }
            lock (_sync) { wake = WakeFirst(); }
        }
        else
        {
            lock (_sync)
            {
                var first = _waiters.First?.Value;
                if (first is null)
                {
                    Interlocked.Exchange(ref _held, 0);
                }
                else if (HasTurn(first, now))
                {
                    if (first.State == queued) { wake = first.Wake; }
                    if (first.State != arrived) { Volatile.Write(ref _givesWay, everybody); }
                    Remove(first);
                    Volatile.Write(ref first.State, given);
                }
                else
                {
                    // Halfway to its turn the first waiter is woken, so that it runs when the permit becomes its
                    // own. With nobody at the gate the permit would stay unused until the next client comes.
                    if (first.Passed > _turn / 2 || now - first.Since >= _patience / 2 || Volatile.Read(ref _watching) == 0) { wake = WakeFirst(); }
                    Interlocked.Exchange(ref _held, 0);
                }
            }
        }

        wake?.SetResult();
    }

    // Counts a release that found the waiter first in line, and tells whether the permit is now its own.
    private bool HasTurn(Waiter first, long now)
    {
        if (first.Passed++ == 0) { first.Since = _entered; }
        return first.Passed > _turn || now - first.Since >= _patience;
    }

    // Under the monitor. The caller completes the task after it leaves, because that can run other code.
    private TaskCompletionSource? WakeFirst()
    {
        if (_waiters.First?.Value is not { State: queued } first) { return null; }
        first.State = woken;
        Volatile.Write(ref _givesWay, one);
        return first.Wake;
    }

    private static long Ticks(TimeSpan time) => (long)(time.TotalSeconds * Stopwatch.Frequency);

    private bool TryTake() => Volatile.Read(ref _held) == 0 && Interlocked.CompareExchange(ref _held, 1, 0) == 0;

    private void Entered()
    {
        if (Volatile.Read(ref _givesWay) == everybody) { Volatile.Write(ref _givesWay, nobody); }
        _entered = Stopwatch.GetTimestamp();
    }

    private void Remove(Waiter waiter)
    {
        _waiters.Remove(waiter.Node);
        Volatile.Write(ref _waiting, _waiters.Count);
    }

    // Puts a waiter at the end of the line, or keeps the place it has. False when the caller holds the permit.
    internal bool Enqueue(Waiter waiter)
    {
        lock (_sync)
        {
            if (waiter.State == given) { return false; }
            waiter.Wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (waiter.Node.List is null) { _waiters.AddLast(waiter.Node); }
            waiter.State = queued;
            Interlocked.Exchange(ref _waiting, _waiters.Count);
            if (!TryTake()) { return true; }
            Remove(waiter);
            return false;
        }
    }

    // A woken waiter looks for the permit, at most until the end of its wait. True when it holds it.
    internal bool Arrive(Waiter waiter, long end, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref waiter.State, arrived, woken) == given) { return true; }
        Interlocked.CompareExchange(ref _givesWay, nobody, one);
        if (!TryTake() && !Watch(waiter, end, cancellationToken)) { return false; }
        if (Volatile.Read(ref waiter.State) == given) { return true; }
        lock (_sync) { Remove(waiter); }
        return true;
    }

    // Takes a waiter that gave up out of the line. False when a release gave it the permit first.
    internal bool Withdraw(Waiter waiter)
    {
        TaskCompletionSource? wake = null;
        lock (_sync)
        {
            if (waiter.State == given) { return false; }
            Remove(waiter);
            // The release that woke this waiter left the permit for it. Its wake-up passes on.
            if (!IsHeld) { wake = WakeFirst(); }
        }
        wake?.SetResult();
        return true;
    }

    // Ends a wait that an exception cut short. False when a cancellation came after a release gave the waiter the permit:
    // the wait succeeds then.
    internal bool GivesUp(Waiter waiter, Exception exception)
    {
        if (Withdraw(waiter)) { return true; }
        if (exception is OperationCanceledException) { return false; }
        Entered();
        Release();
        return true;
    }

    // Watches the permit without sleeping. True when the caller holds it. A waiter that was woken may always watch, a
    // client that comes only beside few others. After a long hold nobody does, because the next one may be as long.
    private bool Watch(Waiter? waiter, long end, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _lastHold) > _patience) { return false; }
        try
        {
            if (Interlocked.Increment(ref _watching) > _watchers && waiter is null) { return false; }
            if (waiter is null && GivesWay()) { return false; }
            long until = Math.Min(end, Stopwatch.GetTimestamp() + _patience);
            int pause = 4;
            do
            {
                Thread.SpinWait(pause);
                if ((waiter is not null && Volatile.Read(ref waiter.State) == given) || TryTake()) { return true; }
                if (pause < 16) { pause <<= 1; }
            }
            while (Stopwatch.GetTimestamp() < until && !cancellationToken.IsCancellationRequested && (waiter is not null || Volatile.Read(ref _givesWay) != everybody));
            return false;
        }
        finally { Interlocked.Decrement(ref _watching); }
    }

    // Whether a client that comes has to leave its thread to a waiter that needs one.
    private bool GivesWay() => Volatile.Read(ref _givesWay) switch
    {
        nobody => false,
        one => Interlocked.CompareExchange(ref _givesWay, nobody, one) == one,
        _ => true,
    };

    [DebuggerDisplay("Waiter")]
    [DebuggerTypeProxy(typeof(DebugView))]
    internal sealed class Waiter
    {
        internal readonly LinkedListNode<Waiter> Node;
        internal TaskCompletionSource Wake = null!;
        internal int State;
        internal int Passed;
        internal long Since;

        internal Waiter() => Node = new LinkedListNode<Waiter>(this);

        private sealed class DebugView
        {
            public DebugView(Waiter waiter) { }
        }
    }

    private sealed class DebugView
    {
        public DebugView(ApplyGate gate) { }
    }
}
