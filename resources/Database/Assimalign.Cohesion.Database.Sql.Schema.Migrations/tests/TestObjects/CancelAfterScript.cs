using System.Diagnostics.Tracing;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests.TestObjects;

// The engine raises ScriptApplied synchronously after completing the receipt and before starting the next script.
internal sealed class CancelAfterScript : EventListener
{
    private readonly string _script;
    private readonly CancellationTokenSource _cancellation;
    private readonly int _afterCommits;
    private int _remaining;

    internal CancelAfterScript(string script, CancellationTokenSource cancellation, bool afterNextCommit = false)
        : this(script, cancellation, afterNextCommit ? 1 : 0)
    {
    }

    internal CancelAfterScript(string script, CancellationTokenSource cancellation, int afterCommits)
    {
        _script = script;
        _cancellation = cancellation;
        _afterCommits = afterCommits;
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Assimalign.Cohesion.Database.Sql") { EnableEvents(source, EventLevel.Informational); }
        if (source.Name == "Assimalign.Cohesion.Database.Transactions") { EnableEvents(source, EventLevel.Verbose); }
    }

    protected override void OnEventWritten(EventWrittenEventArgs data)
    {
        if (data.EventName == "ScriptApplied" && data.Payload is ["changelog", "app", string script, ..] && script == _script)
        {
            _remaining = _afterCommits;
            if (_remaining == 0) { _cancellation.Cancel(); }
        }
        if (_remaining > 0 && data.EventName == "TransactionCommitted" && data.Payload is ["app", _] && --_remaining == 0)
        {
            _cancellation.Cancel();
        }
    }
}
