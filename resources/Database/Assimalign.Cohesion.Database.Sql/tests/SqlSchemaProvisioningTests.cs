using System;
using System.IO;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlSchemaProvisioningTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(
        Path.GetTempPath(),
        "cohesion-sql-schema-tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            try
            {
                Directory.Delete(_rootPath, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ownership: session-created objects remain mutable")]
    public async Task SessionCreatedObjects_ShouldBeAdhocAndAllowDdl()
    {
        await using var engine = CreateEngine();
        SqlDatabase database = await engine.CreateDatabaseAsync("orders");
        var catalog = database.ShouldBeOfType<SqlDatabase>().Catalog;
        await using SqlDatabaseSession session = await database.CreateSessionAsync();

        await session.ExecuteAsync("CREATE TABLE scratch (id BIGINT);");
        catalog.TryGetTable("dbo", "scratch", out var table).ShouldBeTrue();
        table.Owner.ShouldBe(DatabaseObjectOwner.Adhoc);
        table.OwningSchema.ShouldBeNull();
        await session.ExecuteAsync("ALTER TABLE scratch ADD COLUMN note TEXT;");
        await session.ExecuteAsync("CREATE INDEX ix_scratch_id ON scratch (id);");
        catalog.TryGetIndex(table.ObjectId, "ix_scratch_id", out var index).ShouldBeTrue();
        index.Owner.ShouldBe(DatabaseObjectOwner.Adhoc);
        index.OwningSchema.ShouldBeNull();
        await session.ExecuteAsync("DROP INDEX ix_scratch_id ON scratch;");
        await session.ExecuteAsync("ALTER TABLE scratch DROP COLUMN note;");
        await session.ExecuteAsync("DROP TABLE scratch;");

        catalog.TryGetTable("dbo", "scratch", out _).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Ownership: waiting DDL cannot use a lock on a replaced identity")]
    [InlineData("DROP TABLE orders;")]
    [InlineData("ALTER TABLE orders ADD COLUMN extra TEXT;")]
    [InlineData("ALTER TABLE orders DROP COLUMN note;")]
    [InlineData("DROP INDEX ix_orders_id ON orders;")]
    public async Task WaitingDdl_WhenAdhocTableReplaced_ShouldRequireRetry(string statement)
    {
        await using var engine = CreateEngine();
        SqlDatabase database = await engine.CreateDatabaseAsync("orders");
        var catalog = database.ShouldBeOfType<SqlDatabase>().Catalog;
        await using SqlDatabaseSession holder = await database.CreateSessionAsync();
        await using SqlDatabaseSession waiter = await database.CreateSessionAsync();
        await using SqlDatabaseSession creator = await database.CreateSessionAsync();
        await holder.ExecuteAsync("CREATE TABLE orders (id BIGINT PRIMARY KEY, note TEXT);");
        await using SqlDatabaseTransaction holdingTransaction = await holder.BeginTransactionAsync();
        await ExecuteDdlForLockTestAsync(database, holdingTransaction, "CREATE INDEX ix_orders_id ON orders (id);");
        await using SqlDatabaseTransaction waitingTransaction = await waiter.BeginTransactionAsync();

        var waiting = ExecuteDdlForLockTestAsync(database, waitingTransaction, statement);
        waiting.IsCompleted.ShouldBeFalse();
        await ExecuteDdlForLockTestAsync(database, holdingTransaction, "DROP TABLE orders;");
        await creator.ExecuteAsync("CREATE TABLE orders (id BIGINT PRIMARY KEY, note TEXT);");
        await creator.ExecuteAsync("CREATE INDEX ix_orders_id ON orders (id);");
        await holdingTransaction.CommitAsync();

        DatabaseException exception = await Should.ThrowAsync<DatabaseException>(async () => await waiting);
        exception.Message.ShouldContain("was replaced while waiting for a DDL lock");
        await waitingTransaction.RollbackAsync();
        catalog.TryGetTable("dbo", "orders", out var replacement).ShouldBeTrue();
        replacement.Owner.ShouldBe(DatabaseObjectOwner.Adhoc);
        replacement.FindColumn("note").ShouldNotBeNull();
        replacement.FindColumn("extra").ShouldBeNull();
        catalog.TryGetIndex(replacement.ObjectId, "ix_orders_id", out _).ShouldBeTrue();
    }

    private static Task<DatabaseResult> ExecuteDdlForLockTestAsync(
        SqlDatabase database, SqlDatabaseTransaction transaction, string statement)
    {
        var instance = database;
        var executor = new SqlQueryExecutor(instance.DataStorage, instance.Catalog, instance.IndexManager, instance.Definitions);
        var scope = new SqlStatementContext(transaction.Context, instance.Coordinator);
        return executor.ExecuteAsync(SqlQueryRequest.FromSql(statement), scope, TestTimeout.Token());
    }

    private SqlDatabaseEngine CreateEngine()
        => SqlDatabaseEngine.Create("schema-tests", new SqlDatabaseEngineOptions
        {
            RootPath = _rootPath,
        });
}
