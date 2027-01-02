using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

public sealed class KeyValueInterruptedCreationTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), "cohesion-kv-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath)) { Directory.Delete(_rootPath, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Creation: A completed database cut to two pages is refused by ordinary and declared opens")]
    public async Task OpenDatabaseAsync_TruncatedAfterCreationCheckpoint_ShouldNeverRestartAsync()
    {
        // Arrange: preserve the generation written by creation and remove every page beyond page one.
        var token = TestTimeout.Token();
        await using (var engine = KeyValueDatabaseEngine.Create("create", new() { RootPath = _rootPath }))
        {
            var database = await engine.CreateDatabaseAsync("kv", token);
            database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
        }
        using (var data = File.OpenWrite(Path.Combine(_rootPath, "kv", "keyvalue.dat")))
        {
            data.Length.ShouldBeGreaterThan(2L * Page.Size);
            data.SetLength(2L * Page.Size);
        }

        // Act / Assert
        await AssertCreationRefusedAsync(token);
    }

    /// <summary>
    /// Committed user data, or materialized registrations without their bootstrap journal,
    /// contradict the first header generation even when the second slot cannot verify.
    /// </summary>
    /// <param name="eraseSlot">Clear the complete slot instead of damaging only its checksum.</param>
    /// <param name="emptyJournal">Remove the checkpoint record before opening the database.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Creation: Damage to the completion slot cannot authorize a fresh bootstrap")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OpenDatabaseAsync_DamagedCompletionSlot_ShouldRefuseWithoutWritingAsync(bool eraseSlot, bool emptyJournal)
    {
        // Arrange: stop after the creation checkpoint so clean close cannot advance slot zero.
        var token = TestTimeout.Token();
        await using (var engine = KeyValueDatabaseEngine.Create("create", new() { RootPath = _rootPath }))
        {
            var database = await engine.CreateDatabaseAsync("kv", token);
            database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
            var storage = database.DataStorage;
            storage.WriteAheadJournal.ReadAll().ShouldHaveSingleItem().Type.ShouldBe(JournalRecordType.Checkpoint);
            // A checkpoint alone could be the BEGIN before a torn slot write.
            // A user write proves publication when the journal survives.
            if (!emptyJournal)
            {
                await using var session = await database.CreateSessionAsync(token);
                await database.PutAsync(session, new byte[] { 1 }, new byte[] { 2 }, cancellationToken: token);
            }
            storage.TakeOffline(StorageOfflineCause.RecoveryInterrupted, "Simulated stop after creation.",
                new IOException("Stopped before close.")).ShouldBeTrue();
        }
        string dataPath = Path.Combine(_rootPath, "kv", "keyvalue.dat");
        byte[] bytes = File.ReadAllBytes(dataPath);
        StorageHeaderSlotFormat.TryReadSlot(bytes, 0, out var first).ShouldBeTrue();
        StorageHeaderSlotFormat.TryReadSlot(bytes, 1, out var second).ShouldBeTrue();
        first.Generation.ShouldBe(1L);
        second.Generation.ShouldBe(2L);
        const int secondSlot = StorageHeaderSlotFormat.Slot1Offset;
        if (eraseSlot) { bytes.AsSpan(secondSlot, StorageHeaderSlotFormat.SlotSize).Clear(); }
        else { bytes[secondSlot + StorageHeaderSlotFormat.ChecksumOffset] ^= 1; }
        File.WriteAllBytes(dataPath, bytes);
        if (emptyJournal) { File.WriteAllBytes(Path.Combine(_rootPath, "kv", "keyvalue.log"), []); }

        // Act / Assert
        await AssertCreationRefusedAsync(token);
    }

    private async Task AssertCreationRefusedAsync(CancellationToken token)
    {
        var before = FormatProbeCrash.Snapshot(_rootPath);
        var builder = KeyValueDatabaseEngine.CreateBuilder("declared");
        builder.Options.RootPath = _rootPath;
        builder.AddDatabase("kv");

        // Act
        await using (var engine = KeyValueDatabaseEngine.Create("ordinary", new() { RootPath = _rootPath }))
        {
            var open = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("kv", token));
            open.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06104");
            engine.TryGetDatabase("kv", out _).ShouldBeFalse();
        }
        FormatProbeCrash.AssertUnchanged(_rootPath, before);
        var declared = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(token));

        // Assert
        declared.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06104");
        FormatProbeCrash.AssertUnchanged(_rootPath, before);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Creation: A verified header or a checkpoint protects a short primary from restart")]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public async Task CreateDatabaseAsync_SinglePagePrimary_ShouldPreserveCheckpointEvidenceAsync(bool sidecars, bool checkpoint, bool verified)
    {
        // Arrange: retain page zero, with either a verified or a torn first slot.
        string directory = Path.Combine(_rootPath, "kv");
        Directory.CreateDirectory(directory);
        var initialHeader = new byte[Page.Size];
        using (var storage = KeyValueStorage.Create(
            StorageStream.FromFile(Path.Combine(directory, "keyvalue.dat"), FileMode.CreateNew, FileShare.Read),
            sidecars ? StorageStream.FromFile(Path.Combine(directory, "keyvalue.log"), FileMode.CreateNew, FileShare.Read) : StorageStream.FromInMemory(),
            sidecars ? StorageStream.FromFile(Path.Combine(directory, "keyvalue.bak"), FileMode.CreateNew, FileShare.Read) : StorageStream.FromInMemory(),
            "kv"))
        {
            // Capture page zero before disposal can publish the completion slot.
            storage.Data.ReadPage((PageId)0L, initialHeader);
            if (!checkpoint)
            {
                storage.TakeOffline(StorageOfflineCause.RecoveryInterrupted, "Interrupted creation.",
                    new IOException("Stopped before checkpoint.")).ShouldBeTrue();
            }
        }
        StorageHeaderSlotFormat.TryReadSlot(initialHeader, 0, out var first).ShouldBeTrue();
        first.Generation.ShouldBe(1L);
        initialHeader.AsSpan(StorageHeaderSlotFormat.Slot1Offset, StorageHeaderSlotFormat.SlotSize).ContainsAnyExcept((byte)0).ShouldBeFalse();
        if (!verified)
        {
            initialHeader[StorageHeaderSlotFormat.Slot0Offset + StorageHeaderSlotFormat.ChecksumOffset] ^= 1;
            StorageHeaderSlotFormat.TryReadSlot(initialHeader, 0, out _).ShouldBeFalse();
        }
        bool preserve = verified || checkpoint;
        File.WriteAllBytes(Path.Combine(directory, "keyvalue.dat"), initialHeader);
        new FileInfo(Path.Combine(directory, "keyvalue.dat")).Length.ShouldBe(Page.Size);
        var before = FormatProbeCrash.Snapshot(_rootPath);
        if (checkpoint) { before[Path.Combine(directory, "keyvalue.log")].ShouldNotBeEmpty(); }

        // Act / Assert: neither ordinary caller may change this directory.
        await using (var engine = KeyValueDatabaseEngine.Create("keyvalue-engine", new() { RootPath = _rootPath }))
        {
            var open = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("kv", TestTimeout.Token()));
            FormatProbeCrash.AssertUnchanged(_rootPath, before);
            var create = await Should.ThrowAsync<DatabaseException>(async () => await engine.CreateDatabaseAsync("kv", TestTimeout.Token()));
            open.Message.ShouldBe(create.Message);
            open.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(preserve ? "CV06104" : "CV06106");
            create.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(preserve ? "CV06104" : "CV06106");
            open.Message.ShouldContain(preserve ? "Preserve all files and restore the complete file set from backup"
                : "DropDatabaseAsync and then CreateDatabaseAsync to start again", Case.Sensitive);
            open.Message.ShouldNotContain(preserve ? "DropDatabaseAsync" : "restore", Case.Sensitive);
            engine.TryGetDatabase("kv", out _).ShouldBeFalse();
        }
        FormatProbeCrash.AssertUnchanged(_rootPath, before);

        var builder = KeyValueDatabaseEngine.CreateBuilder("declared");
        builder.Options.RootPath = _rootPath;
        builder.AddDatabase("kv");
        if (preserve)
        {
            var refusal = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(TestTimeout.Token()));
            refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06104");
            FormatProbeCrash.AssertUnchanged(_rootPath, before);
        }

        // Follow the explicit drop and recreate remedy on every refused image.
        var token = TestTimeout.Token();
        await using (var replacement = KeyValueDatabaseEngine.Create("drop", new() { RootPath = _rootPath }))
        {
            await replacement.DropDatabaseAsync("kv", token);
            Directory.Exists(directory).ShouldBeFalse();
            var created = await replacement.CreateDatabaseAsync("kv", token);
            created.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
            await created.DisposeAsync();
            var reopened = await replacement.OpenDatabaseAsync("kv", token);
            reopened.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
            KeyValueStatisticsRecord.Read(reopened.DataStorage).ShouldBe((0L, 0L));
            using (var rows = reopened.DataStorage.GetUnitIterator(KeyValueStorage.KeySpaceOwner))
            {
                rows.MoveNext().ShouldBeFalse();
            }
            if (preserve) { return; }
            await replacement.DropDatabaseAsync("kv", token);
        }

        // Exercise the declared restart on exactly the same interrupted image.
        Directory.CreateDirectory(directory);
        foreach (var (path, bytes) in before) { File.WriteAllBytes(path, bytes); }
        FormatProbeCrash.AssertUnchanged(_rootPath, before);
        await using var declared = await builder.BuildAsync(TestTimeout.Token());
        declared.TryGetDatabase("kv", out var restarted).ShouldBeTrue();
        restarted!.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
    }
}
