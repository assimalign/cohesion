using System;
using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Connections.Tcp.Internal;

internal sealed partial class ThreadedTcpConnection
{
    // WriteAsync sends directly from the caller's memory. Only GetMemory and a short
    // send need storage. A canceled wait leaves the unsent suffix ahead of later writes.
    [DebuggerDisplay("SocketWriter")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private sealed class SocketWriter : PipeWriter
    {
        private readonly ThreadedTcpConnection _connection;
        private byte[]? _staging;
        private int _written;
        private byte[]? _pending;
        private int _start;
        private int _end;
        private bool _cancelNext;
        private bool _completed;
        private TaskCompletionSource<FlushResult>? _flush;

        internal SocketWriter(ThreadedTcpConnection connection)
        {
            _connection = connection;
        }

        internal bool HasBuffer => _staging != null || _pending != null;
        internal bool NeedsWrite => _pending != null;
        public override bool CanGetUnflushedBytes => true;
        public override long UnflushedBytes => _written;

        public override void Advance(int bytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(bytes);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(bytes, (_staging?.Length ?? 0) - _written);
            _written += bytes;
        }

        public override Memory<byte> GetMemory(int sizeHint = 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
            ObjectDisposedException.ThrowIf(_completed, this);
            int size = checked(_written + Math.Max(1, sizeHint));
            if (_staging is null || _staging.Length < size)
            {
                byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(4096, size));
                _staging.AsSpan(0, _written).CopyTo(larger);
                ReleaseStaging();
                _staging = larger;
            }

            return _staging.AsMemory(_written);
        }

        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
            => WriteAsync(default, cancellationToken);

        public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_connection._gate)
            {
                if (_completed || _connection._owner == Owner.Stopped)
                {
                    return Failure();
                }

                if (_written > 0)
                {
                    SubmitStaging();
                }

                if (!source.IsEmpty)
                {
                    Submit(source.Span);
                }

                if (_connection._owner == Owner.Stopped)
                {
                    return Failure();
                }

                if (_cancelNext)
                {
                    _cancelNext = false;
                    return new(new FlushResult(isCanceled: true, isCompleted: false));
                }

                if (_pending == null)
                {
                    return default;
                }

                _flush ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                return new(_flush.Task.WaitAsync(cancellationToken));
            }
        }

        private ValueTask<FlushResult> Failure()
            => ValueTask.FromException<FlushResult>(_connection._error ?? new ConnectionAbortedException());

        private void SubmitStaging()
        {
            Submit(_staging.AsSpan(0, _written));
            _written = 0;
            ReleaseStaging();
        }

        private void ReleaseStaging()
        {
            if (_staging != null)
            {
                ArrayPool<byte>.Shared.Return(_staging, clearArray: true);
                _staging = null;
            }
        }

        private void Submit(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty || _connection._owner == Owner.Stopped)
            {
                return;
            }

            if (_pending == null)
            {
                bytes = bytes[Send(bytes)..];
                if (bytes.IsEmpty || _connection._owner == Owner.Stopped)
                {
                    return;
                }

                _pending = ArrayPool<byte>.Shared.Rent(bytes.Length);
                _connection._watcher.Wake();
            }
            else if (_pending.Length - _end < bytes.Length)
            {
                int remaining = _end - _start;
                byte[] larger = ArrayPool<byte>.Shared.Rent(checked(remaining + bytes.Length));
                _pending.AsSpan(_start, remaining).CopyTo(larger);
                ArrayPool<byte>.Shared.Return(_pending, clearArray: true);
                _pending = larger;
                _start = 0;
                _end = remaining;
            }

            bytes.CopyTo(_pending.AsSpan(_end));
            _end += bytes.Length;
        }

        private int Send(ReadOnlySpan<byte> bytes)
        {
            int sent = _connection.Socket.Send(bytes, SocketFlags.None, out SocketError error);
            if (error == SocketError.Success)
            {
                return sent;
            }

            if (error != SocketError.WouldBlock)
            {
                _connection.Fail(error, "sending");
            }

            return 0;
        }

        // One nonblocking send per selection keeps other sockets moving even on a large drain.
        internal void Resume()
        {
            int sent = Send(_pending.AsSpan(_start, _end - _start));
            if (_pending != null && (_start += sent) == _end)
            {
                ReturnPending();
                _flush?.TrySetResult(default);
                _flush = null;
                if (_completed)
                {
                    _connection.Stop(abort: false);
                }
            }
        }

        private void ReturnPending()
        {
            if (_pending != null)
            {
                ArrayPool<byte>.Shared.Return(_pending, clearArray: true);
                _pending = null;
                _start = _end = 0;
            }
        }

        internal void Stop()
        {
            ReturnPending();
            _flush?.TrySetException(_connection._error ?? new ConnectionAbortedException());
            _flush = null;
        }

        public override void CancelPendingFlush()
        {
            lock (_connection._gate)
            {
                if (_flush == null)
                {
                    _cancelNext = true;
                }
                else
                {
                    _flush.TrySetResult(new FlushResult(isCanceled: true, isCompleted: false));
                    _flush = null;
                }
            }
        }

        public override void Complete(Exception? exception = null)
        {
            lock (_connection._gate)
            {
                if (_completed)
                {
                    return;
                }

                _completed = true;
                if (exception is not null && _connection._owner != Owner.Stopped)
                {
                    // Like a completed output pipe, an error ends the connection without sending the rest.
                    TcpConnectionEventSource.Log.ConnectionError(_connection.Id, "sending", exception);
                    _connection.Stop(abort: true, exception);
                }

                SubmitStaging();
                if (_connection._owner != Owner.Stopped)
                {
                    _connection._state = ConnectionState.Closing;
                    if (_pending == null)
                    {
                        _connection.Stop(abort: false);
                    }
                }
            }
        }

        private sealed class DebugView
        {
            private readonly SocketWriter _writer;

            public DebugView(SocketWriter writer)
            {
                _writer = writer;
            }

            public long UnflushedBytes => _writer.UnflushedBytes;
        }
    }
}
