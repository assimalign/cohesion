using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class StorageOpenFailureTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Open: I/O failures are coded and permit retry")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_StorageReadFailure_ShouldCodeAndReleaseFiles(bool rawIo)
    {
        // Arrange
        var strategy = new FaultInjectingJournalSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("open-failures", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using (var session = await database.CreateSessionAsync(CancellationToken.None))
        {
            await session.ExecuteAsync("CREATE TABLE items (id INT NOT NULL)", cancellationToken: CancellationToken.None);
            await session.ExecuteAsync("INSERT INTO items VALUES (42)", cancellationToken: CancellationToken.None);
        }
        await database.DisposeAsync();
        Exception cause = rawIo ? new IOException("Injected device failure.") : new StorageIOException("Injected storage failure.");
        strategy.OpenFailure = cause;

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => engine.OpenDatabaseAsync("test", CancellationToken.None).AsTask());

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06041");
        failure.InnerException.ShouldBeSameAs(cause);
        failure.Message.ShouldContain("test", Case.Sensitive);
        engine.TryGetDatabase("test", out _).ShouldBeFalse();
        strategy.OpenFailure = null;
        var reopened = await engine.OpenDatabaseAsync("test", CancellationToken.None);
        reopened.Name.ShouldBe((DatabaseName)"test");
        await using var reader = await reopened.CreateSessionAsync(CancellationToken.None);
        await using var rows = (DatabaseResultSet)await reader.ExecuteAsync("SELECT id FROM items", cancellationToken: CancellationToken.None);
        int count = 0;
        await foreach (var row in rows.GetRowsAsync(CancellationToken.None))
        {
            row.GetValue(0).ShouldBe(42);
            count++;
        }
        count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Create: wrapped storage subclasses carry the model code before publication")]
    public async Task CreateDatabaseAsync_WrappedStorageFailure_ShouldCodeAndLeaveUnpublished()
    {
        // Arrange
        var cause = new AggregateException(new InvalidOperationException("Other failure."), new StorageTransactionException("Injected create failure."));
        var strategy = new FaultInjectingJournalSqlStorageStrategy { CreateFailure = cause };
        await using var engine = SqlDatabaseEngine.Create("create-failures", new() { StorageStrategy = strategy });

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => engine.CreateDatabaseAsync("test", CancellationToken.None).AsTask());

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06041");
        failure.InnerException.ShouldBeSameAs(cause);
        engine.TryGetDatabase("test", out _).ShouldBeFalse();
    }

    /// <summary>
    /// The failed operation determines the remedy for a nested offline error.
    /// </summary>
    /// <param name="create">Whether to create a new database or reopen a closed one.</param>
    /// <param name="written">Whether the storage appended its commit record.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Engine: Wrapped offline failures report the failed operation")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task PublishDatabase_WrappedOfflineFailure_ShouldReportTheOperationAsync(bool create, bool written)
    {
        // Arrange
        var token = TestTimeout.Token();
        using var source = SqlTestCatalog.CreateStorage("source");
        source.TakeOffline(StorageOfflineCause.RecoveryInterrupted, "Interrupted", new IOException());
        var offline = source.OfflineError.ShouldNotBeNull();
        var cause = written ? StorageOfflineException.CommitUnconfirmed(offline) : offline;
        var wrapped = new AggregateException(new InvalidOperationException(), cause);
        var strategy = new FaultInjectingJournalSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("failures", new() { StorageStrategy = strategy });
        if (create) { strategy.CreateFailure = wrapped; }
        else
        {
            await (await engine.CreateDatabaseAsync("test", token)).DisposeAsync();
            strategy.OpenFailure = wrapped;
        }

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (create) { await engine.CreateDatabaseAsync("test", token); }
            else { await engine.OpenDatabaseAsync("test", token); }
        });

        // Assert
        StorageOfflineException.Find(failure).ShouldBeSameAs(cause);
        if (create)
        {
            failure.ShouldBeOfType<DatabaseException>();
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06041");
            failure.InnerException.ShouldBeSameAs(wrapped);
        }
        else
        {
            failure.ShouldBeOfType<DatabaseOfflineException>();
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
            failure.InnerException.ShouldBeSameAs(cause);
        }
        engine.TryGetDatabase("test", out _).ShouldBeFalse();
    }
}
