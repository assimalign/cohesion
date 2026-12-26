using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql;

// Deviates from RootNamespace to bind the shared engine tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const string undoCode = "CS05067";
    private const string undoFolder = "";
    private static bool UndoRefusalAborts => false;

    private static SqlDatabaseEngineBuilder CreateSpillBuilder(SpillRoot root)
    {
        var builder = CreateBuilder();
        builder.Options.RootPath = root.DirectoryPath;
        builder.Options.UndoMemoryLimit = undoMemory;
        // The copy of a crash needs idle background writers.
        builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        return builder;
    }

    private static async Task PrepareUndoAsync(SqlDatabaseSession session)
    {
        await session.ExecuteAsync("CREATE TABLE undone (k INT PRIMARY KEY, p TEXT)");
        await session.ExecuteAsync("CREATE INDEX by_p ON undone(p)");
        await session.ExecuteAsync("CREATE INDEX words ON undone USING FULLTEXT(p)");
        await WriteUndoAsync(session, 1, 0);
    }

    private static async Task<Func<Task>> SetUndoSavepointAsync(SqlDatabase database, SqlDatabaseSession session, string name)
    {
        await session.ExecuteAsync("SAVEPOINT " + name);
        return async () => await session.ExecuteAsync("ROLLBACK TO SAVEPOINT " + name);
    }

    private static async Task WriteUndoAsync(SqlDatabaseSession session, int seed, int part, bool oneStatement = false)
    {
        var random = new Random(seed * 10 + part);
        string[] words = ["green", "blue", "red"];
        int size = part is 0 or 4 ? 20 : 100;
        if (oneStatement)
        {
            await InsertAsync(5_000, 1_500);
            return;
        }
        for (int round = part is 0 or 4 ? 2 : 10; round > 0; round--)
        {
            int first = random.Next(1_500), second = random.Next(1_500);
            await session.ExecuteAsync($"DELETE FROM undone WHERE k >= {first} AND k < {first + size}");
            await InsertAsync(first, size);
            await session.ExecuteAsync($"UPDATE undone SET p = {Text()} WHERE k >= {second} AND k < {second + size / 2}");
        }

        async Task InsertAsync(int first, int count) => await session.ExecuteAsync("INSERT INTO undone VALUES "
            + string.Join(",", Enumerable.Range(first, count).Select(k => $"({k},{Text()})")));

        string Text() => $"'{words[random.Next(3)]} w{random.Next(40)} {new string((char)('a' + random.Next(26)), 80)}'";
    }

    private static async Task<string> ReadUndoAsync(SqlDatabaseSession session)
    {
        var rows = new List<string>();
        foreach (string query in new[]
        {
            "SELECT k, p FROM undone ORDER BY k",
            "SELECT k FROM undone WHERE p >= 'blue' AND p < 'blue w9' ORDER BY k",
            "SELECT k FROM undone WHERE to_tsvector(p) @@ to_tsquery('w7') ORDER BY k",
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
