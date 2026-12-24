using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphCatalog
{
    // MERGE needs assignment before its first probe. Readers of this directory
    // use the committed view, except for the transaction checking a proposed rule.
    // A failed schema statement discards its proposal with the transaction.
    private GraphNumberRules _numbers = GraphNumberRules.Empty;
    private GraphNumberRules? _proposedNumbers;
    private TransactionContext? _numberWriter;

    internal GraphNumberRules Numbers(TransactionContext context)
    {
        if (Volatile.Read(ref _numberWriter) is null) { return _numbers; }
        lock (_sync)
        {
            if (_numberWriter is null) { return _numbers; }
            var state = _numberWriter.State;
            if (state == TransactionState.Active)
            { return _numberWriter.Sequence == context.Sequence ? _proposedNumbers! : _numbers; }
            if (state == TransactionState.Committed) { _numbers = _proposedNumbers!; }
            _proposedNumbers = null;
            Volatile.Write(ref _numberWriter, null);
            return _numbers;
        }
    }

    internal void ProposeNumbers(TransactionContext context, GraphTypeDeclaration? previous, GraphTypeDeclaration next)
    {
        // The database writer lock serializes proposals. Build the new immutable
        // directory outside the catalog monitor, then check for session teardown.
        var current = Numbers(context);
        var proposed = current.Change(previous, false).Change(next, true);
        if (proposed == current) { return; }
        lock (_sync)
        {
            EnsureActive(context);
            StageNumbers(context, proposed);
        }
    }

    private void StageNumbers(TransactionContext context, GraphNumberRules proposed)
    {
        _proposedNumbers = proposed;
        Volatile.Write(ref _numberWriter, context);
    }

    private void TrackPropertyRule(TransactionContext context, CatalogRecord record, bool add)
    {
        if (record.Constraint is not { Type: { } type } property || !GraphNumberRules.Numeric(type)) { return; }
        lock (_sync)
        {
            EnsureActive(context);
            StageNumbers(context, ChangePropertyRule(Numbers(context), property, add));
        }
    }

    private GraphNumberRules ChangePropertyRule(GraphNumberRules rules, GraphConstraintMetadata property, bool add)
    {
        if (!_definitions.TryGetValue(property.DefinitionId, out var keys)) { return rules; }
        // SaveDefinitionAsync enforces one immutable (kind, name) per identity.
        var owner = keys.First();
        return rules.Change(owner.Kind == 2, owner.Name, property.PropertyKey, property.Type!.Value, add);
    }
}
