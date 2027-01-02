using System;
using System.IO;
using System.Linq;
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
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlCreateRecoveryTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - An established database cut back to its initial pages is never restarted")]
    public async Task OpenDatabaseAsync_EstablishedHeaderWithTruncatedData_ShouldRefuseWithoutWritingAsync()
    {
        // Arrange: the last checkpoint covers the table's heap as well as the catalog.
        var token = TestTimeout.Token();
        await using (var engine = SqlDatabaseEngine.Create("create", new() { RootPath = _root }))
        {
            var database = await engine.CreateDatabaseAsync("sales", token);
            await using var session = await database.CreateSessionAsync(token);
            await session.ExecuteAsync("CREATE TABLE orders (id INT)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO orders VALUES (1)", cancellationToken: token);
        }
        using (var data = File.OpenWrite(Path.Combine(_root, "sales", "sql.dat")))
        {
            data.Length.ShouldBeGreaterThan(2L * Page.Size);
            data.SetLength(2L * Page.Size);
        }

        // Act / Assert
        await AssertContradictionAsync(token);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A journal page cannot mask a truncated checkpoint")]
    public async Task OpenDatabaseAsync_TruncatedPrimaryWithReplay_ShouldRefuseBeforeExtendingFileAsync()
    {
        // Arrange: replay has an image for the page the checkpoint already required.
        var token = TestTimeout.Token();
        var strategy = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("create", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("sales", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE orders (id INT)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO orders VALUES (1)", cancellationToken: token);
        database.Coordinator.Checkpoint(token);
        await session.ExecuteAsync("INSERT INTO orders VALUES (2)", cancellationToken: token);
        var image = strategy.GetDurableImage("sales");
        image.Data.Length.ShouldBeGreaterThan(2 * Page.Size);
        JournalFrames.Carries(image.Journal, JournalRecordType.CommitTransaction).ShouldBeTrue();
        image.Data = image.Data[..(2 * Page.Size)];
        WriteImage(image);

        // Act / Assert
        await AssertContradictionAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Losing the completion slot cannot authorize creation over a completed catalog")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OpenDatabaseAsync_DamagedCompletionSlot_ShouldRefuseWithoutWritingAsync(bool eraseSlot, bool emptyJournal)
    {
        // A checkpoint record alone can be an unpublished BEGIN. Add a committed
        // user table so this prefix proves publication even after slot damage.
        var token = TestTimeout.Token();
        var strategy = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("create", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("sales", token);
        await using var session = await database.CreateSessionAsync(token);
        (await session.ExecuteAsync("CREATE TABLE orders (id INT)", cancellationToken: token)).Status.ShouldBe(DatabaseResultStatus.Success);
        var image = strategy.GetDurableImage("sales");
        StorageHeaderSlotFormat.TryReadSlot(image.Data, 0, out var first).ShouldBeTrue();
        StorageHeaderSlotFormat.TryReadSlot(image.Data, 1, out var second).ShouldBeTrue();
        first.Generation.ShouldBe(1L);
        second.Generation.ShouldBe(2L);
        const int slot = StorageHeaderSlotFormat.Slot1Offset;
        if (eraseSlot) { image.Data.AsSpan(slot, StorageHeaderSlotFormat.SlotSize).Clear(); }
        else { image.Data[slot + StorageHeaderSlotFormat.ChecksumOffset] ^= 1; }
        JournalFrames.Carries(image.Journal, JournalRecordType.Checkpoint).ShouldBeTrue();
        if (emptyJournal) { image.Journal = []; }
        WriteImage(image);

        // Act / Assert
        await AssertContradictionAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Foreign data or checkpoint evidence contradicts an unfinished creation")]
    [InlineData("intent")]
    [InlineData("owner")]
    [InlineData("freed")]
    [InlineData("prefix")]
    [InlineData("short")]
    [InlineData("third-page")]
    [InlineData("partial-page")]
    [InlineData("checkpoint")]
    [InlineData("torn-before-marker")]
    public async Task OpenDatabaseAsync_ContradictoryPrefix_ShouldNeverStampOrRestartAsync(string fault)
    {
        // Arrange: commit the anomaly without advancing the header.
        var token = TestTimeout.Token();
        var strategy = new CrashCaptureSqlStorageStrategy();
        using var storage = strategy.CreateStorage("sales");
        if (fault == "checkpoint") { storage.WriteAheadJournal.Checkpoint([]); }
        else if (fault is not ("torn-before-marker" or "partial-page"))
        {
            using var bracket = storage.BeginTransaction();
            switch (fault)
            {
                case "freed":
                    var slot = SqlTestCatalog.Insert(storage, bracket, SqlReclamationRecord.Encode(1, "dbo", "orders"));
                    SqlTestCatalog.Delete(storage, bracket, slot.PageId, slot.SlotIndex);
                    break;
                case "third-page":
                    storage.InsertRow(bracket, 1, [1, 2, 3]);
                    break;
                case "intent":
                    SqlTestCatalog.Insert(storage, bracket, SqlReclamationRecord.Encode(1, "dbo", "orders"));
                    break;
                default:
                    using (var handle = storage.OpenPageForWrite(bracket, (PageId)1L))
                    {
                        var page = handle.Page;
                        var records = new SlottedPage(page);
                        if (fault == "owner") { page.OwnerId = 1; }
                        else if (fault == "short") { records.InsertSlot([1, 2, 3]); }
                        else
                        {
                            var payload = new DatabaseKeyWriter().AppendInt32(2).AppendInt64(1).AppendInt64(0).ToArray();
                            var bytes = new byte[SqlTestCatalog.PrefixLength + payload.Length];
                            payload.CopyTo(bytes, SqlTestCatalog.PrefixLength);
                            bytes[0] = 1;
                            records.InsertSlot(bytes);
                        }
                        handle.MarkDirty();
                    }
                    break;
            }
            bracket.Commit();
        }
        var image = strategy.GetDurableImage("sales");
        if (fault == "partial-page") { image.Data = [.. image.Data, 1]; }
        if (fault == "torn-before-marker")
        {
            // The namespace commit establishes a resumable prefix, but a torn
            // completion slot requires the format marker to have committed too.
            image = await CaptureCreationAsync("dbo", Collation.Binary, StorageCommitDurability.Synchronous, token);
            image.Data[StorageHeaderSlotFormat.Slot1Offset] = 1;
        }
        StorageHeaderSlotFormat.TryReadSlot(image.Data, 0, out var first).ShouldBeTrue();
        first.Generation.ShouldBe(1L);
        WriteImage(image);

        // Act / Assert
        await AssertContradictionAsync(token);
    }

    private async Task AssertContradictionAsync(CancellationToken token)
    {
        var before = FormatProbeCrash.Snapshot(_root);
        await using (var engine = SqlDatabaseEngine.Create("ordinary", new() { RootPath = _root }))
        {
            var open = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("sales", token));
            open.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03401");
            open.Message.ShouldBe("Database 'sales' has inconsistent creation metadata. Preserve all files and restore the complete database from backup.");
            engine.TryGetDatabase("sales", out _).ShouldBeFalse();
        }
        FormatProbeCrash.AssertUnchanged(_root, before);
        var declared = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            await using var unexpected = await Declare(Collation.Binary).BuildAsync(token);
        });
        declared.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03401");
        declared.Message.ShouldContain("Preserve all files and restore the complete database from backup", Case.Sensitive);
        FormatProbeCrash.AssertUnchanged(_root, before);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - A verified slot or journal protects even a short primary from restart")]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(Page.Size - 1, false, false)]
    [InlineData(Page.Size, false, false)]
    [InlineData(Page.Size, true, false)]
    [InlineData(Page.Size, true, true)]
    [InlineData(1, true, true)]
    public async Task CreateDatabaseAsync_IncompleteInitialPages_ShouldPreserveEvidenceOrFollowTheRemedyAsync(int length, bool sidecars, bool journal)
    {
        // Arrange: only the full page carries a verified generation-one slot.
        var token = TestTimeout.Token();
        string directory = Directory.CreateDirectory(Path.Combine(_root, "sales")).FullName;
        var image = await CaptureCreationAsync("empty", Collation.Binary, StorageCommitDurability.Synchronous, token);
        StorageHeaderSlotFormat.TryReadSlot(image.Data, 0, out var first).ShouldBeTrue();
        first.Generation.ShouldBe(1L);
        image.Data.AsSpan(StorageHeaderSlotFormat.Slot1Offset, StorageHeaderSlotFormat.SlotSize).ContainsAnyExcept((byte)0).ShouldBeFalse();
        bool preserve = journal || length == Page.Size;
        File.WriteAllBytes(Path.Combine(directory, "sql.dat"), length == Page.Size ? image.Data[..Page.Size] : new byte[length]);
        if (sidecars)
        {
            if (journal)
            {
                var checkpoint = await CaptureCreationAsync("checkpoint", Collation.Binary, StorageCommitDurability.Synchronous, token);
                image.Journal = checkpoint.Journal;
                image.Journal.ShouldNotBeEmpty();
            }
            File.WriteAllBytes(Path.Combine(directory, "sql.log"), image.Journal);
            File.WriteAllBytes(Path.Combine(directory, "sql.bak"), image.Backup);
        }
        var before = FormatProbeCrash.Snapshot(_root);

        // Act / Assert
        await using (var engine = SqlDatabaseEngine.Create("ordinary", new() { RootPath = _root }))
        {
            var open = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("sales", token));
            FormatProbeCrash.AssertUnchanged(_root, before);
            var create = await Should.ThrowAsync<DatabaseException>(async () => await engine.CreateDatabaseAsync("sales", token));
            create.Message.ShouldBe(open.Message);
            create.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03401");
            open.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03401");
            open.Message.ShouldContain(preserve ? "Preserve all files and restore the complete file set from backup"
                : "DropDatabaseAsync and then CreateDatabaseAsync to start again", Case.Sensitive);
            open.Message.ShouldNotContain(preserve ? "DropDatabaseAsync" : "restore", Case.Sensitive);
            engine.TryGetDatabase("sales", out _).ShouldBeFalse();
        }
        FormatProbeCrash.AssertUnchanged(_root, before);
        if (preserve)
        {
            var refusal = await Should.ThrowAsync<DatabaseException>(async () =>
            {
                await using var unexpected = await Declare(Collation.Binary).BuildAsync(token);
            });
            refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03401");
            refusal.Message.ShouldContain("Preserve all files and restore the complete file set from backup", Case.Sensitive);
            FormatProbeCrash.AssertUnchanged(_root, before);
            return;
        }

        await using (var replacement = SqlDatabaseEngine.Create("drop", new() { RootPath = _root }))
        {
            await replacement.DropDatabaseAsync("sales", token);
            Directory.Exists(directory).ShouldBeFalse();
            var created = await replacement.CreateDatabaseAsync("sales", token);
            await AssertUsableAfterRestartAsync(replacement, created, Collation.Binary, token);
            await replacement.DropDatabaseAsync("sales", token);
        }
        Directory.CreateDirectory(directory);
        foreach (var (path, bytes) in before) { File.WriteAllBytes(path, bytes); }
        FormatProbeCrash.AssertUnchanged(_root, before);
        await using var declared = await Declare(Collation.CaseInsensitive).BuildAsync(token);
        await AssertUsableAfterRestartAsync(declared, await declared.OpenDatabaseAsync("sales", token), Collation.CaseInsensitive, token);
    }

    [LinkFact(DisplayName = "Cohesion Test [Database.Sql] - A linked journal prevents restart of an incomplete primary")]
    public async Task BuildAsync_LinkedJournal_ShouldPreserveEveryFileAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        string engineRoot = Path.Combine(_root, "root");
        string directory = Directory.CreateDirectory(Path.Combine(engineRoot, "sales")).FullName;
        File.WriteAllBytes(Path.Combine(directory, "sql.dat"), new byte[Page.Size]);
        string target = Path.Combine(_root, "target");
        File.WriteAllBytes(target, []);
        string journal = Path.Combine(directory, "sql.log");
        File.CreateSymbolicLink(journal, target);
        var before = Directory.GetFiles(directory).ToDictionary(path => path, File.ReadAllBytes);
        var builder = SqlDatabaseEngine.CreateBuilder("retry");
        builder.Options.RootPath = engineRoot;
        builder.AddDatabase("sales");

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            await using var unexpected = await builder.BuildAsync(token);
        });

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK06004");
        new FileInfo(journal).LinkTarget.ShouldBe(target);
        Directory.GetFileSystemEntries(directory).ShouldBe(before.Keys, ignoreOrder: true);
        foreach (var (path, bytes) in before) { File.ReadAllBytes(path).ShouldBe(bytes); }
    }
}
