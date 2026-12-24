using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Schema.Migrations.Internal;

internal static class GraphSchemaComparison
{
    internal static IReadOnlyList<string> Compare(GraphSchema schema, GraphSchemaState current)
    {
        var statements = new List<string>();
        var desired = schema.Statements.FirstOrDefault()?.GraphType ?? new GqlGraphTypeCommand();
        CompareType(desired, current, statements);
        CompareIndexes(schema.Statements.Skip(1), current, statements);
        return statements;
    }

    private static void CompareType(GqlGraphTypeCommand desired, GraphSchemaState current, List<string> statements)
    {
        var nodes = CompareElements(desired.Nodes, current.Type.Nodes, current, "NODE TYPE",
            node => node.Label, node => new GqlGraphTypeCommand { Nodes = [node] }.ToString());
        var edges = CompareElements(desired.Edges, current.Type.Edges, current, "EDGE TYPE",
            edge => edge.Type, edge => new GqlGraphTypeCommand { Edges = [edge] }.ToString());

        bool add = nodes.Added.Count + edges.Added.Count != 0;
        bool alter = nodes.Changed.Count + edges.Changed.Count != 0;
        bool drop = nodes.Removed.Count + edges.Removed.Count != 0;
        switch (add, alter, drop)
        {
            case (false, false, false):
                break;
            case (true, false, false):
                Emit(GqlGraphTypeOperation.Add, nodes.Added, edges.Added);
                break;
            case (false, true, false):
                Emit(GqlGraphTypeOperation.Alter, nodes.Changed, edges.Changed);
                break;
            case (false, false, true):
                // DROP identifies an edge by type alone and requires empty endpoints.
                Emit(GqlGraphTypeOperation.Drop, nodes.Removed,
                    edges.Removed.Select(edge => new GqlGraphEdgeType(edge.Type, "", "", [])).ToArray());
                break;
            default:
                Emit(GqlGraphTypeOperation.Set, [.. desired.Nodes, .. nodes.Retained], [.. desired.Edges, .. edges.Retained]);
                break;
        }

        // SET keeps the owner of an unchanged element, only ALTER takes it over. That needs its own
        // statement, and it comes last: a start the rules stop has not changed an owner either.
        if (nodes.TakeOver.Count + edges.TakeOver.Count != 0)
        {
            Emit(GqlGraphTypeOperation.Alter, nodes.TakeOver, edges.TakeOver);
        }

        void Emit(GqlGraphTypeOperation operation, IReadOnlyList<GqlGraphNodeType> nodeTypes, IReadOnlyList<GqlGraphEdgeType> edgeTypes)
        {
            // No mode suffix. The database keeps its OPEN or CLOSED setting.
            statements.Add(new GqlGraphTypeCommand { Operation = operation, Nodes = nodeTypes, Edges = edgeTypes }.ToString());
        }
    }

    private static Changes<T> CompareElements<T>(IReadOnlyList<T> desired, IReadOnlyList<T> existing,
        GraphSchemaState current, string kind, Func<T, string> name, Func<T, string> canonical)
    {
        var changes = new Changes<T>();
        var remaining = existing.ToDictionary(name, StringComparer.Ordinal);
        foreach (var element in desired)
        {
            string key = name(element);
            if (!remaining.Remove(key, out var old)) { changes.Added.Add(element); }
            else if (canonical(old) != canonical(element)) { changes.Changed.Add(element); }
            else if (!current.Owned.Contains((kind, key))) { changes.TakeOver.Add(element); }
        }
        foreach (var (key, element) in remaining)
        {
            if (current.Owned.Contains((kind, key))) { changes.Removed.Add(element); }
            else { changes.Retained.Add(element); }
        }
        return changes;
    }

    private static void CompareIndexes(IEnumerable<GqlSchemaCommand> desired, GraphSchemaState current, List<string> statements)
    {
        var creates = new Dictionary<string, string>(StringComparer.Ordinal);
        var exclusive = new HashSet<(GqlIndexMethod? Method, string? Label, string? Property)>();
        foreach (var index in desired)
        {
            creates.Add(index.Name!, index.ToString());
            if (index.Method is GqlIndexMethod.Exact or GqlIndexMethod.Text)
            {
                exclusive.Add((index.Method, index.Definition, index.Property));
            }
        }

        foreach (var index in current.Indexes)
        {
            string name = index.Name!;
            bool owned = current.Owned.Contains(("INDEX", name));
            if (creates.TryGetValue(name, out string? definition))
            {
                // Neither side names the bounds of a POINT index: the declaration has none and SHOW omits them.
                if (owned && definition == index.ToString())
                {
                    creates.Remove(name);
                    continue;
                }
            }
            else if (!owned && !exclusive.Contains((index.Method, index.Definition, index.Property)))
            {
                continue;
            }

            statements.Add(new GqlSchemaCommand { Kind = GqlSchemaObjectKind.Index, Name = name, Drop = true }.ToString());
        }
        // Follow the declaration even when the catalog enumerated the old indexes in another order.
        foreach (var index in desired)
        {
            if (creates.TryGetValue(index.Name!, out string? statement)) { statements.Add(statement); }
        }
    }

    private sealed class Changes<T>
    {
        internal List<T> Added { get; } = [];
        internal List<T> Changed { get; } = [];
        internal List<T> Removed { get; } = [];
        internal List<T> TakeOver { get; } = [];
        internal List<T> Retained { get; } = [];
    }
}
