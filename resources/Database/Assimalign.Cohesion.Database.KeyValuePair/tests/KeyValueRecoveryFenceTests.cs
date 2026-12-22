using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// Recovery must retain the evidence for every unfinished writer until both purges finish.
/// </summary>
public sealed class KeyValueRecoveryFenceTests
{
    /// <summary>
    /// Interrupt the real primary purge after record scrub and recover the same files again.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: Failed primary purge preserves the journal for retry")]
    public async Task OpenDatabaseAsync_InterruptedPrimaryPurge_ShouldRetainWriterEvidenceForRetryAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var (writer, leaf) = await CaptureCrashAsync(root.FullName, token);
            string journal = Path.Combine(root.FullName, "kv", "keyvalue.log");
            var evidence = File.ReadAllBytes(journal);
            evidence.ShouldNotBeEmpty();
            var files = new FailingIndexPurgeStorageStrategy(root.FullName, leaf);
            await using var engine = KeyValueDatabaseEngine.Create("recovery", new()
            {
                StorageStrategy = files,
                Durability = StorageCommitDurability.Synchronous,
            });

            // Act
            var failure = await Should.ThrowAsync<InvalidOperationException>(async () =>
                await engine.OpenDatabaseAsync("kv", token));

            // Assert
            failure.ShouldBeSameAs(files.Failure);
            engine.TryGetDatabase("kv", out _).ShouldBeFalse();
            // The row scrub committed before the leaf write failed. Its commit must
            // follow the original lifecycle records, which the next open still needs.
            var retained = File.ReadAllBytes(journal);
            retained.Length.ShouldBeGreaterThanOrEqualTo(evidence.Length);
            retained.AsSpan().StartsWith(evidence).ShouldBeTrue();
            JournalFrames.Carries(retained.AsSpan(evidence.Length), JournalRecordType.CommitTransaction).ShouldBeTrue();
            files.Data!.OfflineError!.Cause.ShouldBe(StorageOfflineCause.RecoveryInterrupted);
            files.Catalog!.OfflineError.ShouldBeSameAs(files.Data.OfflineError);

            var recovered = await engine.OpenDatabaseAsync("kv", token);
            await using var reader = await recovered.CreateSessionAsync(token);
            (await recovered.GetAsync(reader, new byte[] { 1 }, token)).ShouldNotBeNull();
            (await recovered.GetAsync(reader, new byte[] { 2 }, token)).ShouldBeNull();
            using (var rows = recovered.DataStorage.GetUnitIterator(1))
            {
                rows.MoveNext().ShouldBeTrue();
                RecordVersionStamp.ReadStamps(rows.Current.Data.Span).Writer.ShouldNotBe(writer);
                rows.MoveNext().ShouldBeFalse();
            }

            // A point lookup could hide a dangling leaf entry. A second physical purge
            // for precisely this writer must find neither an entry nor a tombstone.
            using var check = recovered.DataStorage.BeginTransaction();
            (await recovered.IndexManager.PurgeWritersAsync(check, new HashSet<TransactionSequence> { writer }, token))
                .ShouldBe(0L);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<(TransactionSequence Writer, long Leaf)> CaptureCrashAsync(string root, CancellationToken token)
    {
        string source = Path.Combine(root, "source");
        await using var engine = KeyValueDatabaseEngine.Create("source", new()
        {
            RootPath = source,
            Durability = StorageCommitDurability.Synchronous,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("kv", token);
        await using var session = await database.CreateSessionAsync(token);
        await database.PutAsync(session, new byte[] { 1 }, new byte[] { 11 }, cancellationToken: token);
        database.Coordinator.Checkpoint(token);

        await using var transaction = await session.BeginTransactionAsync(token);
        await database.PutAsync(session, new byte[] { 2 }, new byte[] { 22 }, cancellationToken: token);
        database.DataStorage.WriteAheadJournal.Flush();
        // Copy the committed physical bracket before the session records its logical decision.
        var destination = Directory.CreateDirectory(Path.Combine(root, "kv"));
        foreach (string path in Directory.GetFiles(Path.Combine(source, "kv")))
        {
            using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var output = File.Create(Path.Combine(destination.FullName, Path.GetFileName(path)));
            await input.CopyToAsync(output, token);
        }
        return (transaction.Context.Sequence, database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().RootPageId);
    }
}
