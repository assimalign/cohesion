using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Sql.Tests;

// A database that its engine did not close: what the next open reads, writes and releases (#2277).
public sealed class SqlOpenRecoveryTests
{
    private const int rowCount = 200;

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Open: Should replay the journal of a crashed database once and load its catalog once")]
    public async Task OpenDatabaseAsync_CrashedDatabase_ShouldReplayOnceAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        var image = await CrashAsync(token);
        var strategy = new ImageStorageStrategy(image);
        await using var engine = SqlDatabaseEngine.Create("replay", new() { StorageStrategy = strategy });

        // Act
        var database = await engine.OpenDatabaseAsync("sales", token);

        // Assert: one pass verifies and applies the records, one finds the records of each page, and the
        // check reads those of the catalog pages. A second replay would add at least one pass.
        strategy.JournalReadsAtOpen.ShouldBeLessThan(CountingMemoryStream.JournalReadBytes(image.Journal, 3));
        database.Catalog.ShouldBeSameAs(database.DataStorage.CheckedCatalog);
        await AssertRowsAsync(database, token);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Open: Should change no file at the open after a recovery")]
    public async Task OpenDatabaseAsync_AfterRecovery_ShouldChangeNothingAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        var strategy = new ImageStorageStrategy(await CrashAsync(token));
        await using var engine = SqlDatabaseEngine.Create("again", new() { StorageStrategy = strategy });
        await (await engine.OpenDatabaseAsync("sales", token)).DisposeAsync();

        // Act
        var database = await engine.OpenDatabaseAsync("sales", token);

        // Assert
        strategy.WritesAtOpen.ShouldBe(0);
        await AssertRowsAsync(database, token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Open: Should stop the recovery when the caller cancels, and recover at the next open")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OpenDatabaseAsync_CanceledRecovery_ShouldLeaveTheFilesAloneAsync(int passes)
    {
        // Arrange: cancel in the first read, in the pass that finds the records of each page, or in the check.
        var token = TestTimeout.Token();
        var image = await CrashAsync(token);
        var strategy = new ImageStorageStrategy(image);
        await using var engine = SqlDatabaseEngine.Create("cancel", new() { StorageStrategy = strategy });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        long boundary = CountingMemoryStream.JournalReadBytes(image.Journal, passes);
        int late = 0;
        strategy.JournalReading = () =>
        {
            if (cancellation.IsCancellationRequested) { late++; }
            else if (strategy.Journal!.BytesRead >= boundary) { cancellation.Cancel(); }
        };

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () => await engine.OpenDatabaseAsync("sales", cancellation.Token));

        // Assert
        cancellation.IsCancellationRequested.ShouldBeTrue();
        late.ShouldBeLessThanOrEqualTo(2, "one frame takes at most a few reads");
        AssertReleasedUnchanged(strategy);
        engine.TryGetDatabase("sales", out _).ShouldBeFalse();
        engine.FailedOpens.ShouldBeEmpty();
        strategy.JournalReading = null;
        await AssertRowsAsync(await engine.OpenDatabaseAsync("sales", token), token);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Open: Should recover at the next open when the caller cancels while the recovery writes")]
    public async Task OpenDatabaseAsync_CanceledWhileItWrites_ShouldRecoverAtTheNextOpenAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        var strategy = new ImageStorageStrategy(await CrashAsync(token));
        await using var engine = SqlDatabaseEngine.Create("cancel-write", new() { StorageStrategy = strategy });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        strategy.DataWritten = cancellation.Cancel;

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () => await engine.OpenDatabaseAsync("sales", cancellation.Token));

