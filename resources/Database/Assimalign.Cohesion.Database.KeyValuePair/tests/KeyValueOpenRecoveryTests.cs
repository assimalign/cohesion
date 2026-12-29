using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

// A database that its engine did not close: what the next open reads, writes and releases (#2277).
public sealed class KeyValueOpenRecoveryTests
{
    private const int entryCount = 200;

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: Should replay the journal of a crashed database once")]
    public async Task OpenDatabaseAsync_CrashedDatabase_ShouldReplayOnce()
    {
        // Arrange
        var token = TestTimeout.Token();
        var image = await CrashAsync("kv", token);
        var strategy = new ImageStorageStrategy(image);
        await using var engine = KeyValueDatabaseEngine.Create("replay", new() { StorageStrategy = strategy });

        // Act
        var database = await engine.OpenDatabaseAsync("kv", token);

        // Assert: one pass verifies and applies the records, one finds the records of each page, and the
        // check reads those of the catalog pages. A second replay would add at least one pass.
        strategy.JournalReadsAtOpen.ShouldBeLessThan(CountingMemoryStream.JournalReadBytes(image.Journal, 3));
        await AssertEntriesAsync(database, token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: Should stop the recovery when the caller cancels, and recover at the next open")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OpenDatabaseAsync_CanceledRecovery_ShouldLeaveTheFilesAlone(int passes)
    {
        // Arrange: cancel in the first read, in the pass that finds the records of each page, or in the check.
        var token = TestTimeout.Token();
        var image = await CrashAsync("kv", token);
        var strategy = new ImageStorageStrategy(image);
        await using var engine = KeyValueDatabaseEngine.Create("cancel", new() { StorageStrategy = strategy });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        long boundary = CountingMemoryStream.JournalReadBytes(image.Journal, passes);
        int late = 0;
        strategy.JournalReading = () =>
        {
            if (cancellation.IsCancellationRequested) { late++; }
            else if (strategy.Journal!.BytesRead >= boundary) { cancellation.Cancel(); }
        };

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () => await engine.OpenDatabaseAsync("kv", cancellation.Token));

        // Assert
        cancellation.IsCancellationRequested.ShouldBeTrue();
        late.ShouldBeLessThanOrEqualTo(2, "one frame takes at most a few reads");
        strategy.Data!.CanRead.ShouldBeFalse();
        strategy.Journal!.CanRead.ShouldBeFalse();
        strategy.Data.Writes.ShouldBe(0);
        strategy.Journal.Writes.ShouldBe(0);
        engine.TryGetDatabase("kv", out _).ShouldBeFalse();
        engine.FailedOpens.ShouldBeEmpty();
        strategy.JournalReading = null;
        await AssertEntriesAsync(await engine.OpenDatabaseAsync("kv", token), token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: Should recover at the next open when the caller cancels while the recovery writes")]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OpenDatabaseAsync_CanceledWhileItWrites_ShouldRecoverAtTheNextOpen(int writes)
    {
        // Arrange
        var token = TestTimeout.Token();
        var strategy = new ImageStorageStrategy(await CrashAsync("kv", token));
        await using var engine = KeyValueDatabaseEngine.Create("cancel-write", new() { StorageStrategy = strategy });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        strategy.DataWritten = () => { if (strategy.Data!.Writes == writes) { cancellation.Cancel(); } };

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () => await engine.OpenDatabaseAsync("kv", cancellation.Token));

        // Assert: some recovered pages are in the data file, and the journal still holds every change.
        strategy.Data!.Writes.ShouldBeGreaterThanOrEqualTo(writes);
        strategy.Data.CanRead.ShouldBeFalse();
        strategy.Journal!.CanRead.ShouldBeFalse();
        engine.FailedOpens.ShouldBeEmpty();
        strategy.DataWritten = null;
        await AssertEntriesAsync(await engine.OpenDatabaseAsync("kv", token), token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: Should observe the token in the files and in memory, and open afterwards")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenStorage_CanceledToken_ShouldReleaseTheStreams(bool files)
    {
        // Arrange
        var token = TestTimeout.Token();
        string root = Path.Combine(Path.GetTempPath(), "cohesion-KeyValuePair-token-" + Guid.NewGuid().ToString("N"));
        try
        {
            KeyValueStorageStrategy strategy = files ? new FileSystemKeyValueStorageStrategy(root) : new InMemoryKeyValueStorageStrategy();
            await using var engine = KeyValueDatabaseEngine.Create("token", new() { StorageStrategy = strategy });
            await (await engine.CreateDatabaseAsync("kv", token)).DisposeAsync();

            // Act
            var canceled = Record.Exception(() => strategy.OpenStorage("kv", cancellationToken: new CancellationToken(canceled: true)));

            // Assert
            canceled.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
            (await engine.OpenDatabaseAsync("kv", token)).Name.ToString().ShouldBe("kv");
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: Should release every file when the open fails")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Open_FailedOpen_ShouldReleaseTheFiles(bool header)
    {
        // Arrange: the header page is empty, or the journal cannot be read.
        var token = TestTimeout.Token();
        var image = await CrashAsync("kv", token);
        var data = new CountingMemoryStream(image.Data);
        var journal = new CountingMemoryStream(image.Journal);
        var backup = new CountingMemoryStream([]);
        if (header) { data.GetBuffer().AsSpan(0, Page.Size).Clear(); }
        else { journal.BytesReading = () => throw new IOException("Injected read failure."); }

        // Act
        var failure = Record.Exception(() => KeyValueStorage.Open(new StorageStream(data), new StorageStream(journal),
            new StorageStream(backup), checkpointOnOpen: false, durability: null, token));

        // Assert
        failure.ShouldNotBeNull();
        data.CanRead.ShouldBeFalse();
        journal.CanRead.ShouldBeFalse();
        backup.CanRead.ShouldBeFalse();
        data.Writes.ShouldBe(0);
        journal.Writes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Create: Should refuse a declared and existing database from its header alone")]
    public async Task CreateDatabaseAsync_DeclaredExistingDatabase_ShouldNotReadTheJournal()
    {
        // Arrange
        var token = TestTimeout.Token();
        var image = await CrashAsync("kv", token);
        var strategy = new ImageStorageStrategy(image);
        var builder = KeyValueDatabaseEngine.CreateBuilder("declared");
        builder.Options.StorageStrategy = strategy;
        builder.AddDatabase("kv");
        await using var engine = await builder.BuildAsync(token);
        await (await engine.OpenDatabaseAsync("kv", token)).DisposeAsync();

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await engine.CreateDatabaseAsync("kv", token));

        // Assert
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK03001");
        strategy.Journal!.BytesRead.ShouldBe(0);
        strategy.Data!.BytesRead.ShouldBeLessThanOrEqualTo(Page.Size);
        strategy.Data.Writes.ShouldBe(0);
        await AssertEntriesAsync(await engine.OpenDatabaseAsync("kv", token), token);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Enumeration: Should list the other databases and report an unfinished creation")]
    public async Task GetDatabasesAsync_UnfinishedCreation_ShouldListTheOthers()
    {
        // Arrange: the files of "middle" are those of a creation that stopped before its first commit.
        var token = TestTimeout.Token();
        var strategy = new FaultInjectingJournalStorageStrategy();
        await using var engine = KeyValueDatabaseEngine.Create("listing", new() { StorageStrategy = strategy });
        await engine.CreateDatabaseAsync("alpha", token);
        strategy.StorageCreated = () => strategy.CopyDatabase("zulu", "middle");
        await engine.CreateDatabaseAsync("zulu", token);
        strategy.StorageCreated = null;

        // Act
        var first = await engine.GetDatabasesAsync(token).Select(database => database.Name.ToString()).ToArrayAsync(token);
        var second = await engine.GetDatabasesAsync(token).Select(database => database.Name.ToString()).ToArrayAsync(token);

        // Assert
        first.ShouldBe(["alpha", "zulu"]);
        second.ShouldBe(first);
        var failure = engine.FailedOpens.ShouldHaveSingleItem();
        failure.Name.ToString().ShouldBe("middle");
        failure.FailureCode.ShouldBe("CV06106");

        // The drop that the refusal names clears the report.
        await engine.DropDatabaseAsync("middle", token);
        engine.FailedOpens.ShouldBeEmpty();
        (await engine.GetDatabasesAsync(token).CountAsync(token)).ShouldBe(2);
    }

    private static async Task<(byte[] Data, byte[] Journal)> CrashAsync(string name, CancellationToken token)
    {
        var strategy = new FaultInjectingJournalStorageStrategy();
        await using var engine = KeyValueDatabaseEngine.Create("crash", new()
        {
            StorageStrategy = strategy,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });

        // The close writes the pages of the first round into the data file. The journal then holds the
        // second round, as changes of those pages.
        await using (var created = await engine.CreateDatabaseAsync(name, token)) { await PutAsync(created, round: 1, token); }
        var database = await engine.OpenDatabaseAsync(name, token);
        await PutAsync(database, round: 2, token);
        var image = strategy.Capture(name);
        JournalFrames.UsedLength(image.Journal).ShouldBeGreaterThan(8L * Page.Size);
        return (image.Data, image.Journal);
    }

    private static async Task PutAsync(KeyValueDatabase database, byte round, CancellationToken token)
    {
        await using var session = await database.CreateSessionAsync(token);
        for (int i = 0; i < entryCount; i++) { await database.PutAsync(session, Key(i), Value(i, round), cancellationToken: token); }
    }

    private static async Task AssertEntriesAsync(KeyValueDatabase database, CancellationToken token)
    {
        await using var session = await database.CreateSessionAsync(token);
        for (int i = 0; i < entryCount; i++)
        {
            var entry = (await database.GetAsync(session, Key(i), token)).ShouldNotBeNull();
            entry.Value.ToArray().ShouldBe(Value(i, round: 2));
        }
        KeyValueStatisticsRecord.Read(database.DataStorage).Entries.ShouldBe(entryCount);
    }

    private static byte[] Key(int index) => BitConverter.GetBytes(index);

    private static byte[] Value(int index, byte round)
    {
        var value = new byte[500];
        Array.Fill(value, (byte)index);
        value[0] = round;
        return value;
    }

    // Serves one database from the bytes that its last storage left behind, and counts the device calls.
    private sealed class ImageStorageStrategy : KeyValueStorageStrategy
    {
        private (byte[] Data, byte[] Journal) _image;

        internal ImageStorageStrategy((byte[] Data, byte[] Journal) image) => _image = image;

        internal CountingMemoryStream? Data { get; private set; }
        internal CountingMemoryStream? Journal { get; private set; }
        internal long JournalReadsAtOpen { get; private set; }
        internal Action? JournalReading { get; set; }
        internal Action? DataWritten { get; set; }

        public override KeyValueStorage OpenStorage(string databaseName, bool resume = false, CancellationToken cancellationToken = default)
        {
            if (Data is not null) { _image = (Data.ToArray(), Journal!.ToArray()); }
            Data = new CountingMemoryStream(_image.Data) { Written = DataWritten };
            Journal = new CountingMemoryStream(_image.Journal) { BytesReading = JournalReading };
            try
            {
                return OpenExisting(databaseName, new StorageStream(Data), new StorageStream(Journal), StorageStream.FromInMemory(),
                    durability: null, resume, cancellationToken);
            }
            catch
            {
                // As the shipped strategies do.
                Journal.Dispose();
                Data.Dispose();
                throw;
            }
            finally { JournalReadsAtOpen = Journal.BytesRead; }
        }

        public override KeyValueStorage CreateStorage(string databaseName) => throw new NotSupportedException();
        public override void DropStorage(string databaseName) => throw new NotSupportedException();
        public override bool StorageExists(string databaseName) => true;
        internal override IEnumerable<DatabaseName> GetDatabaseNames() => ["kv"];
    }
}
