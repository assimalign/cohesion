using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

[Collection(nameof(KeyValueDatabaseEventSourceCollection))]
public sealed class UndoLedgerTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Mixed indexed writes match a twin without discarded work")]
    [InlineData(17, "27676ED0E652EC625AF411819124DC95C46BC78BFC108DC78CDA2CD9A1030477")]
    [InlineData(83, "5DC40BD74E99BEB7E8FD42A642C27E320662A19BE152E494E069C66E1EBF60B3")]
    public async Task ExecuteAsync_MixedUndo_ShouldMatchCommittedTwin(int seed, string digest)
    {
        // Arrange
        await using var engine = KeyValueDatabaseEngine.Create("undo", new());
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
                await database.PutAsync(session, new byte[] { (byte)id }, Encoding.UTF8.GetBytes(word), cancellationToken: CancellationToken.None);
            }

            async Task DeleteAsync(int id)
            {
                (await database.TryDeleteAsync(session, new byte[] { (byte)id }, cancellationToken: CancellationToken.None)).ShouldBeTrue();
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Undo limit discards only the refused statement and allows either transaction end")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_LedgerFull_ShouldKeepEarlierWorkUsable(bool commit)
    {
        // Arrange
        await using var engine = KeyValueDatabaseEngine.Create("limit", new() { UndoLedgerLimit = 16 * 1024 + 256 });
        var database = await engine.CreateDatabaseAsync("limit", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string empty = await ScanAsync(session);
        await using var transaction = await session.BeginTransactionAsync();
        await database.PutAsync(session, new byte[] { 0 }, "green"u8.ToArray(), cancellationToken: CancellationToken.None);
        string prefix = await ScanAsync(session);
        prefix.ShouldNotBe(empty);
        var batch = new KeyValueWriteRequest([.. Enumerable.Range(1, 1_000).Select(id =>
            new KeyValuePutRequest(BitConverter.GetBytes(id), "green"u8.ToArray()))]);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(batch, CancellationToken.None));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CV05004");
        failure.Message.ShouldContain("transaction undo ledger limit");
        failure.Message.ShouldContain("Commit in smaller transactions");
        var limit = failure.InnerException.ShouldBeOfType<TransactionUndoLimitException>();
        failure.Message.ShouldContain($"{limit.ChargedBytes} bytes charged");
        var wrapped = new AggregateException(new InvalidOperationException("wrapped", limit));
        var translated = database.TranslateFailure(wrapped).ShouldBeAssignableTo<DatabaseException>();
        translated.Diagnostics[0].Code.ShouldBe("CV05004");
        translated.InnerException.ShouldBeSameAs(wrapped);
        (await ScanAsync(session)).ShouldBe(prefix);
        (await database.GetAsync(session, BitConverter.GetBytes(1), CancellationToken.None)).ShouldBeNull();
        await database.PutAsync(session, new byte[] { 0 }, "ochre"u8.ToArray(), cancellationToken: CancellationToken.None);
        string continued = await ScanAsync(session);
        continued.ShouldNotBe(prefix);
        if (commit) { await transaction.CommitAsync(); }
        else { await transaction.RollbackAsync(); }
        (await ScanAsync(session)).ShouldBe(commit ? continued : empty);
        await database.PutAsync(session, new byte[] { 2 }, "green"u8.ToArray(), cancellationToken: CancellationToken.None);
        (await ScanAsync(session)).ShouldNotBe(empty);
    }

    private static async Task FailAsync(KeyValueDatabaseSession session)
    {
        var database = session.Database;
        KeyValueOperationExecutor.AfterWritesApplied = () => throw new InvalidOperationException();
        try
        {
            await Should.ThrowAsync<InvalidOperationException>(async () =>
                await database.PutAsync(session, new byte[] { 100 }, "blue"u8.ToArray(), cancellationToken: CancellationToken.None));
        }
        finally { KeyValueOperationExecutor.AfterWritesApplied = null; }
    }

    private static async Task<string> ScanAsync(KeyValueDatabaseSession session)
    {
        var rows = new List<string>();
        await KeyValueStatisticsTests.AssertMatchesScanAsync(session, CancellationToken.None);
        await foreach (var entry in session.Database.ScanAsync(session, cancellationToken: CancellationToken.None))
        {
            var value = (await session.Database.GetAsync(session, entry.Key, CancellationToken.None))!.Value;
            value.Value.ToArray().ShouldBe(entry.Value.ToArray());
            rows.Add(Convert.ToHexString(entry.Key.Span) + "=" + Encoding.UTF8.GetString(entry.Value.Span));
        }
        return string.Join("/", rows);
    }
}