        // Assert: some recovered pages are in the data file, and the journal still holds every change.
        strategy.Data!.Writes.ShouldBeGreaterThan(0);
        AssertReleased(strategy);
        engine.FailedOpens.ShouldBeEmpty();
        strategy.DataWritten = null;
        await AssertRowsAsync(await engine.OpenDatabaseAsync("sales", token), token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Open: Should release every file and change none when the open fails")]
    [InlineData("header")]
    [InlineData("record")]
    [InlineData("device")]
    public async Task OpenDatabaseAsync_FailedOpen_ShouldReleaseTheFilesAsync(string cause)
    {
        // Arrange: the header page is empty, a record in the middle of the journal
        // has another format, or the journal cannot be read.
        var token = TestTimeout.Token();
        var image = await CrashAsync(token);
        if (cause == "header") { image.Data.AsSpan(0, Page.Size).Clear(); }
        if (cause == "record") { ChangeRecordFormat(image.Journal); }
        var strategy = new ImageStorageStrategy(image);
        if (cause == "device") { strategy.JournalReading = () => throw new IOException("Injected read failure."); }
        await using var engine = SqlDatabaseEngine.Create("failed", new() { StorageStrategy = strategy });

        // Act
        await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("sales", token));

        // Assert
        AssertReleasedUnchanged(strategy);
        engine.TryGetDatabase("sales", out _).ShouldBeFalse();
        engine.FailedOpens.ShouldHaveSingleItem().Name.ToString().ShouldBe("sales");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Open: Should refuse a storage that its strategy did not check")]
    public async Task OpenDatabaseAsync_UncheckedStorage_ShouldRefuseAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        var strategy = new ImageStorageStrategy(await CrashAsync(token)) { SkipsCheck = true };
        await using var engine = SqlDatabaseEngine.Create("unchecked", new() { StorageStrategy = strategy });

        // Act
        var failure = await Record.ExceptionAsync(async () => await engine.OpenDatabaseAsync("sales", token));

        // Assert
        failure.ShouldNotBeNull().GetBaseException().Message.ShouldBe("The storage strategy opened database 'sales' without its format check.");
        AssertReleased(strategy);
        engine.TryGetDatabase("sales", out _).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Create: Should refuse a declared and existing database from its header alone")]
    public async Task CreateDatabaseAsync_DeclaredExistingDatabase_ShouldNotReadTheJournalAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        var strategy = new ImageStorageStrategy(await CrashAsync(token));
        var builder = SqlDatabaseEngine.CreateBuilder("declared");
        builder.Options.StorageStrategy = strategy;
        builder.AddDatabase("sales");
        await using var engine = await builder.BuildAsync(token);
        await (await engine.OpenDatabaseAsync("sales", token)).DisposeAsync();

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await engine.CreateDatabaseAsync("sales", token));

