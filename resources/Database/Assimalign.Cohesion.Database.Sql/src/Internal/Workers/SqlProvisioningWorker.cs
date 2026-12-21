using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.Internal;

[global::System.Diagnostics.DebuggerDisplay("SqlProvisioningWorker {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlProvisioningWorker.DebugView))]
internal sealed class SqlProvisioningWorker : DatabaseEngineWorker
{
    private readonly object _pendingSync = new();
    private readonly LinkedList<SqlTableRewrite> _pending = new();
    private readonly Dictionary<SqlTableRewrite, LinkedListNode<SqlTableRewrite>> _queuedRewrites = new();
    private readonly ManualResetEventSlim _signal = new();
    private readonly ManualResetEventSlim _ready = new();
    private bool _closed;

    internal SqlProvisioningWorker(SqlDatabaseEngine engine)
        : base(engine.Name + "/provisioning", DatabaseEngineWorkerKind.Provisioning, TimeSpan.FromSeconds(1))
    {
    }

    internal int PendingRewriteCount
    {
        get { lock (_pendingSync) { return _queuedRewrites.Count; } }
    }

    // Test-only producer failure injection, invoked outside the queue monitor.
    internal Action? BeforeEnqueue { get; set; }

    internal void Enqueue(SqlTableRewrite rewrite)
    {
        BeforeEnqueue?.Invoke();
        // Admission may enqueue while holding the rewrite monitor. This queue monitor
        // protects links only: it never spans invocation or completion of any work.
        lock (_pendingSync)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            var node = _pending.AddLast(rewrite);
            try
            {
                _queuedRewrites.Add(rewrite, node);
                _signal.Set();
            }
            catch
            {
                _pending.Remove(node);
                _queuedRewrites.Remove(rewrite);
                throw;
            }
        }
    }

    internal void Remove(SqlTableRewrite rewrite)
    {
        lock (_pendingSync)
        {
            if (_queuedRewrites.Remove(rewrite, out var node)) { _pending.Remove(node); }
        }
    }

    internal void CompleteBuild() => _ready.Set();

    protected override void WaitForTrigger(CancellationToken cancellationToken)
    {
        var stop = cancellationToken.WaitHandle;
        if (!_ready.IsSet && WaitHandle.WaitAny([stop, _ready.WaitHandle]) == 0)
        {
            return;
        }

        WaitHandle.WaitAny([stop, _signal.WaitHandle]);
    }

    protected override void RunIterationCore(CancellationToken cancellationToken)
    {
        _signal.Reset();
        while (!cancellationToken.IsCancellationRequested)
        {
            SqlTableRewrite rewrite;
            lock (_pendingSync)
            {
                if (_pending.First is not { } node) { break; }
                rewrite = node.Value;
                _pending.RemoveFirst();
                _queuedRewrites.Remove(rewrite);
            }
            // Work owns its cleanup and failure handling. Never retry a job on the pump.
            rewrite.Run(cancellationToken);
        }
    }

    protected override ValueTask DisposeAsyncCore()
    {
        lock (_pendingSync)
        {
            _closed = true;
            _pending.Clear();
            _queuedRewrites.Clear();
            _signal.Dispose();
            _ready.Dispose();
        }
        return ValueTask.CompletedTask;
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlProvisioningWorker _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlProvisioningWorker value)
        {
            _target = value;
        }

        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.DatabaseEngineWorkerKind Kind => _target.Kind;
        public global::System.TimeSpan Interval => _target.Interval;
    }
}
