using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

/// <summary>
/// Changes many nodes and edges. The database stores all changes of a statement or none.
/// </summary>
/// <param name="Text">The statement.</param>
/// <param name="Parameters">The values in the statement.</param>
/// <param name="Parts">Where the parts of the text start, each with the class that it changes.</param>
internal sealed record GraphSaveStatement(string Text, QueryStatement Parameters, IReadOnlyList<(int Start, EntityMap Map)> Parts)
{
    // A parameter can have 65,536 values and a request 16 MiB. The database also limits the work and the memory for a statement.
    private const int maxPartValues = 30_000;
    private const int maxPartLength = 4 * 1024 * 1024;
    private const int maxRows = 10_000;
    private const int maxLength = 12 * 1024 * 1024;

    /// <summary>
    /// Writes the statements for a save.
    /// </summary>
    /// <param name="plan">What changed.</param>
    /// <returns>The statements in their order. Only a very large save has more than one.</returns>
    public static IReadOnlyList<GraphSaveStatement> Create(SavePlan plan)
    {
        IEnumerable<GraphSaveRow[]> parts = GraphSaveRow.Create(plan).OrderBy(row => row.Step).GroupBy(row => (row.Step, row.Map, row.Text))
            .SelectMany(rows => Split(rows, row => row.Size, maxPartValues, maxPartLength));
        // Each part takes about as long to plan as ten rows take to store.
        return [.. Split(parts, rows => (rows.Length + 10, rows.Sum(row => row.Size.Length)), maxRows, maxLength).Select(Create)];
    }

    /// <summary>
    /// Finds out which check of the statement failed.
    /// </summary>
    /// <param name="position">The position of the error in the text.</param>
    /// <returns>The reason and the class, or <see langword="null"/> when it was something else.</returns>
    public (OrmErrorCode Reason, EntityMap Map)? FindFailure(int position)
        => GraphSaveText.FindReason(Text, position) is { } reason ? (reason, Parts.Last(part => part.Start <= position).Map) : null;

    private static GraphSaveStatement Create(GraphSaveRow[][] parts)
    {
        QueryStatement parameters = new();
        StringBuilder text = new();
        List<(int, EntityMap)> starts = [];
        foreach (GraphSaveRow[] rows in parts)
        {
            starts.Add((text.Length, rows[0].Map));
            string clauses = rows[0].Text;
            object?[] values = [.. rows.Select(row => row.Values)];
            if (rows[0].Edge is not null)
            {
                var nodes = rows.GroupBy(row => new EntityKey(row.Values!), row => row.Edge!.Value).ToArray();
                values = [.. nodes.Select((node, i) => (object?[])[.. node.Key.Parts, i, node.Count()])];
                clauses = clauses.Replace(GraphSaveText.Edges, parameters.AddParameter(nodes.Select(node => GetEdges(node, 0)).ToArray()), StringComparison.Ordinal);
            }

            text.Append($"{(text.Length > 0 ? " " : "")}CALL () {{ FOR s IN {parameters.AddParameter(values)} {clauses} }}");
        }

        return new GraphSaveStatement(text.ToString(), parameters, starts);
    }

    // The database finds a value in a map at once, but it reads a list from the start.
    private static object GetEdges(IEnumerable<(string[] Key, object?[] Values)> edges, int part)
        => edges.First() is var (key, values) && key.Length == part ? values
            : edges.GroupBy(edge => edge.Key[part]).ToDictionary(group => group.Key, group => (object?)GetEdges(group, part + 1));

    private static IEnumerable<T[]> Split<T>(IEnumerable<T> items, Func<T, (int Count, long Length)> measure, int maxCount, int maxLength)
    {
        List<T> part = [];
        (int count, long length) = (0, 0);
        foreach (T item in items)
        {
            var size = measure(item);
            if (part.Count > 0 && (count + size.Count > maxCount || length + size.Length > maxLength))
            {
                yield return [.. part];
                part.Clear();
                (count, length) = (0, 0);
            }

            part.Add(item);
            count += size.Count;
            length += size.Length;
        }

        if (part.Count > 0)
        {
            yield return [.. part];
        }
    }
}
