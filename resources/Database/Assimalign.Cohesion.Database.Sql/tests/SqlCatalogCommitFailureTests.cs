using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlCatalogCommitFailureTests
{
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Function publication failure fences the committed catalog")]
    public async Task ReplaceFunctionAsync_PublicationFails_ShouldFenceAndRecoverDefinitionAsync()
    {
        // Arrange
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var backup = new MemoryStream();
        using var storage = SqlTestCatalog.CreateStorage(data, journal, backup, "function-publication");
        var catalog = SqlTestCatalog.Open(storage);
        var original = Function("1");
        await catalog.CreateFunctionAsync(original);
        ulong generation = catalog.DdlGeneration;
        ulong observed = 0;
        var injected = new InvalidOperationException("Injected definition publication failure.");

        // Act
        var failure = await Should.ThrowAsync<TransactionCommitUnconfirmedException>(async () =>
            await catalog.ReplaceFunctionAsync(original, Function("2"), null, () =>
            {
                observed = catalog.BindingGeneration.Definition;
                throw injected;
            }, CancellationToken.None));

        // Assert
        observed.ShouldBe(generation + 1);
        storage.IsOffline.ShouldBeTrue();
        storage.OfflineError!.Cause.ShouldBe(StorageOfflineCause.ProvisioningFailure);
        failure.InnerException.ShouldBeSameAs(storage.OfflineError);
        storage.OfflineError.InnerException.ShouldBeSameAs(injected);
        Should.Throw<StorageOfflineException>(() => _ = catalog.Functions);
        using var recovered = SqlTestCatalog.OpenStorage(new MemoryStream(data.ToArray()),
            new MemoryStream(journal.ToArray()), new MemoryStream(backup.ToArray()));
        var reopened = SqlTestCatalog.Open(recovered);
        reopened.DdlGeneration.ShouldBe(observed);
        reopened.Functions.Single().Body.ShouldBe("2");

        static SqlCatalogFunction Function(string body) => new("f", "\"F\"()", [], [], "INT", "IMMUTABLE",
            false, body, [], DatabaseObjectOwner.Adhoc, null);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Unconfirmed catalog commit: both database file sets stay offline until recovery")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_CatalogDurabilityWaitFails_ShouldFenceDatabaseAndRecover(bool scriptState)
    {
        // Arrange: the grouped callback runs only after the commit record is appended.
        // Keep its bytes to exercise recovery's committed outcome deterministically.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("catalog-fail-stop", new SqlDatabaseEngineOptions
        {
            StorageStrategy = strategy,
            Durability = StorageCommitDurability.Grouped,
        });
        var database = await engine.CreateDatabaseAsync("catalog-failure", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        ulong generation = database.Catalog.DdlGeneration;
        var target = new SqlCatalogScriptState(new string('b', 64), generation);
        int pending = 0;
        database.CatalogStorage.OnCommitPending = () =>
        {
            database.CatalogStorage.FlushPendingCommits();
            pending++;
            throw new NotSupportedException("Injected grouped durability wait failure after the commit record.");
        };

        // Act
        if (scriptState)
        {
            (await Should.ThrowAsync<StorageOfflineException>(async () =>
                await database.Catalog.SaveScriptStateAsync(target, CancellationToken.None)))
                .CommitRecordWritten.ShouldBeTrue();
        }
        else
        {
            await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(async () =>
                await session.ExecuteAsync("CREATE TABLE t_first (id INT NOT NULL)", cancellationToken: CancellationToken.None));
        }

        // Assert: every session and both file sets are fenced; a retry cannot reuse cached state.
        pending.ShouldBe(1);
        database.IsOffline.ShouldBeTrue();
        database.DataStorage.IsOffline.ShouldBeTrue();
        database.CatalogStorage.IsOffline.ShouldBeTrue();
        engine.OfflineDatabases.ShouldContain(database.Name);
        await Should.ThrowAsync<DatabaseOfflineException>(async () =>
            await session.ExecuteAsync("CREATE TABLE retry (id INT)", cancellationToken: CancellationToken.None));

        // Act / Assert: reopen recovers the actual catalog before accepting another DDL.
        var reopened = await engine.OpenDatabaseAsync("catalog-failure", CancellationToken.None);
        reopened.IsOffline.ShouldBeFalse();
        reopened.Catalog.DdlGeneration.ShouldBe(generation + (scriptState ? 0UL : 2UL));
        if (scriptState)
        {
            reopened.Catalog.ScriptState.ShouldNotBeNull().ContentHash.ShouldBe(target.ContentHash);
            await reopened.Catalog.SaveScriptStateAsync(new SqlCatalogScriptState(new string('c', 64), generation), CancellationToken.None);
            SqlCatalog.Open(reopened.CatalogStorage).ScriptState.ShouldNotBeNull().ContentHash.ShouldBe(new string('c', 64));
        }
        else
        {
            reopened.Catalog.TryGetTable("dbo", "t_first", out var first).ShouldBeTrue();
            first.ObjectId.ShouldBe(1UL);
            await using var next = await reopened.CreateSessionAsync(CancellationToken.None);
            await next.ExecuteAsync("CREATE TABLE t_second (id INT NOT NULL)", cancellationToken: CancellationToken.None);
            reopened.Catalog.TryGetTable("dbo", "t_second", out var second).ShouldBeTrue();
            second.ObjectId.ShouldBe(2UL);
            reopened.Catalog.DdlGeneration.ShouldBe(generation + 4);
        }
    }
}
