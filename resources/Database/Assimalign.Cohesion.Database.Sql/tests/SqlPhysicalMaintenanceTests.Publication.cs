using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Canceled admission and failed physical publication leave no replacement marker (#1283, #1777)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishStorageReplacementAsync_FailedBeforeCommit_ShouldKeepReadFastPath(bool cancelAdmission)
    {
        // Arrange.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var engine = await Builder(new CrashCaptureSqlStorageStrategy()).BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await ExecuteOwnedDdlAsync(database, guard.Token,
            "CREATE TABLE rewrite (v INT NOT NULL)", "CREATE TABLE items (v INT, w INT)");
        var old = Table(database);
        await using var reader = await database.CreateSessionAsync(guard.Token);
        await reader.ExecuteAsync("INSERT INTO items VALUES(7,8)", cancellationToken: guard.Token);
        await reader.ExecuteAsync("INSERT INTO rewrite VALUES(1)", cancellationToken: guard.Token);
        // A replacement without a reservation fails inside the real catalog bracket.
        // The table upsert and retirement record must both roll back.
        var replacement = new SqlCatalogTable(old.ObjectId + 1, old.Schema, old.Name, old.Columns,
            old.PrimaryKeyColumns, old.Owner, old.OwningSchema, old.Constraints, old.DroppedColumnOrdinals);
        Task? holder = null;
        SqlBindingCaller? publishing = null;
        try
        {
            if (cancelAdmission)
            {
                holder = Task.Factory.StartNew(() =>
                {
                    using var lease = TransactionCheckpointInterlock.ForStorage(SqlTestCatalog.Storage(database)).Enter("Test", cancellationToken: guard.Token);
                    entered.Set();
                    release.Wait(guard.Token);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                entered.Wait(guard.Token);
            }
            publishing = new SqlBindingCaller(async () => await database.Catalog.PublishStorageReplacementAsync(
                [old], null, [replacement], [], database.IndexManager.ExportRegistrations(), new(),
                false, TransactionSequence.None, string.Empty, null, cancel.Token));

            // Act
            if (cancelAdmission)
            {
                (await publishing.WaitUntilBlockedAsync()).ShouldBeTrue();
                cancel.Cancel();
            }
            var failure = await publishing.JoinAsync();

            // Assert.
            if (cancelAdmission) { failure.ShouldBeAssignableTo<OperationCanceledException>(); }
            else { failure.ShouldBeOfType<KeyNotFoundException>(); }
        }
        finally
        {
            release.Set();
            if (holder is not null) { await holder.WaitAsync(guard.Token); }
            if (publishing is not null) { await publishing.JoinAsync(); }
        }
        SqlTestCatalog.Storage(database).HasActiveTransactions.ShouldBeFalse();
        Table(database).ShouldBeSameAs(old);
        database.Catalog.IsTruncatedTable(old).ShouldBeFalse();
        (await RowsAsync(reader, "SELECT i.v,r.v FROM items i CROSS JOIN rewrite r", guard.Token))
            .Single().ShouldBe(new object?[] { 7, 1 });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Physical replacement: duplicate index names refuse before the catalog transaction (#1778, #1821)")]
    public async Task PublishStorageReplacementAsync_DuplicateName_ShouldRefuseBeforeWrite()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = await Builder(new()).BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await ExecuteOwnedDdlAsync(database, guard.Token,
            "CREATE TABLE items (Id INT NOT NULL, Part INT NOT NULL, CONSTRAINT PK_items PRIMARY KEY (Id))",
            "CREATE INDEX IX_items_Part ON items(Part)");
        var table = Table(database);
        var indexes = database.Catalog.GetIndexes(table.ObjectId).ToArray();
        var duplicate = indexes.Single(index => index.Name == "IX_items_Part");
        long before = SqlTestCatalog.Storage(database).JournalLength;
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        var failure = await Should.ThrowAsync<SqlCatalogException>(async () => await database.Catalog.PublishStorageReplacementAsync(
            [table], null, [table], indexes.Append(duplicate).ToArray(), database.IndexManager.ExportRegistrations(), new(), false,
            TransactionSequence.None, string.Empty, null, guard.Token));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05060");
        failure.Message.ShouldContain("IX_items_Part", Case.Sensitive);
        SqlTestCatalog.Storage(database).JournalLength.ShouldBe(before);
        database.Catalog.DdlGeneration.ShouldBe(generation);
        DurableIndexRows(database, "IX_items_Part").ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A post-commit publication fault fences storage and leaves durable state to recovery (#1777)")]
    public async Task PublishStorageReplacementAsync_PostCommitFault_ShouldFenceAndRecover()
    {
        // Arrange: publish a replacement for the empty table, leaving the populated table untouched.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var storage = new CrashCaptureSqlStorageStrategy();
        CrashCaptureSqlStorageStrategy? crash = null;
        await using (var engine = await Builder(storage).BuildAsync(guard.Token))
        {
            var database = await engine.CreateDatabaseAsync("typed", guard.Token);
            await ExecuteOwnedDdlAsync(database, guard.Token,
                "CREATE TABLE rewrite (v INT NOT NULL)", "CREATE TABLE items (v INT, w INT)");
            database.Catalog.TryGetTable("dbo", "rewrite", out var old).ShouldBeTrue();
            var replacements = await database.Catalog.ReserveStorageReplacementAsync([old], null, null, guard.Token);
            await using var writer = await database.CreateSessionAsync(guard.Token);
            await writer.ExecuteAsync("INSERT INTO items VALUES(7,8)", cancellationToken: guard.Token);
            var injected = new InvalidOperationException("injected after publication commit");

            ulong generation = database.Catalog.DdlGeneration;
            var publishing = new PublicationTables(replacements, () =>
            {
                if (database.Catalog.DdlGeneration == generation) { return; }
                crash = storage.CaptureDurableImages();
                throw injected;
            });

            // Act
            var failure = await Record.ExceptionAsync(async () => await database.Catalog.PublishStorageReplacementAsync(
                [old], null, publishing, [], database.IndexManager.ExportRegistrations(), new(), false,
                TransactionSequence.None, string.Empty, null, guard.Token, definitionChange: true));

            // Assert
            failure.ShouldNotBeNull();
            database.CatalogStorage.IsOffline.ShouldBeTrue();
            database.DataStorage.IsOffline.ShouldBeTrue();
            var offline = failure.ShouldBeOfType<StorageOfflineException>();
            offline.CommitRecordWritten.ShouldBeTrue();
            offline.Cause.ShouldBe(database.CatalogStorage.OfflineError!.Cause);
            offline.Message.ShouldBe(database.CatalogStorage.OfflineError.Message);
            failure.InnerException.ShouldBeSameAs(injected);
            database.CatalogStorage.OfflineError!.InnerException.ShouldBeSameAs(injected);
            database.CatalogStorage.OfflineError.Message.ShouldContain("Catalog publication failed after its commit", Case.Sensitive);
        }
        await using var reopened = await Builder(crash!).BuildAsync(guard.Token);
        var current = await reopened.OpenDatabaseAsync("typed", guard.Token);
        await using var reader = await current.CreateSessionAsync(guard.Token);
        (await RowsAsync(reader, "SELECT v,w FROM items", guard.Token)).Single().ShouldBe(new object?[] { 7, 8 });
        (await RowsAsync(reader, "SELECT v FROM rewrite", guard.Token)).ShouldBeEmpty();
        await ReclamationWait.DrainReclamationAsync(current, guard.Token);
        current.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
    }

    private static int DurableIndexRows(SqlDatabase database, string name)
    {
        int count = 0;
        using var rows = SqlTestCatalog.Scan(database);
        while (rows.MoveNext())
        {
            var reader = new DatabaseKeyReader(rows.Current.Data.Span);
            if (reader.ReadInt32() != 5) { continue; }
            reader.ReadInt64();
            if (reader.ReadString(out _).Equals(name, StringComparison.OrdinalIgnoreCase)) { count++; }
        }
        return count;
    }

    // Count is read during preparation and again when the committed catalog drops
    // prepared-owner entries. Inject at the first post-commit access without adding
    // a failure hook to the engine.
    private sealed class PublicationTables : IReadOnlyList<SqlCatalogTable>
    {
        private readonly SqlCatalogTable[] _tables;
        private readonly Action _onCount;

        internal PublicationTables(SqlCatalogTable[] tables, Action onCount)
        {
            _tables = tables;
            _onCount = onCount;
        }

        public int Count
        {
            get
            {
                _onCount();
                return _tables.Length;
            }
        }

        public SqlCatalogTable this[int index] => _tables[index];
        public IEnumerator<SqlCatalogTable> GetEnumerator() => ((IEnumerable<SqlCatalogTable>)_tables).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
