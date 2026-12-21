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
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection("SQL namespace DDL interlock")]
public sealed class SqlSchemaDdlAdmissionTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - A namespace changed during DROP's lock wait receives a coded retry refusal")]
    public async Task ExecuteAsync_NamespaceChangedWhileWaiting_ShouldReleaseLocksWithoutPublication()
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

        // Act: creation is allowed while DROP has no metadata lease and waits on the writer.
        var pending = dropper.ExecuteAsync("DROP SCHEMA sales CASCADE", cancellationToken: timeout.Token).AsTask();
        await waits.WaitForAsync(value => value.EventName == "LockWaitStart" &&
            value.Payload is { Count: > 3 } payload && Equals(payload[0], "db") && Equals(payload[3], "Exclusive"), timeout.Token);
        await creator.ExecuteAsync("CREATE TABLE sales.added(id INT)", cancellationToken: timeout.Token);
        ulong generation = database.Catalog.DdlGeneration;
        await transaction.CommitAsync(timeout.Token);
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await pending.WaitAsync(timeout.Token));

        // Assert: the retry operates on the complete new set, with no stranded locks.
        failure.Diagnostics.ShouldContain(value => value.Code == "CS05013");
        failure.Message.ShouldContain("Retry the statement", Case.Sensitive);
        database.Catalog.DdlGeneration.ShouldBe(generation);
        database.Catalog.Tables.Count.ShouldBe(2);
        (await dropper.ExecuteAsync("DROP SCHEMA sales CASCADE", cancellationToken: timeout.Token)).Status.ShouldBe(DatabaseResultStatus.Success);
        database.Catalog.Tables.ShouldBeEmpty();
        database.IsOffline.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Deferred metadata admission waits cancellably for a definition lease")]
    public async Task EnterMetadataAsync_DefinitionLease_ShouldCancelAndAdmitAfterRelease()
    {
        // Arrange
        var interlock = new SqlDdlInterlock();
        using var definition = interlock.EnterMetadata("db", definition: true);
        using var cancellation = new CancellationTokenSource();

        // Act
        var waiting = interlock.EnterMetadataAsync(definition: false, cancellation.Token).AsTask();
        waiting.IsCompleted.ShouldBeFalse();
        cancellation.Cancel();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(async () => await waiting);
        definition.Dispose();
        using var admitted = await interlock.EnterMetadataAsync(definition: false, CancellationToken.None);
    }
}
