using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const string undoCode = "CG05020";
    private const string undoFolder = "graph";
    private static bool UndoRefusalAborts => true;

    private static GraphDatabaseEngineBuilder CreateSpillBuilder(SpillRoot root)
    {
        var builder = CreateBuilder();
        builder.Options.RootPath = root.DirectoryPath;
        builder.Options.UndoMemoryLimit = undoMemory;
        // The copy of a crash needs idle background writers.
        builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        return builder;
    }

    private static async Task PrepareUndoAsync(GraphDatabaseSession session)
    {
        await session.ExecuteAsync("CREATE INDEX by_k FOR (n:N) ON (n.k)");
        await session.ExecuteAsync("CREATE INDEX by_p FOR (n:N) ON (n.p)");
        await session.ExecuteAsync("CREATE FULLTEXT INDEX ft FOR (n:N) ON EACH [n.p]");
        await session.ExecuteAsync("INSERT (:Hub)");
        await WriteUndoAsync(session, 1, 0);
    }

    private static async Task<Func<Task>> SetUndoSavepointAsync(GraphDatabase database, GraphDatabaseSession session, string name)
    {
        await session.ExecuteAsync("SAVEPOINT " + name);
        return async () => await session.ExecuteAsync("ROLLBACK TO SAVEPOINT " + name);
    }

    private static async Task WriteUndoAsync(GraphDatabaseSession session, int seed, int part, bool oneStatement = false)
    {
        var random = new Random(seed * 10 + part);
        string[] words = ["green", "blue", "red"];
        int size = part is 0 or 4 ? 8 : 60;
        if (oneStatement)
        {
            await InsertAsync(5_000, 600);
            return;
        }
        for (int round = part is 0 or 4 ? 2 : 10; round > 0; round--)
        {
            int first = random.Next(800), second = random.Next(800);
            await session.ExecuteAsync($"MATCH (n:N) WHERE n.k >= {first} AND n.k < {first + size} DETACH DELETE n");
            await InsertAsync(first, size);
            await session.ExecuteAsync($"MATCH (n:N) WHERE n.k >= {second} AND n.k < {second + size / 2} SET n.p = {Text()}");
            // A label and a relationship type of the part, so the undo takes new names away too.
            await session.ExecuteAsync($"MATCH (h:Hub), (n:N) WHERE n.k >= {second} AND n.k < {second + size / 4} SET n:P{part} INSERT (h)-[:T{part} {{v:{round}}}]->(n)");
        }

        async Task InsertAsync(int first, int count) => await session.ExecuteAsync("INSERT "
            + string.Join(",", Enumerable.Range(first, count).Select(k => $"(:N {{k:{k},p:{Text()}}})")));

        string Text() => $"'{words[random.Next(3)]} w{random.Next(40)} {new string((char)('a' + random.Next(26)), 80)}'";
    }

    private static async Task<string> ReadUndoAsync(GraphDatabaseSession session)
    {
        var rows = new List<string>();
        foreach (string query in new[]
        {
            "MATCH (n:N) RETURN n.k, n.p ORDER BY n.k",
            "MATCH (n:N) WHERE n.k = 7 RETURN n.p",
            "MATCH (n:N) WHERE n.p >= 'blue' AND n.p < 'blue w9' RETURN n.k ORDER BY n.k",
            "MATCH (n) SEARCH n IN (FULLTEXT INDEX ft FOR 'w7') RETURN n.k ORDER BY n.k",
            "MATCH (n:P0) RETURN n.k ORDER BY n.k",
            "MATCH (n:P1) RETURN n.k ORDER BY n.k",
            "MATCH (n:P2) RETURN n.k ORDER BY n.k",
            "MATCH (:Hub)-[r]->(n:N) RETURN n.k, r.v ORDER BY n.k, r.v",
            "MATCH (:Hub)-[r:T3]->(n:N) RETURN n.k, r.v ORDER BY n.k, r.v",
        })
        {
            await using var result = (await session.ExecuteAsync(query)).ShouldBeAssignableTo<DatabaseResultSet>();
            await foreach (var row in result.GetRowsAsync())
            { rows.Add(string.Join(",", Enumerable.Range(0, row.FieldCount).Select(row.GetValue))); }
            rows.Add("|");
        }
        return string.Join("/", rows);
    }
}