        // Assert
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK03001");
        strategy.Journal!.BytesRead.ShouldBe(0);
        strategy.Data!.BytesRead.ShouldBeLessThanOrEqualTo(Page.Size);
        AssertReleasedUnchanged(strategy);
        await AssertRowsAsync(await engine.OpenDatabaseAsync("sales", token), token);
    }

    private static async Task<(byte[] Data, byte[] Journal)> CrashAsync(CancellationToken token)
    {
        var strategy = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("crash", new()
        {
            StorageStrategy = strategy,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
        });

        // The checkpoint writes the pages of the first round into the data file. The journal then holds the
        // second round, as changes of those pages.
        var database = await engine.CreateDatabaseAsync("sales", token);
        await ExecuteAsync(database, "CREATE TABLE orders (id INT PRIMARY KEY, round INT, note VARCHAR(500))", token);
        for (int id = 0; id < rowCount; id++) { await ExecuteAsync(database, $"INSERT INTO orders VALUES ({id}, 1, '{Note(id)}')", token); }
        database.Coordinator.Checkpoint(token);
        for (int id = 0; id < rowCount; id++) { await ExecuteAsync(database, $"UPDATE orders SET round = 2 WHERE id = {id}", token); }
        var image = strategy.CaptureDurableImages().GetDurableImage("sales");
        JournalFrames.UsedLength(image.Journal).ShouldBeGreaterThan(8L * Page.Size);
        return (image.Data, image.Journal);
    }

    private static async Task ExecuteAsync(SqlDatabase database, string sql, CancellationToken token)
    {
        await using var session = await database.CreateSessionAsync(token);
        (await session.ExecuteAsync(sql, cancellationToken: token)).Status.ShouldBe(DatabaseResultStatus.Success);
    }

    private static async Task AssertRowsAsync(SqlDatabase database, CancellationToken token)
    {
        await using var session = await database.CreateSessionAsync(token);
        await using var result = (await session.ExecuteAsync("SELECT id, round, note FROM orders ORDER BY id", cancellationToken: token))
            .ShouldBeAssignableTo<DatabaseResultSet>();
        int id = 0;
        await foreach (var row in result!.GetRowsAsync(token))
        {
            row.GetValue(0).ShouldBe(id);
            row.GetValue(1).ShouldBe(2);
            row.GetValue(2).ShouldBe(Note(id));
            id++;
        }
        id.ShouldBe(rowCount);
    }

    // Gives the first record after the middle of the journal another format version, with a valid checksum.
    private static void ChangeRecordFormat(byte[] journal)
    {
        const int prefixSize = 2 * sizeof(int);
        // Locate a complete frame by its LSN, including when the first
        // recovered byte lies partway through a reused piece.
        using var reader = StorageJournal.Create(new MemoryStream(journal));
        long middle = reader.Length / 2;
        long logical = 0;
        int offset = -1;
        foreach (var record in reader.ReadSequential())
        {
            if (logical >= middle)
            {
                int length = 26 + record.Payload.Length;
                for (int at = JournalFrames.PieceHeader; at <= journal.Length - prefixSize - length - sizeof(uint); at++)
                {
                    if (BinaryPrimitives.ReadInt32LittleEndian(journal.AsSpan(at)) != length
                        || BinaryPrimitives.ReadInt64LittleEndian(journal.AsSpan(at + prefixSize + 1)) != record.Lsn
                        || Crc32C.Compute(journal.AsSpan(at, prefixSize + length)) != BinaryPrimitives.ReadUInt32LittleEndian(journal.AsSpan(at + prefixSize + length))) { continue; }
                    offset = at;
                    break;
                }
                if (offset >= 0) { break; }
            }
            logical += 38 + record.Payload.Length;
        }
        offset.ShouldBeGreaterThanOrEqualTo(JournalFrames.PieceHeader);
        var body = journal.AsSpan(offset + prefixSize, BinaryPrimitives.ReadInt32LittleEndian(journal.AsSpan(offset)));
        body[0]++;
        BinaryPrimitives.WriteUInt32LittleEndian(journal.AsSpan(offset + prefixSize + body.Length), Crc32C.Compute(journal.AsSpan(offset, prefixSize + body.Length)));
    }

    private static string Note(int id) => new((char)('a' + id % 26), 400);

    private static void AssertReleased(ImageStorageStrategy strategy)
    {
        strategy.Data!.CanRead.ShouldBeFalse();
        strategy.Journal!.CanRead.ShouldBeFalse();
        strategy.Backup!.CanRead.ShouldBeFalse();
    }

    private static void AssertReleasedUnchanged(ImageStorageStrategy strategy)
    {
        AssertReleased(strategy);
        strategy.Data!.Writes.ShouldBe(0);
        strategy.Journal!.Writes.ShouldBe(0);
        strategy.Backup!.Writes.ShouldBe(0);
    }

    // Serves one database from the bytes that its last storage left behind, and counts the device calls.
    private sealed class ImageStorageStrategy : SqlStorageStrategy
    {
        private (byte[] Data, byte[] Journal) _image;

        internal ImageStorageStrategy((byte[] Data, byte[] Journal) image)
        {
            _image = image;
        }

        internal CountingMemoryStream? Data { get; private set; }
        internal CountingMemoryStream? Journal { get; private set; }
        internal CountingMemoryStream? Backup { get; private set; }
        internal long JournalReadsAtOpen { get; private set; }
        internal int WritesAtOpen { get; private set; }
        internal bool SkipsCheck { get; init; }
        internal Action? JournalReading { get; set; }
        internal Action? DataWritten { get; set; }

        public override SqlStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
        {
            if (Data is not null) { _image = (Data.ToArray(), Journal!.ToArray()); }
            Data = new CountingMemoryStream(_image.Data) { Written = DataWritten };
            Journal = new CountingMemoryStream(_image.Journal) { BytesReading = JournalReading };
            Backup = new CountingMemoryStream([]);
            try
            {
                if (SkipsCheck) { return SqlStorage.Open(new StorageStream(Data), new StorageStream(Journal), new StorageStream(Backup), checkpointOnOpen: false); }
                return OpenExisting(databaseName, new StorageStream(Data), new StorageStream(Journal), new StorageStream(Backup),
                    durability: null, resume, cancellationToken);
            }
            catch
            {
                // As the shipped strategies do.
                Backup.Dispose();
                Journal.Dispose();
                Data.Dispose();
                throw;
            }
            finally
            {
                JournalReadsAtOpen = Journal.BytesRead;
                WritesAtOpen = Data.Writes + Journal.Writes + Backup.Writes;
            }
        }

        public override SqlStorage CreateStorage(string databaseName) => throw new NotSupportedException();
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        public override bool StorageExists(string databaseName) => true;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => ["sales"];
    }
}
