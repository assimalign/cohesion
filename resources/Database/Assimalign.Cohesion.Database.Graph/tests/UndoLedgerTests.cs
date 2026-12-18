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

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(TestObjects.GraphConcurrencyCollection))]
public sealed class UndoLedgerTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Mixed indexed writes match a twin without discarded work")]
    [InlineData(17, "F3C9943446511A13AD9946BEE0E79EB7FBF383FDF39D9E50006CC571192DBEFC")]
    [InlineData(83, "7A67AACB8CBAEF68076CD9A1B83AEE39C6C1C5055232B2B44B1E526B1A2A8986")]
    public async Task ExecuteAsync_MixedUndo_ShouldMatchCommittedTwin(int seed, string digest)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("undo", new());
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
                await session.ExecuteAsync($"MATCH (:Hub)-[r:LINK]->(:Leaf) SET r.v={step}", cancellationToken: CancellationToken.None);
                if (discard)
                {
                    var point = await database.Coordinator.CreateSavepointAsync(transaction.Context, CancellationToken.None);
                    await DeleteAsync(key);
                    await WriteAsync(key, "discarded", insert: true);
                    await session.ExecuteAsync("MATCH (:Hub)-[r:LINK]->(:Leaf) DELETE r", cancellationToken: CancellationToken.None);
                    await session.ExecuteAsync("MATCH (a:Hub),(b:Leaf) INSERT (a)-[:LINK {v:999}]->(b)", cancellationToken: CancellationToken.None);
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
                    ? $"INSERT (:N {{k:{id},p:'{word}'}})"
                    : $"MATCH (n:N) WHERE n.k={id} SET n.p='{word}'", cancellationToken: CancellationToken.None);
            }

            async Task DeleteAsync(int id)
            {
                await session.ExecuteAsync($"MATCH (n:N) WHERE n.k={id} DELETE n", cancellationToken: CancellationToken.None);
            }
        }
    }

    private static async Task PrepareAsync(GraphDatabaseSession session)
    {
        await session.ExecuteAsync("CREATE INDEX by_k FOR (n:N) ON (n.k)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE TEXT INDEX words FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT (:Hub)-[:LINK {v:1}]->(:Leaf)", cancellationToken: CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Undo limit discards only the refused statement and allows either transaction end")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_LedgerFull_ShouldKeepEarlierWorkUsable(bool commit)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("limit", new() { UndoLedgerLimit = 17 * 1024 });
        var database = await engine.CreateDatabaseAsync("limit", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await PrepareAsync(session);
        string empty = await ScanAsync(session);
        await using var transaction = await session.BeginTransactionAsync();
        await session.ExecuteAsync("INSERT (:N {k:0,p:'green'})", cancellationToken: CancellationToken.None);
        string prefix = await ScanAsync(session);
        prefix.ShouldNotBe(empty);
        string batch = "FOR x IN [" + string.Join(",", Enumerable.Range(1, 100)) + "] INSERT (:N {k:x,p:'blue'})";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(batch, cancellationToken: CancellationToken.None));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CG05020");
        failure.Message.ShouldContain("transaction undo ledger limit");
        failure.Message.ShouldContain("Commit in smaller transactions");
        (await ScanAsync(session)).ShouldBe(prefix);
        await session.ExecuteAsync("INSERT (:N {k:1,p:'green'})", cancellationToken: CancellationToken.None);
        string continued = await ScanAsync(session);
        continued.ShouldNotBe(prefix);
        if (commit) { await transaction.CommitAsync(); }
        else { await transaction.RollbackAsync(); }
        (await ScanAsync(session)).ShouldBe(commit ? continued : empty);
        await session.ExecuteAsync("INSERT (:N {k:2,p:'green'})", cancellationToken: CancellationToken.None);
        (await ScanAsync(session)).ShouldNotBe(empty);
    }

    private static async Task FailAsync(GraphDatabaseSession session)
    {
        var request = GraphQueryRequest.FromGql("INSERT (:N {k:100,p:'blue'})", null,
            new Protocol.GraphQueryLimits { MemoryBytes = 1 });
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(request, CancellationToken.None));
        error.Diagnostics[0].Code.ShouldBe("CG05020");
    }

    private static async Task<string> ScanAsync(GraphDatabaseSession session)
    {
        var rows = new List<string>();
        string[] queries =
        [
            "MATCH (n:N) RETURN n.k,n.p ORDER BY n.k",
            "MATCH (n:N) WHERE n.k=3 RETURN n.p",
            "MATCH (n:N) WHERE n.p CONTAINS 'blue' RETURN n.k ORDER BY n.k",
            "MATCH (:Hub)-[r:LINK]->(:Leaf) RETURN r.v ORDER BY r.v",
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
