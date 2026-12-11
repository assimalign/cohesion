using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>Shared transaction end monitor and optional model pre-commit validation.</summary>
[DebuggerDisplay("Transaction end latch")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class TransactionEndLatch
{
    internal Func<CancellationToken, ValueTask>? BeforeCommit;

    private sealed class DebugView
    {
        public DebugView(TransactionEndLatch value) { _ = value; }
    }
}
