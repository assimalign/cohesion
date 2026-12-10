using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Counts replacements as a separate statement would for this invocation, while storage publishes once.
/// </summary>
[DebuggerDisplay("GraphCallEffects")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class GraphCallEffects : IDisposable
{
    private readonly GraphPlanExecutor.ExpansionBudget _budget;
    private readonly GraphCallEffects? _parent;
    private readonly GraphCallEffects _root;
    private bool _hasDeletions;
    private readonly GraphMemoryOwner? _memory;
    private readonly Dictionary<(bool Node, ulong Id), bool> _createdHere = [];

    internal GraphCallEffects(GraphPlanExecutor.ExpansionBudget budget)
    {
        _budget = budget;
        _parent = budget.CallEffects;
        _root = _parent?._root ?? this;
        if (GraphPlanExecutor.ReserveCallBuffer("effects"))
        {
            _memory = new GraphMemoryOwner(budget.Memory);
            try { _memory.Add(192); }
            catch { _memory.Dispose(); throw; }
        }
        budget.CallEffects = this;
    }

    internal long ChangedCount { get; private set; }
    internal bool HasDeletions => _root._hasDeletions;

    // The normalized parameter belongs to the outer statement even if only a nested body reads it.
    internal void RetainParameter(object value, CancellationToken token) => _root._memory?.RetainValueOnce(value, token);

    internal void Record(bool node, ulong id, bool created)
    {
        if (_createdHere.TryAdd((node, id), created))
        {
            _memory?.Add(96);
            if (!created) { ChangedCount++; }
        }
    }

    internal void Delete(bool node, ulong id)
    {
        _root._hasDeletions = true;
        if (_createdHere.Remove((node, id), out bool created) && !created) { ChangedCount--; }
    }

    public void Dispose()
    {
        _budget.CallEffects = _parent;
        _createdHere.Clear();
        _memory?.Dispose();
    }

    private sealed class DebugView
    {
        public DebugView(GraphCallEffects value)
        {
            _ = value;
        }
    }
}
