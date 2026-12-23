using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks independent catalog writes against the gate of the storage they target.
/// </summary>
public sealed class SqlCatalogWriteEntryTests
{
    /// <summary>
    /// Nested writers must leave cached values, fresh reservations and option suppliers untouched.
    /// </summary>
    /// <param name="raw">Use a raw writer as the outer operation instead of a coordinated apply.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Catalog writes on a held gate refuse before callbacks, cached allocation or append")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllocateSequence_NestedCatalogWrites_ShouldLeaveCursorsAndJournalUnchanged(bool raw)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var storage = SqlTestCatalog.CreateStorage("catalog-entry");
        await using var coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, new SqlTransactionRecordSpace(storage))
        { GuardIndependentWrites = true };
        var catalog = SqlTestCatalog.Open(storage);
        await catalog.CreateSchemaAsync(new SqlCatalogNamespace("dbo"), token);
        var table = await catalog.CreateTableAsync("dbo", "t",
            [new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int64), false, identity: new SqlCatalogIdentity(false))],
            cancellationToken: token);
        var index = new SqlCatalogIndex(table.ObjectId, "ix_id", ["id"], false);
        var check = new SqlCatalogConstraint("ck_id", SqlCatalogConstraintKind.Check, ["id"], checkExpression: "id > 0");
        var view = new SqlCatalogView("dbo", "v", "SELECT id FROM t", table.Columns,
            [table.ObjectId], [SqlObjectIdentity.Column(table.ObjectId, "id")], []);
        await catalog.CreateDomainAsync(new SqlCatalogDomain("d", "INT", null, false, null, null, [], DatabaseObjectOwner.Adhoc, null), token);
        var cached = await catalog.CreateSequenceAsync("dbo", "cached", new(), token);
        var fresh = await catalog.CreateSequenceAsync("dbo", "fresh", new(), token);
        catalog.AllocateIdentity(table, token).ShouldBe(1);
        catalog.AllocateSequence(cached, token).ShouldBe(1);
        ulong next = catalog.NextReservedIdentity;
        ulong generation = catalog.DdlGeneration;
        int entries = 0;
        int reservations = 0;
        int suppliers = 0;
        catalog.AllocationEntering = () => entries++;
        catalog.ReservationCommitting = () => reservations++;

        void AttemptWrites()
        {
            long length = storage.JournalLength;
            long last = storage.WriteAheadJournal.LastLsn;
            int dirty = storage.DirtyPageCount;
            Should.Throw<StorageTransactionException>(() => catalog.AllocateIdentity(table, token));
            Should.Throw<StorageTransactionException>(() => catalog.AllocateSequence(cached, token));
            Should.Throw<StorageTransactionException>(() => catalog.AllocateSequence(cached.ObjectId, token));
            Should.Throw<StorageTransactionException>(() => catalog.AllocateSequence(fresh, token));
            Should.Throw<StorageTransactionException>(() => catalog.SetSequence(cached, 10, true, token));
            Should.Throw<StorageTransactionException>(() => catalog.ReserveIndexTreeOwnerAsync(table.ObjectId, token).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() => catalog.CreateSequenceIfAbsentAsync("dbo", "supplied",
                () => { suppliers++; return new(); }, false, token, () => { suppliers++; return default; }).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() =>
                catalog.CreateSchemaAsync(new SqlCatalogNamespace("other"), token).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() => catalog.DropSchemaAsync("dbo", true, token).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() => catalog.DropTableAsync("dbo", "t", token).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() => catalog.CreateIndexAsync(index, [], token).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() => catalog.AddConstraintAsync("dbo", "t", check, token).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() => catalog.CreateViewAsync(view, false, token).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() => catalog.DropDomainAsync("d", token).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() =>
                catalog.RenameTableAsync(table, "renamed", new Dictionary<string, string>(), token).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() =>
                catalog.BeginScriptAsync("seed", new string('a', 64), 1, token).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() => catalog.ReserveStorageReplacementAsync([table], null, null, token).GetAwaiter().GetResult());
            Should.Throw<StorageTransactionException>(() =>
                catalog.ReserveTableAsAsync("dbo", "copy", table.Columns, null, null, false, token).GetAwaiter().GetResult());
            storage.JournalLength.ShouldBe(length);
            storage.WriteAheadJournal.LastLsn.ShouldBe(last);
            storage.DirtyPageCount.ShouldBe(dirty);
        }

        // Act
        if (raw)
        {
            using var lease = TransactionCheckpointInterlock.ForStorage(storage).EnterIndependent("CatalogTest", cancellationToken: token);
            AttemptWrites();
        }
        else
        {
            var transaction = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
            await coordinator.ApplyStatementAsync(transaction, _ => { AttemptWrites(); return true; }, token);
            await coordinator.CommitAsync(transaction, token);
        }

        // Assert
        suppliers.ShouldBe(0);
        entries.ShouldBe(0);
        reservations.ShouldBe(0);
        catalog.NextReservedIdentity.ShouldBe(next);
        catalog.DdlGeneration.ShouldBe(generation);
        catalog.Namespaces.ShouldHaveSingleItem().Name.ShouldBe("dbo");
        catalog.FindSequence("dbo", "supplied").ShouldBeNull();
        catalog.AllocateIdentity(table, token).ShouldBe(2);
        catalog.AllocateSequence(cached, token).ShouldBe(2);
        reservations.ShouldBe(0);
        catalog.AllocateSequence(fresh, token).ShouldBe(1);
        reservations.ShouldBe(1);
        entries.ShouldBe(3);
        await catalog.CreateSchemaAsync(new SqlCatalogNamespace("other"), token);
        catalog.Namespaces.ShouldContain(schema => schema.Name == "other");
    }

    /// <summary>
    /// A statement on a different storage does not own the catalog gate.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A catalog writer can enter while a different storage is applying a statement")]
    public async Task ApplyStatementAsync_UnrelatedStorage_ShouldAllowCatalogWrite()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("unrelated-gate", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        var coordinator = database.Coordinator;
        var transaction = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        using var storage = SqlTestCatalog.CreateStorage("separate");
        var catalog = SqlTestCatalog.Open(storage);

        // Act
        await coordinator.ApplyStatementAsync(transaction, async _ =>
        {
            await catalog.CreateSchemaAsync(new SqlCatalogNamespace("other"), token);
            return true;
        }, durable: false, cancellationToken: token);
        await coordinator.CommitAsync(transaction, token);

        // Assert
        SqlTestCatalog.Open(storage).Namespaces.ShouldHaveSingleItem().Name.ShouldBe("other");
    }

    /// <summary>
    /// The engine's data coordinator guards callbacks while an apply owns the gate,
    /// and a captured context must lose that restriction when its own apply ends.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - The engine releases a captured write guard between statements")]
    public async Task ApplyStatementAsync_EngineCoordinator_ShouldRevokeCapturedOwnership()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("writer-context", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        var coordinator = database.Coordinator;
        var gate = TransactionCheckpointInterlock.ForStorage(database.DataStorage);
        var transaction = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);

        // Act
        var captured = await coordinator.ApplyStatementAsync(transaction, _ =>
        {
            Should.Throw<StorageTransactionException>(gate.ThrowIfWriteNested);
            return ExecutionContext.Capture();
        }, token);

        // Assert
        coordinator.GuardIndependentWrites.ShouldBeTrue();
        ExecutionContext.Run(captured.ShouldNotBeNull(), _ =>
        {
            using var independent = gate.EnterIndependent("AfterStatement", cancellationToken: token);
        }, null);
        await coordinator.RollbackAsync(transaction, token);
    }
}
