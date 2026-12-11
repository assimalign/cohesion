using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static partial class GraphPlanExecutor
{
    private static readonly AsyncLocal<Func<string, bool>?> _callReservationHook = new();

    internal static Func<string, bool>? CallReservationTestHook
    {
        get => _callReservationHook.Value;
        set => _callReservationHook.Value = value;
    }

    internal static bool ReserveCallBuffer(string name) => CallReservationTestHook?.Invoke(name) != false;

    private static Dictionary<string, object?> ReadCallImports(GraphCallStagePlan call, IReadOnlyDictionary<string, object?> binding,
        GraphOperation operation, GraphMemoryOwner memory, CancellationToken token)
    {
        var imports = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (operation.QueryBudget?.CallEffects is null)
        {
            foreach (string name in call.Imports) { imports.Add(name, binding[name]); }
            memory.RetainValue(imports, token);
            return imports;
        }

        // Refreshing the next import may copy another list, map or path. Keep every completed
        // key and value charged while that happens. This map's storage is owned directly here.
        memory.Add(128L + 80L * call.Imports.Count);
        foreach (string name in call.Imports)
        {
            token.ThrowIfCancellationRequested();
            var value = operation.Updates.Current(binding[name]);
            memory.RetainValue(name, token);
            memory.RetainValue(value, token);
            imports.Add(name, value);
        }
        return imports;
    }

    private static IAsyncEnumerable<IReadOnlyDictionary<string, object?>> StreamCallAsync(GraphDatabase database,
        GraphOperation operation, GraphCallStagePlan call, IAsyncEnumerable<IReadOnlyDictionary<string, object?>> input,
        GraphBindingLayout layout, ExpansionBudget budget, CancellationToken token, StrongBox<long>? affected = null)
        => call.Inner.Writes
            ? StreamMaterializedCallAsync(database, operation, call, input, layout, budget, token, affected)
            : StreamReturningCallAsync(database, operation, call, input, layout, budget, token);

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> StreamMaterializedCallAsync(GraphDatabase database,
        GraphOperation operation, GraphCallStagePlan call, IAsyncEnumerable<IReadOnlyDictionary<string, object?>> input,
        GraphBindingLayout layout, ExpansionBudget budget, [EnumeratorCancellation] CancellationToken token, StrongBox<long>? affected)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        using var iteratorMemory = budget.Memory.Reserve(256);
        var parentBindings = operation.FunctionBindings;
        try
        {
            await foreach (var binding in input.ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested(); operation.EnsureActive(); budget.Consume();
                // Release a unit invocation's entire table before returning its borrowed outer row.
                {
                    using var argumentsMemory = new GraphMemoryOwner(budget.Memory);
                    var imports = ReadCallImports(call, binding, operation, argumentsMemory, token);
                    using var executionMemory = budget.Memory.Reserve(512);
                    using var table = new GraphWriteTable(budget, token, imports);
                    using var layoutMemory = new GraphMemoryOwner(budget.Memory);
                    var innerLayout = new GraphBindingLayout(layoutMemory);
                    using var effects = new GraphCallEffects(budget);
                    operation.FunctionBindings = call.Inner.FunctionBindings;
                    long changed = await RunWritingStagesAsync(database, operation, call.Inner, table, innerLayout, budget, token, imports).ConfigureAwait(false);
                    if (affected is not null) { affected.Value += changed + effects.ChangedCount; }
                    if (!call.IsUnit)
                    {
                        var final = call.Inner.Stages[^1];
                        var projection = StreamBoundaryAsync(final.Plan, (GqlReturnStage)final.Stage, StreamBindingsAsync(table.Bindings, token),
                            innerLayout, budget, operation, call.Inner.Parameters, token, imports, exhaustive: true);
                        await using var cursor = projection.GetAsyncEnumerator(token);
                        bool found = false;
                        while (true)
                        {
                            operation.FunctionBindings = call.Inner.FunctionBindings;
                            bool moved;
                            try { moved = await cursor.MoveNextAsync().ConfigureAwait(false); }
                            finally { operation.FunctionBindings = parentBindings; }
                            if (!moved) { break; }
                            token.ThrowIfCancellationRequested(); operation.EnsureActive(); budget.Consume();
                            found = true;
                            var row = new GraphBindingRow(layout, binding);
                            foreach (var column in call.Inner.Projections) { row.Add(column.BindingName!, cursor.Current[column.BindingName!]); }
                            using (budget.Memory.Reserve(row.RetainedBytes)) { yield return row; }
                        }
                        if (!found && call.Call.Optional)
                        {
                            token.ThrowIfCancellationRequested(); operation.EnsureActive(); budget.Consume();
                            var row = new GraphBindingRow(layout, binding);
                            foreach (var column in call.Inner.Projections) { row.Add(column.BindingName!, null); }
                            using (budget.Memory.Reserve(row.RetainedBytes)) { yield return row; }
                        }
                    }
                }
                if (call.IsUnit)
                {
                    token.ThrowIfCancellationRequested(); operation.EnsureActive(); budget.Consume();
                    operation.FunctionBindings = parentBindings;
                    yield return binding;
                }
            }
        }
        finally { operation.FunctionBindings = parentBindings; }
    }

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> StreamReturningCallAsync(GraphDatabase database,
        GraphOperation operation, GraphCallStagePlan call, IAsyncEnumerable<IReadOnlyDictionary<string, object?>> input,
        GraphBindingLayout layout, ExpansionBudget budget, [EnumeratorCancellation] CancellationToken token)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        using var iteratorMemory = budget.Memory.Reserve(256);
        var parentBindings = operation.FunctionBindings;
        try
        {
            await foreach (var binding in input.ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested(); operation.EnsureActive(); budget.Consume();
                using var argumentsMemory = new GraphMemoryOwner(budget.Memory);
                var imports = ReadCallImports(call, binding, operation, argumentsMemory, token);
                IReadOnlyDictionary<string, object?>[] incoming = [imports];
                using var inputMemory = budget.Memory.Reserve(32 + 8);
                var source = call.Composite is { } composite
                    ? StreamCompositeRowsAsync(database, operation, composite, token, incoming, globals: imports)
                    : StreamCompositeOperandAsync(database, operation, call.Inner, token, incoming, imports);
                await using var cursor = source.GetAsyncEnumerator(token);
                bool found = false;
                while (true)
                {
                    operation.FunctionBindings = call.Inner.FunctionBindings;
                    bool moved;
                    try { moved = await cursor.MoveNextAsync().ConfigureAwait(false); }
                    finally { operation.FunctionBindings = parentBindings; }
                    if (!moved) { break; }
                    token.ThrowIfCancellationRequested(); operation.EnsureActive(); budget.Consume();
                    found = true;
                    var values = cursor.Current;
                    var row = new GraphBindingRow(layout, binding);
                    for (int i = 0; i < values.Length; i++) { row.Add(call.Plan.Projections[i].BindingName!, values[i]); }
                    using var valuesMemory = new GraphMemoryOwner(budget.Memory);
                    valuesMemory.RetainValue(values, token);
                    using (budget.Memory.Reserve(row.RetainedBytes)) { yield return row; }
                }
                if (!found && call.Call.Optional)
                {
                    token.ThrowIfCancellationRequested(); operation.EnsureActive(); budget.Consume();
                    var row = new GraphBindingRow(layout, binding);
                    foreach (var projection in call.Plan.Projections) { row.Add(projection.BindingName!, null); }
                    using (budget.Memory.Reserve(row.RetainedBytes)) { yield return row; }
                }
            }
        }
        finally { operation.FunctionBindings = parentBindings; }
    }

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> RestoreCallImportsAsync(
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> input, IReadOnlyDictionary<string, object?> globals,
        GraphBindingLayout layout, ExpansionBudget budget, [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var binding in input.ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (globals.Count == 0) { yield return binding; continue; }
            if (binding is GraphGroupedBinding grouped)
            {
                var combined = new GraphGroupedBinding(grouped.ValuesByExpression);
                foreach (var pair in binding) { combined[pair.Key] = pair.Value; }
                foreach (var pair in globals) { combined[pair.Key] = pair.Value; }
                using (budget.Memory.Reserve(256 + 80L * combined.Count)) { yield return combined; }
                continue;
            }
            var row = new GraphBindingRow(layout, binding);
            foreach (var pair in globals) { row[pair.Key] = pair.Value; }
            using (budget.Memory.Reserve(row.RetainedBytes)) { yield return row; }
        }
    }
}
