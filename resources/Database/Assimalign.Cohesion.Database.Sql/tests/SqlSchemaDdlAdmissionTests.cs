using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection("SQL namespace DDL interlock")]
public sealed class SqlSchemaDdlAdmissionTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - DROP SCHEMA CASCADE also drops a table created during its lock wait")]
    public async Task ExecuteAsync_NamespaceChangedWhileWaiting_ShouldDropCurrentObjects()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("schema-revalidation", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var holder = await database.CreateSessionAsync(timeout.Token);
        await using var dropper = await database.CreateSessionAsync(timeout.Token);
        await using var creator = await database.CreateSessionAsync(timeout.Token);
        await holder.ExecuteAsync("CREATE SCHEMA sales", cancellationToken: timeout.Token);
        await holder.ExecuteAsync("CREATE TABLE sales.t(id INT)", cancellationToken: timeout.Token);
        await using var transaction = await holder.BeginTransactionAsync(timeout.Token);
        await holder.ExecuteAsync("INSERT INTO sales.t VALUES (1)", cancellationToken: timeout.Token);
        using var waits = new EventSourceRecorder(EventSource.GetSources().Single(value =>
            value.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);

        // Act: creation is allowed while DROP waits on the writer and has no definition lease yet.
        var pending = dropper.ExecuteAsync("DROP SCHEMA sales CASCADE", cancellationToken: timeout.Token).AsTask();
        await waits.WaitForAsync(value => value.EventName == "LockWaitStart" &&
            value.Payload is { Count: > 3 } payload && Equals(payload[0], "db") && Equals(payload[3], "Exclusive"), timeout.Token);
        await creator.ExecuteAsync("CREATE TABLE sales.added(id INT)", cancellationToken: timeout.Token);
        await transaction.CommitAsync(timeout.Token);
        var result = await pending.WaitAsync(timeout.Token);

        // Assert
        result.Status.ShouldBe(DatabaseResultStatus.Success);
        database.Catalog.Tables.ShouldBeEmpty();
        (await creator.ExecuteAsync("CREATE SCHEMA sales", cancellationToken: timeout.Token)).Status.ShouldBe(DatabaseResultStatus.Success);
        database.IsOffline.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease waits cancellably for an exclusive holder")]
    public async Task EnterDefinitionsAsync_ExclusiveHolder_ShouldCancelAndAdmitAfterRelease()
    {
        // Arrange
        var locks = new LockManager();
        var holder = new TransactionSequence(1);
        var waiter = new TransactionSequence(2);
        await SqlDdlInterlock.EnterDefinitionsAsync(locks, holder, definition: true, "db", CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        // Act
        var waiting = SqlDdlInterlock.EnterDefinitionsAsync(locks, waiter, definition: false, "db", cancellation.Token).AsTask();
        waiting.IsCompleted.ShouldBeFalse();
        cancellation.Cancel();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(async () => await waiting);
        locks.ReleaseAll(holder);
        await SqlDdlInterlock.EnterDefinitionsAsync(locks, waiter, definition: false, "db", CancellationToken.None);
        await SqlDdlInterlock.EnterDefinitionsAsync(locks, holder, definition: false, "db", CancellationToken.None);
        locks.TryAcquire(new TransactionSequence(3), SqlDdlInterlock.DefinitionResource, LockMode.Exclusive).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease deadlock names the definitions of the database")]
    public async Task EnterDefinitionsAsync_DeadlockVictim_ShouldNameDatabaseDefinitions()
    {
        // Arrange: the shared holder waits for a table the exclusive requester holds.
        var locks = new LockManager();
        var statement = new TransactionSequence(1);
        var transaction = new TransactionSequence(2);
        await locks.AcquireAsync(transaction, LockResource.Object(42), LockMode.Exclusive);
        await SqlDdlInterlock.EnterDefinitionsAsync(locks, statement, definition: false, "sales", CancellationToken.None);
        var tableWait = locks.AcquireAsync(statement, LockResource.Object(42), LockMode.Shared).AsTask();
        tableWait.IsCompleted.ShouldBeFalse();

        // Act
        var failure = await Should.ThrowAsync<TransactionDeadlockException>(async () =>
            await SqlDdlInterlock.EnterDefinitionsAsync(locks, transaction, definition: true, "sales", CancellationToken.None));

        // Assert
        failure.Message.ShouldContain("SQL definitions of database sales");
        failure.Message.ShouldNotContain(ulong.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
        locks.ReleaseAll(transaction);
        await tableWait;
    }
}
