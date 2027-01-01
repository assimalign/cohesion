using System;
using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Assimalign.Cohesion.Connections.Tcp.Internal;

internal sealed partial class ThreadedTcpConnection
{
    // GetResult takes the snapshot. Read-ahead can extend the buffer between the
    // notification and the consumer running, without allocating another operation.
    [DebuggerDisplay("SocketReader")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private sealed class SocketReader : PipeReader, IValueTaskSource<ReadResult>
    {
        private readonly ThreadedTcpConnection _connection;
        private readonly long _limit;
        private ManualResetValueTaskSourceCore<bool> _ready;
        private CancellationTokenRegistration _registration;
        private CancellationToken _token;
        private bool _canceled;
        private bool _completed;
        private Exception? _failure;
        private bool _paused;
        private int _deliveryThread;
        private byte _handoffs;
        private long _asked;
        private ReplyWaits _waits;
        private byte[]? _buffer;
        private byte[]? _borrowed;
        private ReadOnlySequence<byte> _view;
        private int _start;
        private int _end;
        private int _examined;

        internal SocketReader(ThreadedTcpConnection connection, long? limit)
        {
            _connection = connection;
            _limit = limit is > 0 ? limit.Value : long.MaxValue;
        }

        internal ReplyWaits Waits => _waits;
        internal bool HasBuffer => _buffer is not null;

        internal bool HasEmptyBuffer => _end == 0 && _borrowed == null && _buffer != null;
        internal bool CanReceive => !_paused && (!_completed || _connection._state == ConnectionState.Open);
        internal bool Waiting { get; private set; }

        private bool Available => _end > _examined || _canceled || _completed || _connection._owner == Owner.Stopped;

        public override bool TryRead(out ReadResult result)
        {
            lock (_connection._gate)
            {
                if (Available)
                {
                    result = Snapshot();
                    return true;
                }

                result = default;
                return false;
            }
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            ThreadedTcpConnection connection = _connection;
            lock (connection._gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Available)
                {
                    return new(Snapshot());
                }

                if (!connection._client)
                {
                    return Wait(cancellationToken);
                }

                _asked = Stopwatch.GetTimestamp();
                if (!TryStartPoll())
                {
                    return Wait(cancellationToken);
                }

                connection._lastActivity = Environment.TickCount64;
                connection._owner = Owner.Caller;
                connection._polling = true;
            }

            bool readable;
            try
            {
                readable = connection.Poll(1000);
            }
            finally
            {
                Interlocked.Decrement(ref _pollingClients);
            }

            lock (connection._gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (readable && !Available)
                {
                    Receive();
                }

                if (Available)
                {
                    _waits.Add(Stopwatch.GetTimestamp() - _asked);
                    return new(Snapshot());
                }

                return Wait(cancellationToken);
            }
        }

        private bool TryStartPoll()
        {
            // A reply that takes longer would only hold the caller's thread for the whole poll.
            if (!_waits.AreShort || ConnectionWorker.IsServing)
            {
                return false;
            }

            if (Interlocked.Increment(ref _pollingClients) <= maxPollingClients)
            {
                return true;
            }

            Interlocked.Decrement(ref _pollingClients);
            return false;
        }

        private ValueTask<ReadResult> Wait(CancellationToken token)
        {
            _ready.Reset();
            Waiting = true;
            _token = token;
            if (_connection._client)
            {
                // A read that did not poll leaves the socket with the watcher, which looks at it already.
                if (_connection._owner != Owner.Watcher)
                {
                    _connection._owner = Owner.Watcher;
                    _connection._watcher.Wake();
                }
            }
            else if (_connection._owner == Owner.Worker && _deliveryThread != 0)
            {
                // Each bit records whether the application left the thread that
                // delivered the previous read before asking for the next one.
                int changed = _deliveryThread == Environment.CurrentManagedThreadId ? 0 : 1;
                _handoffs = unchecked((byte)((_handoffs << 1) | changed));
            }
            else
            {
                _handoffs = 0;
            }

            _registration = token.UnsafeRegister(static (state, canceled) =>
            {
                SocketReader reader = (SocketReader)state!;
                lock (reader._connection._gate)
                {
                    if (reader._token == canceled)
                    {
                        reader.SignalAsync();
                    }
                }
            }, this);

            return new(this, _ready.Version);
        }

        // Keep the poller, even under contention. Only defer a continuation
        // when at least two of the last eight reads involved a handoff.
        internal bool ClaimInline()
        {
            if (_handoffs != 0 && BitOperations.PopCount(_handoffs) >= 2 && ConnectionWorker.IsCrowded)
            {
                SignalAsync();
                return false;
            }

            return Claim();
        }

        // Exactly one of readiness, closure and cancellation may take a pending operation.
        private bool Claim()
        {
            if (!Waiting)
            {
                return false;
            }

            Waiting = false;
            _registration.Unregister();
            return true;
        }

        internal void SignalAsync()
        {
            if (Claim())
            {
                _ready.RunContinuationsAsynchronously = true;
                if (_token.IsCancellationRequested)
                {
                    _ready.SetException(new OperationCanceledException(_token));
                }
                else if (_end == _start && _connection._error is { } error)
                {
                    _ready.SetException(error);
                }
                else
                {
                    _ready.SetResult(true);
                }
            }
        }

        internal void Resume()
        {
            _ready.RunContinuationsAsynchronously = false;
            _ready.SetResult(true);
        }

        ReadResult IValueTaskSource<ReadResult>.GetResult(short token)
        {
            _ready.GetResult(token);
            lock (_connection._gate)
            {
                if (!_connection._client)
                {
                    _deliveryThread = Environment.CurrentManagedThreadId;
                }

                return Snapshot();
            }
        }

        ValueTaskSourceStatus IValueTaskSource<ReadResult>.GetStatus(short token) => _ready.GetStatus(token);

        void IValueTaskSource<ReadResult>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _ready.OnCompleted(continuation, state, token, flags);

        private ReadResult Snapshot()
        {
            if (_canceled)
            {
                _canceled = false;
                return new(default, isCanceled: true, isCompleted: false);
            }

            if (_end == _start && _connection._error is { } failure)
            {
                throw failure;
            }

            _borrowed = _buffer;
            _view = new ReadOnlySequence<byte>(_buffer.AsMemory(_start, _end - _start));
            return new(_view, isCanceled: false, isCompleted: _completed || _connection._owner == Owner.Stopped);
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            lock (_connection._gate)
            {
                int offset = (int)_view.Slice(0, consumed).Length;
                _examined = _start + (int)_view.Slice(0, examined).Length;
                _start += offset;
                _view = default;
                if (_borrowed != null && _borrowed != _buffer)
                {
                    ArrayPool<byte>.Shared.Return(_borrowed, clearArray: true);
                }

                _borrowed = null;
                if (_start == _end)
                {
                    _start = _examined = _end = 0;
                    if (_connection._owner is Owner.Watcher or Owner.Stopped)
                    {
                        Trim();
                    }
                }

                // Like a pipe, receive again when half of the limit is free. Each small piece that a
                // slow consumer takes from a full buffer would otherwise wake the watcher.
                if (_paused && _end - _examined <= _limit / 2)
                {
                    _paused = false;
                    TcpConnectionEventSource.Log.ConnectionResumed(_connection.Id);
                    _connection._watcher.Wake();
                }
            }
        }

        public override void CancelPendingRead()
        {
            lock (_connection._gate)
            {
                _canceled = true;
                SignalAsync();
            }
        }

        public override void Complete(Exception? exception = null)
        {
            lock (_connection._gate)
            {
                _completed = true;
                _failure ??= exception;
                SignalAsync();
                if (_paused)
                {
                    // The bytes that wait in the socket now end the connection.
                    _paused = false;
                    TcpConnectionEventSource.Log.ConnectionResumed(_connection.Id);
                    _connection._watcher.Wake();
                }

                if (_borrowed == null)
                {
                    _start = _examined = _end = 0;
                    Trim();
                }
            }
        }

        internal void Trim()
        {
            if (HasEmptyBuffer)
            {
                ArrayPool<byte>.Shared.Return(_buffer!, clearArray: true);
                _buffer = null;
            }
        }

        internal bool Receive()
        {
            if (_completed)
            {
                // Like a completed input pipe, the next receive ends this connection.
                if (_failure is { } failure)
                {
                    TcpConnectionEventSource.Log.ConnectionError(_connection.Id, "receiving", failure);
                }

                _connection.Stop(abort: true, _failure);
                return false;
            }

            EnsureSpace();
            int size = (int)Math.Min(_buffer!.Length - _end, _limit - (_end - _examined));
            int count = _connection.Socket.Receive(_buffer.AsSpan(_end, size), SocketFlags.None, out SocketError error);
            if (error != SocketError.Success)
            {
                if (error != SocketError.WouldBlock)
                {
                    _connection.Fail(error, "receiving");
                }

                return false;
            }

            if (count == 0)
            {
                TcpConnectionEventSource.Log.ConnectionFinished(_connection.Id);
                _completed = true;
                if (_connection._state == ConnectionState.Open)
                {
                    _connection.Stop(abort: true);
                }
                else
                {
                    SignalAsync();
                }

                return false;
            }

            _connection._lastActivity = Environment.TickCount64;
            _end += count;
            if (Waiting && _connection._client)
            {
                _waits.Add(Stopwatch.GetTimestamp() - _asked);
            }

            if (_end - _examined >= _limit)
            {
                _paused = true;
                TcpConnectionEventSource.Log.ConnectionPaused(_connection.Id);
            }

            return true;
        }

        private void EnsureSpace()
        {
            if (_buffer is null)
            {
                _buffer = ArrayPool<byte>.Shared.Rent(4096);
            }
            else if (_end == _buffer.Length)
            {
                // The consumer can still be looking at the previous snapshot. Its positions
                // stay valid through AdvanceTo, even if read-ahead needs a larger array.
                byte[] old = _buffer;
                int remaining = _end - _start;
                if (old == _borrowed || remaining > old.Length / 2)
                {
                    _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(4096, checked(remaining * 2)));
                }

                old.AsSpan(_start, remaining).CopyTo(_buffer);
                if (old != _buffer && old != _borrowed)
                {
                    ArrayPool<byte>.Shared.Return(old, clearArray: true);
                }

                _end = remaining;
                _examined -= _start;
                _start = 0;
            }
        }

        private sealed class DebugView
        {
            public DebugView(SocketReader reader)
            {
            }
        }
    }
}
