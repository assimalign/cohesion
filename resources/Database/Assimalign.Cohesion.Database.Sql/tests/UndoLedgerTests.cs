using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class UndoLedgerTests
{
    private readonly ITestOutputHelper _output;

    public UndoLedgerTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - A transaction with 200 MiB of undo ends in a heap that cannot hold its undo")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_ThreeTimesTheDefaultLimit_ShouldEndInSmallHeap(bool commit)
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, 192 * 1024 * 1024, ExecuteAsync_ThreeTimesTheDefaultLimit_ShouldEndInSmallHeap, commit);
            return;
        }
        const int rows = 2_000;
        using var root = new SpillRoot("");
        await using var engine = SqlDatabaseEngine.Create("huge", new() { RootPath = root.DirectoryPath });
        var database = await engine.CreateDatabaseAsync("huge");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE items (k INT PRIMARY KEY, p TEXT)");
        foreach (string index in new[] { "a ON items(p)", "b ON items(p, k)", "c ON items(p DESC)" })
        {
            await session.ExecuteAsync("CREATE INDEX " + index);
        }
        for (int k = 0; k < rows; k += 200)
        {
            await session.ExecuteAsync("INSERT INTO items VALUES " + string.Join(",", Enumerable.Range(k, 200)
                .Select(key => $"({key},'0{key * 7919L % 1_000_003:D7}{new string('x', 940)}')")));
        }
        string committed = await ReadAsync();
        long idle = GC.GetTotalMemory(forceFullCollection: true), peak = 0;
        await using var transaction = await session.BeginTransactionAsync();

        // Act
        string written = committed;
        for (int round = 0; root.CountFiles() < 6; round++)
        {
            char letter = (char)('a' + round % 26);
            await session.ExecuteAsync($"UPDATE items SET p = '{letter}' || SUBSTRING(p FROM 2)");
            written = letter + committed[1..];
            peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true) - idle);
        }
        long spilled = root.CountBytes();
        if (commit) { await transaction.CommitAsync(); }
        else { await transaction.RollbackAsync(); }

        // Assert
        _output.WriteLine($"{spilled >> 20} MiB in files, {peak >> 20} MiB more in memory");
        spilled.ShouldBeGreaterThan(192L << 20);
        peak.ShouldBeLessThan(128L << 20);
        root.CountFiles().ShouldBe(0);
        (await ReadAsync()).ShouldBe(commit ? written : committed);

        async Task<string> ReadAsync()
        {
            await using var result = (await session.ExecuteAsync("SELECT MIN(p), COUNT(*), SUM(k) FROM items WHERE p >= '0'"))
                .ShouldBeAssignableTo<DatabaseResultSet>();
            var values = new List<object?>();
            await foreach (var row in result.GetRowsAsync()) { values.AddRange([row.GetValue(0), row.GetValue(1), row.GetValue(2)]); }
            return string.Join(",", values);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Mixed indexed writes match a twin without discarded work")]
    [InlineData(17, "16887C79B3C9394254593643B9A6990058D75453FDA45BDC554E7201272F36D0")]
    [InlineData(83, "93B37D2424D12F90046C701690408ED8A429A63EF37A61D07C3CD177C01F5E6C")]
    public async Task ExecuteAsync_MixedUndo_ShouldMatchCommittedTwin(int seed, string digest)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("undo", new());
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
                    ? $"INSERT INTO items VALUES ({id},'{word}')"
                    : $"UPDATE items SET p='{word}' WHERE k={id}", cancellationToken: CancellationToken.None);
            }

            async Task DeleteAsync(int id)
            {
                await session.ExecuteAsync($"DELETE FROM items WHERE k={id}", cancellationToken: CancellationToken.None);
            }
        }
    }

    private static async Task PrepareAsync(SqlDatabaseSession session)
    {
        await session.ExecuteAsync("CREATE TABLE items (k INT PRIMARY KEY, p TEXT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX by_p ON items(p)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX words ON items USING FULLTEXT(p)", cancellationToken: CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Undo limit discards only the refused statement and allows either transaction end")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_LedgerFull_ShouldKeepEarlierWorkUsable(bool commit)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("limit", new() { UndoLedgerLimit = 16 * 1024 });
        var database = await engine.CreateDatabaseAsync("limit", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await PrepareAsync(session);
        string empty = await ScanAsync(session);
        await using var transaction = await session.BeginTransactionAsync();
        await session.ExecuteAsync("INSERT INTO items VALUES (0,'green')", cancellationToken: CancellationToken.None);
        string prefix = await ScanAsync(session);
        prefix.ShouldNotBe(empty);
        string batch = "INSERT INTO items VALUES " + string.Join(",",
                Enumerable.Range(1, 300).Select(i => $"({i},'blue')"));

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(batch, cancellationToken: CancellationToken.None));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS05067");
        failure.Message.ShouldContain("transaction undo ledger limit");
        failure.Message.ShouldContain("Commit in smaller transactions");
        var limit = failure.InnerException.ShouldBeOfType<TransactionUndoLimitException>();
        failure.Message.ShouldContain($"{limit.ChargedBytes} bytes charged");
        var wrapped = new AggregateException(new InvalidOperationException("wrapped", limit));
        var translated = database.TranslateFailure(wrapped).ShouldBeAssignableTo<DatabaseException>();
        translated.Diagnostics[0].Code.ShouldBe("CS05067");
        translated.InnerException.ShouldBeSameAs(wrapped);
        (await ScanAsync(session)).ShouldBe(prefix);
        await session.ExecuteAsync("INSERT INTO items VALUES (1,'green')", cancellationToken: CancellationToken.None);
        string continued = await ScanAsync(session);
        continued.ShouldNotBe(prefix);
        if (commit) { await transaction.CommitAsync(); }
        else { await transaction.RollbackAsync(); }
        (await ScanAsync(session)).ShouldBe(commit ? continued : empty);
        await session.ExecuteAsync("INSERT INTO items VALUES (2,'green')", cancellationToken: CancellationToken.None);
        (await ScanAsync(session)).ShouldNotBe(empty);
    }

    private static async Task FailAsync(SqlDatabaseSession session)
    {
        await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("INSERT INTO items VALUES (100,'blue'),(0,'red')", cancellationToken: CancellationToken.None));
    }

    private static async Task<string> ScanAsync(SqlDatabaseSession session)
    {
        var rows = new List<string>();
        string[] queries =
        [
            "SELECT k,p FROM items ORDER BY k",
            "SELECT k FROM items WHERE p='green' ORDER BY k",
            "SELECT k FROM items WHERE to_tsvector(p) @@ to_tsquery('blue') ORDER BY k",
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
