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
    /// <summary>
    /// Only a verified completion slot lets the creation check disregard a read failure.
    /// </summary>
    /// <param name="cut">The last durable step of creation.</param>
    /// <param name="block">The half of page zero that cannot be read.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Creation: a failed read requires independent proof of completion")]
    [InlineData("dbo", 0)]
    [InlineData("dbo", 1)]
    [InlineData("marker", 0)]
    [InlineData("marker", 1)]
    [InlineData("checkpoint", 0)]
    [InlineData("checkpoint", 1)]
    public async Task Check_UnreadableSlot_ShouldRequireProofFromOtherSlotAsync(string cut, int block)
    {
        // Arrange
        var image = await CaptureCreationAsync(cut, Collation.Binary, StorageCommitDurability.Synchronous, TestTimeout.Token());
        using var view = OpenImage(image);
        var faults = new DeviceFaults { UnreadableHeaderBlock = block };
        using var primary = new StorageStream(faults.WrapData(new StorageStream(new MemoryStream(image.Data, writable: false))));

        // Act / Assert. A declaration can resume after the marker commit. Only
        // the checkpoint puts generation 2 in slot one.
        SqlCatalog Check() => SqlCreation.Check("sales", view, primary, resume: cut == "marker");
        if (cut == "checkpoint" && block == 0)
        {
            DatabaseCreation.IsComplete(primary).ShouldBeTrue();
            Check().RecordSpaceFormatVersion.ShouldBe(SqlRowCodec.RecordSpaceFormatVersion);
        }
        else
        {
            Should.Throw<IOException>(() => DatabaseCreation.IsComplete(primary));
            Should.Throw<IOException>(() => Check());
        }
        faults.HeaderReadFailures.ShouldBe(2);
    }

    /// <summary>
    /// Verifies each durable creation boundary through real files under the requested policy.
    /// </summary>
    /// <param name="cut">The last step preserved by the crash.</param>
    /// <param name="insensitive">Whether the database writes an explicit default collation.</param>
    /// <param name="durability">The initial and reopened database's durability policy.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Creation: only a declaration finishes a prefix before the completion header")]
    [InlineData("empty", false, StorageCommitDurability.Synchronous)]
    [InlineData("dbo", false, StorageCommitDurability.Synchronous)]
    [InlineData("marker", false, StorageCommitDurability.Synchronous)]
    [InlineData("torn", false, StorageCommitDurability.Synchronous)]
    [InlineData("begin", false, StorageCommitDurability.Synchronous)]
    [InlineData("checkpoint", false, StorageCommitDurability.Synchronous)]
    [InlineData("empty", true, StorageCommitDurability.Synchronous)]
    [InlineData("collation", true, StorageCommitDurability.Synchronous)]
    [InlineData("dbo", true, StorageCommitDurability.Synchronous)]
    [InlineData("marker", true, StorageCommitDurability.Synchronous)]
    [InlineData("torn", true, StorageCommitDurability.Synchronous)]
    [InlineData("begin", true, StorageCommitDurability.Synchronous)]
    [InlineData("checkpoint", true, StorageCommitDurability.Synchronous)]
    [InlineData("empty", false, StorageCommitDurability.Grouped)]
    [InlineData("dbo", false, StorageCommitDurability.Grouped)]
    [InlineData("marker", false, StorageCommitDurability.Grouped)]
    [InlineData("torn", false, StorageCommitDurability.Grouped)]
    [InlineData("begin", false, StorageCommitDurability.Grouped)]
    [InlineData("checkpoint", false, StorageCommitDurability.Grouped)]
    [InlineData("empty", true, StorageCommitDurability.Grouped)]
    [InlineData("collation", true, StorageCommitDurability.Grouped)]
    [InlineData("dbo", true, StorageCommitDurability.Grouped)]
    [InlineData("marker", true, StorageCommitDurability.Grouped)]
    [InlineData("torn", true, StorageCommitDurability.Grouped)]
    [InlineData("begin", true, StorageCommitDurability.Grouped)]
    [InlineData("checkpoint", true, StorageCommitDurability.Grouped)]
    [InlineData("empty", false, StorageCommitDurability.None)]
    [InlineData("dbo", false, StorageCommitDurability.None)]
    [InlineData("marker", false, StorageCommitDurability.None)]
    [InlineData("torn", false, StorageCommitDurability.None)]
    [InlineData("begin", false, StorageCommitDurability.None)]
    [InlineData("checkpoint", false, StorageCommitDurability.None)]
    [InlineData("empty", true, StorageCommitDurability.None)]
    [InlineData("collation", true, StorageCommitDurability.None)]
    [InlineData("dbo", true, StorageCommitDurability.None)]
    [InlineData("marker", true, StorageCommitDurability.None)]
    [InlineData("torn", true, StorageCommitDurability.None)]
    [InlineData("begin", true, StorageCommitDurability.None)]
    [InlineData("checkpoint", true, StorageCommitDurability.None)]
    public async Task OpenDatabaseAsync_BootstrapPrefix_ShouldPublishOnlyAfterCompletionHeaderAsync(
        string cut, bool insensitive, StorageCommitDurability durability)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var collation = insensitive ? Collation.CaseInsensitive : Collation.Binary;
        var image = await CaptureCreationAsync(cut, collation, durability, token);
        bool complete = cut == "checkpoint";
        StorageHeaderSlotFormat.TryReadSlot(image.Data, 0, out var first).ShouldBeTrue();
        first.Generation.ShouldBe(1L);
        StorageHeaderSlotFormat.TryReadSlot(image.Data, 1, out var second).ShouldBe(complete);
        if (complete) { second.Generation.ShouldBe(2L); }
        using (var view = OpenImage(image))
        {
            view.PageManager.PageCount.ShouldBe(2L);
            view.PageManager.GetPageOwner((PageId)1L).ShouldBe(0UL);
            var catalog = SqlTestCatalog.Open(view);
            catalog.DefaultCollation.ShouldBe(cut == "empty" ? Collation.Binary : collation);
            catalog.Namespaces.Count.ShouldBe(cut is "empty" or "collation" ? 0 : 1);
            catalog.RecordSpaceFormatVersion.ShouldBe(cut is "empty" or "collation" or "dbo" ? 0 : SqlRowCodec.RecordSpaceFormatVersion);
            var journal = view.WriteAheadJournal.ReadAll();
            if (cut == "checkpoint") { journal.ShouldHaveSingleItem().Type.ShouldBe(JournalRecordType.Checkpoint); }
            else
            {
                journal.Count(record => record.Type == JournalRecordType.Checkpoint)
                    .ShouldBe(cut is "begin" or "torn" ? 1 : 0);
                journal.Count(record => record.Type == JournalRecordType.CommitTransaction)
                    .ShouldBe(cut == "empty" ? 0 : (insensitive ? 1 : 0) + (cut == "collation" ? 0 : cut == "dbo" ? 1 : 2));
            }
        }
        WriteImage(image);
        var before = FormatProbeCrash.Snapshot(_root);

        // Act
        await using (var ordinary = SqlDatabaseEngine.Create("ordinary", new() { RootPath = _root, Durability = durability }))
        {
            var refused = await Should.ThrowAsync<DatabaseException>(async () => await ordinary.CreateDatabaseAsync("SALES", token));
            refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(cut == "empty" ? "CS03401" : "CK03001");
            FormatProbeCrash.AssertUnchanged(_root, before);
            if (complete)
            {
                var opened = await ordinary.OpenDatabaseAsync("sales", token);
                AssertCreated(opened, collation);
                (await ordinary.OpenDatabaseAsync("SALES", token)).ShouldBeSameAs(opened);
            }
            else
            {
                var failure = await Should.ThrowAsync<DatabaseException>(async () => await ordinary.OpenDatabaseAsync("sales", token));
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03401");
                failure.Message.ShouldBe("Creation of database 'sales' did not finish. Declare it on the engine builder with AddDatabase " +
                    "so the engine finishes creation at startup, or call DropDatabaseAsync and then CreateDatabaseAsync to start again.");
                ordinary.TryGetDatabase("sales", out _).ShouldBeFalse();
                FormatProbeCrash.AssertUnchanged(_root, before);
                await ordinary.DropDatabaseAsync("sales", token);
                Directory.Exists(Path.Combine(_root, "sales")).ShouldBeFalse();
                await AssertUsableAfterRestartAsync(ordinary, await ordinary.CreateDatabaseAsync("sales", collation, token), collation, token);
                await ordinary.DropDatabaseAsync("sales", token);
            }
        }

        // Assert: give the declaration exactly the same prefix the ordinary caller saw.
        if (!complete)
        {
            WriteImage(image);
            FormatProbeCrash.AssertUnchanged(_root, before);
        }
        await using var declared = await Declare(collation, durability).BuildAsync(token);
        var recovered = await declared.OpenDatabaseAsync("sales", token);
        await AssertUsableAfterRestartAsync(declared, recovered, collation, token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - A cancelled resume leaves the drained namespace or marker for the next declaration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_CancelledResume_ShouldFinishOnNextDeclarationAsync(bool atMarker)
    {
        // Arrange: the first creation stopped immediately after page one.
        var token = TestTimeout.Token();
        var source = new CrashCaptureSqlStorageStrategy();
        CrashCaptureSqlStorageStrategy interrupted;
        using (source.CreateStorage("sales")) { interrupted = source.CaptureDurableImages(); }
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        byte[]? retained = null;
        int drains = 0;
        interrupted.DurableChanged = () =>
        {
            var journal = interrupted.GetDurableImage("sales").Journal;
            if (!JournalFrames.Carries(journal, JournalRecordType.CommitTransaction)) { return; }
            if (++drains == (atMarker ? 2 : 1))
            {
                retained = journal;
                cancel.Cancel();
            }
        };
        var builder = SqlDatabaseEngine.CreateBuilder("resume");
        builder.Options.StorageStrategy = interrupted;
        builder.Options.Durability = StorageCommitDurability.Synchronous;
        builder.AddDatabase("sales");

        // Act
        try
        {
            var failure = await Should.ThrowAsync<OperationCanceledException>(async () =>
            {
                await using var unexpected = await builder.BuildAsync(cancel.Token);
            });
            failure.CancellationToken.ShouldBe(cancel.Token);
        }
        finally { interrupted.DurableChanged = null; }

        // Assert
        var image = interrupted.GetDurableImage("sales");
        image.Journal.ShouldBe(retained.ShouldNotBeNull());
        StorageHeaderSlotFormat.TryReadSlot(image.Data, 1, out _).ShouldBeFalse();
        using (var view = OpenImage(image))
        {
            var catalog = SqlTestCatalog.Open(view);
            catalog.Namespaces.ShouldHaveSingleItem().Name.ShouldBe("dbo");
            catalog.RecordSpaceFormatVersion.ShouldBe(atMarker ? SqlRowCodec.RecordSpaceFormatVersion : 0);
        }
        WriteImage(image);
        await using var next = await Declare(Collation.Binary).BuildAsync(token);
        await AssertUsableAfterRestartAsync(next, await next.OpenDatabaseAsync("sales", token), Collation.Binary, token);
    }

    private static SqlStorage OpenImage((byte[] Data, byte[] Journal, byte[] Backup) image)
        => SqlStorage.Open(new MemoryStream(image.Data, writable: false), new MemoryStream(image.Journal, writable: false),
            new MemoryStream(image.Backup, writable: false), checkpointOnOpen: false);

    private static async Task AssertUsableAfterRestartAsync(SqlDatabaseEngine engine, SqlDatabase database,
        Collation collation, CancellationToken token)
    {
        AssertCreated(database, collation);
        database.Catalog.Tables.ShouldBeEmpty();
        await using (var writer = await database.CreateSessionAsync(token))
        {
            (await writer.ExecuteAsync("CREATE TABLE orders (id INT PRIMARY KEY)", cancellationToken: token)).Status.ShouldBe(DatabaseResultStatus.Success);
            (await writer.ExecuteAsync("INSERT INTO orders VALUES (1)", cancellationToken: token)).Status.ShouldBe(DatabaseResultStatus.Success);
        }
        await database.DisposeAsync();
        var reopened = await engine.OpenDatabaseAsync("SALES", token);
        reopened.ShouldNotBeSameAs(database);
        AssertCreated(reopened, collation);
        reopened.Catalog.Tables.ShouldHaveSingleItem().Name.ShouldBe("orders");
        await using var reader = await reopened.CreateSessionAsync(token);
        await using var rows = (await reader.ExecuteAsync("SELECT id FROM orders", cancellationToken: token)).ShouldBeAssignableTo<DatabaseResultSet>();
        int count = 0;
        await foreach (var row in rows!.GetRowsAsync(token))
        {
            row.GetValue(0).ShouldBe(1);
            count++;
        }
        count.ShouldBe(1);
    }
}
