using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Connections.Tcp.Internal;

/// <summary>
/// Direct, nonblocking socket I/O. The watcher holds a socket reference from registration to
/// removal, and the one possible poller holds another while outside the gate.
/// </summary>
[DebuggerDisplay("ThreadedTcpConnection {Id,nq}")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed partial class ThreadedTcpConnection : DuplexConnection
{
    private const int idleMilliseconds = 100;
    private const int maxWorkers = 256;
    private const int maxPollingClients = 64;
    private static int _pollingClients;

    private readonly Lock _gate = new();
    private readonly SocketWatcher _watcher;
    private readonly bool _client;
    private readonly SocketReader _input;
    private readonly SocketWriter _output;
    private readonly CancellationTokenSource _closed = new();
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeSpan _closeTimeout;
    private volatile ConnectionState _state = ConnectionState.Open;
    private long _lastActivity = Environment.TickCount64;
    private volatile Owner _owner;
    private bool _polling;
    private bool _assigned;
    private bool _requested;
    private bool _detached;
    private Exception? _error;

    private enum Owner { Watcher, Worker, Caller, Stopped }

    internal ThreadedTcpConnection(Socket socket, bool isClient, long? maxReadBufferSize,
        ListenerId listenerId, TimeSpan? closeTimeout = null)
    {
        Socket = socket;
        socket.Blocking = false;
        LocalEndPoint = socket.LocalEndPoint;
        RemoteEndPoint = socket.RemoteEndPoint;
        ConnectionProtocol protocol = SocketConnectionProtocol.FromAddressFamily(socket.AddressFamily);
        Capabilities = new ConnectionCapabilities(protocol, ConnectionDelivery.Stream, true, true, false, ConnectionSecurity.None);
        _client = isClient;
        _owner = isClient ? Owner.Caller : Owner.Watcher;
        _closeTimeout = closeTimeout ?? TcpConnectionSettings.DefaultCloseTimeout;
        _input = new SocketReader(this, maxReadBufferSize);
        _output = new SocketWriter(this);
        _watcher = SocketWatcher.Reserve();
        TcpConnectionEventSource.Log.ConnectionOpened(Id, listenerId, protocol, LocalEndPoint, RemoteEndPoint);
        _watcher.Register(this);
    }

    public override ConnectionId Id { get; } = ConnectionId.New();
    public override EndPoint? LocalEndPoint { get; }
    public override EndPoint? RemoteEndPoint { get; }
    public override ConnectionCapabilities Capabilities { get; }
    public override PipeReader Input => _input;
    public override PipeWriter Output => _output;
    public override ConnectionState State => _state;
    public override CancellationToken ConnectionClosed => _closed.Token;

    internal Socket Socket { get; }
    internal static int ThreadLimit { get; set; } = maxWorkers;
    internal static int PollingClients => Volatile.Read(ref _pollingClients);
    internal bool HasWorker { get { lock (_gate) { return _owner == Owner.Worker; } } }
    internal ReplyWaits ReplyWaits { get { lock (_gate) { return _input.Waits; } } }
    internal bool HasBuffer { get { lock (_gate) { return _input.HasBuffer || _output.HasBuffer; } } }

    public override void Abort(Exception? reason = null)
    {
        lock (_gate)
        {
            Stop(abort: true, reason);
        }

        SignalClosed();
    }

    public override async ValueTask DisposeAsync()
    {
        _output.Complete();
        _input.Complete();
        if (!_released.Task.IsCompleted)
        {
            try
            {
                await _released.Task.WaitAsync(_closeTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Abort();
                await _released.Task.ConfigureAwait(false);
            }
        }

        SignalClosed();
        lock (_gate)
        {
            if (_state == ConnectionState.Closing)
            {
                _state = ConnectionState.Closed;
            }
        }
    }

    // Called under the gate. Shutdown interrupts Poll, but closing a descriptor in Select would
    // let its number be reused by an unrelated socket before the watcher examines the result.
    private void Stop(bool abort, Exception? reason = null)
    {
        if (_owner == Owner.Stopped)
        {
            return;
        }

        _owner = Owner.Stopped;
        _error = reason;
        _state = abort ? ConnectionState.Aborted : ConnectionState.Closing;
        try
        {
            Socket.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
            // The peer may already have reset the connection.
        }

        _output.Stop();
        _input.SignalAsync();
        TcpConnectionEventSource.Log.ConnectionClosed(Id);
        _watcher.Wake();
        ThreadPool.UnsafeQueueUserWorkItem(static connection => connection.SignalClosed(), this, preferLocal: false);
    }

    private void SignalClosed()
    {
        try
        {
            _closed.Cancel();
        }
        catch (AggregateException)
        {
            // A failing application callback cannot prevent shutdown.
        }
    }

    private void ReleaseIfUnused()
    {
        if (_detached && !_polling)
        {
            Socket.Dispose();
            _released.SetResult();
        }
    }

    private void Fail(SocketError error, string operation)
    {
        SocketException failure = new((int)error);
        if (SocketHelper.IsConnectionResetError(error))
        {
            TcpConnectionEventSource.Log.ConnectionReset(Id);
            Stop(abort: true, new ConnectionResetException(failure.Message, failure));
        }
        else
        {
            TcpConnectionEventSource.Log.ConnectionError(Id, operation, failure);
            Stop(abort: true, failure);
        }
    }

    // The watcher reads the interest of a connection without the gate, which a busy connection holds often.
    // Whoever adds an interest calls Wake after the change, and the phase of the watcher orders the two.
    internal bool Watch(long now, List<Socket> read, List<Socket> write, ref int timeout)
    {
        if (_owner == Owner.Stopped)
        {
            lock (_gate)
            {
                _detached = true;
                ReleaseIfUnused();
            }

            return false;
        }

        // A quiet connection gives its socket and its buffer back. A client that takes its socket from the
        // watcher wakes nobody: the wait in progress still covers the socket and reports the peer's end.
        if (_owner != Owner.Watcher || _input.HasEmptyBuffer)
        {
            int remaining = idleMilliseconds - (int)Math.Min(idleMilliseconds, now - Volatile.Read(ref _lastActivity));
            if (remaining == 0)
            {
                Park(now);
                remaining = idleMilliseconds;
            }

            timeout = Math.Min(timeout, remaining * 1000);
        }

        if (_owner == Owner.Watcher && _input.CanReceive)
        {
            read.Add(Socket);
        }

        if (_output.NeedsWrite)
        {
            write.Add(Socket);
        }

        return true;
    }

    // The watcher takes a quiet socket, also from a worker whose statement runs long, so that it sees the peer's end.
    private void Park(long now)
    {
        if (!_gate.TryEnter())
        {
            // The connection is in use. The next round looks again.
            return;
        }

        try
        {
            if (_owner != Owner.Stopped && !_polling && now - _lastActivity >= idleMilliseconds)
            {
                _owner = Owner.Watcher;
                _input.Trim();
            }
        }
        finally
        {
            _gate.Exit();
        }
    }

    internal void Writable()
    {
        if (!_gate.TryEnter())
        {
            // Readiness is level-triggered. Try again on the next round.
            return;
        }

        try
        {
            if (_output.NeedsWrite)
            {
                _output.Resume();
            }
        }
        finally
        {
            _gate.Exit();
        }
    }

    internal void Readable()
    {
        if (!_gate.TryEnter())
        {
            // Readiness is level-triggered. Try again on the next round.
            return;
        }

        try
        {
            // An idle client may have reclaimed the socket while Select was in progress.
            if (_owner != Owner.Watcher || !_input.CanReceive)
            {
                return;
            }

            // A worker stays for 100 ms. The pool runs a request after a longer pause, so that connections
            // used once a second do not keep hundreds of threads and their watcher busy.
            long now = Environment.TickCount64;
            bool frequent = !_requested || now - _lastActivity < idleMilliseconds;
            _requested = true;
            if (frequent && !_client && !_assigned && _input.Waiting && ConnectionWorker.TryAssign(this))
            {
                _owner = Owner.Worker;
                _assigned = true;
                _lastActivity = now;
                return;
            }

            if (_input.Receive())
            {
                _input.SignalAsync();
            }
        }
        finally
        {
            _gate.Exit();
        }
    }

    internal void ReleaseWorker()
    {
        lock (_gate)
        {
            _assigned = false;
        }
    }

    // No recursive reads. Completing the pending read runs the application until it yields.
    // If it yielded to a lock or the journal we keep polling, including when no read is pending.
    internal void Serve()
    {
        bool ready = true;
        while (true)
        {
            bool complete;
            int remaining;
            lock (_gate)
            {
                if (_owner != Owner.Worker)
                {
                    return;
                }

                complete = ready && _input.CanReceive && _input.Receive() && _input.ClaimInline();
                if (_owner == Owner.Stopped)
                {
                    return;
                }

                remaining = idleMilliseconds - (int)(Environment.TickCount64 - _lastActivity);
                if (!complete && (!_input.CanReceive || remaining <= 0))
                {
                    _owner = Owner.Watcher;
                    _input.Trim();
                    _watcher.Wake();
                    return;
                }

                _polling = !complete;
            }

            if (complete)
            {
                _input.Resume();
                ready = false;
            }
            else
            {
                ready = Poll(remaining * 1000);
            }
        }
    }

    private bool Poll(int microseconds)
    {
        try
        {
            return Socket.Poll(microseconds, SelectMode.SelectRead);
        }
        catch (SocketException exception)
        {
            lock (_gate)
            {
                if (_owner != Owner.Stopped)
                {
                    Fail(exception.SocketErrorCode, "receiving");
                }
            }

            return false;
        }
        finally
        {
            lock (_gate)
            {
                _polling = false;
                ReleaseIfUnused();
            }
        }
    }

    private sealed class DebugView
    {
        private readonly ThreadedTcpConnection _connection;

        public DebugView(ThreadedTcpConnection connection)
        {
            _connection = connection;
        }

        public ConnectionId Id => _connection.Id;
        public EndPoint? LocalEndPoint => _connection.LocalEndPoint;
        public EndPoint? RemoteEndPoint => _connection.RemoteEndPoint;
        public ConnectionState State => _connection.State;
        public ConnectionCapabilities Capabilities => _connection.Capabilities;
        public PipeReader Input => _connection.Input;
        public PipeWriter Output => _connection.Output;
        public CancellationToken ConnectionClosed => _connection.ConnectionClosed;
    }
}
