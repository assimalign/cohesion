using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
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
