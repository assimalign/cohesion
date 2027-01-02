using System.Diagnostics.Tracing;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests.TestObjects;

// The engine raises ScriptApplied synchronously after completing the receipt and before starting the next script.
internal sealed class CancelAfterScript : EventListener
{
    private readonly string _script;
    private readonly CancellationTokenSource _cancellation;
    private readonly bool _afterNextCommit;
    private bool _waitingForCommit;

    internal CancelAfterScript(string script, CancellationTokenSource cancellation, bool afterNextCommit = false)
    {
        _script = script;
        _cancellation = cancellation;
        _afterNextCommit = afterNextCommit;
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
            if (_afterNextCommit) { _waitingForCommit = true; }
            else { _cancellation.Cancel(); }
        }
        if (_waitingForCommit && data.EventName == "TransactionCommitted" && data.Payload is ["app", _])
        {
            _waitingForCommit = false;
            _cancellation.Cancel();
        }
    }
}
