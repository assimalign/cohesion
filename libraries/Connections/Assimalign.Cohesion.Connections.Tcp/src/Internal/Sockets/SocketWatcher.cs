using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Assimalign.Cohesion.Connections.Tcp.Internal;

// A single owner builds and consumes each Select snapshot. Only additions and wake-ups cross threads.
[DebuggerDisplay("SocketWatcher")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SocketWatcher
{
    // One ready socket costs a round over all of them. Small groups keep a request on
    // a rarely busy connection cheap beside thousands of others.
    private const int socketsPerWatcher = 128;
    internal const string ThreadName = "Cohesion TCP watcher";
    // Every new interest wakes the watcher. The regular round only makes up for a lost datagram.
    private const int longestWait = 1_000_000;
    private static readonly List<SocketWatcher> _watchers = [];
    private static readonly Lock _gate = new();

    private readonly Socket _wake = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly Socket _signal = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly ConcurrentQueue<ThreadedTcpConnection> _added = new();
    // Rebuilds observe changes made during dispatch. Only a watcher about to
    // enter Select (or already in it) needs a wake datagram.
    private const int rebuilding = 0;
    private const int selecting = 1;
    private const int notified = 2;
    private int _phase;
    private int _count;

    private SocketWatcher()
    {
        _wake.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _signal.Connect(_wake.LocalEndPoint!);
        _wake.Connect(_signal.LocalEndPoint!);
        _wake.Blocking = _signal.Blocking = false;
    }

    // How long a watcher without connections waits for new ones before its thread ends.
    internal static int RetireMilliseconds { get; set; } = 10_000;
    internal static int Watchers { get { lock (_gate) { return _watchers.Count; } } }

    // A test turns the regular rounds off to see that no wake-up is missing.
    internal static bool LooksRegularly { get; set; } = true;

    internal static SocketWatcher Reserve()
    {
        lock (_gate)
        {
            SocketWatcher? watcher = null;
            foreach (SocketWatcher candidate in _watchers)
            {
                if (watcher is null || candidate.Count < watcher.Count)
                {
                    watcher = candidate;
                }

                if (watcher.Count < socketsPerWatcher)
                {
                    break;
                }
            }

            if (watcher is null || watcher.Count >= socketsPerWatcher)
            {
                // Without sockets or a thread for another watcher the existing ones take more connections.
                // The first one has no substitute: its failure ends only the connection that asked for it.
                watcher = TryStart(out SocketError error) ?? watcher ?? throw new SocketException((int)error);
            }

            Interlocked.Increment(ref watcher._count);
            return watcher;
        }
    }

    private int Count => Volatile.Read(ref _count);

    private static SocketWatcher? TryStart(out SocketError error)
    {
        SocketWatcher watcher;
        try
        {
            watcher = new SocketWatcher();
        }
        catch (SocketException exception)
        {
            error = exception.SocketErrorCode;
            return null;
        }

        if (!ConnectionThread.TryStart(watcher.Run, ThreadName))
        {
            watcher.Close();
            error = SocketError.NoBufferSpaceAvailable;
            return null;
        }

        _watchers.Add(watcher);
        error = SocketError.Success;
        return watcher;
    }

    private void Close()
    {
        _wake.Dispose();
        _signal.Dispose();
    }

    // A connection that has reserved its place may not be in the queue yet, so only the count decides.
    private bool TryRetire()
    {
        lock (_gate)
        {
            if (Count != 0)
            {
                return false;
            }

            _watchers.Remove(this);
        }

        Close();
        return true;
    }

    internal void Register(ThreadedTcpConnection connection)
    {
        _added.Enqueue(connection);
        Wake();
    }

    internal void Wake()
    {
        if (Interlocked.Exchange(ref _phase, notified) == selecting)
        {
            _signal.Send([1], SocketFlags.None, out SocketError error);
            if (error != SocketError.Success)
            {
                Interlocked.CompareExchange(ref _phase, selecting, notified);
            }
        }
    }

    private void Run()
    {
        Dictionary<Socket, ThreadedTcpConnection> connections = new();
        List<Socket> read = [];
        List<Socket> write = [];
        Span<byte> signal = stackalloc byte[1];
        long used = Environment.TickCount64;
        while (true)
        {
            Interlocked.Exchange(ref _phase, rebuilding);
            while (_added.TryDequeue(out ThreadedTcpConnection? added))
            {
                connections.Add(added.Socket, added);
            }

            read.Clear();
            write.Clear();
            read.Add(_wake);
            int timeout = longestWait;
            long now = Environment.TickCount64;
            foreach (var (socket, connection) in connections)
            {
                if (!connection.Watch(now, read, write, ref timeout))
                {
                    connections.Remove(socket);
                    Interlocked.Decrement(ref _count);
                }
            }

            if (connections.Count != 0)
            {
                used = now;
                timeout = LooksRegularly ? timeout : Timeout.Infinite;
            }
            else if (now - used >= RetireMilliseconds && TryRetire())
            {
                return;
            }

            try
            {
                // An interest change during the rebuild may be missing from
                // this snapshot. Service current readiness and rebuild at once.
                if (Interlocked.CompareExchange(ref _phase, selecting, rebuilding) != rebuilding)
                {
                    timeout = 0;
                }

                Socket.Select(read, write, null, timeout);
            }
            catch (SocketException)
            {
                // Some providers cannot select sockets of different families together.
                // Rebuild from the registry, since even a failed select can alter both lists.
                read.Clear();
                write.Clear();
                if (_wake.Poll(1000, SelectMode.SelectRead))
                {
                    read.Add(_wake);
                }

                foreach (var (socket, connection) in connections)
                {
                    if (socket.Poll(0, SelectMode.SelectRead)) { connection.Readable(); }
                    if (socket.Poll(0, SelectMode.SelectWrite)) { connection.Writable(); }
                }
            }

            Interlocked.Exchange(ref _phase, rebuilding);
            foreach (Socket socket in read)
            {
                if (socket == _wake)
                {
                    _wake.Receive(signal, SocketFlags.None, out _);
                }
                else
                {
                    connections[socket].Readable();
                }
            }

            foreach (Socket socket in write)
            {
                connections[socket].Writable();
            }
        }
    }

    private sealed class DebugView
    {
        public DebugView(SocketWatcher watcher)
        {
        }
    }
}
