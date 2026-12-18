using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class UndoLedgerTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Documents] - Mixed indexed writes match a twin without discarded work")]
    [InlineData(17, "236253765B77C41279F3F47CBE57A827F702766929A3C2FA9D05BEDD2103258C")]
    [InlineData(83, "8BA44AB497E380D0C8733252C2EFBD337A0ACCE32007BADF0A05F25FAD1FC67D")]
    public async Task ExecuteAsync_MixedUndo_ShouldMatchCommittedTwin(int seed, string digest)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("undo", new());
        string[] words = ["green", "blue", "blue sky", "green sky"];

        // Act
        string actual = await ReplayAsync(true);
        string twin = await ReplayAsync(false);

        // Assert
        actual.ShouldBe(twin);
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actual))).ShouldBe(digest);

        async Task<string> ReplayAsync(bool discard)
        {
            var random = new Random(seed);
            var database = await engine.CreateDatabaseAsync(discard ? "subject" : "twin", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await PrepareAsync(session);
            for (int id = 0; id < 8; id++) { await WriteAsync(id, "green", insert: true); }
            if (discard) { await FailAsync(session); }

            for (int step = 0; step < 12; step++)
            {
                int key = random.Next(8);
                string value = words[random.Next(words.Length)];
                bool abort = step % 4 == 1;
                if (abort && !discard) { continue; }

                await using var transaction = await session.BeginTransactionAsync();
                await WriteAsync(key, value);
                if (discard)
                {
                    var point = await database.Coordinator.CreateSavepointAsync(transaction.Context, CancellationToken.None);
                    await DeleteAsync(key);
                    await WriteAsync(key, "discarded", insert: true);
                    await WriteAsync(99, "blue", insert: true);
                    await database.Coordinator.RollbackToSavepointAsync(transaction.Context, point, CancellationToken.None);
                    await database.Coordinator.ReleaseSavepointAsync(transaction.Context, point, CancellationToken.None);
                }
                int replaced = (key + 1) % 8;
                await DeleteAsync(replaced);
                await WriteAsync(replaced, "blue", insert: true);
                if (abort) { await transaction.RollbackAsync(); }
                else { await transaction.CommitAsync(); }
            }
            return await ScanAsync(session);

            async Task WriteAsync(int id, string word, bool insert = false)
            {
                await session.ExecuteAsync(insert
                    ? $"INSERT INTO items (KEY, VALUE) VALUES ('k{id}',{{k:{id},p:'{word}',tags:['{word}','{word}']}})"
                    : $"UPDATE items SET p='{word}', tags=['{word}'] WHERE k={id}", cancellationToken: CancellationToken.None);
            }

            async Task DeleteAsync(int id)
            {
                await session.ExecuteAsync($"DELETE FROM items WHERE k={id}", cancellationToken: CancellationToken.None);
            }
        }
    }

    private static async Task PrepareAsync(DocumentDatabaseSession session)
    {
        await session.CreateCollectionAsync("items", CancellationToken.None);
        await session.ExecuteAsync("CREATE UNIQUE INDEX by_k ON items(k)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX words ON items(p) USING FTS", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX tags_ix ON items (DISTINCT ARRAY v FOR v IN tags END)", cancellationToken: CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Documents] - Undo limit discards only the refused statement and allows either transaction end")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_LedgerFull_ShouldKeepEarlierWorkUsable(bool commit)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("limit", new() { UndoLedgerLimit = 16 * 1024 });
        var database = await engine.CreateDatabaseAsync("limit", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await PrepareAsync(session);
        string empty = await ScanAsync(session);
        await using var transaction = await session.BeginTransactionAsync();
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('k0',{k:0,p:'green',tags:['green','green']})", cancellationToken: CancellationToken.None);
        string prefix = await ScanAsync(session);
        prefix.ShouldNotBe(empty);
        string batch = "INSERT INTO items (KEY, VALUE) VALUES " + string.Join(",",
                Enumerable.Range(1, 200).Select(i => $"('k{i}',{{k:{i},p:'blue',tags:['blue']}})"));

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(batch, cancellationToken: CancellationToken.None));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CD05018");
        failure.Message.ShouldContain("transaction undo ledger limit");
        failure.Message.ShouldContain("Commit in smaller transactions");
        (await ScanAsync(session)).ShouldBe(prefix);
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('k1',{k:1,p:'green',tags:['green','green']})", cancellationToken: CancellationToken.None);
        string continued = await ScanAsync(session);
        continued.ShouldNotBe(prefix);
        if (commit) { await transaction.CommitAsync(); }
        else { await transaction.RollbackAsync(); }
        (await ScanAsync(session)).ShouldBe(commit ? continued : empty);
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('k2',{k:2,p:'green',tags:['green','green']})", cancellationToken: CancellationToken.None);
        (await ScanAsync(session)).ShouldNotBe(empty);
    }

    private static async Task FailAsync(DocumentDatabaseSession session)
    {
        await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('k0',{k:0,p:'blue'})", cancellationToken: CancellationToken.None));
    }

    private static async Task<string> ScanAsync(DocumentDatabaseSession session)
    {
        var rows = new List<string>();
        string[] queries =
        [
            "SELECT d.k,d.p FROM items d ORDER BY d.k",
            "SELECT d.p FROM items d WHERE d.k=3",
            "SELECT d.k FROM items d WHERE SEARCH(d,'blue') ORDER BY d.k",
            "SELECT d.k FROM items d WHERE ANY x IN d.tags SATISFIES x='blue' END ORDER BY d.k",
        ];
        foreach (string query in queries)
        {
            await using var result = (await session.ExecuteAsync(query, cancellationToken: CancellationToken.None))
                .ShouldBeAssignableTo<DatabaseResultSet>();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                rows.Add(string.Join(",", Enumerable.Range(0, row.FieldCount).Select(row.GetValue)));
            }
            rows.Add("|");
        }
        return string.Join("/", rows);
    }
}
