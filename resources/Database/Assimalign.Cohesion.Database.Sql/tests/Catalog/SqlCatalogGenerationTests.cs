using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Catalog.Tests;

public sealed class SqlCatalogGenerationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - DDL generation: every mutation advances durably")]
    public async Task DdlGeneration_AllCatalogMutations_ShouldAdvanceWithEachCommit()
    {
        // Arrange
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var storage = SqlTestCatalog.CreateStorage(new NonClosingStream(data), new NonClosingStream(journal),
            new MemoryStream(), "generation");
        var catalog = SqlTestCatalog.Open(storage);
        catalog.DdlGeneration.ShouldBe(0UL);

        // Act / Assert: each publication, including reservations and ad-hoc DDL, changes the counter.
        await catalog.SetRecordSpaceFormatVersionAsync(8, CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(1UL);
        var table = await catalog.ReserveTableAsync("dbo", "owned", [Column("id")], ["id"], [],
            "App", CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(2UL);
        catalog.Tables.ShouldBeEmpty();
        await catalog.PublishTableAsync(table, [], [], cancellationToken: CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(3UL);
        await catalog.AddColumnAsync("dbo", "owned", Column("note"), CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(4UL);
        await catalog.DropColumnAsync("dbo", "owned", "note", CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(5UL);
        await catalog.AddConstraintAsync("dbo", "owned",
            new SqlCatalogConstraint("ck_id", SqlCatalogConstraintKind.Check, ["id"], checkExpression: "id > 0"),
            CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(6UL);
        await catalog.DropConstraintAsync("dbo", "owned", "ck_id", CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(7UL);
        var registration = await PreparedCatalogIndexes.CreateAsync(catalog, storage, table.ObjectId, new IndexDefinition("ix_id"));
        await catalog.CreateIndexAsync(new SqlCatalogIndex(table.ObjectId, "ix_id", ["id"], false,
            DatabaseObjectOwner.Schema, "App"), [registration], CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(8UL);
        await catalog.DropIndexAsync(table.ObjectId, "ix_id", [], CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(9UL);
        await catalog.CreateTableAsync("dbo", "adhoc", [Column("id")], cancellationToken: CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(11UL);
        await catalog.DropTableAsync("dbo", "adhoc", CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(12UL);
        registration = await PreparedCatalogIndexes.CreateAsync(catalog, storage, table.ObjectId, new IndexDefinition("ix_id"));
        await catalog.CreateIndexAsync(new SqlCatalogIndex(table.ObjectId, "ix_id", ["id"], false), [registration], CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(13UL);
        catalog.GetIndexRegistrations().ShouldBe([registration]);
        await catalog.DropTableAsync("dbo", "owned", CancellationToken.None);
        catalog.DdlGeneration.ShouldBe(14UL);

        using var reopenedStorage = Reopen(data, journal);
        var reopened = SqlTestCatalog.Open(reopenedStorage);
        reopened.DdlGeneration.ShouldBe(14UL);
        reopened.Tables.ShouldBeEmpty();
        reopened.GetIndexRegistrations().ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - DDL generation: failed first commit rolls back counter and table reservation")]
    public async Task ReserveTableAsAsync_CommitRefused_ShouldKeepGenerationAndPermitRetry()
    {
        // Arrange
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        var journalHandle = new CatalogDurabilityHandle(journal);
        using var storage = SqlTestCatalog.CreateStorage(new StorageStream(new CatalogDurabilityHandle(data)),
            new StorageStream(journalHandle), new StorageStream(new CatalogDurabilityHandle(new MemoryStream())), "generation-rollback");
        var catalog = SqlTestCatalog.Open(storage);
        journalHandle.SupportsDurableFlush = false;

        // Act. A table-as reservation needs its own durable commit. The journal
        // refuses after the catalog has staged both the counter and the intent.
        await Should.ThrowAsync<NotSupportedException>(async () =>
            await catalog.ReserveTableAsAsync("dbo", "refused", [Column("id")], null, null, false, CancellationToken.None));

        // Assert
        storage.IsOffline.ShouldBeFalse();
        catalog.DdlGeneration.ShouldBe(0UL);
        catalog.Tables.ShouldBeEmpty();
        catalog.CaptureTableReclamations().ShouldBeEmpty();
        using (var rolledBackStorage = Reopen(data, journal))
        {
            var rolledBack = SqlTestCatalog.Open(rolledBackStorage);
            rolledBack.DdlGeneration.ShouldBe(0UL);
            rolledBack.Tables.ShouldBeEmpty();
            rolledBack.CaptureTableReclamations().ShouldBeEmpty();
        }

        // Act / Assert: failed publication left no counter location or identity to poison a retry.
        journalHandle.SupportsDurableFlush = true;
        var table = (await catalog.ReserveTableAsAsync("dbo", "accepted", [Column("id")], null, null, false,
            CancellationToken.None)).ShouldNotBeNull();
        table.ObjectId.ShouldBe(1UL);
        catalog.DdlGeneration.ShouldBe(1UL);
        catalog.CaptureTableReclamations().ShouldHaveSingleItem().ObjectId.ShouldBe(table.ObjectId);
        (await catalog.PublishTableAsync(table, [], [], cancellationToken: CancellationToken.None)).ShouldBeTrue();
        catalog.CaptureTableReclamations().ShouldBeEmpty();
        catalog.DdlGeneration.ShouldBe(2UL);
        using var reopenedStorage = Reopen(data, journal);
        var reopened = SqlTestCatalog.Open(reopenedStorage);
        reopened.DdlGeneration.ShouldBe(2UL);
        reopened.CaptureTableReclamations().ShouldBeEmpty();
        reopened.TryGetTable("dbo", "accepted", out _).ShouldBeTrue();
        reopened.TryGetTable("dbo", "refused", out _).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - DDL generation: failed replacement preserves the committed generation")]
    public async Task AddColumn_CommitRefused_ShouldKeepPriorDefinitionAndGeneration()
    {
        // Arrange
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        var journalHandle = new CatalogDurabilityHandle(journal);
        using var storage = SqlTestCatalog.CreateStorage(new StorageStream(new CatalogDurabilityHandle(data)),
            new StorageStream(journalHandle), new StorageStream(new CatalogDurabilityHandle(new MemoryStream())), "generation-replacement-rollback");
        var catalog = SqlTestCatalog.Open(storage);
        await catalog.CreateTableAsync("dbo", "t", [Column("id")], cancellationToken: CancellationToken.None);
        journalHandle.SupportsDurableFlush = false;

        // Act
        await Should.ThrowAsync<NotSupportedException>(async () =>
            await catalog.AddColumnAsync("dbo", "t", Column("refused"), CancellationToken.None));
        journalHandle.SupportsDurableFlush = true;
        using var reopenedStorage = Reopen(data, journal);
        var reopened = SqlTestCatalog.Open(reopenedStorage);

        // Assert
        storage.IsOffline.ShouldBeFalse();
        catalog.DdlGeneration.ShouldBe(2UL);
        catalog.TryGetTable("dbo", "t", out var live).ShouldBeTrue();
        live.Columns.Count.ShouldBe(1);
        reopened.DdlGeneration.ShouldBe(2UL);
        reopened.TryGetTable("dbo", "t", out var persisted).ShouldBeTrue();
        persisted.Columns.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - DDL generation: unchanged maintenance and cancellation preserve the counter")]
    public async Task DdlGeneration_UnchangedMaintenanceAndCancellation_ShouldRemainStable()
    {
        // Arrange
        using var storage = SqlTestCatalog.CreateStorage("generation-noop");
        var catalog = SqlTestCatalog.Open(storage);
        await catalog.SetRecordSpaceFormatVersionAsync(8, CancellationToken.None);
        var table = await catalog.CreateTableAsync("dbo", "t", [Column("id")], cancellationToken: CancellationToken.None);
        var registration = await PreparedCatalogIndexes.CreateAsync(catalog, storage, table.ObjectId, new IndexDefinition("ix"));
        await catalog.CreateIndexAsync(new SqlCatalogIndex(table.ObjectId, "ix", ["id"], false), [registration], CancellationToken.None);
        ulong generation = catalog.DdlGeneration;

        // Act
        await catalog.SetRecordSpaceFormatVersionAsync(8, CancellationToken.None);
        storage.Checkpoint();
        await catalog.SaveScriptStateAsync(new SqlCatalogScriptState(new string('a', 64), generation), CancellationToken.None);
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await catalog.CreateTableAsync("dbo", "cancelled", [Column("id")], cancellationToken: new CancellationToken(true)));

        // Assert
        catalog.DdlGeneration.ShouldBe(generation);
        catalog.ScriptState.ShouldNotBeNull();
        catalog.ScriptState.Generation.ShouldBe(generation);
        catalog.Tables.Count.ShouldBe(1);
        catalog.TryGetTable("dbo", "cancelled", out _).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - DDL generation: database collation initialization is a committed change")]
    public void Open_NonDefaultCollation_ShouldAdvanceGenerationOnce()
    {
        // Arrange
        using var storage = SqlTestCatalog.CreateStorage("generation-collation");

        // Act
        var catalog = SqlTestCatalog.Open(storage, Collation.CaseInsensitive);
        var reopened = SqlTestCatalog.Open(storage, Collation.CaseInsensitive);

        // Assert
        catalog.DdlGeneration.ShouldBe(1UL);
        reopened.DdlGeneration.ShouldBe(1UL);
        reopened.DefaultCollation.ShouldBe(Collation.CaseInsensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - Counter format: a counter without generation is refused")]
    public void Open_CounterMissingGeneration_ShouldReportCorruption()
    {
        // Arrange
        using var storage = SqlTestCatalog.CreateStorage("old-counter");
        var record = new DatabaseKeyWriter();
        record.AppendInt32(2).AppendInt64(1);
        using (var transaction = storage.BeginTransaction())
        {
            SqlTestCatalog.Insert(storage, transaction, record.ToArray());
            transaction.Commit();
        }

        // Act / Assert
        Should.Throw<SqlCatalogException>(() => SqlTestCatalog.Open(storage)).Message.ShouldContain("Malformed catalog counter record");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - DDL generation: exhaustion refuses writes instead of wrapping")]
    public async Task CreateTable_ExhaustedGeneration_ShouldRefuseWithoutPublishing()
    {
        // Arrange
        using var storage = SqlTestCatalog.CreateStorage("exhausted-generation");
        var record = new DatabaseKeyWriter();
        record.AppendInt32(2).AppendInt64(1).AppendInt64(-1);
        using (var transaction = storage.BeginTransaction())
        {
            SqlTestCatalog.Insert(storage, transaction, record.ToArray());
            transaction.Commit();
        }
        var catalog = SqlTestCatalog.Open(storage);

        // Act
        await Should.ThrowAsync<SqlCatalogException>(async () =>
            await catalog.CreateTableAsync("dbo", "refused", [Column("id")], cancellationToken: CancellationToken.None));

        // Assert
        catalog.DdlGeneration.ShouldBe(ulong.MaxValue);
        catalog.Tables.ShouldBeEmpty();
        SqlTestCatalog.Open(storage).DdlGeneration.ShouldBe(ulong.MaxValue);
        SqlTestCatalog.Open(storage).Tables.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Catalog] - Unconfirmed catalog commit: grouped flush failure fences stale metadata until recovery")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_GroupedDurableFlushFailure_ShouldFenceCatalogAndRecoverWithoutReusedCounters(bool scriptState)
    {
        // Arrange: the handle advertises durability until its actual fsync fails, after
        // storage appended the commit record. NotSupportedException exercised the old
        // completed-but-online path, unlike IOException's existing offline path.
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        var journalHandle = new CatalogDurabilityHandle(journal);
        using var storage = SqlTestCatalog.CreateStorage(new StorageStream(new CatalogDurabilityHandle(data)),
            new StorageStream(journalHandle), new StorageStream(new CatalogDurabilityHandle(new MemoryStream())), "unconfirmed-catalog");
        storage.CommitDurability = StorageCommitDurability.Grouped;
        storage.GroupCommitWindow = TimeSpan.Zero;
        var catalog = SqlTestCatalog.Open(storage);
        if (scriptState)
        {
            await catalog.CreateTableAsync("dbo", "first", [Column("id")], cancellationToken: CancellationToken.None);
            await catalog.SaveScriptStateAsync(new SqlCatalogScriptState(new string('a', 64), catalog.DdlGeneration), CancellationToken.None);
        }
        var target = new SqlCatalogScriptState(new string('b', 64), catalog.DdlGeneration);
        journalHandle.NextDurableFlushFailure = new NotSupportedException("Injected durable flush failure after the commit record.");

        // Act
        var failure = await Should.ThrowAsync<StorageOfflineException>(async () =>
        {
            if (scriptState)
            {
                await catalog.SaveScriptStateAsync(target, CancellationToken.None);
            }
            else
            {
                await catalog.CreateTableAsync("dbo", "first", [Column("id")], cancellationToken: CancellationToken.None);
            }
        });

        // Assert: neither stale metadata reads nor a retry may use the old locations.
        journalHandle.FailedDurableFlushes.ShouldBe(1);
        failure.CommitRecordWritten.ShouldBeTrue();
        storage.IsOffline.ShouldBeTrue();
        Should.Throw<StorageOfflineException>(() => catalog.DdlGeneration);
        Should.Throw<StorageOfflineException>(() => catalog.ScriptState);
        Should.Throw<StorageOfflineException>(() => catalog.Tables);
        await Should.ThrowAsync<StorageOfflineException>(async () =>
            await catalog.CreateTableAsync("dbo", "retry", [Column("id")], cancellationToken: CancellationToken.None));
        await Should.ThrowAsync<StorageOfflineException>(async () =>
            await catalog.SaveScriptStateAsync(target, CancellationToken.None));

        // Act / Assert: the failed fsync's bytes survived; recovery owns their outcome.
        using var reopenedStorage = Reopen(data, journal);
        var reopened = SqlTestCatalog.Open(reopenedStorage);
        reopened.DdlGeneration.ShouldBe(2UL);
        reopened.TryGetTable("dbo", "first", out var first).ShouldBeTrue();
        first.ObjectId.ShouldBe(1UL);
        reopened.TryGetTable("dbo", "retry", out _).ShouldBeFalse();
        if (scriptState)
        {
            reopened.ScriptState.ShouldNotBeNull().ContentHash.ShouldBe(target.ContentHash);
            await reopened.SaveScriptStateAsync(new SqlCatalogScriptState(new string('c', 64), reopened.DdlGeneration), CancellationToken.None);
            SqlTestCatalog.Open(reopenedStorage).ScriptState.ShouldNotBeNull().ContentHash.ShouldBe(new string('c', 64));
        }
        var second = await reopened.CreateTableAsync("dbo", "second", [Column("id")], cancellationToken: CancellationToken.None);
        second.ObjectId.ShouldBe(2UL);
        reopened.DdlGeneration.ShouldBe(4UL);
        SqlTestCatalog.Open(reopenedStorage).DdlGeneration.ShouldBe(4UL);
    }

    private static SqlCatalogColumn Column(string name)
        => new(name, new DatabaseTypeInfo(DatabaseType.Int64), isNullable: false);

    private static SqlStorage Reopen(MemoryStream data, MemoryStream journal)
        => SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), new MemoryStream());

    private static MemoryStream Copy(MemoryStream source)
    {
        var copy = new MemoryStream();
        copy.Write(source.ToArray());
        copy.Position = 0;
        return copy;
    }
}
