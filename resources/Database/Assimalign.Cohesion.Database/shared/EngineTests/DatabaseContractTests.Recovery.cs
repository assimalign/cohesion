using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

// Deviates from RootNamespace because the five model test projects supply their own sessions and writes.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - An interruption after a recovery commit preserves the journal for a second open")]
    [InlineData(nameof(InvalidOperationException))]
    [InlineData(nameof(OutOfMemoryException))]
    [InlineData(nameof(OperationCanceledException))]
    public async Task OpenDatabaseAsync_InterruptedScrub_ShouldKeepTheJournalForRetry(string kind)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = await CaptureUnfinishedAsync(root, [], CancellationToken.None);
            string journal = Path.Combine(directory, DataSet + ".log");
            byte[] image = File.ReadAllBytes(journal);
            // The scrub preserves every verified byte. It must discard spare capacity
            // before extending the interrupted cycle.
            byte[] evidence = image[..checked((int)JournalFrames.UsedLength(image))];
            Exception injected = kind switch
            {
                nameof(InvalidOperationException) => new InvalidOperationException(),
                nameof(OutOfMemoryException) => new OutOfMemoryException(),
                nameof(OperationCanceledException) => new OperationCanceledException(),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
            var strategy = new HeaderReadStrategy(directory, 0) { Enabled = false };
            strategy.OnWritableOpen = storage =>
            {
                PagePinnedForWrite(storage) = _ =>
                {
                    WriteAheadLog(storage).Flush();
                    using var input = HeldFile.Open(journal);
                    if (input.Length <= evidence.Length) { return; }
                    input.Position = evidence.Length;
                    var tail = new byte[input.Length - evidence.Length];
                    input.ReadExactly(tail);
                    if (JournalFrames.Carries(tail, JournalRecordType.CommitTransaction)) { throw injected; }
                };
            };
            var builder = CreateBuilder();
            builder.Options.StorageStrategy = strategy;
            await using var engine = await builder.BuildAsync(CancellationToken.None);

            // Act
            var failure = await Record.ExceptionAsync(async () => await engine.OpenDatabaseAsync("sales", CancellationToken.None));

            // Assert
            failure.ShouldBeSameAs(injected);
            engine.TryGetDatabase("sales", out _).ShouldBeFalse();
            var retained = File.ReadAllBytes(journal);
            retained.AsSpan().StartsWith(evidence).ShouldBeTrue();
            JournalFrames.Carries(retained.AsSpan(evidence.Length), JournalRecordType.CommitTransaction).ShouldBeTrue();
            JournalFrames.Carries(retained.AsSpan(evidence.Length), JournalRecordType.Checkpoint).ShouldBeFalse();

            strategy.OnWritableOpen = null;
            var reopened = await engine.OpenDatabaseAsync("sales", CancellationToken.None);
            (await ReadDataAsync(reopened)).ShouldBe(7);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<string> CaptureUnfinishedAsync(string root, DeclaredPrincipal[] principals,
        CancellationToken cancellationToken, int writes = 65)
    {
        string source = Path.Combine(root, "source");
        var builder = CreateBuilder();
        builder.Options.RootPath = source;
        builder.Options.CheckpointInterval = TimeSpan.FromHours(1);
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
        builder.AddDatabase("sales", database => AddPrincipals(database, principals));
        await using var engine = await builder.BuildAsync(cancellationToken);
        var database = await engine.OpenDatabaseAsync("sales", cancellationToken);
        await WriteDataAsync(database);
        await using var session = await database.CreateSessionAsync(cancellationToken);
        await using var transaction = await session.BeginTransactionAsync(cancellationToken);
        // Scrub commits after 64 records. The next write pin sees that commit in the journal.
        for (int i = 0; i < writes; ++i) { await WriteUnfinishedAsync(database, session, 10 + i); }
        WriteAheadLog(database.DataStorage).Flush();

        string directory = Directory.CreateDirectory(Path.Combine(root, "sales")).FullName;
        foreach (string file in StorageFiles())
        {
            using var input = HeldFile.Open(Path.Combine(source, "sales", file));
            using var output = File.Create(Path.Combine(directory, file));
            await input.CopyToAsync(output, cancellationToken);
        }
        return directory;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "PagePinnedForWrite")]
    private static extern ref Action<PageId>? PagePinnedForWrite(Storage.Storage storage);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_WriteAheadLog")]
    private static extern StorageJournal WriteAheadLog(Storage.Storage storage);
}
