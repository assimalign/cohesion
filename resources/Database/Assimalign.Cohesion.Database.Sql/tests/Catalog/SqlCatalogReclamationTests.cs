using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Catalog.Tests;

public sealed class SqlCatalogReclamationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - DROP durably publishes a private reclamation record with its unpublication")]
    public async Task DropTable_CommittedUnpublication_ShouldPersistRetiredIdentity()
    {
        // Arrange
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var storage = SqlTestCatalog.CreateStorage(data, journal, new MemoryStream(), "reclamation");
        var catalog = SqlTestCatalog.Open(storage);
        var table = await catalog.CreateTableAsync("dbo", "t", [new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int32))]);

        // Act
        await catalog.DropTableAsync("dbo", "t");
        catalog.GetPendingTableReclamations().ShouldBe([table.ObjectId]);
        using var recoveredStorage = SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), new MemoryStream());
        var recovered = SqlTestCatalog.Open(recoveredStorage);

        // Assert: the intent names the retired identity even when the table name is reused.
        recovered.TryGetTable("dbo", "t", out _).ShouldBeFalse();
        recovered.GetPendingTableReclamations().ShouldBe([table.ObjectId]);
        using var iterator = SqlTestCatalog.ScanIntents(recoveredStorage, table.ObjectId);
        iterator.MoveNext().ShouldBeTrue();
        var reader = new DatabaseKeyReader(iterator.Current.Data.Span);
        reader.ReadInt32().ShouldBe(SqlReclamationRecord.Kind);
        SqlReclamationRecord.Decode(ref reader).ShouldBe((table.ObjectId, "dbo", "t"));
        iterator.MoveNext().ShouldBeFalse();
        var replacement = await recovered.CreateTableAsync("dbo", "t", [new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int32))]);
        replacement.ObjectId.ShouldBeGreaterThan(table.ObjectId);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - Pending reclamation snapshots survive cancellation and retire independently of replacement names")]
    public async Task CompleteTableReclamation_CanceledThenRepeated_ShouldPreserveCommittedState()
    {
        // Arrange
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var storage = SqlTestCatalog.CreateStorage(data, journal, new MemoryStream(), "retirement");
        var catalog = SqlTestCatalog.Open(storage);
        var table = await catalog.CreateTableAsync("dbo", "t", [new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int32))]);
        await catalog.DropTableAsync("dbo", "t", CancellationToken.None);
        var snapshot = catalog.GetPendingTableReclamations();
        var replacement = await catalog.CreateTableAsync("dbo", "t", [new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int32))]);
        ulong generation = catalog.DdlGeneration;
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        // Act / Assert: canceled retirement changes neither cached nor persisted state.
        await Should.ThrowAsync<OperationCanceledException>(async () => await catalog.CompleteTableReclamationAsync(table.ObjectId, canceled.Token));
        catalog.GetPendingTableReclamations().ShouldBe([table.ObjectId]);
        using (var canceledStorage = SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), new MemoryStream()))
        {
            SqlTestCatalog.Open(canceledStorage).GetPendingTableReclamations().ShouldBe([table.ObjectId]);
        }
        await catalog.CompleteTableReclamationAsync(table.ObjectId, CancellationToken.None);
        await catalog.CompleteTableReclamationAsync(table.ObjectId, CancellationToken.None);
        await catalog.CompleteTableReclamationAsync(replacement.ObjectId, CancellationToken.None);
        // Include the worker's deferred removal in the image copied for recovery.
        storage.EnsureCommitDurable(storage.WriteAheadJournal.LastLsn);

        // Assert: snapshots are stable, retirement is idempotent bookkeeping, and the live id is untouched.
        snapshot.ShouldBe([table.ObjectId]);
        catalog.GetPendingTableReclamations().ShouldBeEmpty();
        catalog.DdlGeneration.ShouldBe(generation);
        using var recoveredStorage = SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), new MemoryStream());
        var recovered = SqlTestCatalog.Open(recoveredStorage);
        recovered.GetPendingTableReclamations().ShouldBeEmpty();
        recovered.TryGetTable("dbo", "t", out var live).ShouldBeTrue();
        live.ObjectId.ShouldBe(replacement.ObjectId);
        recovered.DdlGeneration.ShouldBe(generation);
        SqlTestCatalog.IntentCount(recoveredStorage, table.ObjectId).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - A live table cannot also be a pending reclamation identity")]
    public async Task Open_LiveAndRetiredIdentity_ShouldRefuseCorruptCatalog()
    {
        // Arrange
        using var storage = SqlTestCatalog.CreateStorage("corrupt");
        var catalog = SqlTestCatalog.Open(storage);
        var table = await catalog.CreateTableAsync("dbo", "t", [new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int32))]);
        using (var transaction = storage.BeginTransaction())
        {
            SqlTestCatalog.Insert(storage, transaction, SqlReclamationRecord.Encode(table.ObjectId, "dbo", "t"));
            transaction.Commit();
        }

        // Act
        var failure = Should.Throw<SqlCatalogException>(() => SqlTestCatalog.Open(storage));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06059");
        failure.Message.ShouldContain("pending reclamation", Case.Sensitive);
    }

    private static MemoryStream Copy(MemoryStream original)
    {
        var copy = new MemoryStream();
        copy.Write(original.ToArray());
        copy.Position = 0;
        return copy;
    }
}
