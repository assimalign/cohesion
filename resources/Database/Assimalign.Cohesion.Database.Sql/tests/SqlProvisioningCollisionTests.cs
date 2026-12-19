using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlProvisioningCollisionTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - B2: table DDL during joint preparation is refused before publication")]
    public async Task ApplySchemaAsync_TableDdlDuringPreparation_ShouldRefuseAndDiscardUnpublishedWork()
    {
        // Arrange: the callback injects the exact interleaving without racing threads.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("collisions", CancellationToken.None);
        await using var adhoc = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        await adhoc.ExecuteAsync("CREATE TABLE preserved (id INT)", cancellationToken: CancellationToken.None);
        await adhoc.ExecuteAsync("INSERT INTO preserved (id) VALUES (42)", cancellationToken: CancellationToken.None);
        var schema = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "collisions", false, [],
            [Table("a_first"), Table("z_collision")], []);
        int completed = 0;
        database.SchemaProvisioner.BeforeJointPublication = step =>
        {
            completed++;
            step.Operation.Kind.ShouldBe(SqlSchemaMigrationOperationKind.AddTable);
            step.Operation.ObjectName.ShouldBe("a_first");
            adhoc.ExecuteAsync("CREATE TABLE z_collision (id INT)", cancellationToken: CancellationToken.None)
                .AsTask().GetAwaiter().GetResult();
        };

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
            await database.ApplySchemaAsync(schema, CancellationToken.None));

        // Assert: prepared schema-owned work was discarded; existing objects survive.
        completed.ShouldBe(1);
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03402");
        failure.InnerException!.InnerException.ShouldBeOfType<Catalog.SqlCatalogException>().Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03404");
        database.Catalog.TryGetTable("dbo", "a_first", out _).ShouldBeFalse();
        database.Catalog.TryGetTable("dbo", "z_collision", out _).ShouldBeFalse();
        database.Catalog.TryGetTable("dbo", "preserved", out var preserved).ShouldBeTrue();
        preserved.Owner.ShouldBe(DatabaseObjectOwner.Adhoc);
        database.Catalog.SchemaState.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Schema publication: touched-table SELECT and DDL wait and bind the published schema (#1778)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplySchemaAsync_ReviewTouchedStatement_ShouldWaitAndBindNewSchema(bool ddl)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("collisions", guard.Token);
        var initial = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "collisions", false, [], [Table("orders")], []);
        await database.ApplySchemaAsync(initial, guard.Token);
        var desired = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "collisions", false, [],
            [new CompiledSchemaTable("orders", "Row_orders",
                [new("id", DatabaseType.Int32, false), new("note", DatabaseType.String, true)],
                null, [new CompiledSchemaIndex("ix_orders_id", ["id"])], [])], []);
        await using var session = await database.CreateSessionAsync(guard.Token);
        await session.ExecuteAsync("CREATE INDEX ix_preserved ON orders(id)", cancellationToken: guard.Token);
        await session.ExecuteAsync("INSERT INTO orders VALUES(42)", cancellationToken: guard.Token);
        database.SchemaProvisioner.JointStage = stage =>
        { if (stage == "Publishing") { entered.TrySetResult(); release.Wait(guard.Token); } };
        using var listener = new LockWaitListener(database.Name);
        listener.Observed = value => { if (value.EventName == "LockWaitStart") { waiting.TrySetResult(); } };
        var applying = Task.Run(async () => await database.ApplySchemaAsync(desired, guard.Token), guard.Token);
        await entered.Task.WaitAsync(guard.Token);
        try
        {
            // Act
            var statement = session.ExecuteAsync(ddl ? "CREATE INDEX ix_after ON orders(note)" : "SELECT * FROM orders", cancellationToken: guard.Token).AsTask();
            (await Task.WhenAny(waiting.Task, statement).WaitAsync(guard.Token)).ShouldBeSameAs(waiting.Task);
            statement.IsCompleted.ShouldBeFalse();
            release.Set(); await applying.WaitAsync(guard.Token);
            var result = await statement.WaitAsync(guard.Token);
            // Assert
            database.Catalog.TryGetTable("dbo", "orders", out var table).ShouldBeTrue();
            table.FindColumn("note").ShouldNotBeNull();
            database.Catalog.TryGetIndex(table.ObjectId, "ix_preserved", out _).ShouldBeTrue();
            database.Catalog.SchemaState!.ContentHash.ShouldBe(desired.Hash);
            if (ddl) { database.Catalog.TryGetIndex(table.ObjectId, "ix_after", out _).ShouldBeTrue(); }
            else
            {
                await using var rows = (Assimalign.Cohesion.Database.Execution.DatabaseResultSet)result;
                rows.Columns.Count.ShouldBe(2); rows.Columns[1].Name.ShouldBe("note");
                int count = 0;
                await foreach (var row in rows.GetRowsAsync(guard.Token))
                { count++; row.GetValue(0).ShouldBe(42); row.GetValue(1).ShouldBeNull(); }
                count.ShouldBe(1);
            }
        }
        finally { release.Set(); await applying.WaitAsync(guard.Token); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A queued index build can bind the new column as soon as the apply releases its table")]
    public async Task ApplySchemaAsync_TouchedDdlAtReservationRelease_ShouldBindPublishedColumn()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var finish = new ManualResetEventSlim();
        var unlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("collisions", guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        var initial = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "collisions", false, [], [Table("orders")], []);
        var target = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "collisions", false, [],
            [new CompiledSchemaTable("orders", "Row_orders",
                [new("id", DatabaseType.Int32, false), new("note", DatabaseType.String, true)], null, [], [])], []);
        await database.ApplySchemaAsync(initial, guard.Token);
        await session.ExecuteAsync("CREATE INDEX ix_preserved ON orders(id)", cancellationToken: guard.Token);

        using var listener = new LockWaitListener(database.Name);
        bool waited = false;
        listener.Observed = value => { if (value.EventName == "LockWaitStart") { waited = true; } };
        Task? statement = null;
        database.SchemaProvisioner.JointStage = stage =>
        {
            if (stage == "Publishing")
            {
                statement = session.ExecuteAsync("CREATE INDEX ix_after ON orders(note)", cancellationToken: guard.Token).AsTask();
            }
        };
        // Let the lock waiter run before the apply can finish its outer cleanup.
        database.SchemaProvisioner.RewriteRolledBack = () => { unlocked.TrySetResult(); finish.Wait(guard.Token); };

        // Act
        var applying = Task.Run(async () => await database.ApplySchemaAsync(target, guard.Token), guard.Token);
        try
        {
            (await Task.WhenAny(unlocked.Task, applying).WaitAsync(guard.Token)).ShouldBeSameAs(unlocked.Task);
            waited.ShouldBeTrue();
            await statement.ShouldNotBeNull().WaitAsync(guard.Token);
            applying.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            finish.Set();
            await applying.WaitAsync(guard.Token);
        }

        // Assert
        database.Catalog.TryGetTable("dbo", "orders", out var table).ShouldBeTrue();
        database.Catalog.TryGetIndex(table.ObjectId, "ix_preserved", out _).ShouldBeTrue();
        database.Catalog.TryGetIndex(table.ObjectId, "ix_after", out _).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Applied and unchanged schemas immediately admit session DDL and verification")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplySchemaAsync_InlineCompletion_ShouldReleaseBothGates(bool alreadyApplied)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("collisions", guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        var schema = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "collisions", false, [], [Table("orders")], []);
        if (alreadyApplied) { await database.ApplySchemaAsync(schema, guard.Token); }

        // Act
        var result = await database.ApplySchemaAsync(schema, guard.Token);

        // Assert
        var verify = database.VerifySchemaAsync(schema, guard.Token);
        await session.ExecuteAsync("CREATE INDEX ix_preserved ON orders(id)", cancellationToken: guard.Token);
        result.WasAlreadyApplied.ShouldBe(alreadyApplied);
        database.SchemaProvisioner.Deferred.ShouldBeNull();
        (await verify).WasAlreadyApplied.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - A refused, failed or cancelled apply releases both gates before throwing")]
    [InlineData("refused")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task ApplySchemaAsync_UnsuccessfulApply_ShouldReleaseBothGates(string outcome)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("collisions", guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        var initial = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "collisions", false, [], [Table("orders")], []);
        await database.ApplySchemaAsync(initial, guard.Token);
        var target = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, outcome == "refused" ? "other" : "collisions",
            false, [], [Table("orders"), Table("additional")], []);
        bool publishing = false;
        database.SchemaProvisioner.JointStage = stage =>
        {
            if (stage != "Publishing") { return; }
            publishing = true;
            if (outcome == "failed") { throw new InvalidOperationException(); }
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        };

        // Act
        async Task ApplyAsync() => await database.ApplySchemaAsync(target, cancellation.Token);
        if (outcome == "cancelled") { await Should.ThrowAsync<OperationCanceledException>(ApplyAsync); }
        else { await Should.ThrowAsync<SqlSchemaMigrationException>(ApplyAsync); }

        // Assert
        (await database.ApplySchemaAsync(initial, guard.Token)).WasAlreadyApplied.ShouldBeTrue();
        await session.ExecuteAsync("CREATE INDEX ix_preserved ON orders(id)", cancellationToken: guard.Token);
        publishing.ShouldBe(outcome != "refused");
        database.SchemaProvisioner.Deferred.ShouldBeNull();
        database.Catalog.PendingMigration.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Refusal by an active DDL statement returns the provisioner semaphore")]
    public async Task ApplySchemaAsync_StatementOwnsAdmission_ShouldReleaseOnlyTheSemaphore()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("collisions", guard.Token);
        var schema = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "collisions", false, [], [Table("orders")], []);
        await database.ApplySchemaAsync(schema, guard.Token);
        using (database.DdlInterlock.EnterStatement(database.Name))
        {
            // Act
            await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await database.ApplySchemaAsync(schema, guard.Token));

            // Assert
            (await database.VerifySchemaAsync(schema, guard.Token)).WasAlreadyApplied.ShouldBeTrue();
            Should.Throw<DatabaseObjectLockedException>(() => database.DdlInterlock.EnterApply(schema.Name).Dispose());
        }
        (await database.ApplySchemaAsync(schema, guard.Token)).WasAlreadyApplied.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A deferred index build retains apply and definition admission until worker cleanup")]
    public async Task ApplyAsync_DeferredIndex_ShouldTransferReservationsToWorker()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("collisions", guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        var orders = Table("orders");
        var initial = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "collisions", false, [], [orders], []);
        await database.ApplySchemaAsync(initial, guard.Token);
        await session.ExecuteAsync("INSERT INTO orders VALUES(42)", cancellationToken: guard.Token);
        var target = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "collisions", false, [],
            [new CompiledSchemaTable(orders.Name, orders.RowType, orders.Columns, null, [new("ix_orders", ["id"])], [])], []);
        database.SchemaProvisioner.BeforeDeferredStep = (_, token) => { entered.TrySetResult(); release.Wait(token); };

        // Act
        try
        {
            await database.SchemaProvisioner.ApplyAsync(target, guard.Token, deferDataScalingSteps: true);
            var migration = database.SchemaProvisioner.Deferred.ShouldNotBeNull();

            // Assert
            await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await database.VerifySchemaAsync(target, guard.Token));
            using (database.DdlInterlock.EnterStatement(database.Name))
            {
                migration.ReleaseApplyGate.ShouldBeTrue();
            }
            await Should.ThrowAsync<DatabaseObjectLockedException>(async () =>
                await session.ExecuteAsync("CREATE SCHEMA sales", cancellationToken: guard.Token));
            await entered.Task.WaitAsync(guard.Token);
            release.Set();
            await migration.Completion.WaitAsync(guard.Token);
            (await database.ApplySchemaAsync(target, guard.Token)).WasAlreadyApplied.ShouldBeTrue();
            await session.ExecuteAsync("CREATE SCHEMA sales", cancellationToken: guard.Token);
        }
        finally { release.Set(); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - B2: ad-hoc CREATE IF NOT EXISTS retains its ordinary no-op behavior")]
    public async Task ExecuteAsync_AdhocCreateIfNotExists_ShouldPreserveExistingObjects()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("collisions", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE orders (id INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX ix_orders_id ON orders (id)", cancellationToken: CancellationToken.None);
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        await session.ExecuteAsync("CREATE TABLE IF NOT EXISTS orders (id INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX IF NOT EXISTS ix_orders_id ON orders (id)", cancellationToken: CancellationToken.None);

        // Assert
        database.Catalog.DdlGeneration.ShouldBe(generation);
        database.Catalog.TryGetTable("dbo", "orders", out var table).ShouldBeTrue();
        database.Catalog.TryGetIndex(table.ObjectId, "ix_orders_id", out _).ShouldBeTrue();
    }

    private static SqlDatabaseEngine CreateEngine()
    {
        var builder = SqlDatabaseEngine.CreateBuilder("provisioning-collisions");
        builder.Options.StorageStrategy = new CrashCaptureSqlStorageStrategy();
        return builder.Build();
    }

    private static CompiledSchemaTable Table(string name)
        => new(name, "Row_" + name, [new CompiledSchemaColumn("id", DatabaseType.Int32, false)], null, [], []);
}
