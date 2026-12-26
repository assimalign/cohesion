using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Execution;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const string undoCode = "CD05018";
    private const string undoFolder = "document";
    private static bool UndoRefusalAborts => true;

    private static DocumentDatabaseEngineBuilder CreateSpillBuilder(SpillRoot root)
    {
        var builder = CreateBuilder();
        builder.Options.RootPath = root.DirectoryPath;
        builder.Options.UndoMemoryLimit = undoMemory;
        // The copy of a crash needs idle background writers.
        builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        return builder;
    }

    private static async Task PrepareUndoAsync(DocumentDatabaseSession session)
    {
        await session.CreateCollectionAsync("undone");
        await session.ExecuteAsync("CREATE UNIQUE INDEX by_k ON undone(k)");
        await session.ExecuteAsync("CREATE INDEX by_p ON undone(p)");
        await session.ExecuteAsync("CREATE INDEX words ON undone(p) USING FTS");
        await session.ExecuteAsync("CREATE VECTOR INDEX vec ON undone (v VECTOR) WITH {\"dimension\":2,\"similarity\":\"euclidean\"}");
        await session.ExecuteAsync("CREATE INDEX tags_ix ON undone (DISTINCT ARRAY v FOR v IN tags END)");
        await WriteUndoAsync(session, 1, 0);
    }

    private static async Task<Func<Task>> SetUndoSavepointAsync(DocumentDatabase database, DocumentDatabaseSession session, string name)
    {
        await session.ExecuteAsync("SAVEPOINT " + name);
        return async () => await session.ExecuteAsync("ROLLBACK TO SAVEPOINT " + name);
    }

    private static async Task WriteUndoAsync(DocumentDatabaseSession session, int seed, int part, bool oneStatement = false)
    {
        var random = new Random(seed * 10 + part);
        string[] words = ["green", "blue", "red"];
        int size = part is 0 or 4 ? 10 : 80;
        if (oneStatement)
        {
            await InsertAsync(5_000, 1_000);
            return;
        }
        for (int round = part is 0 or 4 ? 2 : 10; round > 0; round--)
        {
            int first = random.Next(1_000), second = random.Next(1_000);
            await session.ExecuteAsync($"DELETE FROM undone WHERE k >= {first} AND k < {first + size}");
            await InsertAsync(first, size);
            await session.ExecuteAsync($"UPDATE undone SET p = {Text()}, tags = ['x{random.Next(5)}'] WHERE k >= {second} AND k < {second + size / 2}");
        }

        async Task InsertAsync(int first, int count) => await session.ExecuteAsync("INSERT INTO undone (KEY, VALUE) VALUES "
            + string.Join(",", Enumerable.Range(first, count).Select(k =>
                $"('k{k}',{{k:{k},p:{Text()},tags:['x{random.Next(5)}','x{random.Next(5)}'],v:{(k % 20 == 0 ? $"[{k},{random.Next(9)}]" : "null")}}})")));

        string Text() => $"'{words[random.Next(3)]} w{random.Next(40)} {new string((char)('a' + random.Next(26)), 80)}'";
    }

    private static async Task<string> ReadUndoAsync(DocumentDatabaseSession session)
    {
        var rows = new List<string>();
        foreach (string query in new[]
        {
            "SELECT d.k, d.p FROM undone d ORDER BY d.k",
            "SELECT d.p FROM undone d WHERE d.k = 7",
            "SELECT d.k FROM undone d WHERE d.p >= 'blue' AND d.p < 'blue w9' ORDER BY d.k",
            "SELECT d.k FROM undone d WHERE SEARCH(d,'w7') ORDER BY d.k",
            "SELECT d.k FROM undone d WHERE ANY x IN d.tags SATISFIES x='x3' END ORDER BY d.k",
            "SELECT d.k, ANN_DISTANCE(d.v,[0,0],'L2') AS dist FROM undone d ORDER BY dist LIMIT 5",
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
