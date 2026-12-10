using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Owns the complete input table for one writing pipeline, replacing it only after the next stage finishes.
/// </summary>
[DebuggerDisplay("GraphWriteTable")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class GraphWriteTable : IDisposable
{
    internal GraphWriteTable(GraphPlanExecutor.ExpansionBudget budget, CancellationToken token,
        IReadOnlyDictionary<string, object?>? imports = null)
    {
        Bindings = new List<Dictionary<string, object?>> { imports is null ? new(StringComparer.Ordinal) : new(imports, StringComparer.Ordinal) };
        if (imports is not null && !GraphPlanExecutor.ReserveCallBuffer("bindings")) { return; }
        Memory = new GraphMemoryOwner(budget.Memory);
        try
        {
            Memory.Add(256);
            Memory.RetainValue(Bindings[0], token);
        }
        catch { Dispose(); throw; }
    }

    internal List<Dictionary<string, object?>> Bindings { get; private set; }
    internal GraphMemoryOwner? Memory { get; private set; }

    internal async ValueTask ReplaceAsync(GraphPlanExecutor.ExpansionBudget budget, CancellationToken token,
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> source)
    {
        var nextMemory = Memory is null ? null : new GraphMemoryOwner(budget.Memory);
        var next = new List<Dictionary<string, object?>>();
        try
        {
            await foreach (var binding in source.ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var copy = new Dictionary<string, object?>(binding, StringComparer.Ordinal);
                nextMemory?.Add(64);
                nextMemory?.RetainValue(copy, token);
                next.Add(copy);
            }
            Dispose();
            Bindings = next;
            Memory = nextMemory;
        }
        catch { next.Clear(); nextMemory?.Dispose(); throw; }
    }

    public void Dispose()
    {
        Bindings.Clear();
        Memory?.Dispose();
    }

    private sealed class DebugView
    {
        public DebugView(GraphWriteTable value)
        {
            _ = value;
        }
    }
}
