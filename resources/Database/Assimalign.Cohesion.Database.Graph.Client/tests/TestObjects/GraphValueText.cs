using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

/// <summary>
/// Describes a result value in full, with runtime types and decimal scale, so that an in-process result and a
/// received one can be compared.
/// </summary>
internal static class GraphValueText
{
    internal static string Describe(object? value) => value switch
    {
        null => "NULL",
        GraphNode node => $"node {node.Id.Value} [{string.Join(',', node.Labels)}] {Describe(node.Properties)}",
        GraphRelationship edge => $"edge {edge.Id.Value} {edge.Type} {edge.From.Value}->{edge.To.Value} {Describe(edge.Properties)}",
        GraphPath path => $"path ({string.Join(' ', path.Nodes.Select(node => Describe(node)))}) ({string.Join(' ', path.Relationships.Select(edge => Describe(edge)))})",
        IReadOnlyDictionary<string, object?> map => "{" + string.Join(", ", map.Select(pair => pair.Key + ": " + Describe(pair.Value))) + "}",
        IList list and not byte[] => "[" + string.Join(", ", list.Cast<object?>().Select(Describe)) + "]",
        _ => value.GetType().Name + " " + Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    internal static async Task<List<string>> ExecuteAsync(GraphDatabaseSession session, string statement,
        IReadOnlyDictionary<string, object?>? parameters, CancellationToken token)
    {
        var rows = new List<string>();
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(statement, parameters, token);
        await foreach (var row in result.GetRowsAsync(token))
        { rows.Add(string.Join(" | ", Enumerable.Range(0, result.Columns.Count).Select(i => Describe(row.GetValue(i))))); }
        return rows;
    }
}
