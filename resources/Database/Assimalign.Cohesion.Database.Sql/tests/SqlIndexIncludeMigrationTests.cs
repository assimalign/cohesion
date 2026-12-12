using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlIndexIncludeMigrationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Corrupt INCLUDE vectors are rejected before a catalog is attached")]
    [InlineData(0, false)]
    [InlineData(32, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    public void OpenCatalog_InvalidIncludeVector_ShouldRefuse(int count, bool overlap)
    {
        using var storage = SqlStorage.Create(new MemoryStream(), new MemoryStream(), new MemoryStream(), "include-catalog");
        var record = new DatabaseKeyWriter().AppendInt32(5).AppendInt64(1).AppendString("ix", Collation.Binary)
            .AppendBoolean(false).AppendInt32(1).AppendString("k", Collation.Binary)
            .AppendInt8((sbyte)DatabaseObjectOwner.Adhoc).AppendNull().AppendInt32(4).AppendBoolean(false)
            .AppendNull().AppendInt32(0).AppendInt32(0).AppendInt8(0).AppendInt32(count);
        if (overlap) { record.AppendString("K", Collation.Binary); }
        using (var bracket = storage.BeginTransaction())
        {
            storage.InsertRow(bracket, record.ToArray());
            bracket.Commit();
        }

        var failure = Should.Throw<SqlCatalogException>(() => SqlCatalog.Open(storage));

        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS06059");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Renaming, retyping and dropping an included column preserve or retire its index")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlterTable_IncludeDependency_ShouldMaintainPhysicalAndCatalogState(bool partial)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("include-ddl", new());
        var db = await engine.CreateDatabaseAsync("db", token);
        await using var session = await db.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE items(k INT, v INT, x INT)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO items VALUES(1,42,3)", cancellationToken: token);
        await session.ExecuteAsync("CREATE INDEX ix ON items(k) INCLUDE(v,x)" + (partial ? " WHERE k>0" : ""), cancellationToken: token);
        await session.ExecuteAsync("ALTER TABLE items RENAME COLUMN v TO version_value", cancellationToken: token);
        Index(db).IncludedColumns.ShouldBe(["version_value", "x"]);
        await CheckPayloadAsync(db, [42,3], token);

        await session.ExecuteAsync("ALTER TABLE items ALTER COLUMN version_value TYPE BIGINT", cancellationToken: token);
        Index(db).IncludedColumns.ShouldBe(["version_value", "x"]);
        await CheckPayloadAsync(db, [42L,3], token);
        ulong owner = Index(db).TableObjectId;
        await session.ExecuteAsync("ALTER TABLE items DROP COLUMN version_value", cancellationToken: token);
        db.Catalog.TryGetIndex(owner, "ix", out _).ShouldBeFalse();
        db.IndexManager.TryGetIndex(owner, "ix", out _).ShouldBeFalse();

        await session.ExecuteAsync("CREATE INDEX ix ON items(k) INCLUDE(x)", cancellationToken: token);
        await session.ExecuteAsync("DROP TABLE items", cancellationToken: token);
        db.Catalog.TryGetIndex(owner, "ix", out _).ShouldBeFalse();
        db.IndexManager.TryGetIndex(owner, "ix", out _).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A foreign key protects a unique INCLUDE index when an included column is dropped")]
    public async Task DropColumn_ReferencedUniqueInclude_ShouldPreserveParentKey()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("include-foreign-key", new());
        var db = await engine.CreateDatabaseAsync("db", token);
        await using var session = await db.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE items(k INT, v INT)", cancellationToken: token);
        await session.ExecuteAsync("CREATE UNIQUE INDEX ix ON items(k) INCLUDE(v)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE child(k INT REFERENCES items(k))", cancellationToken: token);

        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("ALTER TABLE items DROP COLUMN v", cancellationToken: token));

        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03056");
        Index(db).IncludedColumns.ShouldBe(["v"]);
        db.Catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
        table.FindColumn("v").ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Compiled reconciliation preserves a SQL INCLUDE definition during an owner rewrite")]
    public async Task ApplySchema_AdhocIncludedIndex_ShouldKeepSqlDefinitionAcrossReconciliation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("include-schema", new());
        var db = await engine.CreateDatabaseAsync("typed", token);
        var original = Declaration(DatabaseType.Int32);
        await db.ApplySchemaAsync(original, token);
        await using var session = await db.CreateSessionAsync(token);
        await session.ExecuteAsync("INSERT INTO items VALUES(1,42)", cancellationToken: token);
        await session.ExecuteAsync("CREATE INDEX ix ON items(k) INCLUDE(v)", cancellationToken: token);
        var stale = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await db.VerifySchemaAsync(original, token));
        stale.Message.ShouldContain("DDL generation changed", Case.Sensitive);
        stale.Message.ShouldNotContain("index", Case.Insensitive);
        await db.ApplySchemaAsync(original, token);
        await db.VerifySchemaAsync(original, token);
        db.SchemaProvisioner.LastPlan!.Operations.ShouldBeEmpty();
        var stored = SqlCompiledSchemaSerializer.Deserialize(db.Catalog.SchemaState!.CanonicalDocument);
        stored.Tables.Single().Indexes.ShouldBeEmpty();
        stored.Hash.ShouldBe(original.Hash);

        ulong oldHeap = Index(db).TableObjectId;
        var wide = Declaration(DatabaseType.Int64);
        await db.ApplySchemaAsync(wide, token);
        await db.VerifySchemaAsync(wide, token);
        Index(db).TableObjectId.ShouldNotBe(oldHeap);
        Index(db).IncludedColumns.ShouldBe(["v"]);
        await CheckPayloadAsync(db, [42L], token);

        var mismatch = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
            await db.VerifySchemaAsync(Declaration(DatabaseType.Int64, declared: true), token));
        mismatch.Message.ShouldContain("INCLUDE", Case.Sensitive);
        var collision = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
            await db.ApplySchemaAsync(Declaration(DatabaseType.Int64, declared: true), token));
        collision.Message.ShouldContain("INCLUDE", Case.Sensitive);
        var drop = await Should.ThrowAsync<DatabaseException>(async () =>
            await db.ApplySchemaAsync(Declaration(null), token));
        drop.Message.ShouldContain("ix", Case.Insensitive);
        await db.VerifySchemaAsync(wide, token);
        await CheckPayloadAsync(db, [42L], token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Reconstruction refuses a schema-owned INCLUDE index without a script receipt")]
    public async Task ApplySchema_UnrepresentableOwnedIndex_ShouldRefuseLossySnapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("include-reconstruct", new());
        var db = await engine.CreateDatabaseAsync("typed", token);
        var original = Declaration(DatabaseType.Int32);
        await db.ApplySchemaAsync(original, token);
        await using var owner = db.CreateSchemaSession("typed", token);
        await owner.ExecuteAsync("CREATE INDEX ix ON items(k) INCLUDE(v)", cancellationToken: token);

        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await db.ApplySchemaAsync(original, token));

        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03105");
        failure.Message.ShouldContain("INCLUDE", Case.Sensitive);
        Index(db).IncludedColumns.ShouldBe(["v"]);
        db.Catalog.SchemaState!.ContentHash.ShouldBe(original.Hash);
    }

    private sealed record ScriptRow(int Key, int Value);

    [Fact(DisplayName = "Cohesion Test [Sql] - A typed declaration cannot adopt a script index that includes columns")]
    public async Task ApplySchema_ScriptOwnedInclude_ShouldRefuseTypedPromotion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var schema = SqlSchema.Create("typed", declaration => declaration.Table<ScriptRow>("items", table =>
        { table.Column(row => row.Key); table.Column(row => row.Value); }));
        var storage = new CrashCaptureSqlStorageStrategy();
        var builder = SqlDatabaseEngine.CreateBuilder("include-script");
        builder.Options.StorageStrategy = storage;
        builder.AddDatabase("typed", database =>
        {
            database.Schema(schema);
            database.Script("001", "CREATE INDEX ix ON items(\"Key\") INCLUDE(\"Value\")");
        });
        await using (var seed = await builder.BuildAsync(token))
        {
            var seeded = await seed.OpenDatabaseAsync("typed", token);
            Index(seeded).IncludedColumns.ShouldBe(["Value"]);
            storage = storage.CaptureDurableImages();
        }
        // An undeclared open accepts an imperative migration target. The durable catalog
        // still identifies the index as belonging to its SQL script.
        await using var engine = SqlDatabaseEngine.Create("include-script", new() { StorageStrategy = storage });
        var db = await engine.OpenDatabaseAsync("typed", token);
        var original = schema.Compile();
        var prior = original.Tables.Single();
        var target = new SqlCompiledSchema(original.Format, original.Name, true, original.Types,
            [new CompiledSchemaTable(prior.Name, prior.RowType, prior.Columns, prior.PrimaryKey, [new("ix", ["Key"])], prior.Constraints)], original.Principals);

        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await db.ApplySchemaAsync(target, token));

        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03105");
        failure.Message.ShouldContain("INCLUDE", Case.Sensitive);
        Index(db).IncludedColumns.ShouldBe(["Value"]);
        db.Catalog.SchemaState!.ContentHash.ShouldBe(original.Hash);
    }

    private static SqlCompiledSchema Declaration(DatabaseType? type, bool declared = false)
    {
        var columns = type is { } valueType
            ? new CompiledSchemaColumn[] { new("k", DatabaseType.Int32, true), new("v", valueType, true) }
            : [new CompiledSchemaColumn("k", DatabaseType.Int32, true)];
        return new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "typed", true, [],
            [new CompiledSchemaTable("items", "items", columns, null, declared ? [new("ix", ["k"])] : [], [])], []);
    }

    private static SqlCatalogIndex Index(SqlDatabase db)
    {
        db.Catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
        db.Catalog.TryGetIndex(table.ObjectId, "ix", out var index).ShouldBeTrue();
        return index;
    }

    private static async Task CheckPayloadAsync(SqlDatabase db, object?[] included, CancellationToken token)
    {
        db.IndexManager.TryGetIndex(Index(db).TableObjectId, "ix", out var tree).ShouldBeTrue();
        await using var session = await db.CreateSessionAsync(token);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        string query = "SELECT " + string.Join(",", Index(db).IncludedColumns) + " FROM items WHERE k=1";
        var values = (await SqlPartialIndexTests.Rows(session, query)).ShouldHaveSingleItem();
        values.ShouldBe(included);
        session.LastStatementMetrics!.IndexEntriesRead.ShouldBe(1);
        session.LastStatementMetrics.BaseRowsFetched.ShouldBe(0);
        session.ForceHeapForCoveredReads = true;
        try { (await SqlPartialIndexTests.Rows(session, query)).ShouldHaveSingleItem().ShouldBe(values); }
        finally { session.ForceHeapForCoveredReads = false; }
        await using var cursor = tree.OpenCursor(transaction.Context, IndexKeyRange.All);
        (await cursor.MoveNextAsync(token)).ShouldBeTrue();
        var reader = new DatabaseKeyReader(cursor.CurrentPayload.Span);
        foreach (object? expected in included)
        { DatabaseValueCodec.Read(ref reader).ShouldBe(expected); }
        reader.IsAtEnd.ShouldBeTrue();
        (await cursor.MoveNextAsync(token)).ShouldBeFalse();
    }
}
