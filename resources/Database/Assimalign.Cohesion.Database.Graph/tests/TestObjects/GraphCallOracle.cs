using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

internal static class GraphCallOracle
{
    internal static async Task SeedDeleteTargetsAsync(GraphDatabaseSession session, string setup, CancellationToken token)
    {
        string statement = setup switch
        {
            "AB" => "INSERT (a:A {k:0})-[:R {k:1}]->(:B {k:1}), (a)-[:R {k:2}]->(:B {k:2})",
            "P" => "INSERT (:P {k:1})",
            _ => "FOR k IN [1,2,3] INSERT (:V {k:k})",
        };
        await session.ExecuteAsync(statement, cancellationToken: token);
        string label = setup == "AB" ? "B" : setup;
        await GraphSchema.Open(session.Database, session).CreateIndexAsync(label, "by_key", "k", token);
    }

    internal static async Task<(string[] Rows, long Affected)> ExecuteAsync(GraphDatabaseSession session, string statement,
        CancellationToken token)
    {
        var result = await session.ExecuteAsync(statement, cancellationToken: token);
        var rows = new List<string>();
        if (result is DatabaseResultSet resultSet)
        {
            await using (resultSet)
            {
                await foreach (var row in resultSet.GetRowsAsync(token))
                {
                    rows.Add(string.Join("|", Enumerable.Range(0, row.FieldCount)
                        .Select(column => row.GetValue(column) is { } value ? Convert.ToString(value, CultureInfo.InvariantCulture) : "NULL")));
                }
            }
        }
        return (rows.ToArray(), result.AffectedCount);
    }

    // Compare logical identity by creation order. Storage sequence numbers may also be consumed
    // by the separate statements used by the oracle.
    internal static async Task<string[]> CaptureAsync(GraphDatabase database, GraphDatabaseSession session, CancellationToken token)
    {
        await using var transaction = await session.BeginTransactionAsync(token);
        var snapshot = transaction.Context.Snapshot;
        var store = database.Store;
        var image = new List<string>();
        var nodes = store.GetNodes(null, snapshot).OrderBy(node => node.Id).ToArray();
        var ordinals = nodes.Select((node, index) => (node.Id, index)).ToDictionary(item => item.Id, item => item.index);
        var edges = new Dictionary<ulong, int>();
        // This small fixture owns the database. Entity IDs and the new reader's sequence
        // come from the same allocator, so this visits every possible relationship ID
        // independently of the type and adjacency postings being checked below.
        for (ulong id = 1; id < (ulong)transaction.Context.Sequence.Value; id++)
        {
            if (store.FindRelationship(id, snapshot) is not { } edge) { continue; }
            int ordinal = edges.Count;
            edges.Add(id, ordinal);
            image.Add($"edge {ordinal} {ordinals[edge.SourceId]}>{ordinals[edge.TargetId]} {edge.Type} {Properties(edge.Properties)}");
        }
        foreach (var node in nodes)
        {
            int ordinal = ordinals[node.Id];
            image.Add($"node {ordinal} {string.Join(",", node.Labels.Order(StringComparer.Ordinal))} {Properties(node.Properties)}");
            var incident = await store.GetIncidentAsync(node.Id, snapshot, token);
            foreach (var edge in incident.OrderBy(edge => edge.Id))
            {
                image.Add($"incident {ordinal} {edges[edge.Id]}");
            }
        }
        var labels = database.Catalog.GetLabels(snapshot);
        foreach (var label in labels.OrderBy(label => label.Name, StringComparer.Ordinal))
        {
            image.Add($"label {label.Name} {string.Join(",", store.GetNodes(label.Name, snapshot).Select(node => ordinals[node.Id]))}");
        }
        foreach (var type in database.Catalog.GetRelationshipTypes(snapshot).OrderBy(type => type.Name, StringComparer.Ordinal))
        {
            image.Add($"type {type.Name}");
            foreach (var edge in store.ScanRelationshipTypes([type.Name], snapshot, token))
            { image.Add($"type-entry {edges[edge.Id]}"); }
        }
        foreach (var index in store.GetIndexes(snapshot).OrderBy(index => index.Label, StringComparer.Ordinal)
            .ThenBy(index => index.PropertyKey, StringComparer.Ordinal))
        {
            if (index.IsText)
            {
                foreach (string term in new[] { "aaa", "bbb", "ccc", "zzz" })
                {
                    var matches = new List<int>();
                    await foreach (var node in store.StreamTextIndexAsync(index.Label, index.PropertyKey, term,
                        "CONTAINS", snapshot, token, static () => { }, static _ => { }))
                    { matches.Add(ordinals[node.Id]); }
                    image.Add($"text {index.Label}.{index.PropertyKey}~{term} {string.Join(",", matches.Order())}");
                }
                continue;
            }
            // The generated graph uses keys 0..3. Probe absent keys as well as every populated key.
            for (long key = -1; key <= 4; key++)
            {
                var matches = await store.SearchIndexAsync(index.Label, index.PropertyKey, key, snapshot, token);
                image.Add($"index {index.Label}.{index.PropertyKey}={key} {string.Join(",", matches.Select(node => ordinals[node.Id]).Order())}");
            }
        }
        await transaction.CommitAsync(token);
        return image.ToArray();
    }

    private static string Properties(IReadOnlyDictionary<string, object?> properties)
        => string.Join(",", properties.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={Convert.ToString(pair.Value, CultureInfo.InvariantCulture)}"));
}
