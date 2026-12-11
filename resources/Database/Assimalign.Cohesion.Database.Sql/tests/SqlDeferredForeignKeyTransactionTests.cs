using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlDeferredForeignKeyTransactionTests
{
    private const string foreignKey = "CONSTRAINT fk_target FOREIGN KEY(k) REFERENCES p(id)";
    private const string initiallyDeferred = " DEFERRABLE INITIALLY DEFERRED";

    [Theory(DisplayName = "Cohesion Test [Sql] - Foreign-key cycles close across statements only in deferred mode")]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task CommitAsync_ReferenceCycle_ShouldValidateAllFinalParents(int tables, bool deferred)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-cycle", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        string mode = deferred ? initiallyDeferred : " DEFERRABLE INITIALLY IMMEDIATE";
        for (int i = 0; i < tables; i++)
        {
            await session.ExecuteAsync($"CREATE TABLE t{i}(id INT PRIMARY KEY,k INT)", cancellationToken: token);
        }
        for (int i = 0; i < tables; i++)
        {
            await session.ExecuteAsync($"ALTER TABLE t{i} ADD CONSTRAINT fk{i} FOREIGN KEY(k) REFERENCES t{(i + 1) % tables}(id)" + mode, cancellationToken: token);
        }

        // Act
        await using var transaction = await session.BeginTransactionAsync(token);
        const string first = "INSERT INTO t0 VALUES (1,2)";
        if (!deferred)
        {
            var error = await SqlConstraintAssertions.ThrowAsync(async () => await session.ExecuteAsync(first, cancellationToken: token));
            error.ConstraintName.ShouldBe("fk0");
            transaction.PendingForeignKeyCount.ShouldBe(0);
            return;
        }
        await session.ExecuteAsync(first, cancellationToken: token);
        if (tables == 1)
        {
            await session.ExecuteAsync("INSERT INTO t0 VALUES(2,1)", cancellationToken: token);
        }
        else
        {
            for (int i = 1; i < tables; i++)
            {
                int target = i == tables - 1 ? 1 : i + 2;
                await session.ExecuteAsync($"INSERT INTO t{i} VALUES({i + 1},{target})", cancellationToken: token);
            }
        }
        await transaction.CommitAsync(token);

        // Assert
        for (int i = 0; i < tables; i++)
        {
            (await CountAsync(session, "t" + i, token)).ShouldBe(tables == 1 ? 2L : 1L);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Commit failure rolls back prior statements and leaves the session reusable")]
    [InlineData("typed")]
    [InlineData("text")]
    [InlineData("autocommit")]
    [InlineData("dispose")]
    public async Task CommitAsync_DeferredOrphan_ShouldRemoveUncommittedRows(string close)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-commit", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await CreateAsync(session, initiallyDeferred, token);

        // Act
        if (close == "autocommit")
        {
            var error = await SqlConstraintAssertions.ThrowAsync(async () =>
                await session.ExecuteAsync("INSERT INTO c VALUES(1,NULL),(2,9)", cancellationToken: token));
            error.ConstraintName.ShouldBe("fk_target");
        }
        else
        {
            await using var transaction = await session.BeginTransactionAsync(token);
            await session.ExecuteAsync("INSERT INTO p VALUES (1)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO c VALUES (1,9)", cancellationToken: token);
            if (close == "dispose")
            {
                await transaction.DisposeAsync();
            }
            else
            {
                var error = await SqlConstraintAssertions.ThrowAsync(async () =>
                {
                    if (close == "text") { await session.ExecuteAsync("COMMIT", cancellationToken: token); }
                    else { await transaction.CommitAsync(token); }
                });
                error.ConstraintName.ShouldBe("fk_target");
                error.Message.ShouldContain("fk_target", Case.Sensitive);
            }
            transaction.State.ShouldBe(TransactionState.RolledBack);
        }

        // Assert
        session.CurrentTransaction.ShouldBeNull();
        (await CountAsync(session, "p", token)).ShouldBe(0);
        (await CountAsync(session, "c", token)).ShouldBe(0);
        await session.ExecuteAsync("INSERT INTO p VALUES(9)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO c VALUES(1,9)", cancellationToken: token);
        (await CountAsync(session, "c", token)).ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - ROLLBACK TO and RELEASE restore the deferred keys and modes at the marker")]
    [InlineData("discard")]
    [InlineData("release")]
    [InlineData("restore validated")]
    [InlineData("restore obsolete")]
    public async Task ExecuteAsync_SavepointControl_ShouldRestoreDeferredChecks(string scenario)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-markers", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await CreateAsync(session, initiallyDeferred, token);
        await using var transaction = await session.BeginTransactionAsync(token);
        bool restore = scenario.StartsWith("restore", StringComparison.Ordinal);
        if (restore) { await session.ExecuteAsync("INSERT INTO c VALUES(1,9)", cancellationToken: token); }
        await session.ExecuteAsync("SAVEPOINT marker", cancellationToken: token);

        // Act
        if (scenario == "restore validated")
        {
            await session.ExecuteAsync("INSERT INTO p VALUES(9)", cancellationToken: token);
            await session.ExecuteAsync("SET CONSTRAINTS fk_target IMMEDIATE", cancellationToken: token);
            transaction.PendingForeignKeyCount.ShouldBe(0);
        }
        else if (scenario == "restore obsolete")
        {
            await session.ExecuteAsync("DELETE FROM c WHERE id=1", cancellationToken: token);
        }
        else { await session.ExecuteAsync("INSERT INTO c VALUES(1,9)", cancellationToken: token); }
        await session.ExecuteAsync(scenario == "release" ? "RELEASE marker" : "ROLLBACK TO marker", cancellationToken: token);

        // Assert
        if (scenario == "discard")
        {
            transaction.PendingForeignKeyCount.ShouldBe(0);
            await transaction.CommitAsync(token);
        }
        else
        {
            transaction.PendingForeignKeyCount.ShouldBe(1);
            if (scenario == "restore validated")
            {
                await session.ExecuteAsync("INSERT INTO c VALUES(2,9)", cancellationToken: token);
                transaction.PendingForeignKeyCount.ShouldBe(1);
            }
            var failure = await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(token));
            failure.ConstraintName.ShouldBe("fk_target");
        }
        (await CountAsync(session, "c", token)).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Later child edits and parent replacements satisfy the final key")]
    [InlineData("delete")]
    [InlineData("rekey")]
    [InlineData("restore parent")]
    public async Task CommitAsync_ObsoleteKey_ShouldValidateOnlyLiveReferences(string repair)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-final-keys", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await CreateAsync(session, initiallyDeferred, token);
        await session.ExecuteAsync("INSERT INTO p VALUES(1)", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await session.ExecuteAsync("INSERT INTO c VALUES (1,8),(2,8)", cancellationToken: token);
        transaction.PendingForeignKeyCount.ShouldBe(1);

        // Act
        await session.ExecuteAsync(repair switch
        {
            "delete" => "DELETE FROM c",
            "rekey" => "UPDATE c SET k=1",
            _ => "INSERT INTO p VALUES(8)",
        }, cancellationToken: token);
        await transaction.CommitAsync(token);

        // Assert
        (await CountAsync(session, "c", token)).ShouldBe(repair == "delete" ? 0 : 2);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Shared-key witnesses remain pending if even one child survives")]
    [InlineData("DELETE FROM c WHERE id=1")]
    [InlineData("UPDATE c SET k=NULL WHERE id=1")]
    public async Task CommitAsync_OneOfTwoChildrenRemoved_ShouldRefuse(string remove)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-witnesses", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await CreateAsync(session, initiallyDeferred, token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await session.ExecuteAsync("INSERT INTO c VALUES (1,8),(2,8)", cancellationToken: token);

        // Act
        await session.ExecuteAsync(remove, cancellationToken: token);

        // Assert
        transaction.PendingForeignKeyCount.ShouldBe(1);
        (await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(token))).ConstraintName.ShouldBe("fk_target");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Foreign-key checks see committed parent deletions at either isolation level")]
    [InlineData(IsolationLevel.ReadCommitted, false)]
    [InlineData(IsolationLevel.Snapshot, false)]
    [InlineData(IsolationLevel.ReadCommitted, true)]
    [InlineData(IsolationLevel.Snapshot, true)]
    public async Task CommitAsync_OverlappingParentDeleteAndChildInsert_ShouldRejectOrphan(IsolationLevel isolation, bool deleteFirst)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-overlap", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var child = await database.CreateSessionAsync(token);
        await using var parent = await database.CreateSessionAsync(token);
        await CreateAsync(child, initiallyDeferred, token);
        await child.ExecuteAsync("INSERT INTO p VALUES(1)", cancellationToken: token);
        await using var childTransaction = await child.BeginTransactionAsync(isolation, token);
        await using var parentTransaction = await parent.BeginTransactionAsync(isolation, token);

        // Act
        if (deleteFirst) { await parent.ExecuteAsync("DELETE FROM p WHERE id=1", cancellationToken: token); }
        await child.ExecuteAsync("INSERT INTO c VALUES(2,1)", cancellationToken: token);
        if (!deleteFirst) { await parent.ExecuteAsync("DELETE FROM p WHERE id=1", cancellationToken: token); }
        await parentTransaction.CommitAsync(token);
        var error = await SqlConstraintAssertions.ThrowAsync(async () => await childTransaction.CommitAsync(token));

        // Assert
        if (!deleteFirst)
        {
            var oracle = ReadVisibility("disappears", isolation);
            string code = oracle[5] == "-" && oracle[4] == "23503" ? "CS03039" : oracle[5];
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        }
        error.ConstraintName.ShouldBe("fk_target");
        (await CountAsync(child, "p", token)).ShouldBe(0);
        (await CountAsync(child, "c", token)).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A parent inserted after the snapshot follows PostgreSQL deferred-check visibility")]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task CommitAsync_ParentAppearsAfterSnapshot_ShouldMatchPostgres16(IsolationLevel isolation)
    {
        // Arrange. These outcomes were recorded with two independent PostgreSQL 16.15 sessions.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var expected = ReadVisibility("appears", isolation);
        await using var engine = SqlDatabaseEngine.Create("fk-parent-visibility", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var parent = await database.CreateSessionAsync(token);
        await using var child = await database.CreateSessionAsync(token);
        await CreateAsync(parent, initiallyDeferred, token);
        await using var transaction = await child.BeginTransactionAsync(isolation, token);
        (await CountAsync(child, "p", token)).ShouldBe(0);

        // Act
        await parent.ExecuteAsync("INSERT INTO p VALUES(1)", cancellationToken: token);
        expected[2].ShouldBe("00000");
        await child.ExecuteAsync("INSERT INTO c VALUES(1,1)", cancellationToken: token);
        expected[3].ShouldBe("00000");

        // Assert
        if (expected[4] == "00000")
        {
            await transaction.CommitAsync(token);
            (await CountAsync(child, "c", token)).ShouldBe(1);
        }
        else
        {
            expected[4].ShouldBe("23503");
            var error = await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(token));
            error.ConstraintName.ShouldBe("fk_target");
            (await CountAsync(child, "c", token)).ShouldBe(0);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cancellation while a pre-commit key check waits rolls back the child")]
    public async Task CommitAsync_CancelDuringValidation_ShouldReleaseTransactionAndReuseSession()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var engine = SqlDatabaseEngine.Create("fk-cancel", new());
        var database = await engine.CreateDatabaseAsync("fk_cancel", token);
        await using var parent = await database.CreateSessionAsync(token);
        await using var child = await database.CreateSessionAsync(token);
        await CreateAsync(parent, initiallyDeferred, token);
        await parent.ExecuteAsync("INSERT INTO p VALUES(1)", cancellationToken: token);
        await using var childTransaction = await child.BeginTransactionAsync(token);
        await child.ExecuteAsync("INSERT INTO c VALUES(2,1)", cancellationToken: token);
        await using var parentTransaction = await parent.BeginTransactionAsync(token);
        await parent.ExecuteAsync("DELETE FROM p WHERE id=1", cancellationToken: token);
        using var waits = new LockWaitListener(database.Name);

        // Act
        var pending = childTransaction.CommitAsync(cancellation.Token).AsTask();
        await waits.WaitForWaitAsync(childTransaction.Context.Sequence, token);
        pending.IsCompleted.ShouldBeFalse();
        await cancellation.CancelAsync();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(async () => await pending);
        child.CurrentTransaction.ShouldBeNull();
        (await CountAsync(child, "c", token)).ShouldBe(0);
        await parentTransaction.RollbackAsync(token);
        await child.ExecuteAsync("INSERT INTO c VALUES(2,1)", cancellationToken: token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred child checks apply to every action while RESTRICT stays immediate")]
    [InlineData("CASCADE")]
    [InlineData("SET NULL")]
    [InlineData("SET DEFAULT")]
    [InlineData("RESTRICT")]
    [InlineData("NO ACTION")]
    public async Task ExecuteAsync_ChildWriteUnderReferentialAction_ShouldDeferExistence(string action)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-actions", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await CreateAsync(session, " ON DELETE " + action + " ON UPDATE " + action + initiallyDeferred, token);
        await using var transaction = await session.BeginTransactionAsync(token);

        // Act
        await session.ExecuteAsync("INSERT INTO c VALUES(1,8)", cancellationToken: token);
        await session.ExecuteAsync("UPDATE c SET k=9", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO p VALUES(9)", cancellationToken: token);

        // Assert
        if (action == "RESTRICT")
        {
            (await SqlConstraintAssertions.ThrowAsync(async () => await session.ExecuteAsync("DELETE FROM p", cancellationToken: token))).ConstraintName.ShouldBe("fk_target");
            (await SqlConstraintAssertions.ThrowAsync(async () => await session.ExecuteAsync("UPDATE p SET id=10", cancellationToken: token))).ConstraintName.ShouldBe("fk_target");
        }
        await transaction.CommitAsync(token);
        (await CountAsync(session, "c", token)).ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Parent referential actions execute at the statement even when the constraint is deferred")]
    [InlineData("CASCADE", false)]
    [InlineData("CASCADE", true)]
    [InlineData("SET NULL", false)]
    [InlineData("SET NULL", true)]
    [InlineData("SET DEFAULT", false)]
    [InlineData("SET DEFAULT", true)]
    [InlineData("NO ACTION", false)]
    [InlineData("NO ACTION", true)]
    public async Task ExecuteAsync_DeferredParentAction_ShouldExposeStatementResult(string action, bool update)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-parent-actions", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY, k INT DEFAULT 7, " + foreignKey +
            " ON DELETE " + action + " ON UPDATE " + action + initiallyDeferred + ")", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO p VALUES(1),(7)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO c VALUES(1,1)", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);

        // Act
        await session.ExecuteAsync(update ? "UPDATE p SET id=2 WHERE id=1" : "DELETE FROM p WHERE id=1", cancellationToken: token);

        // Assert
        await using (var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT k FROM c", cancellationToken: token))
        {
            var rows = await SqlT1ScalarTests.ReadAsync(result);
            if (action == "CASCADE" && !update) { rows.ShouldBeEmpty(); }
            else
            {
                object? value = action switch { "SET NULL" => null, "SET DEFAULT" => 7, "CASCADE" => 2, _ => 1 };
                rows.ShouldHaveSingleItem()[0].ShouldBe(value);
            }
        }
        if (action == "NO ACTION")
        {
            var error = await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(token));
            error.ConstraintName.ShouldBe("fk_target");
        }
        else { await transaction.CommitAsync(token); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - SET DEFAULT rechecks the removed key at the statement and the new child key at commit")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExecuteAsync_SetDefaultOnParent_ShouldRecheckOnlyTheRemovedKeyImmediately(bool update, bool retainsOldKey)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-default-recheck", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync($"CREATE TABLE c(id INT PRIMARY KEY,k INT DEFAULT {(retainsOldKey ? 1 : 2)}, " +
            foreignKey + " ON DELETE SET DEFAULT ON UPDATE SET DEFAULT" + initiallyDeferred + ")", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO p VALUES(1)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO c VALUES(1,1)", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);
        string sql = update ? "UPDATE p SET id=3 WHERE id=1" : "DELETE FROM p WHERE id=1";

        // Act and assert
        if (retainsOldKey)
        {
            var refused = await SqlConstraintAssertions.ThrowAsync(async () => await session.ExecuteAsync(sql, cancellationToken: token));
            refused.ConstraintName.ShouldBe("fk_target");
            await transaction.CommitAsync(token);
        }
        else
        {
            await session.ExecuteAsync(sql, cancellationToken: token);
            var refused = await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(token));
            refused.ConstraintName.ShouldBe("fk_target");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred composite keys use the unique index order and collation for both endpoints")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CommitAsync_PermutedCompositeKey_ShouldUseDirectedCollatedIndex(bool removeParent, bool repair)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-index-shape", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(label TEXT COLLATE case_insensitive,tenant INT)", cancellationToken: token);
        await session.ExecuteAsync("CREATE UNIQUE INDEX uq ON p(tenant DESC NULLS LAST,label ASC NULLS FIRST)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY, t INT,l TEXT COLLATE case_insensitive," +
            "CONSTRAINT fk_pair FOREIGN KEY(l,t) REFERENCES p(label,tenant)" + initiallyDeferred + ")", cancellationToken: token);
        if (removeParent)
        {
            await session.ExecuteAsync("INSERT INTO p VALUES('Key',7)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO c VALUES(1,7,'KEY'),(2,7,'key')", cancellationToken: token);
        }
        await using var transaction = await session.BeginTransactionAsync(token);

        // Act
        if (removeParent) { await session.ExecuteAsync("DELETE FROM p WHERE tenant=7", cancellationToken: token); }
        else { await session.ExecuteAsync("INSERT INTO c VALUES(1,7,'KEY'),(2,7,'key')", cancellationToken: token); }
        transaction.PendingForeignKeyCount.ShouldBe(1);
        await session.ExecuteAsync("DELETE FROM c WHERE id=1", cancellationToken: token);
        transaction.PendingForeignKeyCount.ShouldBe(1);
        await session.ExecuteAsync(repair ? "INSERT INTO p VALUES('kEy',7)" : "INSERT INTO p VALUES('kEy',8),('another',7)", cancellationToken: token);

        // Assert
        if (repair)
        {
            await transaction.CommitAsync(token);
            (await CountAsync(session, "c", token)).ShouldBe(1);
        }
        else
        {
            var error = await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(token));
            error.ConstraintName.ShouldBe("fk_pair");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Parent deletion and child reference release serialize on the parent row")]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task CommitAsync_ConcurrentChildRelease_ShouldRespectParentLockOrder(bool rekey, bool survivor, bool childFirst)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-child-removal", new());
        var database = await engine.CreateDatabaseAsync("fk_child_removal", token);
        await using var parent = await database.CreateSessionAsync(token);
        await using var child = await database.CreateSessionAsync(token);
        await CreateAsync(parent, initiallyDeferred, token);
        await parent.ExecuteAsync("INSERT INTO p VALUES(1)", cancellationToken: token);
        await parent.ExecuteAsync(survivor ? "INSERT INTO c VALUES(1,1),(2,1)" : "INSERT INTO c VALUES(1,1)", cancellationToken: token);
        await using var parentTransaction = await parent.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await using var childTransaction = await child.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        string release = rekey ? "UPDATE c SET k=NULL WHERE id=1" : "DELETE FROM c WHERE id=1";
        const string removeParent = "DELETE FROM p WHERE id=1";
        using var waits = new LockWaitListener(database.Name);

        // Act. The releaser takes S on the old parent version and the deleter takes X.
        if (childFirst)
        {
            await child.ExecuteAsync(release, cancellationToken: token);
            var pending = parent.ExecuteAsync(removeParent, cancellationToken: token).AsTask();
            await waits.WaitForWaitAsync(parentTransaction.Context.Sequence, token);
            pending.IsCompleted.ShouldBeFalse();
            await childTransaction.CommitAsync(token);
            await pending;
        }
        else
        {
            await parent.ExecuteAsync(removeParent, cancellationToken: token);
            var pending = child.ExecuteAsync(release, cancellationToken: token).AsTask();
            await waits.WaitForWaitAsync(childTransaction.Context.Sequence, token);
            pending.IsCompleted.ShouldBeFalse();
            var failure = await SqlConstraintAssertions.ThrowAsync(async () => await parentTransaction.CommitAsync(token));
            failure.ConstraintName.ShouldBe("fk_target");
            await pending;
            await childTransaction.CommitAsync(token);
        }

        // Assert
        bool parentRemoved = childFirst && !survivor;
        if (parentRemoved) { await parentTransaction.CommitAsync(token); }
        else if (childFirst)
        {
            var failure = await SqlConstraintAssertions.ThrowAsync(async () => await parentTransaction.CommitAsync(token));
            failure.ConstraintName.ShouldBe("fk_target");
        }
        (await CountAsync(parent, "p", token)).ShouldBe(parentRemoved ? 0 : 1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - MATCH SIMPLE excludes a partially null composite key from the queue")]
    public async Task CommitAsync_PartiallyNullCompositeReference_ShouldSkipWitness()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-match-simple", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(a INT,b INT,CONSTRAINT uq UNIQUE(a,b))", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(a INT,b INT,CONSTRAINT fk_pair FOREIGN KEY(a,b) REFERENCES p(a,b)" +
            initiallyDeferred + ")", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);

        // Act
        await session.ExecuteAsync("INSERT INTO c VALUES(NULL,1),(1,NULL),(NULL,NULL)", cancellationToken: token);

        // Assert
        transaction.PendingForeignKeyCount.ShouldBe(0);
        await transaction.CommitAsync(token);
        (await CountAsync(session, "c", token)).ShouldBe(3);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Failed statement publication restores the deferred ledger")]
    [InlineData("INSERT INTO c VALUES(2,10) RETURNING 1/(id-2)")]
    [InlineData("UPDATE c SET k=10 RETURNING 1/(id-1)")]
    public async Task ExecuteAsync_ResultFailure_ShouldRollbackNewPendingKeys(string statement)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-returning", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await CreateAsync(session, initiallyDeferred, token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await session.ExecuteAsync("INSERT INTO c VALUES(1,9)", cancellationToken: token);

        // Act
        await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(statement, cancellationToken: token));

        // Assert
        transaction.PendingForeignKeyCount.ShouldBe(1);
        await session.ExecuteAsync("INSERT INTO p VALUES(9)", cancellationToken: token);
        await transaction.CommitAsync(token);
        (await CountAsync(session, "c", token)).ShouldBe(1);
    }

    private static string[] ReadVisibility(string change, IsolationLevel isolation)
    {
        string directory = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(directory, "resources", "Database")))
        { directory = Directory.GetParent(directory)!.FullName; }
        string path = Path.Combine(directory, "resources/Database/Assimalign.Cohesion.Database.Sql/tests/TestObjects/DeferredParentVisibilityPostgres16.tsv");
        string level = isolation == IsolationLevel.ReadCommitted ? "READ COMMITTED" : "REPEATABLE READ";
        return File.ReadLines(path).Skip(1).Select(line => line.Split('\t')).Single(row => row[0] == change && row[1] == level);
    }

    private static async Task CreateAsync(SqlDatabaseSession session, string timing, CancellationToken token)
    {
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY,k INT," + foreignKey + timing + ")", cancellationToken: token);
    }

    private static async Task<long> CountAsync(SqlDatabaseSession session, string table, CancellationToken token)
    {
        await using var rows = (await session.ExecuteAsync("SELECT COUNT(*) FROM " + table, cancellationToken: token)).ShouldBeAssignableTo<DatabaseResultSet>();
        await foreach (var row in rows.GetRowsAsync(token)) { return Convert.ToInt64(row.GetValue(0)); }
        throw new InvalidOperationException("COUNT returned no row.");
    }
}
