using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks who abandons a reserved tree when its build cannot publish.
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlIndexBuildAbandonmentTests
{
    /// <summary>
    /// A failed build releases the gate before notifying reclamation, even when no root was created.
    /// </summary>
    /// <param name="stage">The point at which to cancel the build.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - CREATE INDEX abandons once after the physical bracket and gate have closed")]
    [InlineData("owner-reserved")]
    [InlineData("root-opened")]
    [InlineData("root-before-commit")]
    [InlineData("root-committed")]
    public async Task ExecuteAsync_CanceledTreeBuild_ShouldAbandonOnceOutsideApply(string stage)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var build = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var engine = SqlDatabaseEngine.Create("index-abandon", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("typed", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await writer.ExecuteAsync("CREATE TABLE t(v INT)", cancellationToken: timeout.Token);
        ulong reserved = 0;
        int requests = 0;
        int opened = 0;
        bool gateReleased = false;
        database.Catalog.IndexBuildFinished += (owner, succeeded) =>
        {
            owner.ShouldBe(reserved);
            succeeded.ShouldBeFalse();
            database.DataStorage.HasActiveTransactions.ShouldBeFalse();
            TransactionCheckpointInterlock.ForStorage(database.DataStorage).ThrowIfWriteNested();
            gateReleased = true;
        };
        database.Catalog.IndexReclamationRequested += () => requests++;
        SqlPlanExecutor.IndexBuildBoundary = (boundary, _, _) =>
        {
            if (boundary == "owner-reserved")
            {
                reserved = SqlTestCatalog.Open(database).GetPendingTableReclamations().ShouldHaveSingleItem();
                database.Catalog.IsOwnerPrepared(reserved).ShouldBeTrue();
            }
            if (stage == boundary)
            {
                build.Cancel();
                build.Token.ThrowIfCancellationRequested();
            }
        };
        SqlPlanExecutor.IndexBuildBracketOpened = _ =>
        {
            opened++;
            // Let the physical manager itself observe cancellation inside the bracket.
            if (stage == "root-opened") { build.Cancel(); }
        };

        // Act
        long pin = database.TableReclamation.EnterStatement();
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await writer.ExecuteAsync("CREATE INDEX ix ON t(v)", cancellationToken: build.Token));

            // Assert the durable intent before the worker is allowed to reclaim it.
            opened.ShouldBe(stage == "owner-reserved" ? 0 : 1);
            reserved.ShouldBeGreaterThan(0UL);
            requests.ShouldBe(1);
            gateReleased.ShouldBeTrue();
            database.Coordinator.TryCheckpoint(TimeSpan.Zero, timeout.Token).ShouldBeTrue();
            database.Catalog.IsOwnerPrepared(reserved).ShouldBeFalse();
            database.Catalog.IsOwnerRetiring(reserved).ShouldBeTrue();
            database.Catalog.GetPendingTableReclamations().ShouldHaveSingleItem().ShouldBe(reserved);
            database.IndexManager.ExportRegistrations().ShouldBeEmpty();
            if (stage == "root-committed") { database.DataStorage.GetOwnerIndexPageCount(reserved).ShouldBeGreaterThan(0); }
            else { database.DataStorage.GetOwnerIndexPageCount(reserved).ShouldBe(0); }
        }
        finally
        {
            SqlPlanExecutor.IndexBuildBoundary = null;
            SqlPlanExecutor.IndexBuildBracketOpened = null;
            database.TableReclamation.ExitStatement(pin);
        }
        await ReclamationWait.DrainReclamationAsync(database, timeout.Token);
        await ReclamationWait.WaitDoneAsync(database, [reserved], timeout.Token);
        SqlTestCatalog.Open(database).GetPendingTableReclamations().ShouldBeEmpty();
    }

    /// <summary>
    /// A duplicate found after the backfill retires the registered constraint tree.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - ADD CONSTRAINT abandons the registered tree once on duplicate keys")]
    public async Task ExecuteAsync_DuplicateConstraint_ShouldAbandonRegisteredTreeAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("duplicate-constraint", new());
        var database = await engine.CreateDatabaseAsync("typed", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE t(v INT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("INSERT INTO t VALUES (1), (1)", cancellationToken: timeout.Token);
        var owners = new List<ulong>();
        var requests = ObserveRequests(database);
        long pin = database.TableReclamation.EnterStatement();
        try
        {
            SqlPlanExecutor.IndexBuildBoundary = (boundary, _, _) =>
            {
                if (boundary == "owner-reserved") { CaptureReservation(database, owners); }
            };

            // Act
            var failure = await SqlConstraintAssertions.ThrowAsync(async () =>
                await session.ExecuteAsync("ALTER TABLE t ADD CONSTRAINT u UNIQUE(v)", cancellationToken: timeout.Token));

            // Assert
            failure.ConstraintName.ShouldBe("u");
            failure.ConstraintKind.ShouldBe("UNIQUE");
            database.IndexManager.ExportRegistrations().ShouldBeEmpty();
            AssertAbandoned(database, owners, requests, 1);
        }
        finally
        {
            SqlPlanExecutor.IndexBuildBoundary = null;
            database.TableReclamation.ExitStatement(pin);
        }
        await ReclamationWait.DrainReclamationAsync(database, timeout.Token);
        await ReclamationWait.WaitDoneAsync(database, owners, timeout.Token);
    }

    /// <summary>
    /// A second constraint can fail either before or after its root enters the directory.
    /// </summary>
    /// <param name="stage">The boundary at which to cancel the second build.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - CREATE TABLE abandons both owners once when the second constraint is cancelled")]
    [InlineData("owner-reserved")]
    [InlineData("root-before-commit")]
    public async Task ExecuteAsync_CanceledSecondConstraint_ShouldAbandonBothTreesAsync(string stage)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var build = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var engine = SqlDatabaseEngine.Create("second-constraint", new());
        var database = await engine.CreateDatabaseAsync("typed", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        var owners = new List<ulong>();
        var requests = ObserveRequests(database);
        long pin = database.TableReclamation.EnterStatement();
        try
        {
            SqlPlanExecutor.IndexBuildBoundary = (boundary, _, _) =>
            {
                if (boundary == "owner-reserved") { CaptureReservation(database, owners); }
                if (owners.Count == 2 && boundary == stage)
                {
                    build.Cancel();
                    build.Token.ThrowIfCancellationRequested();
                }
            };

            // Act
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await session.ExecuteAsync("CREATE TABLE t(a INT PRIMARY KEY, b INT UNIQUE)", cancellationToken: build.Token));

            // Assert
            timeout.Token.ThrowIfCancellationRequested();
            database.IndexManager.ExportRegistrations().ShouldBeEmpty();
            AssertAbandoned(database, owners, requests, 2);
        }
        finally
        {
            SqlPlanExecutor.IndexBuildBoundary = null;
            database.TableReclamation.ExitStatement(pin);
        }
        await ReclamationWait.DrainReclamationAsync(database, timeout.Token);
        await ReclamationWait.WaitDoneAsync(database, owners, timeout.Token);
    }

    /// <summary>
    /// Replacement cleanup covers both reserved owners when the roots are already attached.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A cancelled TRUNCATE abandons each detached replacement tree once")]
    public async Task ExecuteAsync_CanceledReplacement_ShouldAbandonAttachedTreeOnce()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var build = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var engine = SqlDatabaseEngine.Create("replacement-owner", new());
        var database = await engine.CreateDatabaseAsync("typed", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE t(a INT PRIMARY KEY, b INT UNIQUE)", cancellationToken: timeout.Token);
        var original = database.IndexManager.ExportRegistrations();
        original.Count.ShouldBe(2);
        var owners = new List<ulong>();
        // Replacement reserves the whole batch before reporting the start of each tree.
        database.Catalog.IndexBuildStarted += owners.Add;
        var requests = ObserveRequests(database);
        long pin = database.TableReclamation.EnterStatement();
        try
        {
            SqlPlanExecutor.TruncatePrepared = build.Cancel;

            // Act
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await session.ExecuteAsync("TRUNCATE TABLE t", cancellationToken: build.Token));

            // Assert
            timeout.Token.ThrowIfCancellationRequested();
            database.IndexManager.ExportRegistrations().ShouldBe(original, ignoreOrder: true);
            AssertAbandoned(database, owners, requests, 2);
        }
        finally
        {
            SqlPlanExecutor.TruncatePrepared = null;
            database.TableReclamation.ExitStatement(pin);
        }
        await ReclamationWait.DrainReclamationAsync(database, timeout.Token);
        await ReclamationWait.WaitDoneAsync(database, owners, timeout.Token);
    }

    private static void CaptureReservation(SqlDatabase database, List<ulong> owners)
    {
        var pending = SqlTestCatalog.Open(database).GetPendingTableReclamations();
        ulong owner = pending.Except(owners).ShouldHaveSingleItem();
        database.Catalog.IsOwnerPrepared(owner).ShouldBeTrue();
        owners.Add(owner);
    }

    private static List<ulong> ObserveRequests(SqlDatabase database)
    {
        // AbandonTableAs ends the build immediately before requesting reclamation.
        // Clear the owner on each request so a duplicate cannot stand in for a missing one.
        var requests = new List<ulong>();
        ulong finished = 0;
        database.Catalog.IndexBuildFinished += (owner, succeeded) => finished = succeeded ? 0 : owner;
        database.Catalog.IndexReclamationRequested += () =>
        {
            requests.Add(finished);
            finished = 0;
        };
        return requests;
    }

    private static void AssertAbandoned(SqlDatabase database, List<ulong> owners, List<ulong> requests, int expected)
    {
        owners.Count.ShouldBe(expected);
        owners.Distinct().Count().ShouldBe(expected);
        requests.Count.ShouldBe(expected);
        foreach (ulong owner in owners)
        {
            owner.ShouldBeGreaterThan(0UL);
            requests.Count(request => request == owner).ShouldBe(1);
            database.Catalog.IsOwnerPrepared(owner).ShouldBeFalse();
            database.Catalog.IsOwnerRetiring(owner).ShouldBeTrue();
        }
    }
}
