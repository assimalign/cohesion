using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types.Text;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphFullTextDifferentialTests
{
    private static readonly string[] queries =
    [
        "red", "blue", "green", "greenish", "yellow", "RED", "red red", "red blue", "blue red green",
        "red OR blue", "red AND blue", "red && green", "green || blue", "red NOT blue", "red !green",
        "-red blue", "+green", "-blue", "+red blue -green", "red OR blue AND green", "red OR (blue AND green)",
        "(blue red) AND (green blue)", "+(red blue) -green", "red AND NOT blue", "red -blue -green",
        "re*", "g*", "red* OR blu*", "red AND g*", "red -gre*", "\"red blue\"", "\"blue red\"",
        "\"red red\"", "\"red blue green\"", "\"blue green\" OR red", "+red \"green blue\"",
        @"r\u0065d", @"red\ blue", @"red\-green", @"\NOT", @"red\* blue", "  ", "blue || (green -red)",
        "blue AND (red OR green)", "+bl* green -red", "(red AND blue) OR (blue AND green)",
    ];

    [Fact(DisplayName = "Cohesion Test [Graph] - Mixed node and relationship writes agree with independent vector scans through reopen")]
    public async Task Execute_MixedWrites_ShouldMatchVisibleElementsAndRanks()
    {
        var random = new Random(18731);
        var options = GraphTextIndexTests.Quiet();
        options.StorageStrategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("vectors", options);
        var database = await engine.CreateDatabaseAsync("graph");
        var session = await database.CreateSessionAsync();
        string[] values = ["'red'", "'red red'", "'red blue green'", "'blue'", "'blue red'", "'green'", "'greenish'",
            "'green blue'", "'green red'", "'...'", "42", "''", "'blue red red'"];
        string Value() => values[random.Next(values.Length)];
        string Insert(int key) => $"INSERT (:Base:N {{k:{key},p:{Value()},q:{Value()}}})-[:{(random.Next(2) == 0 ? "R" : "S")} {{k:{key},p:{Value()},q:{Value()}}}]->(:Sink)";
        for (int key = 0; key < 12; key++) { await session.ExecuteAsync(Insert(key)); }
        await session.ExecuteAsync("CREATE FULLTEXT INDEX nodes FOR (n:N|M) ON EACH [n.p,n.q]");
        await session.ExecuteAsync("CREATE FULLTEXT INDEX edges FOR ()-[r:R|S]-() ON EACH [r.p,r.q]");
        for (int group = 0; group < 32; group++)
        {
            await session.ExecuteAsync("BEGIN");
            for (int i = 0; i < 100; i++)
            {
                if (i == 30) { await session.ExecuteAsync("SAVEPOINT saved"); }
                if (i == 40) { await session.ExecuteAsync("ROLLBACK TO saved"); }
                int key = random.Next(12);
                string node = $"MATCH (n:Base {{k:{key}}}) ";
                string edge = $"MATCH (n:Base {{k:{key}}})-[r]->(b:Sink) ";
                int action = random.Next(12);
                if (action < 2)
                {
                    await session.ExecuteAsync(edge + (action == 0 ? "DETACH DELETE n,b" : "DELETE r,n,b"));
                    await session.ExecuteAsync(Insert(key));
                    continue;
                }
                await session.ExecuteAsync(node + (action switch
                {
                    2 => "SET n:N", 3 => "REMOVE n:N", 4 => "SET n:M", 5 => "REMOVE n:M",
                    6 => "REMOVE n.p", 7 => "REMOVE n.q", 8 or 9 => "SET n.p=" + Value(), _ => "SET n.q=" + Value(),
                }));
                await session.ExecuteAsync(edge + (random.Next(6) switch
                {
                    0 => "REMOVE r.p", 1 => "REMOVE r.q", 2 or 3 => "SET r.p=" + Value(), _ => "SET r.q=" + Value(),
                }));
            }
            await session.ExecuteAsync(group % 5 == 3 ? "ROLLBACK" : "COMMIT");
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync("INSERT (:N {p:'red'})-[:S {p:$half,q:$half}]->(:Sink)",
                    new Dictionary<string, object?> { ["half"] = GraphStatements.HalfElement }));
            failure.Diagnostics.ShouldContain(item => item.Code == "CG02009");
            await CompareAsync(database, session);
        }
        await session.DisposeAsync();
        await database.DisposeAsync();
        await using var reopened = await engine.OpenDatabaseAsync("graph");
        await using var reader = await reopened.CreateSessionAsync();
        await CompareAsync(reopened, reader);
    }

    private static async Task CompareAsync(GraphDatabase database, GraphDatabaseSession session)
    {
        var pin = await database.Coordinator.BeginSnapshotPinAsync();
        try
        {
            var nodes = database.Store.GetNodes(null, pin.Snapshot);
            var allEdges = new List<StoredGraphRelationship>();
            foreach (var sink in nodes.Where(node => node.Labels.Contains("Sink")))
            { allEdges.AddRange(await database.Store.GetIncidentAsync(sink.Id, pin.Snapshot)); }
            allEdges.Count.ShouldBe(12);
            await Compare("MATCH (n) SEARCH n IN (FULLTEXT INDEX nodes FOR $q) SCORE AS s RETURN n.k,s",
                nodes.Where(n => n.Labels.Contains("M") || n.Labels.Contains("N")).Select(n => (n.Id, n.Properties)));
            await Compare("MATCH ()-[r]->() SEARCH r IN (FULLTEXT INDEX edges FOR $q) SCORE AS s RETURN r.k,s",
                allEdges.Select(r => (r.Id, r.Properties)));
        }
        finally { await database.Coordinator.RollbackAsync(pin); }

        async Task Compare(string gql, IEnumerable<(ulong Id, IReadOnlyDictionary<string, object?> Properties)> source)
        {
            var vectors = source.Select(row => (row.Id, Key: (long)row.Properties["k"]!, Vector: Analyze(row.Properties))).ToArray();
            foreach (string text in queries)
            {
                var query = TextQuery.Create(Fields(TextQuery.ParseLucene(TextAnalyzer.Simple, text).Root));
                var expected = vectors.Where(row => query.Matches(row.Vector))
                    .Select(row => (row.Id, row.Key, Score: (double)query.Rank(row.Vector)))
                    .OrderByDescending(row => row.Score).ThenBy(row => row.Id).Select(row => (row.Key, row.Score)).ToArray();
                var actual = await RowsAsync(session, gql, new Dictionary<string, object?> { ["q"] = text });
                actual.Select(row => ((long)row[0]!, (double)row[1]!)).ShouldBe(expected, gql + " " + text);
            }
        }
    }

    private static TextQueryNode Fields(TextQueryNode node, string? field = null)
    {
        if (node.Kind == TextQueryKind.Empty) { return node; }
        if (field is null && node.Kind is TextQueryKind.Operand or TextQueryKind.Phrase)
        { return TextQueryNode.Create(TextQueryKind.Or, Fields(node, "\u0001"), Fields(node, "\u0002")); }
        if (node.Kind == TextQueryKind.Operand) { return TextQueryNode.Create(field + node.Text, node.Weights, node.IsPrefix); }
        return TextQueryNode.Create(node.Kind, Fields(node.Left!, field), node.Right is null ? null : Fields(node.Right, field),
            node.Kind == TextQueryKind.Phrase ? node.Distance : 1);
    }

    private static TextVector Analyze(IReadOnlyDictionary<string, object?> properties)
    {
        var terms = new List<TextLexeme>();
        int offset = 0;
        foreach (var (name, tag) in new[] { ("p", "\u0001"), ("q", "\u0002") })
        {
            if (properties.GetValueOrDefault(name) is not string item) { continue; }
            var words = TextAnalyzer.Simple.Analyze(item).Lexemes;
            foreach (var word in words)
            {
                foreach (var pos in word.Positions)
                { terms.Add(TextLexeme.Create(tag + word.Text, [TextPosition.Create(offset + pos.Position)])); }
            }
            offset += 1 + words.SelectMany(w => w.Positions).Select(p => (int)p.Position).DefaultIfEmpty().Max();
        }
        return TextVector.Create(terms);
    }
}
