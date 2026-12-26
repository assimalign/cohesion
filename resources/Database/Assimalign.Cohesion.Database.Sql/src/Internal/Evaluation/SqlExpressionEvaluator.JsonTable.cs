using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    internal IEnumerable<object?[]> ScanJsonTable(SqlJsonTableScan root, int width, object?[] inputs, bool hasSubqueries)
    {
        if (inputs[^1] is not { } input) { yield break; }
        // transformJsonTableColumn copies PASSING into each active expression.
        // A scan with subqueries must keep the input vector prepared by the
        // asynchronous executor. Its subquery slots have already been released.
        var columnInputs = hasSubqueries ? inputs : null;
        var work = SqlJsonPathExecution.ForExpression(_cancellationToken);
        bool suppress = root.Query.Syntax.OnError != SqlJsonBehavior.Error;
        long mark = work.Reserved;
        long? owned = null;
        try
        {
            // One iterator frame and one current item per active level. The
            // admitted document stays alive while a selector can refer into it.
            work.Reserve(SqlHashJoinTable.RowBytes(inputs) + 128L + 256L * root.Depth);
            var active = new (SqlJsonTableScan Level, JsonElement Item, int Ordinal)[root.Depth];
            using var document = ReadContext();
            owned = work.Reserved - mark;
            foreach (int last in Expand(root, document.RootElement, 0))
            {
                long bytes = 0;
                try
                {
                    Charge(32L + width * 8L);
                    var row = new object?[width];
                    for (int depth = 0; depth <= last; depth++)
                    {
                        var (level, item, ordinal) = active[depth];
                        for (int i = 0; i < level.Columns.Length; i++)
                        {
                            work.CheckCancellation();
                            object? value = level.Columns[i] is { } column
                                ? EvaluateJsonFunction(column, [], item, root.Query, columnInputs) : ordinal;
                            Charge(SqlHashJoinTable.ValueBytes(value));
                            row[level.Offset + i] = value;
                        }
                    }
                    yield return row;
                }
                finally { work.Release(bytes); }

                void Charge(long size)
                {
                    work.Reserve(size);
                    bytes += size;
                }
            }

            JsonDocument ReadContext()
            {
                using var evaluation = work.BeginEvaluation();
                return ReadJsonPathContext(input, work);
            }

            // The row path must finish before its first item is visible. A late
            // suppressed error discards the whole sequence, including any prefix.
            IEnumerable<int> Expand(SqlJsonTableScan level, JsonElement context, int depth)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                work.CheckCancellation();
                long start = work.Reserved;
                long retained = work.Retained;
                long? sequence = null;
                long? bindings = null;
                try
                {
                    List<JsonElement> items;
                    try
                    {
                        // Ends before the first item is visible: the cursor counts nothing for the expressions
                        // that run between two of its rows.
                        using var evaluation = work.BeginEvaluation();
                        work.Reserve(64);
                        var variables = JsonVariables(root.Query, [], work, inputs);
                        items = level.Query.Path!.Evaluate(context, work, false, variables, out _);
                    }
                    catch (DatabaseException error) when (suppress && HandlesJsonError(error)) { yield break; }
                    catch (SqlExecutionException error) { throw error.At(level.Query.Syntax.Path.Location); }
                    sequence = work.Reserved - start;
                    bindings = work.Retained - retained;
                    for (int index = 0; index < items.Count; index++)
                    {
                        work.CheckCancellation();
                        active[depth] = (level, items[index], index + 1);
                        bool matched = false;
                        foreach (var child in level.Children)
                        {
                            foreach (int leaf in Expand(child, items[index], depth + 1))
                            {
                                matched = true;
                                yield return leaf;
                            }
                        }
                        // One outer row only if the entire sibling union is empty.
                        if (!matched) { yield return depth; }
                    }
                }
                finally
                {
                    active[depth] = default;
                    // A join may close several suspended cursors in any order.
                    // Release just this level's charges, never another cursor's.
                    work.Release(sequence ?? work.Reserved - start);
                    work.ReleaseRetainedTo(bindings is long size ? work.Retained - size : retained);
                }
            }
        }
        finally { work.Release(owned ?? work.Reserved - mark); }
    }
}
