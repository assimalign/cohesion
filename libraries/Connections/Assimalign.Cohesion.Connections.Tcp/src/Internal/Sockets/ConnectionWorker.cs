using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Assimalign.Cohesion.Connections.Tcp.Internal;

// Only assignment and retirement take this lock. An active connection never visits the free list.
[DebuggerDisplay("ConnectionWorker")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class ConnectionWorker
{
    private const string workerName = "Cohesion TCP connection";
    private static readonly LinkedList<ConnectionWorker> _free = new();
    private static readonly Lock _gate = new();
    private static int _active;
    private static long _nextStart;

    [ThreadStatic]
    private static ThreadedTcpConnection? _current;

    private readonly AutoResetEvent _assigned = new(false);
    private readonly LinkedListNode<ConnectionWorker> _node;
    private ThreadedTcpConnection? _connection;

    private ConnectionWorker(ThreadedTcpConnection connection)
    {
        _node = new(this);
        _connection = connection;
    }

    internal static bool IsServing => _current is not null;

    // A session whose work already resumes on pool threads can otherwise compete
    // with its own continuations and those of every other active connection.
    internal static bool IsCrowded
    {
        get
        {
            int active = Volatile.Read(ref _active);
            return active >= ThreadedTcpConnection.ThreadLimit || active > Environment.ProcessorCount;
        }
    }

    internal static bool TryAssign(ThreadedTcpConnection connection)
    {
        lock (_gate)
        {
            if (_active >= ThreadedTcpConnection.ThreadLimit)
            {
                return false;
            }

            if (_free.Last is { Value: var worker })
            {
                _free.RemoveLast();
                worker._connection = connection;
                worker._assigned.Set();
            }
            else
            {
                // A system that has just refused a thread is not asked again for each request.
                // Until then the watcher receives for this connection and the pool runs it.
                long now = Environment.TickCount64;
                if (now < _nextStart)
                {
                    return false;
                }

                if (!ConnectionThread.TryStart(new ConnectionWorker(connection).Run, workerName))
                {
                    _nextStart = now + 1000;
                    return false;
                }
            }

            _active++;
            return true;
        }
    }

    private void Run()
    {
        ExecutionContext empty = ExecutionContext.Capture()!;
        while (true)
        {
            _current = _connection!;
            try
            {
                ExecutionContext.Run(empty, static state => ((ThreadedTcpConnection)state!).Serve(), _current);
            }
            catch (Exception exception)
            {
                // Even a manually registered read continuation can throw directly out of SetResult.
                _current.Abort(exception);
            }
            finally
            {
                _current.ReleaseWorker();
                _current = null;
                _connection = null;
                Thread.CurrentThread.Name = workerName;
                SynchronizationContext.SetSynchronizationContext(null);
            }

            lock (_gate)
            {
                _active--;
                _free.AddLast(_node);
            }

            if (!_assigned.WaitOne(TimeSpan.FromSeconds(10)))
            {
                lock (_gate)
                {
                    if (_node.List is not null)
                    {
                        _free.Remove(_node);
                        _assigned.Dispose();
                        return;
                    }

                    // An assignment won the race with retirement. Consume its signal.
                    _assigned.Reset();
                }
            }
        }
    }

    private sealed class DebugView
    {
        public DebugView(ConnectionWorker worker)
        {
        }
    }
}
