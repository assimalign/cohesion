using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises startup deployments over ad hoc indexes on code-owned tables.
/// </summary>
public sealed class SqlAdhocIndexDeploymentTests
{
    private const string indexName = "adhoc_ix";
    private const string declaredIndexName = "schema_ix";
    private const string integerRows = "(1, 7, 2), (2, 7, 1), (3, 8, 4)";
    private const string createItems = "CREATE TABLE items (Id INT NOT NULL, Bucket INT NOT NULL, Amount INT NOT NULL)";
    private const string indexQuery = "SELECT COLUMN_NAME, IS_UNIQUE, PREDICATE FROM COHESION_SCHEMA.INDEXES " +
        "WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'items'";
    private const string ownerQuery = "SELECT OWNER, OWNING_SCHEMA FROM COHESION_SCHEMA.OBJECT_OWNERSHIP " +
        "WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'items'";

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: a later script should rename an indexed column on a script-owned table")]
    [InlineData("single")]
    [InlineData("composite")]
    [InlineData("partial")]
    [InlineData("unique")]
    public async Task BuildAsync_ScriptRenamesColumn_ShouldKeepAdhocTreeAsync(string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        var create = ("create_items", createItems);
        var original = await SeedAsync(deployment, Index(kind), integerRows, create);
        var renamed = Index(kind, column: "Quantity");

        // Act
        await using (var engine = await deployment.BuildAsync(create,
            ("rename_amount", "ALTER TABLE items RENAME COLUMN Amount TO Quantity")))
        {
            // Assert
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            Items(database).FindColumn("Amount").ShouldBeNull();
            (await AssertAdhocIndexAsync(database, renamed, [1], deployment.Token)).ShouldBe(original);
        }
        await AssertReopenedIndexAsync(deployment, renamed, original, [1]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: a forward script can drop its table and ad hoc index, while script omission keeps both")]
    [InlineData("single", true)]
    [InlineData("composite", true)]
    [InlineData("partial", true)]
    [InlineData("unique", true)]
    [InlineData("single", false)]
    [InlineData("composite", false)]
    [InlineData("partial", false)]
    [InlineData("unique", false)]
    public async Task BuildAsync_ScriptOwnedTable_ShouldDropOnlyWhenScriptRequestsDropAsync(string kind, bool drop)
    {
        // Arrange
        using var deployment = new Deployment();
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, ("create_items", createItems));
        var script = drop ? ("drop_items", "DROP TABLE items") : ("create_notes", "CREATE TABLE notes (Id INT)");

        // Act / Assert
        await using (var engine = await deployment.BuildAsync(script))
        {
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            await AssertStateAsync(database);
        }
        await using var reopened = await deployment.BuildAsync();
        await AssertStateAsync(await reopened.OpenDatabaseAsync("app", deployment.Token));

        async Task AssertStateAsync(SqlDatabase database)
        {
            if (drop)
            {
                // Pin the catalog's implicit removal of every index when a script drops its table.
                await AssertDroppedTableAsync(database, index, deployment.Token);
            }
            else
            {
                database.Catalog.TryGetTable("dbo", "notes", out _).ShouldBeTrue();
                (await AssertAdhocIndexAsync(database, index, [1], deployment.Token)).ShouldBe(original);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: a declared index script should report an ad hoc name collision as a diagnostic")]
    [InlineData("single")]
    [InlineData("composite")]
    [InlineData("partial")]
    [InlineData("unique")]
    public async Task BuildAsync_ScriptIndexNameCollision_ShouldReportStructuredRefusalAsync(string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        (string Name, string Text)[] scripts = [("create_items", createItems)];
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, scripts);

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () =>
        {
            await using var engine = await deployment.BuildAsync([.. scripts, ("add_items_index", CreateIndexSql(index, indexName))]);
        });

        // Assert
        const string message = "Cannot adopt existing index 'adhoc_ix' on 'dbo.items'.";
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CS03204");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
        diagnostic.Message.ShouldBe(message);
        var cause = failure.InnerException.ShouldBeOfType<SqlPlanningException>();
        diagnostic.ShouldBeSameAs(cause.Diagnostics.ShouldHaveSingleItem());
        const string statement = "Script 'add_items_index', statement 1 failed. " + message;
        failure.Message.ShouldBe("CS03204: " + statement);
        await AssertReopenedIndexAsync(deployment, index, original, [1]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: a declared index script with equivalent keys should keep both named trees")]
    [InlineData("single")]
    [InlineData("composite")]
    [InlineData("partial")]
    [InlineData("unique")]
    public async Task BuildAsync_ScriptIndexWithDifferentName_ShouldKeepBothIndexesAsync(string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        var create = ("create_items", createItems);
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, create);

        // Act
        await using (var engine = await deployment.BuildAsync(create, ("add_items_index", CreateIndexSql(index, declaredIndexName))))
        {
            // Assert
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            (await AssertAdhocIndexAsync(database, index, [1], deployment.Token)).ShouldBe(original);
            await AssertDeclaredIndexAsync(database, index, deployment.Token);
        }
        await using var reopened = await deployment.BuildAsync();
        var current = await reopened.OpenDatabaseAsync("app", deployment.Token);
        (await AssertAdhocIndexAsync(current, index, [1], deployment.Token)).ShouldBe(original);
        await AssertDeclaredIndexAsync(current, index, deployment.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Create index: an expression key should be refused before deployment")]
    public async Task ExecuteAsync_ExpressionIndexKey_ShouldRefuseWithoutCatalogEntryAsync()
    {
        // Arrange
        using var deployment = new Deployment();
        await using (var engine = await deployment.BuildAsync(("create_items", createItems)))
        {
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            await using var session = await database.CreateSessionAsync(deployment.Token);
            await InsertAsync(session, integerRows, deployment.Token);

            // Act
            var failure = await Should.ThrowAsync<DatabaseParseException>(async () =>
                await session.ExecuteAsync("CREATE INDEX adhoc_ix ON items ((Amount + 1))", cancellationToken: deployment.Token));

            // Assert
            failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS00003" &&
                diagnostic.Message.Contains("an index column name", StringComparison.Ordinal));
            await AssertIndexAbsentAsync(session, deployment.Token);
        }
        await using var reopened = await deployment.BuildAsync();
        var current = await reopened.OpenDatabaseAsync("app", deployment.Token);
        await using var reader = await current.CreateSessionAsync(deployment.Token);
        current.Catalog.GetIndexes(Items(current).ObjectId).ShouldBeEmpty();
        SqlDatabase.EnsureIndexFormats("app", current.DataStorage, current.Catalog);
        await AssertIndexAbsentAsync(reader, deployment.Token);
        const string query = "SELECT Id FROM items WHERE Amount + 1 = 3 ORDER BY Id";
        await AssertScanAsync(reader, query, deployment.Token);
        (await RowsAsync(reader, query, deployment.Token)).Select(row => row[0]).ShouldBe([1]);
    }

    private static IndexShape Index(string kind, string probe = "2", string column = "Amount", string? boundary = null)
    {
        string predicate = $"{column} >= {boundary ?? probe}";
        return kind switch
        {
            "single" => new(column, [column], false, null, $"{column} = {probe}"),
            "composite" => new(column, ["Bucket", column], false, null, $"Bucket = 7 AND {column} = {probe}"),
            "partial" => new(column, ["Bucket"], false, predicate, $"Bucket = 7 AND {predicate}"),
            "unique" => new(column, [column], true, null, $"{column} = {probe}"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static async Task<BTreeIndexRegistration> SeedAsync(Deployment deployment, IndexShape index, string rows,
        params (string Name, string Text)[] scripts)
    {
        await using var engine = await deployment.BuildAsync(scripts);
        var database = await engine.OpenDatabaseAsync("app", deployment.Token);
        await using var session = await database.CreateSessionAsync(deployment.Token);
        await InsertAsync(session, rows, deployment.Token);
        var result = await session.ExecuteAsync(CreateIndexSql(index, indexName),
            cancellationToken: deployment.Token);
        result.Status.ShouldBe(DatabaseResultStatus.Success);
        return await AssertAdhocIndexAsync(database, index, [1], deployment.Token);
    }

    private static string CreateIndexSql(IndexShape index, string name)
    {
        string unique = index.Unique ? "UNIQUE " : "";
        string predicate = index.Predicate is { } condition ? " WHERE " + condition : "";
        return $"CREATE {unique}INDEX {name} ON items ({string.Join(", ", index.Columns)}){predicate}";
    }

    private static async Task InsertAsync(SqlDatabaseSession session, string rows, CancellationToken cancellationToken = default)
    {
        var result = await session.ExecuteAsync("INSERT INTO items (Id, Bucket, Amount) VALUES " + rows, cancellationToken: cancellationToken);
        result.Status.ShouldBe(DatabaseResultStatus.Success);
    }

    private static async Task AssertReopenedIndexAsync(Deployment deployment, IndexShape index, BTreeIndexRegistration expected,
        int[] matches)
    {
        await using var engine = await deployment.BuildAsync();
        var database = await engine.OpenDatabaseAsync("app", deployment.Token);
        (await AssertAdhocIndexAsync(database, index, matches, deployment.Token)).ShouldBe(expected);
    }

    private static async Task<BTreeIndexRegistration> AssertAdhocIndexAsync(SqlDatabase database, IndexShape index,
        int[] expectedIds, CancellationToken cancellationToken = default)
    {
        await using var session = await database.CreateSessionAsync(cancellationToken);
        (await RowsAsync(session, ownerQuery + " AND OBJECT_TYPE = 'TABLE'", cancellationToken)).ShouldBe([["Schema", "app"]]);
        await AssertIndexMetadataAsync(session, index, indexName, "Adhoc", null, cancellationToken);

        string projection = $"SELECT Id, Bucket, {index.Column} FROM items WHERE ";
        string query = projection + $"{index.Filter} ORDER BY Id";
        string scan = projection + $"({index.Filter}) OR FALSE ORDER BY Id";
        (await RowsAsync(session, "EXPLAIN ANALYZE " + query, cancellationToken)).ShouldContain(row =>
            Equals(row[3], "dbo.items") && Equals(row[4], indexName));
        await AssertScanAsync(session, scan, cancellationToken);
        var expected = await RowsAsync(session, scan, cancellationToken);
        expected.Select(row => (int)row[0]!).ShouldBe(expectedIds);
        (await RowsAsync(session, query, cancellationToken)).ShouldBe(expected);

        return await AssertTreeMatchesTableAsync(database, session, index, indexName, cancellationToken);
    }

    private static async Task AssertIndexMetadataAsync(SqlDatabaseSession session, IndexShape index, string name,
        string owner, string? owningSchema, CancellationToken cancellationToken = default)
    {
        var columns = await RowsAsync(session, indexQuery + $" AND INDEX_NAME = '{name}' ORDER BY ORDINAL_POSITION", cancellationToken);
        columns.Select(row => (string)row[0]!).ShouldBe(index.Columns);
        columns.ShouldAllBe(row => Equals(row[1], index.Unique ? "YES" : "NO"));
        columns.ShouldAllBe(row => Equals(row[2], index.Predicate));
        (await RowsAsync(session, ownerQuery + $" AND OBJECT_TYPE = 'INDEX' AND OBJECT_NAME = '{name}'", cancellationToken))
            .ShouldBe([[owner, owningSchema]]);
    }

    private static async Task AssertDeclaredIndexAsync(SqlDatabase database, IndexShape index, CancellationToken cancellationToken = default)
    {
        await using var session = await database.CreateSessionAsync(cancellationToken);
        await AssertIndexMetadataAsync(session, index, declaredIndexName, "Schema", "app", cancellationToken);
        await AssertTreeMatchesTableAsync(database, session, index, declaredIndexName, cancellationToken);
    }

    private static async Task<BTreeIndexRegistration> AssertTreeMatchesTableAsync(SqlDatabase database, SqlDatabaseSession session,
        IndexShape index, string name, CancellationToken cancellationToken = default)
    {
        SqlDatabase.EnsureIndexFormats("app", database.DataStorage, database.Catalog);
        var table = Items(database);
        database.Catalog.TryGetIndex(table.ObjectId, name, out var metadata).ShouldBeTrue();
        var registration = database.IndexManager.ExportRegistrations().Single(entry => entry.Definition.Name == name);
        registration.ObjectId.ShouldBe(table.ObjectId);
        registration.Definition.IsUnique.ShouldBe(index.Unique);
        database.IndexManager.TryGetIndex(table.ObjectId, name, out var tree).ShouldBeTrue();
        string scan = $"SELECT Id FROM items WHERE ({index.Predicate ?? "TRUE"}) OR FALSE ORDER BY Id";
        await AssertScanAsync(session, scan, cancellationToken);
        var expected = (await RowsAsync(session, scan, cancellationToken)).Select(row => (int)row[0]!).ToArray();
        int[] keyOrdinals = index.Columns.Select(name => Enumerable.Range(0, table.Columns.Count)
            .Single(ordinal => table.Columns[ordinal].Name == name)).ToArray();

        // Validate every visible entry's location and encoded key against the heap.
        var actual = new List<int>();
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        await using (var cursor = tree.OpenCursor(transaction.Context, IndexKeyRange.All))
        {
            while (await cursor.MoveNextAsync(cancellationToken))
            {
                var (page, slot) = SqlRecordLocation.Unpack(cursor.CurrentEntryReference);
                database.DataStorage.TryReadRecord(page, slot, table.ObjectId, out var record).ShouldBeTrue();
                var row = SqlRowCodec.Decode(record.Span, table, out _, out _, out _);
                var key = new object?[table.Columns.Count];
                SqlIndexKeyEncoding.DecodeCoveredKey(cursor.CurrentKey.Encoded.Span, table, keyOrdinals,
                    metadata.KeyOrders, database.Catalog.DefaultCollation, key);
                keyOrdinals.Select(ordinal => key[ordinal]).ShouldBe(keyOrdinals.Select(ordinal => row[ordinal]));
                actual.Add((int)row[0]!);
            }
        }
        await transaction.RollbackAsync(cancellationToken);
        actual.Order().ShouldBe(expected);
        return registration;
    }

    private static async Task AssertDroppedTableAsync(SqlDatabase database, IndexShape index, CancellationToken cancellationToken = default)
    {
        database.Catalog.TryGetTable("dbo", "items", out _).ShouldBeFalse();
        database.IndexManager.ExportRegistrations().ShouldBeEmpty();
        SqlDatabase.EnsureIndexFormats("app", database.DataStorage, database.Catalog);
        await using var session = await database.CreateSessionAsync(cancellationToken);
        (await RowsAsync(session, ownerQuery, cancellationToken)).ShouldBeEmpty();
        await AssertIndexAbsentAsync(session, cancellationToken);
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync($"SELECT Id FROM items WHERE {index.Filter}", cancellationToken: cancellationToken));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS01014");
    }

    private static async Task AssertIndexAbsentAsync(SqlDatabaseSession session, CancellationToken cancellationToken = default)
    {
        (await RowsAsync(session, indexQuery, cancellationToken)).ShouldBeEmpty();
        (await RowsAsync(session, ownerQuery + " AND OBJECT_TYPE = 'INDEX'", cancellationToken)).ShouldBeEmpty();
    }

    private static async Task AssertScanAsync(SqlDatabaseSession session, string query, CancellationToken cancellationToken = default)
    {
        var plan = await RowsAsync(session, "EXPLAIN ANALYZE " + query, cancellationToken);
        plan.ShouldContain(row => Equals(row[2], "TableScan") && Equals(row[3], "dbo.items"));
        plan.ShouldNotContain(row => row[4] != null);
    }

    private static SqlCatalogTable Items(SqlDatabase database)
    {
        database.Catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
        return table;
    }

    private static async Task<object?[][]> RowsAsync(SqlDatabaseSession session, string sql, CancellationToken cancellationToken = default)
    {
        await using var result = (await session.ExecuteAsync(sql, cancellationToken: cancellationToken)).ShouldBeAssignableTo<DatabaseResultSet>();
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(cancellationToken))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
        }
        return rows.ToArray();
    }

    private sealed record Item<T>(int Id, int Bucket, T Amount, int? Note);
    private sealed record IndexShape(string Column, string[] Columns, bool Unique, string? Predicate, string Filter);

    private sealed class Deployment : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("cohesion-sql-adhoc-index-");
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(45));
        private readonly SqlScalarFunction[] _functions;

        internal Deployment(params SqlScalarFunction[] functions) => _functions = functions;

        public CancellationToken Token => _timeout.Token;

        public ValueTask<SqlDatabaseEngine> BuildAsync(params (string Name, string Text)[] scripts)
        {
            var builder = SqlDatabaseEngine.CreateBuilder("adhoc-index");
            builder.Options.RootPath = _directory.FullName;
            foreach (var function in _functions) { builder.Functions.Add(function); }
            if (scripts.Length != 0)
            {
                builder.AddDatabase("app", database =>
                {
                    foreach (var (name, text) in scripts) { database.Script(name, text); }
                });
            }
            return builder.BuildAsync(Token);
        }

        public void Dispose()
        {
            _timeout.Dispose();
            _directory.Delete(recursive: true);
        }
    }
}
