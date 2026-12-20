using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Measures SQL profile claims against the live engine's planner, executor, and storage.
/// </summary>
public sealed class SqlLanguageConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: tightening validates visible frozen values and keeps the old schema on refusal (#1778)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplySchemaAsync_SecondReviewFrozenMissingCorpus_ShouldValidateVisibleRows(bool missing)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("frozen-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", guard.Token);
        SqlCompiledSchema Declare(bool appended, int precision = 8, string literal = "12345") => new(SqlCompiledSchema.CurrentFormat, "db", true, [],
            [new CompiledSchemaTable("items", "row", appended ? [new("id", DatabaseType.Int32, false), new("v", DatabaseType.Decimal, true, Precision: precision, Scale: 0, DefaultLiteral: literal)] : [new("id", DatabaseType.Int32, false)],
                new("pk", ["id"]), [], [])], []);
        await database.ApplySchemaAsync(Declare(false), guard.Token);
        await using var writer = await database.CreateSessionAsync(guard.Token);
        await writer.ExecuteAsync("INSERT INTO items VALUES(1)", cancellationToken: guard.Token);
        await database.ApplySchemaAsync(Declare(true), guard.Token);
        if (!missing) { await writer.ExecuteAsync("UPDATE items SET v=1", cancellationToken: guard.Token); }
        var source = Declare(true, literal: "1");
        await database.ApplySchemaAsync(source, guard.Token);
        ulong owner = database.Catalog.Tables.Single().ObjectId;
        // Act / Assert
        if (missing)
        {
            var refusal = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await database.ApplySchemaAsync(Declare(true, 3, "1"), guard.Token));
            refusal.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03402");
            database.Catalog.SchemaState!.ContentHash.ShouldBe(source.Hash);
        }
        else { await database.ApplySchemaAsync(Declare(true, 3, "1"), guard.Token); }
        database.Catalog.Tables.Single().ObjectId.ShouldBe(owner);
        database.IsOffline.ShouldBeFalse(); database.Catalog.PendingMigration.ShouldBeNull();
        await ExpectRowsAsync(writer, "SELECT v FROM items", [[missing ? 12345m : 1m]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: compiled SET and DROP DEFAULT publish without a TYPE rewrite (#1778)")]
    [InlineData("2", 2)]
    [InlineData(null, null)]
    public async Task ApplySchemaAsync_DefaultOnlyCorpus_ShouldPublishOnceAndKeepExistingRows(string? literal, int? expected)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("default-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", guard.Token);
        SqlCompiledSchema Declare(string? value) => new(SqlCompiledSchema.CurrentFormat, "db", true, [],
            [new CompiledSchemaTable("items", "row", [new("id", DatabaseType.Int32, false), new("value", DatabaseType.Int32, true, DefaultLiteral: value)],
                new("pk_items", ["id"]), [], [])], []);
        var source = Declare("1");
        var target = Declare(literal);
        await database.ApplySchemaAsync(source, guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        await session.ExecuteAsync("INSERT INTO items(id) VALUES(1)", cancellationToken: guard.Token);
        ulong owner = database.Catalog.Tables.Single().ObjectId;
        // Act
        await database.ApplySchemaAsync(target, guard.Token);
        await session.ExecuteAsync("INSERT INTO items(id) VALUES(2)", cancellationToken: guard.Token);
        // Assert
        database.Catalog.Tables.Single().ObjectId.ShouldBe(owner);
        database.SchemaProvisioner.JointMetrics!.SelfCommits.ShouldBe(1);
        database.Catalog.SchemaState!.ContentHash.ShouldBe(target.Hash);
        await ExpectRowsAsync(session, "SELECT value FROM items ORDER BY id", [[1], [expected]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: retained SELECT output obeys statement memory admission (#1776)")]
    [InlineData(95L, true)]
    [InlineData(96L, false)]
    public async Task ExecuteAsync_SelectMemoryCorpus_ShouldRefuseBeforeRetainingOutput(long budget, bool refuses)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("memory-conformance");
        builder.Options.StatementMemoryBudget = budget;
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act / Assert
        if (refuses)
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("SELECT 1", cancellationToken: CancellationToken.None));
            failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS05067");
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(0);
        }
        else
        {
            await ExpectRowsAsync(session, "SELECT 1", [[1]]);
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(96);
        }
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: wide output and key aliases pay once within the collector (#1776)")]
    [InlineData(false, 727L, true, 592L)]
    [InlineData(false, 728L, false, 728L)]
    [InlineData(true, 727L, true, 592L)]
    [InlineData(true, 728L, false, 728L)]
    public async Task ExecuteAsync_SharedWideMemoryCorpus_ShouldUseIdentityWithinBuffer(bool forceBase, long budget, bool refuses, long peak)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("wide-memory-conformance");
        builder.Options.StatementMemoryBudget = budget;
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(k INT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(3),(2),(1)");
        database.Definitions.ForceSelectRetentionBasePath = forceBase;
        string payload = new('x', 113);

        // Act / Assert
        async Task Execute()
        {
            await using var rows = (DatabaseResultSet)await session.ExecuteAsync("SELECT @p AS p FROM t ORDER BY k,p",
                new Dictionary<string, object?> { ["p"] = payload }, CancellationToken.None);
            int count = 0;
            await foreach (var row in rows.GetRowsAsync(CancellationToken.None)) { row.GetValue(0).ShouldBeSameAs(payload); count++; }
            count.ShouldBe(3);
        }
        if (refuses)
        { (await Should.ThrowAsync<DatabaseException>(Execute)).Diagnostics[0].Code.ShouldBe("CS05067"); }
        else { await Execute(); }
        session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(peak);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Conformance: bound MERGE above the heuristic limit reports its written normalization (#1629)")]
    public async Task ExecuteAsync_LargeBoundMergeCorpus_ShouldKeepReorderedFalse()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("search-bound-merge-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,k INT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,1)");
        string source = string.Join(" CROSS JOIN ", Enumerable.Range(0, 65).Select(i => $"t r{i}"));
        string query = $"MERGE INTO t USING {source} ON t.id=r0.id WHEN NOT MATCHED THEN INSERT(id,k) VALUES(r0.id,r0.k)";

        // Act
        var details = (await RowsAsync(session, "EXPLAIN " + query)).SelectMany(row => row).OfType<string>().ToArray();

        // Assert
        details.ShouldContain(detail => detail.Contains("join_search=bound", StringComparison.Ordinal) &&
            detail.Contains("reordered=false", StringComparison.Ordinal));
        details.ShouldNotContain(detail => detail.Contains("reordered=true", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: heuristic limit keeps larger statements executable with bound EXPLAIN (#1629)")]
    [InlineData(64, "greedy_connected")]
    [InlineData(65, "bound")]
    public async Task ExecuteAsync_JoinSearchLimitCorpus_ShouldKeepBoundFallback(int count, string method)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("search-limit-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1)");
        string query = "SELECT r0.id FROM " + string.Join(',', Enumerable.Range(0, count).Select(i => $"t r{i}")) +
            " WHERE " + string.Join(" AND ", Enumerable.Range(1, count - 1).Select(i => $"r{i - 1}.id=r{i}.id"));

        // Act / Assert
        await ExpectRowsAsync(session, query, [[1]]);
        (await RowsAsync(session, "EXPLAIN " + query)).SelectMany(row => row).OfType<string>()
            .ShouldContain(detail => detail.Contains($"join_search={method}", StringComparison.Ordinal) &&
                detail.Contains("reordered=false", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Conformance: heuristic join search preserves output columns, ordering and EXPLAIN (#1629)")]
    public async Task ExecuteAsync_LargeJoinSearchCorpus_ShouldPreserveColumns()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("large-search-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,k INT)");
        await ExecuteAsync(session, "CREATE TABLE s(id INT PRIMARY KEY,k INT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(2,2),(1,1)");
        await ExecuteAsync(session, "INSERT INTO s VALUES(1,1)");
        string from = "t r0,t r1," + string.Join(',', Enumerable.Range(2, 10).Select(i => $"s r{i}"));
        string query = "SELECT r11.id,r1.id,r0.id FROM " + from + " WHERE " +
            string.Join(" AND ", Enumerable.Range(1, 11).Select(i => $"r{i - 1}.k=r{i}.k"));

        // Act / Assert
        await ExpectRowsAsync(session, query + " ORDER BY r0.id", [[1, 1, 1]]);
        (await RowsAsync(session, "EXPLAIN " + query)).SelectMany(row => row).OfType<string>()
            .ShouldContain(detail => detail.Contains("join_search=greedy_connected", StringComparison.Ordinal) &&
                detail.Contains("collapse_limit=8", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: typed TYPE publishes complete rows and retains dependent-view refusal (#1447)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplySchemaAsync_TypedTypeCorpus_ShouldUseJointPublication(bool dependentView)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("typed-type-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        SqlCompiledSchema Declare(DatabaseType type) => new(SqlCompiledSchema.CurrentFormat, "db", false, [],
            [new("items", "row", [new("v", type, true)], null, [], [])], []);
        await database.ApplySchemaAsync(Declare(DatabaseType.Int32), timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await ExecuteAsync(session, "INSERT INTO items VALUES(7)");
        if (dependentView) { await ExecuteAsync(session, "CREATE VIEW values_view AS SELECT v FROM items"); }

        // Act / Assert
        if (dependentView)
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await database.ApplySchemaAsync(Declare(DatabaseType.Int64), timeout.Token));
            failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03105");
            failure.InnerException!.InnerException.ShouldBeAssignableTo<DatabaseException>()!
                .Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03302");
            database.Provisioning!.FailureCode.ShouldBe("CS03105");
            await ExpectRowsAsync(session, "SELECT v FROM items", [[7]]);
        }
        else
        {
            await database.ApplySchemaAsync(Declare(DatabaseType.Int64), timeout.Token);
            await ExpectRowsAsync(session, "SELECT v FROM items", [[7L]]);
            database.Catalog.SchemaState!.ContentHash.ShouldBe(Declare(DatabaseType.Int64).Hash);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: exact join search retains written output ordinals and ordering (#1629)")]
    [InlineData("a JOIN b ON a.id=b.id JOIN c ON b.id=c.id")]
    [InlineData("a CROSS JOIN b CROSS JOIN c WHERE a.id=b.id AND b.id=c.id")]
    [InlineData("a JOIN (b JOIN c ON b.id=c.id) ON a.id=b.id")]
    public async Task ExecuteAsync_JoinSearchCorpus_ShouldPreserveColumns(string from)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-search-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string table in new[] { "a", "b", "c" })
        {
            await ExecuteAsync(session, $"CREATE TABLE {table}(id INT PRIMARY KEY)");
            await ExecuteAsync(session, $"INSERT INTO {table} VALUES(2),(1)");
        }

        // Act / Assert
        await ExpectRowsAsync(session, "SELECT a.id,b.id,c.id FROM " + from + " ORDER BY a.id", [[1, 1, 1], [2, 2, 2]]);
        (await RowsAsync(session, "EXPLAIN SELECT a.id,b.id,c.id FROM " + from)).SelectMany(row => row).OfType<string>()
            .ShouldContain(detail => detail.Contains("join_search=exact_dp", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: sequence dependencies remain limited to column defaults (#1770)")]
    [InlineData("CREATE TABLE checked(v INT CHECK(nextval('s') > 0))")]
    [InlineData("CREATE VIEW v AS SELECT nextval('s') AS n")]
    [InlineData("CREATE FUNCTION f() RETURNS BIGINT VOLATILE RETURN nextval('s')")]
    [InlineData("CREATE DOMAIN d AS BIGINT DEFAULT nextval('s')")]
    [InlineData("CREATE DOMAIN d AS BIGINT CHECK(nextval('s') > 0)")]
    [InlineData("CREATE TABLE compound(v BIGINT DEFAULT nextval('s') + 1)")]
    public async Task ExecuteAsync_PersistedSequenceCorpus_ShouldRefuseUnsupportedDependencies(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("sequence-context-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE SEQUENCE s");

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03074");
        await ExpectRowsAsync(session, "SELECT nextval('s')", [[1L]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: TYPE narrowing preserves only excess trailing spaces (#1447)")]
    [InlineData("TEXT")]
    [InlineData("VARCHAR(8)")]
    public async Task ExecuteAsync_AlterTypeNarrowingCorpus_ShouldUseAssignment(string source)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("alter-trim-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, $"CREATE TABLE t(v {source})");
        await ExecuteAsync(session, "INSERT INTO t VALUES('ab    ')");

        // Act
        await ExecuteAsync(session, "ALTER TABLE t ALTER v TYPE VARCHAR(3)");

        // Assert
        (await RowsAsync(session, "SELECT v FROM t")).ShouldHaveSingleItem()[0].ShouldBe("ab ");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: ALTER TYPE converts original literal defaults (#1447)")]
    [InlineData("7", "INT", 7)]
    [InlineData("TRUE", "BOOLEAN", true)]
    public async Task ExecuteAsync_AlterTypeDefaultCorpus_ShouldConvertOriginalDefault(string expression, string target, object expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("alter-default-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, $"CREATE TABLE t(v TEXT DEFAULT {expression})");

        // Act
        await ExecuteAsync(session, $"ALTER TABLE t ALTER v TYPE {target} USING CAST(v AS {target})");
        await ExecuteAsync(session, "INSERT INTO t DEFAULT VALUES");

        // Assert
        (await RowsAsync(session, "SELECT v FROM t")).ShouldHaveSingleItem()[0].ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: ALTER TYPE grammar converts old-row values (#1447)")]
    [InlineData("ALTER COLUMN v TYPE BIGINT", 7L)]
    [InlineData("ALTER v SET DATA TYPE BIGINT USING v+1", 8L)]
    [InlineData("ALTER v TYPE VARCHAR(10) COLLATE binary USING CAST(v AS TEXT)", "7")]
    public async Task ExecuteAsync_AlterTypeCorpus_ShouldConvertOriginalRow(string action, object expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("alter-type-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(v INT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(7)");

        // Act
        await ExecuteAsync(session, "ALTER TABLE t " + action);

        // Assert
        (await RowsAsync(session, "SELECT v FROM t")).ShouldHaveSingleItem()[0].ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Rewrite: empty input and NULL foreign keys commit across a parent replacement (#1265)")]
    [InlineData("UPDATE child SET note=1 WHERE false", 0)]
    [InlineData("INSERT INTO child VALUES (NULL,1),(NULL,2)", 2)]
    [InlineData("INSERT INTO child SELECT 1,1 WHERE false", 0)]
    public async Task RewriteTableAsync_NoParentProbe_ShouldCommitOldSnapshot(string sql, int count)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("rewrite-no-parent-probe", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await using var stale = await database.CreateSessionAsync(timeout.Token);
        await ExecuteAsync(session, "CREATE TABLE t (id INT PRIMARY KEY)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (1)");
        await ExecuteAsync(session, "CREATE TABLE child (pid INT REFERENCES t(id), note INT)");
        await using var snapshot = await stale.BeginTransactionAsync(timeout.Token);
        await database.RewriteTableAsync("dbo", "t", timeout.Token);

        // Act
        (await stale.ExecuteAsync(sql, cancellationToken: timeout.Token)).AffectedCount.ShouldBe(count);
        await snapshot.CommitAsync(timeout.Token);

        // Assert
        (await RowsAsync(session, "SELECT * FROM child")).Count.ShouldBe(count);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Conformance: TRUNCATE retains joining views and indexed snapshot access (#1716)")]
    public async Task ExecuteAsync_TruncateSnapshot_ShouldRetainJoiningViewAndSeek()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("truncate-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await ExecuteAsync(writer, "CREATE TABLE p (id INT PRIMARY KEY)");
        await ExecuteAsync(writer, "CREATE TABLE c (id INT PRIMARY KEY, pid INT REFERENCES p(id))");
        await ExecuteAsync(writer, "CREATE TABLE destination (id INT)");
        await ExecuteAsync(writer, "INSERT INTO p VALUES (1)");
        await ExecuteAsync(writer, "INSERT INTO c VALUES (2,1)");
        await ExecuteAsync(writer, "CREATE VIEW v AS SELECT c.id AS cid, p.id AS pid FROM c JOIN p ON c.pid=p.id");
        await using var snapshot = await reader.BeginTransactionAsync(timeout.Token);

        // Act
        await ExecuteAsync(writer, "TRUNCATE p CASCADE");

        // Assert
        await ExpectRowsAsync(reader, "SELECT cid, pid FROM v", [[2, 1]]);
        await ExpectRowsAsync(reader, "SELECT id FROM p WHERE id=1", [[1]]);
        reader.LastStatementMetrics!.RecordsExamined.ShouldBe(1);
        reader.LastStatementMetrics.AccessPath.ShouldStartWith("seek:");
        await ExpectRowsAsync(writer, "SELECT cid, pid FROM v", []);
        var staleSource = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () =>
            await ExecuteAsync(reader, "INSERT INTO destination SELECT cid FROM v"));
        staleSource.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04006");
        await ExpectRowsAsync(writer, "SELECT id FROM destination", []);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Conformance: embedded identifier quotes survive tables, columns and persisted views (#1235)")]
    public async Task ExecuteAsync_DoubledIdentifierQuotes_ShouldPreserveCatalogAndViewNames()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("quoted-identifiers", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE \"t\"\"x\" (\"a\"\"b\" INT)");
        await ExecuteAsync(session, "INSERT INTO \"t\"\"x\" (\"a\"\"b\") VALUES (7)");

        // Act
        await ExecuteAsync(session, "CREATE VIEW \"v\"\"x\" AS SELECT \"a\"\"b\" AS \"c\"\"d\" FROM \"t\"\"x\"");
        await using var result = (await ExecuteAsync(session, "SELECT \"c\"\"d\" FROM \"v\"\"x\""))
            .ShouldBeAssignableTo<DatabaseResultSet>();

        // Assert
        result.Columns.ShouldHaveSingleItem().Name.ShouldBe("c\"d");
        var values = new List<int>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { values.Add(row.GetInt32(0)); }
        values.ShouldBe([7]);
        (await RowsAsync(session, "SELECT \"a\"\"b\" FROM \"t\"\"x\"")).ShouldHaveSingleItem().ShouldBe([7]);
    }

    /// <summary>Measures constraint diagnostics and statement rollback through the live SQL session.</summary>
    /// <param name="sql">The statement that violates a constraint.</param>
    /// <param name="code">The required engine diagnostic code.</param>
    /// <param name="constraint">The constraint or domain name.</param>
    /// <param name="table">The constrained table, or empty for a domain CAST.</param>
    /// <returns>The asynchronous verification.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Conformance: constraint failures retain exact diagnostics and roll back the statement (#1666)")]
    [InlineData("INSERT INTO t VALUES (3,10,3,3,1)", "CS03037", "uq_t", "dbo.t")]
    [InlineData("INSERT INTO t VALUES (1,30,3,3,1)", "CS03037", "pk_t", "dbo.t")]
    [InlineData("INSERT INTO t VALUES (3,30,3,1,1)", "CS03037", "uq_d", "dbo.t")]
    [InlineData("INSERT INTO t VALUES (3,30,3,3,1),(4,10,4,4,1)", "CS03037", "uq_t", "dbo.t")]
    [InlineData("INSERT INTO t SELECT * FROM source", "CS03037", "uq_t", "dbo.t")]
    [InlineData("UPDATE t SET u = 10 WHERE id = 2", "CS03037", "uq_t", "dbo.t")]
    [InlineData("INSERT INTO t VALUES (3,30,3,3,1),(1,40,4,4,1) ON CONFLICT(id) DO UPDATE SET u = 20", "CS03037", "uq_t", "dbo.t")]
    [InlineData("INSERT INTO t VALUES (3,30,0,3,1)", "CS03038", "ck_t", "dbo.t")]
    [InlineData("UPDATE t SET qty = 0 WHERE id = 1", "CS03038", "ck_t", "dbo.t")]
    [InlineData("INSERT INTO t VALUES (3,30,3,0,1)", "CS03038", "positive", "dbo.t")]
    [InlineData("UPDATE t SET d = 0 WHERE id = 1", "CS03038", "positive", "dbo.t")]
    [InlineData("SELECT CAST(0 AS positive) FROM t", "CS03038", "positive", "")]
    [InlineData("INSERT INTO t VALUES (3,30,3,3,99)", "CS03039", "fk_t", "dbo.t")]
    [InlineData("UPDATE t SET pid = 99 WHERE id = 1", "CS03039", "fk_t", "dbo.t")]
    [InlineData("DELETE FROM p WHERE id = 1", "CS03039", "fk_t", "dbo.t")]
    public async Task ExecuteAsync_ConstraintViolation_ShouldCarryOneLocatedDiagnostic(string sql, string code, string constraint, string table)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("constraint-diagnostics", new());
        var database = await engine.CreateDatabaseAsync("audit", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string[] setup =
        [
            "CREATE DOMAIN positive AS INT CHECK(VALUE > 0)",
            "CREATE TABLE p (id INT PRIMARY KEY)",
            "INSERT INTO p VALUES (1)",
            "CREATE TABLE t (id INT, u INT, qty INT, d positive, pid INT, CONSTRAINT pk_t PRIMARY KEY(id), CONSTRAINT uq_d UNIQUE(d), CONSTRAINT ck_t CHECK(qty > 0), CONSTRAINT fk_t FOREIGN KEY(pid) REFERENCES p(id) ON DELETE RESTRICT)",
            "CREATE UNIQUE INDEX uq_t ON t(u)",
            "INSERT INTO t VALUES (1,10,1,1,1),(2,20,2,2,1)",
            "CREATE TABLE source (id INT, u INT, qty INT, d INT, pid INT)",
            "INSERT INTO source VALUES (3,30,3,3,1),(4,10,4,4,1)",
        ];
        foreach (string statement in setup) { await ExecuteAsync(session, statement); }
        await ExecuteAsync(session, "BEGIN");
        await ExecuteAsync(session, "INSERT INTO p VALUES (9)");
        var request = SqlQueryRequest.FromSql("\n  " + sql);

        // Act
        var failure = await SqlConstraintAssertions.ThrowAsync(async () => await session.ExecuteAsync(request, CancellationToken.None));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Message.ShouldBe(failure.Message);
        diagnostic.Start.ShouldBe(request.Statement.SqlExpression.Location!.Start);
        diagnostic.End.ShouldBe(request.Statement.SqlExpression.Location.End);
        diagnostic.Line.ShouldBe(1);
        diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
        failure.ConstraintName.ShouldBe(constraint);
        failure.Table.ShouldBe(table);
        diagnostic.Message!.ShouldContain(constraint, Case.Sensitive);
        if (table.Length > 0) { diagnostic.Message!.ShouldContain(table, Case.Sensitive); }
        await ExpectRowsAsync(session, "SELECT id, u, qty, d, pid FROM t ORDER BY id", [[1, 10, 1, 1, 1], [2, 20, 2, 2, 1]]);
        await ExecuteAsync(session, "COMMIT");
        await ExpectRowsAsync(session, "SELECT id FROM p ORDER BY id", [[1], [9]]);
    }

    private static readonly string[] _seed =
    [
        "CREATE TABLE t (id INT PRIMARY KEY, name TEXT, age INT);",
        "INSERT INTO t VALUES (1, 'Ada', 36), (2, 'Grace', 45), (3, 'Alan', 41);",
    ];

    private static readonly string[] _orderingSeed =
    [
        "CREATE TABLE ordering_rows (id INT PRIMARY KEY, age INT);",
        "INSERT INTO ordering_rows VALUES (40, 20), (10, 10), (50, 20), (20, 30), (30, 10);",
    ];

    private static readonly object?[][] _orderingInsertionRows = [[40, 20], [10, 10], [50, 20], [20, 30], [30, 10]];

    /// <summary>Requires every advertised clause to have a case with correct live-engine results.</summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Profile: every advertised clause has a verified live execution case")]
    public async Task Profile_EveryAdvertisedClause_ShouldExecuteItsMappedCase()
    {
        // The profile drives enumeration. A newly advertised clause cannot silently escape this test.
        var cases = CreateCases();
        // #1714 adds UPDATE FROM and DELETE USING and #1718 adds quantified comparisons:
        // exactly three over #1118's 51. TRUNCATE and CREATE TABLE AS (#1716) and
        // MERGE (#1715) add one each. WITH RECURSIVE (#1719) adds one measured fixpoint clause.
        // Sequence DDL, NEXT VALUE FOR and DISCARD ALL (#1717) add five; GROUPING SETS, ROLLUP and CUBE (#1720) add three.
        // Window clauses (#1526) add three measured; identity, SERIAL and OVERRIDING (#1717) add four.
        // ON UPDATE (#1723, SQ-F1) adds one metadata declaration clause.
        // Two explicit window frame clauses (#1526, SQ-W2); GROUPS, EXCLUDE and NULL treatment add three (#1526, SQ-W3).
        // Isolation options and SET TRANSACTION (#1012) add exactly two clauses.
        // Partial index WHERE (#1630, SQ-P1) adds one measured declaration clause.
        // Named savepoint controls (#1726, XT-4) add exactly three measured clauses.
        // SQL/JSON query functions (#1722, SQ-N2) add three measured expression clauses.
        // Table COPY TO STDOUT (#1724, SQ-C1) adds one measured streaming clause.
        SqlLanguageProfile.Instance.Clauses.Count().ShouldBe(98);
        RequireExecutionCases(SqlLanguageProfile.Instance.Clauses, cases);
        cases.Keys.Except(SqlLanguageProfile.Instance.Clauses).ShouldBeEmpty("Cases must describe the current profile.");

        foreach (string clause in SqlLanguageProfile.Instance.Clauses)
        {
            var executionCase = cases[clause];
            var parsed = new SqlQueryParser().Parse(executionCase.Statement).ShouldBeOfType<SqlQueryStatement>();
            parsed.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error, clause);
            executionCase.ContainsClause(parsed.SqlExpression).ShouldBeTrue($"The {clause} case must actually contain that clause.");

            await using var engine = SqlDatabaseEngine.Create("sql-profile", new SqlDatabaseEngineOptions());
            var database = await engine.CreateDatabaseAsync("audit");
            await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
            foreach (string setup in executionCase.Setup)
            {
                (await ExecuteAsync(session, setup)).Status.ShouldBe(DatabaseResultStatus.Success, $"{clause}: {setup}");
            }

            var result = executionCase.Execute is { } execute
                ? await execute(session, executionCase.Statement)
                : await ExecuteAsync(session, executionCase.Statement);
            result.Status.ShouldBe(DatabaseResultStatus.Success, clause);
            await executionCase.Verify(session, result);
        }
    }

    /// <summary>Proves that an added profile entry cannot bypass the execution-case completeness guard.</summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Profile: adding an advertised clause without a case fails coverage")]
    public void Profile_AdditionalClauseWithoutExecutionCase_ShouldFailCoverage()
    {
        var clauses = SqlLanguageProfile.Instance.Clauses.Append("FUTURE SQL CLAUSE").ToArray();
        Should.Throw<ShouldAssertException>(() => RequireExecutionCases(clauses, CreateCases()))
            .Message.ShouldContain("FUTURE SQL CLAUSE", Case.Sensitive);
    }

    /// <summary>Measures the literal family through live execution without changing the clause count.</summary>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Literals: typed forms execute with their declared metadata")]
    [MemberData(nameof(SqlTypedLiteralTests.Literals), MemberType = typeof(SqlTypedLiteralTests))]
    public async Task Select_TypedLiteral_ShouldReturnValueAndMetadata(string typeName, string literal, DatabaseType type, object expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("sql-literal-conformance", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("audit");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        await ExecuteAsync(session, _seed[0]);
        await ExecuteAsync(session, _seed[1]);

        // Act
        await using var result = (await ExecuteAsync(session, $"SELECT {literal} FROM t WHERE id = 1;")).ShouldBeAssignableTo<DatabaseResultSet>();

        // Assert
        result.Columns.Single().Type.ShouldBe(type, typeName);
        (await ReadRowsAsync(result)).ShouldHaveSingleItem().ShouldBe(new object?[] { expected });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: distinct predicates execute without adding clauses")]
    [InlineData("NULL IS DISTINCT FROM 1", true)]
    [InlineData("NULL IS NOT DISTINCT FROM NULL", true)]
    public async Task Execute_DistinctPredicate_ShouldReturnBooleanAsync(string expression, bool expected)
        => await VerifyPredicateAsync(expression, expected);

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: truth tests execute without adding clauses")]
    [InlineData("NULL IS UNKNOWN", true)]
    [InlineData("NULL IS NOT FALSE", true)]
    [InlineData("TRUE IS TRUE", true)]
    public async Task Execute_BooleanTest_ShouldReturnBooleanAsync(string expression, bool expected)
        => await VerifyPredicateAsync(expression, expected);

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: LIKE ESCAPE executes without adding clauses")]
    [InlineData("'a%' LIKE 'a!%' ESCAPE '!'", true)]
    [InlineData("'abc' NOT LIKE 'a!%' ESCAPE '!'", true)]
    [InlineData("RPAD('a', 200000, 'a') COLLATE case_insensitive LIKE RPAD('a', 200000, 'a')", true)]
    public async Task Execute_LikeEscape_ShouldReturnBooleanAsync(string expression, bool expected)
        => await VerifyPredicateAsync(expression, expected);

    private static async Task VerifyPredicateAsync(string expression, bool expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("predicates-conformance", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        // Act / Assert
        (await RowsAsync(session, "SELECT " + expression + " FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = 'dbo'")).ShouldHaveSingleItem()[0].ShouldBe(expected);
    }

    /// <summary>Restores the audit's valid conversion cases with target values and metadata.</summary>
    /// <param name="sql">The conversion to submit through the session text entry point.</param>
    /// <param name="expected">The expected value, whose runtime type differs from the operand.</param>
    /// <param name="type">The expected target metadata.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - CAST: audited valid conversions execute with target types")]
    [MemberData(nameof(SqlCastMatrixTests.FamilyConversions), MemberType = typeof(SqlCastMatrixTests))]
    [InlineData("SELECT CAST('42' AS INT) FROM t WHERE id = 1;", 42, DatabaseType.Int32)]
    [InlineData("SELECT CAST(42 AS TEXT) FROM t WHERE id = 1;", "42", DatabaseType.String)]
    public async Task Cast_AuditedValidConversion_ShouldReturnTargetValueAndMetadata(string sql, object expected, DatabaseType type)
    {
        await using var engine = SqlDatabaseEngine.Create("sql-profile-cast", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("audit");
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        await ExecuteAsync(session, _seed[0]);
        await ExecuteAsync(session, _seed[1]);
        await using var result = (await ExecuteAsync(session, sql)).ShouldBeAssignableTo<DatabaseResultSet>();
        result.Columns[0].Type.ShouldBe(type);
        (await ReadRowsAsync(result)).ShouldHaveSingleItem()[0].ShouldBe(expected);
    }

    /// <summary>Reverses the aggregate audit exclusions with verified values and rejects ungrouped columns.</summary>
    /// <param name="projection">An aggregate projection from the original unsupported-forms audit.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - SELECT: audited aggregate forms execute and ungrouped columns fail")]
    [InlineData("COUNT(age)")]
    [InlineData("COUNT(DISTINCT age)")]
    [InlineData("COUNT(ALL age)")]
    [InlineData("SUM(age)")]
    [InlineData("SUM(DISTINCT age)")]
    [InlineData("SUM(ALL age)")]
    [InlineData("AVG(age)")]
    [InlineData("MIN(age)")]
    [InlineData("MAX(age)")]
    [InlineData("COUNT(*), id")]
    [InlineData("COUNT(*) + 1")]
    public async Task Select_AuditedAggregateForms_ShouldExecuteWithGroupingValidation(string projection)
    {
        await using var engine = SqlDatabaseEngine.Create("sql-profile-aggregate", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("audit");
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        foreach (string setup in _seed) { await ExecuteAsync(session, setup); }
        await ExecuteAsync(session, "INSERT INTO t VALUES (4, 'Ada', 36);");
        (await RowsAsync(session, "SELECT COUNT(*) FROM t WHERE age > 40;")).ShouldHaveSingleItem()[0].ShouldBe(2L);
        string sql = $"SELECT {projection} FROM t;";
        new SqlQueryParser().Parse(sql).Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        if (projection == "COUNT(*), id")
        {
            var error = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));
            error.Message.ShouldContain("id", Case.Sensitive);
            error.Message.ShouldContain("GROUP BY", Case.Sensitive);
            return;
        }
        object expected = projection switch
        {
            "COUNT(age)" or "COUNT(ALL age)" => 4L,
            "COUNT(DISTINCT age)" => 3L,
            "SUM(age)" or "SUM(ALL age)" => 158m,
            "SUM(DISTINCT age)" => 122m,
            "AVG(age)" => 158m / 4m,
            "MIN(age)" => 36,
            "MAX(age)" => 45,
            "COUNT(*) + 1" => 5L,
            _ => throw new InvalidOperationException($"Missing expected value for {projection}."),
        };
        (await RowsAsync(session, sql)).ShouldHaveSingleItem()[0].ShouldBe(expected);
        (await RowsAsync(session, $"SELECT {projection} FROM t GROUP BY age - age;")).ShouldHaveSingleItem()[0].ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Conformance: duplicate volatile SUM calls allocate twice per input row (#1763)")]
    [InlineData("", 1)]
    [InlineData(" GROUP BY k", 1)]
    [InlineData(" GROUP BY GROUPING SETS ((k))", 1)]
    [InlineData(" GROUP BY ROLLUP(k)", 2)]
    [InlineData(" GROUP BY CUBE(k)", 2)]
    public async Task Select_DuplicateVolatileAggregates_ShouldReturnIndependentSequenceSums(string grouping, int expectedRows)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("sql-volatile-aggregate-conformance", new());
        var database = await engine.CreateDatabaseAsync("audit", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE SEQUENCE s;");
        await ExecuteAsync(session, "CREATE TABLE volatile_aggregates(k INT);");
        await ExecuteAsync(session, "INSERT INTO volatile_aggregates VALUES(1),(1),(1);");

        // Act
        var rows = await RowsAsync(session, "SELECT SUM(nextval('s')), SUM(nextval('s')) FROM volatile_aggregates" + grouping + ";");
        var sequence = await RowsAsync(session, "SELECT currval('s');");

        // Assert
        rows.Count.ShouldBe(expectedRows);
        rows.ShouldAllBe(row => Equals(row[0], 9m) && Equals(row[1], 12m));
        sequence.ShouldHaveSingleItem().ShouldBe(new object?[] { 6L });
    }

    public static IEnumerable<object[]> VolatileAggregateKeyClauses()
    {
        foreach (string grouping in new[] { "", " GROUP BY k", " GROUP BY GROUPING SETS ((k))", " GROUP BY ROLLUP(k)", " GROUP BY CUBE(k)" })
        {
            yield return [grouping, " ORDER BY SUM(nextval('s'))", 6m, 3L];
            yield return [grouping, " HAVING SUM(nextval('s')) = 12", 9m, 6L];
            yield return [grouping, " HAVING SUM(nextval('s')) = 12 ORDER BY SUM(nextval('s'))", 9m, 6L];
            yield return [grouping, " ORDER BY SUM(nextval('s')) + 1", 9m, 6L];
        }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Conformance: whole aggregate keys reuse targets while HAVING and nested keys stay independent (#1763)")]
    [MemberData(nameof(VolatileAggregateKeyClauses))]
    public async Task Select_VolatileAggregateKeys_ShouldRespectOccurrenceScope(string grouping, string clause, decimal sum, long allocations)
    {
        // Arrange: one slot sums 1+2+3; independent slots sum odd/even allocations.
        await using var engine = SqlDatabaseEngine.Create("sql-aggregate-key-conformance", new());
        var database = await engine.CreateDatabaseAsync("audit", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE SEQUENCE s;");
        await ExecuteAsync(session, "CREATE TABLE volatile_aggregates(k INT);");
        await ExecuteAsync(session, "INSERT INTO volatile_aggregates VALUES(1),(1),(1);");

        // Act
        var rows = await RowsAsync(session, $"SELECT SUM(nextval('s')) FROM volatile_aggregates{grouping}{clause};");
        var sequence = await RowsAsync(session, "SELECT currval('s');");

        // Assert
        rows.Count.ShouldBe(grouping.Contains("ROLLUP") || grouping.Contains("CUBE") ? 2 : 1);
        rows.ShouldAllBe(row => Equals(row[0], sum));
        sequence.ShouldHaveSingleItem()[0].ShouldBe(allocations);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Conformance: wrapped inline window keys can read grouping masks (#1763)")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY GROUPING(p), p) + 1 FROM t GROUP BY ROLLUP(p) ORDER BY 1", false)]
    [InlineData("SELECT p, CASE WHEN GROUPING(p) = 0 THEN RANK() OVER (PARTITION BY GROUPING(p) ORDER BY SUM(v) DESC) END FROM t GROUP BY ROLLUP(p) ORDER BY GROUPING(p), 2", true)]
    public async Task Select_GroupingWindowReports_ShouldReturnDetailAndSubtotalRows(string sql, bool detail)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("sql-grouping-window-conformance", new());
        var database = await engine.CreateDatabaseAsync("audit", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(p INT,v INT);");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,10),(1,20),(2,40),(3,1);");

        // Act
        var rows = await RowsAsync(session, sql);

        // Assert
        object?[][] expected = detail ? [[2, 1L], [1, 2L], [3, 3L], [null, null]] : [[2L], [3L], [4L], [5L]];
        rows.Count.ShouldBe(expected.Length);
        for (int i = 0; i < expected.Length; i++) { rows[i].ShouldBe(expected[i]); }
    }

    /// <summary>Applies the full Int64 count range consistently to every materialized SELECT shape.</summary>
    /// <param name="query">The ordered query producing three rows.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - LIMIT/OFFSET: Int64 counts preserve the row window for every plan shape")]
    [InlineData("SELECT id FROM window_rows ORDER BY id")]
    [InlineData("SELECT w.id FROM window_rows w INNER JOIN window_peers p ON w.id = p.id ORDER BY w.id")]
    [InlineData("SELECT ORDINAL_POSITION FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'window_rows' ORDER BY ORDINAL_POSITION")]
    [InlineData("SELECT id FROM window_rows GROUP BY id ORDER BY id")]
    public async Task Select_Int64RowWindow_ShouldReturnExpectedRows(string query)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("sql-profile-window", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("audit");
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE window_rows (id INT, category INT, label TEXT)");
        await ExecuteAsync(session, "INSERT INTO window_rows VALUES (3, 1, 'c'), (1, 1, 'a'), (2, 2, 'b')");
        await ExecuteAsync(session, "CREATE TABLE window_peers (id INT)");
        await ExecuteAsync(session, "INSERT INTO window_peers VALUES (1), (2), (3)");
        (string Clause, long[] Expected)[] windows =
        [
            ("", [1, 2, 3]),
            ("LIMIT 0", []),
            ("LIMIT 1", [1]),
            ("LIMIT 2 OFFSET 1", [2, 3]),
            ("LIMIT 2147483647", [1, 2, 3]),
            ("LIMIT 2147483648", [1, 2, 3]),
            ("LIMIT 4294967295", [1, 2, 3]),
            ("LIMIT 4294967296", [1, 2, 3]),
            ("LIMIT 4294967297", [1, 2, 3]),
            ("LIMIT 9223372036854775807", [1, 2, 3]),
            ("OFFSET 0", [1, 2, 3]),
            ("OFFSET 3", []),
            ("OFFSET 2147483647", []),
            ("OFFSET 2147483648", []),
            ("OFFSET 4294967295", []),
            ("OFFSET 4294967296", []),
            ("OFFSET 4294967297", []),
            ("OFFSET 9223372036854775807", []),
            ("LIMIT 9223372036854775807 OFFSET 1", [2, 3]),
            ("LIMIT 1 OFFSET 4294967297", []),
            ("LIMIT 9223372036854775807 OFFSET 9223372036854775807", []),
        ];

        foreach (var (clause, expected) in windows)
        {
            // Act
            var rows = await RowsAsync(session, $"{query} {clause}");

            // Assert
            rows.Select(row => Convert.ToInt64(row[0])).ShouldBe(expected, clause);
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - LIMIT: unordered scans stop before unvisited expression faults (#1523)")]
    public async Task Select_UnorderedLimit_ShouldEvaluateOnlyVisitedRows()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("sql-profile-bounded", new());
        var database = await engine.CreateDatabaseAsync("audit", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE bounded_rows (id INT)");
        await ExecuteAsync(session, "INSERT INTO bounded_rows VALUES (1), (3)");

        // Act / Assert
        await ExpectRowsAsync(session, "SELECT 10 / (id - 3) FROM bounded_rows LIMIT 1", [[-5L]]);
        session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBe(1);
        (await RowsAsync(session, "SELECT 10 / (id - 3) FROM bounded_rows LIMIT 0")).ShouldBeEmpty();
        session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBe(0);
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "SELECT id FROM bounded_rows ORDER BY 10 / (id - 3) LIMIT 1", cancellationToken: CancellationToken.None));
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS02001");
    }

    /// <summary>Keeps invalid count diagnostics unchanged before a row window executes.</summary>
    /// <param name="clause">The count clause.</param>
    /// <param name="count">The invalid count.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - LIMIT/OFFSET: negative and fractional counts retain their diagnostics")]
    [InlineData("LIMIT", "-1")]
    [InlineData("LIMIT", "1.5")]
    [InlineData("OFFSET", "-1")]
    [InlineData("OFFSET", "1.5")]
    public async Task Select_InvalidRowWindow_ShouldRetainDiagnostic(string clause, string count)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("sql-profile-window-invalid", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("audit");
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        foreach (string setup in _seed) { await ExecuteAsync(session, setup); }

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, $"SELECT id FROM t {clause} {count}"));

        // Assert
        error.Message.ShouldBe($"{clause} requires a non-negative integer.");
    }

    private static void RequireExecutionCases(IEnumerable<string> clauses, IReadOnlyDictionary<string, ExecutionCase> cases)
        => clauses.Where(clause => !cases.ContainsKey(clause)).ShouldBeEmpty("Every advertised clause needs a live execution case.");

    /// <summary>Reverses the default and ordering audit failures with verified live results.</summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Partial clauses: defaults backfill or reject atomically and ORDER BY aliases and ordinals execute")]
    public async Task PartialForms_DefaultsAndOrdering_ShouldMatchMeasuredBoundaries()
    {
        await using var engine = SqlDatabaseEngine.Create("sql-profile-partial", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("audit");
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        foreach (string setup in _seed) { await ExecuteAsync(session, setup); }
        // #1121: the expression supplies a frozen value to old rows and omitted inserts.
        string alter = "ALTER TABLE t ADD COLUMN extra INT DEFAULT (1 + 2);";
        new SqlQueryParser().Parse(alter).Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        await ExecuteAsync(session, alter);
        await ExpectRowsAsync(session, "SELECT extra FROM t ORDER BY id;", [[3], [3], [3]]);
        await ExecuteAsync(session, "INSERT INTO t (id, name, age) VALUES (4, 'new', 1);");
        await ExpectRowsAsync(session, "SELECT extra FROM t WHERE id = 4;", [[3]]);
        await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN literal_default INT DEFAULT 7;");
        await ExpectRowsAsync(session, "SELECT id, name, age, literal_default FROM t ORDER BY id;",
            [[1, "Ada", 36, 7], [2, "Grace", 45, 7], [3, "Alan", 41, 7], [4, "new", 1, 7]]);
        await ExecuteAsync(session, "INSERT INTO t (id, name, age) VALUES (5, 'next', 2);");
        await ExpectRowsAsync(session, "SELECT literal_default FROM t WHERE id = 5;", [[7]]);
        // #1024: invert the original failures; both complete results differ from insertion and scan order.
        object?[][] years = [[1], [2], [36], [41], [45]];
        RequireReordering(await RowsAsync(session, "SELECT age FROM t;"), [[36], [45], [41], [1], [2]], years);
        await ExpectRowsAsync(session, "SELECT age AS years FROM t ORDER BY years;", years);
        object?[][] reverseIds = [[5], [4], [3], [2], [1]];
        RequireReordering(await RowsAsync(session, "SELECT id FROM t;"), [[1], [2], [3], [4], [5]], reverseIds);
        await ExpectRowsAsync(session, "SELECT id FROM t ORDER BY 1 DESC;", reverseIds);
        // #1122: one measured case per new ALTER action, without a new named clause.
        await ExecuteAsync(session, "ALTER TABLE t ALTER literal_default SET DEFAULT 9;");
        await ExecuteAsync(session, "INSERT INTO t(id) VALUES (6);");
        await ExpectRowsAsync(session, "SELECT literal_default FROM t WHERE id = 6;", [[9]]);
        await ExecuteAsync(session, "ALTER TABLE t ALTER literal_default DROP DEFAULT;");
        await ExecuteAsync(session, "INSERT INTO t(id) VALUES (7);");
        await ExpectRowsAsync(session, "SELECT literal_default FROM t WHERE id = 7;", [[null]]);
        await ExecuteAsync(session, "UPDATE t SET literal_default = 8 WHERE id = 7;");
        await ExecuteAsync(session, "ALTER TABLE t ALTER literal_default SET NOT NULL;");
        await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "UPDATE t SET literal_default = NULL WHERE id = 7;"));
        await ExecuteAsync(session, "ALTER TABLE t ALTER literal_default DROP NOT NULL;");
        await ExecuteAsync(session, "UPDATE t SET literal_default = NULL WHERE id = 7;");
        await ExecuteAsync(session, "ALTER TABLE t RENAME literal_default TO renamed_value;");
        await ExpectRowsAsync(session, "SELECT renamed_value FROM t WHERE id = 6;", [[9]]);
        await ExecuteAsync(session, "ALTER TABLE t RENAME TO renamed_table;");
        await ExpectRowsAsync(session, "SELECT renamed_value FROM renamed_table WHERE id = 6;", [[9]]);
    }

    // PostgreSQL parse_clause.c, findTargetlistEntrySQL92, searches the expanded target
    // list for a bare name. The right input contributes one 2 and two nulls. The merged
    // input key still runs from 1 to 3 when used in arithmetic.
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: a bare name orders the null-extended output")]
    [InlineData("SELECT b.* FROM a NATURAL LEFT JOIN b ORDER BY x DESC NULLS LAST")]
    [InlineData("SELECT b.x FROM a LEFT JOIN b USING (x) ORDER BY x NULLS LAST")]
    public async Task OrderBy_NullExtendedOutput_ShouldSortByProjectedColumn(string query)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("order-output", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedOrderingJoinAsync(session);

        // Act
        var rows = await RowsAsync(session, query);

        // Assert
        CheckRows(rows, [[2], [null], [null]]);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: arithmetic and qualified keys read the join inputs")]
    [InlineData("SELECT b.* FROM a NATURAL LEFT JOIN b ORDER BY x + 0 NULLS LAST")]
    [InlineData("SELECT b.* FROM a NATURAL LEFT JOIN b ORDER BY a.x NULLS LAST")]
    [InlineData("SELECT DISTINCT ON (x + 0) b.* FROM a NATURAL LEFT JOIN b ORDER BY x + 0 NULLS LAST")]
    [InlineData("SELECT b.x FROM a LEFT JOIN b USING (x) GROUP BY x, b.x ORDER BY x + 0 NULLS LAST")]
    public async Task OrderBy_InputExpression_ShouldKeepSourceBinding(string query)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("order-input", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedOrderingJoinAsync(session);

        // Act
        var rows = await RowsAsync(session, query);

        // Assert
        CheckRows(rows, [[null], [2], [null]]);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: DISTINCT ON and grouping use the two projected keys")]
    [InlineData("SELECT DISTINCT ON (x) b.* FROM a NATURAL LEFT JOIN b ORDER BY x DESC NULLS LAST")]
    [InlineData("SELECT b.x FROM a LEFT JOIN b USING (x) GROUP BY b.x ORDER BY x DESC NULLS LAST")]
    [InlineData("SELECT b.x FROM a LEFT JOIN b USING (x) GROUP BY GROUPING SETS ((b.x)) ORDER BY x DESC NULLS LAST")]
    public async Task OrderBy_GroupedOrDistinctOutput_ShouldUseProjectedKey(string query)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("order-groups", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedOrderingJoinAsync(session);

        // Act
        var rows = await RowsAsync(session, query);

        // Assert
        CheckRows(rows, [[2], [null]]);
    }

    private static async Task SeedOrderingJoinAsync(SqlDatabaseSession session)
    {
        await ExecuteAsync(session, "CREATE TABLE a(x INT NOT NULL)");
        await ExecuteAsync(session, "CREATE TABLE b(x INT NOT NULL)");
        await ExecuteAsync(session, "INSERT INTO a VALUES (1),(2),(3)");
        await ExecuteAsync(session, "INSERT INTO b VALUES (2)");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: a single output resolves an ambiguous input name")]
    [InlineData("SELECT a.* FROM a JOIN b ON a.id = b.id ORDER BY id")]
    [InlineData("SELECT a.id FROM a JOIN b ON a.id = b.id ORDER BY id")]
    public async Task OrderBy_SingleJoinedOutput_ShouldResolveAmbiguousInput(string query)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("order-join", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE a(id INT NOT NULL)");
        await ExecuteAsync(session, "CREATE TABLE b(id INT NOT NULL)");

        // Act
        var empty = await RowsAsync(session, query);
        await ExecuteAsync(session, "INSERT INTO a VALUES (3),(1),(2)");
        await ExecuteAsync(session, "INSERT INTO b VALUES (2),(3),(1)");
        var rows = await RowsAsync(session, query);

        // Assert
        empty.ShouldBeEmpty();
        CheckRows(rows, [[1], [2], [3]]);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: different outputs with the same name are ambiguous")]
    [InlineData("SELECT a.*, b.*, 99 AS tail FROM a FULL JOIN b USING (id) ORDER BY tail, id NULLS LAST")]
    [InlineData("SELECT *, -id AS id FROM a ORDER BY id NULLS LAST")]
    [InlineData("SELECT DISTINCT ON (id) a.id, b.id FROM a JOIN b USING (id) ORDER BY 1 NULLS LAST")]
    public async Task OrderBy_DifferentOutputsWithSameName_ShouldRejectAmbiguousKey(string query)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("order-ambiguous", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE a(id INT NOT NULL)");
        await ExecuteAsync(session, "CREATE TABLE b(id INT NOT NULL)");

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, query));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS01019");
        error.Message.ShouldContain("'id'", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: repeated references to the same column are unambiguous")]
    [InlineData("SELECT x, x FROM t ORDER BY x")]
    [InlineData("SELECT t.x AS X, * FROM t ORDER BY x")]
    [InlineData("SELECT x AS k, t.x AS k FROM t ORDER BY k")]
    [InlineData("SELECT CAST(x AS INT) AS k, CAST(t.x AS INT) AS k FROM t ORDER BY k NULLS LAST")]
    [InlineData("SELECT CAST(x + 0 AS INT) AS k, CAST(t.x + 00 AS INT) AS k FROM t ORDER BY k NULLS LAST")]
    public async Task OrderBy_RepeatedColumn_ShouldAcceptEquivalentOutputs(string query)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("order-repeated", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(x INT NOT NULL)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (2),(3),(1)");

        // Act
        var rows = await RowsAsync(session, query);

        // Assert
        CheckRows(rows, [[1, 1], [2, 2], [3, 3]]);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: unaliased expressions use their result header names")]
    [InlineData("SELECT COUNT(*) FROM t GROUP BY x ORDER BY count DESC", "count")]
    [InlineData("SELECT DISTINCT (SELECT t.x AS column1) FROM t ORDER BY column1 DESC NULLS LAST", "column1")]
    public async Task OrderBy_ExpressionHeader_ShouldResolveReportedName(string query, string name)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("order-header", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(x BIGINT NOT NULL)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (2),(1),(3),(2),(3),(3)");

        // Act
        var result = (await ExecuteAsync(session, query)).ShouldBeAssignableTo<DatabaseResultSet>();
        var rows = await ReadRowsAsync(result);

        // Assert
        result.Columns.ShouldHaveSingleItem().Name.ShouldBe(name);
        CheckRows(rows, [[3L], [2L], [1L]]);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: a projected alias wins and a missing output falls back to the source")]
    [InlineData("SELECT y AS x FROM t ORDER BY x", 10, 20, 30)]
    [InlineData("SELECT y FROM t ORDER BY x", 30, 10, 20)]
    public async Task OrderBy_OutputOrSourceName_ShouldRespectPrecedence(string query, int first, int second, int third)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("order-precedence", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(x INT NOT NULL, y INT NOT NULL)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (3,20),(1,30),(2,10)");

        // Act
        var rows = await RowsAsync(session, query);

        // Assert
        CheckRows(rows, [[first], [second], [third]]);
    }

    /// <summary>Uses expanded projection positions without requiring unique output names.</summary>
    /// <param name="projection">The wildcard or duplicate-name projection.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: ordinals address expanded and duplicate-name projections")]
    [InlineData("*")]
    [InlineData("id AS value, age AS value")]
    public async Task OrderBy_ExpandedOrDuplicateProjection_ShouldResolveOrdinals(string projection)
    {
        await using var engine = SqlDatabaseEngine.Create("sql-profile-order-projection", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("audit");
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        foreach (string setup in _orderingSeed) { await ExecuteAsync(session, setup); }

        object?[][] expected = [[30, 10], [10, 10], [50, 20], [40, 20], [20, 30]];
        RequireReordering(await RowsAsync(session, $"SELECT {projection} FROM ordering_rows;"), _orderingInsertionRows, expected);
        await ExpectRowsAsync(session, $"SELECT {projection} FROM ordering_rows ORDER BY 2 ASC, 1 DESC;", expected);
    }

    /// <summary>Resolves an alias once while its projection still reads the same-named source column.</summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: same-name alias uses its computed projection without recursion")]
    public async Task OrderBy_AliasSharingItsOperandName_ShouldUseComputedOutput()
    {
        await using var engine = SqlDatabaseEngine.Create("sql-profile-order-self", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("audit");
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        foreach (string setup in _orderingSeed) { await ExecuteAsync(session, setup); }

        object?[][] expected = [[20, 70L], [50, 80L], [40, 80L], [30, 90L], [10, 90L]];
        object?[][] inserted = [[40, 80L], [10, 90L], [50, 80L], [20, 70L], [30, 90L]];
        RequireReordering(await RowsAsync(session, "SELECT id, 100 - age AS age FROM ordering_rows;"), inserted, expected);
        await ExpectRowsAsync(session, "SELECT id, 100 - age AS age FROM ordering_rows ORDER BY age ASC, 1 DESC;", expected);
    }

    /// <summary>Uses the same alias-first rule for an aggregate alias nested in an ordering expression.</summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: grouped nested alias wins over a source column")]
    public async Task OrderBy_GroupedAliasCollision_ShouldPreferAggregateOutput()
    {
        await using var engine = SqlDatabaseEngine.Create("sql-profile-order-group", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("audit");
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        foreach (string setup in _orderingSeed) { await ExecuteAsync(session, setup); }

        const string query = "SELECT ordering_rows.age AS source_age, SUM(id) AS age FROM ordering_rows GROUP BY ordering_rows.age";
        object?[][] expected = [[30, 20m], [10, 40m], [20, 90m]];
        object?[][] inserted = [[20, 90m], [10, 40m], [30, 20m]];
        RequireReordering(await RowsAsync(session, query), inserted, expected);
        await ExpectRowsAsync(session, query + " ORDER BY age + 1;", expected);
    }

    /// <summary>Rejects ambiguous aliases and keeps projection aliases out of source-expression scope.</summary>
    /// <param name="query">The query whose name binding is invalid.</param>
    /// <param name="message">The precise binding error.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - ORDER BY: ambiguous aliases and alias chains fail binding")]
    [InlineData("SELECT id AS value, age AS value FROM ordering_rows ORDER BY value;", "Ambiguous ORDER BY alias 'value'.")]
    [InlineData("SELECT id AS value, age AS value FROM ordering_rows ORDER BY value + 1;", "Ambiguous ORDER BY alias 'value'.")]
    [InlineData("SELECT age AS value, SUM(id) AS value FROM ordering_rows GROUP BY age ORDER BY value;", "Ambiguous ORDER BY alias 'value'.")]
    [InlineData("SELECT age AS years, years + 1 AS next_year FROM ordering_rows ORDER BY next_year;", "Unknown column 'years'.")]
    [InlineData("SELECT age AS years FROM ordering_rows WHERE years > 0 ORDER BY years;", "Unknown column 'years'.")]
    public async Task OrderBy_InvalidAliasBinding_ShouldFailPrecisely(string query, string message)
    {
        await using var engine = SqlDatabaseEngine.Create("sql-profile-order-invalid", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("audit");
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        foreach (string setup in _orderingSeed) { await ExecuteAsync(session, setup); }

        (await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, query))).ShouldHaveMessage(message);
    }

    // The single function guard: add execution evidence here whenever the profile gains a name.
    private static readonly IReadOnlyDictionary<string, FunctionCase> _functionCases = CreateFunctionCases();

    private static IReadOnlyDictionary<string, FunctionCase> CreateFunctionCases()
    {
        var cases = new Dictionary<string, FunctionCase>(StringComparer.OrdinalIgnoreCase)
        {
            ["GENERATE_SERIES"] = new("g", 1, Source: "generate_series(1,1) g"),
            ["UNNEST"] = new("v", 2, Source: "unnest(ARRAY[2]) AS u(v)"),
            ["ARRAY_AGG"] = new("array_agg(v ORDER BY n)::TEXT", "{2,NULL}", Source: "unnest(ARRAY[2,NULL]) WITH ORDINALITY u(v,n)"),
            ["REGEXP_MATCH"] = new("regexp_match('Ada','(d)a')::TEXT", "{d}"),
            ["REGEXP_MATCHES"] = new("v::TEXT", "{d}", Source: "regexp_matches('Ada','(d)a') u(v)"),
            ["REGEXP_SPLIT_TO_ARRAY"] = new("regexp_split_to_array('Ada','d')::TEXT", "{A,a}"),
            ["REGEXP_SPLIT_TO_TABLE"] = new("v", "Ada", Source: "regexp_split_to_table('Ada',',') u(v)"),
            ["COUNT"] = new("COUNT(*)", 3L),
            ["SUM"] = new("SUM(age)", 122m),
            ["AVG"] = new("AVG(age)", 122m / 3m),
            ["BOOL_AND"] = new("BOOL_AND(age > 40)", false),
            ["BOOL_OR"] = new("BOOL_OR(age > 40)", true),
            ["EVERY"] = new("EVERY(age > 40)", false),
            ["STDDEV"] = new("STDDEV(1)", 0m),
            ["STDDEV_SAMP"] = new("STDDEV_SAMP(1)", 0m),
            ["STDDEV_POP"] = new("STDDEV_POP(1)", 0m),
            ["VARIANCE"] = new("VARIANCE(1)", 0m),
            ["VAR_SAMP"] = new("VAR_SAMP(1)", 0m),
            ["VAR_POP"] = new("VAR_POP(1)", 0m),
            ["GROUPING"] = new("GROUPING(age-age)", 0, DatabaseType.Int32, "t GROUP BY age-age"),
            ["GROUPING_ID"] = new("GROUPING_ID(age-age)", 0, DatabaseType.Int32, "t GROUP BY age-age"),
            ["MIN"] = new("MIN(age)", 36),
            ["MAX"] = new("MAX(age)", 45),
            ["STRING_AGG"] = new("STRING_AGG(name, ',' ORDER BY id)", "Ada,Grace,Alan"),
            ["LISTAGG"] = new("LISTAGG(name, ',') WITHIN GROUP (ORDER BY id)", "Ada,Grace,Alan"),
            // Hand calculations for (1,2), its identical copy and the unit square.
            ["ST_GEOMFROMTEXT"] = new("ST_X(ST_GeomFromText('POINT(1 2)'))", 1d),
            ["ST_GEOMFROMEWKT"] = new("ST_SRID(ST_GeomFromEWKT('SRID=4326;POINT(1 2)'))", 4326),
            ["ST_GEOGFROMTEXT"] = new("ST_SRID(ST_GeogFromText('POINT(1 2)'))", 4326),
            ["ST_GEOMFROMWKB"] = new("ST_X(ST_GeomFromWKB(ST_AsBinary(ST_Point(1,2))))", 1d),
            ["ST_GEOMFROMEWKB"] = new("ST_Y(ST_GeomFromEWKB(ST_AsEWKB(ST_Point(1,2))))", 2d),
            ["ST_GEOMFROMGEOJSON"] = new("ST_X(ST_GeomFromGeoJSON(ST_AsGeoJSON(ST_Point(1,2))))", 1d),
            ["ST_MAKEPOINT"] = new("ST_X(ST_MakePoint(1,2))", 1d),
            ["ST_POINT"] = new("ST_Y(ST_Point(1,2))", 2d),
            ["ST_MAKEENVELOPE"] = new("ST_Area(ST_MakeEnvelope(0,0,1,1))", 1d),
            ["ST_SETSRID"] = new("ST_SRID(ST_SetSRID(ST_Point(1,2),4326))", 4326),
            ["ST_ASTEXT"] = new("ST_AsText(ST_Point(1,2))", "POINT(1 2)"),
            ["ST_ASEWKT"] = new("ST_AsEWKT(ST_Point(1,2,4326))", "SRID=4326;POINT(1 2)"),
            ["ST_ASBINARY"] = new("ST_AsBinary(ST_Point(1,2))", Convert.FromHexString("0101000000000000000000F03F0000000000000040")),
            ["ST_ASEWKB"] = new("ST_AsEWKB(ST_Point(1,2,4326))", Convert.FromHexString("0101000020E6100000000000000000F03F0000000000000040")),
            ["ST_ASGEOJSON"] = new("ST_AsGeoJSON(ST_Point(1,2))", """{"type":"Point","coordinates":[1,2]}"""),
            ["ST_X"] = new("ST_X(ST_Point(1,2))", 1d),
            ["ST_Y"] = new("ST_Y(ST_Point(1,2))", 2d),
            ["ST_Z"] = new("ST_Z(ST_Point(1,2)) IS NULL", true),
            ["ST_SRID"] = new("ST_SRID(ST_Point(1,2))", 0),
            ["ST_GEOMETRYTYPE"] = new("ST_GeometryType(ST_Point(1,2))", "ST_Point"),
            ["ST_ISEMPTY"] = new("ST_IsEmpty(ST_Point(1,2))", false),
            ["ST_ISVALID"] = new("ST_IsValid(ST_Point(1,2))", true),
            ["ST_DISTANCE"] = new("ST_Distance(ST_Point(1,2),ST_Point(1,2))", 0d),
            ["ST_AREA"] = new("ST_Area(ST_Point(1,2))", 0d),
            ["ST_LENGTH"] = new("ST_Length(ST_Point(1,2))", 0d),
            ["ST_INTERSECTS"] = new("ST_Intersects(ST_Point(1,2),ST_Point(1,2))", true),
            ["ST_CONTAINS"] = new("ST_Contains(ST_Point(1,2),ST_Point(1,2))", true),
            ["ST_WITHIN"] = new("ST_Within(ST_Point(1,2),ST_Point(1,2))", true),
            ["ST_COVERS"] = new("ST_Covers(ST_Point(1,2),ST_Point(1,2))", true),
            ["ST_DISJOINT"] = new("ST_Disjoint(ST_Point(1,2),ST_Point(1,2))", false),
            ["ST_DWITHIN"] = new("ST_DWithin(ST_Point(1,2),ST_Point(1,2),0)", true),
            ["TO_TSVECTOR"] = new("to_tsvector('Cats')", "'cat':1"),
            ["TO_TSQUERY"] = new("to_tsquery('Cats')", "'cat'"),
            ["PLAINTO_TSQUERY"] = new("plainto_tsquery('Cats run')", "'cat' & 'run'"),
            ["PHRASETO_TSQUERY"] = new("phraseto_tsquery('Cats run')", "'cat' <-> 'run'"),
            ["WEBSEARCH_TO_TSQUERY"] = new("websearch_to_tsquery('Cats OR dogs')", "'cat' | 'dog'"),
            ["TS_RANK"] = new("ts_rank(to_tsvector('cat'),to_tsquery('cat'))", 0.06079271f),
            ["TS_RANK_CD"] = new("ts_rank_cd(to_tsvector('cat'),to_tsquery('cat'))", 0.1f),
            ["ENUM_FIRST"] = new("enum_first(NULL::direction)", "north"),
            ["ENUM_LAST"] = new("enum_last(NULL::direction)", "east"),
            ["TO_JSON"] = new("TO_JSON(7)", "7", DatabaseType.Json),
            ["ARRAY_TO_JSON"] = new("ARRAY_TO_JSON(ARRAY[1,NULL])", "[1,null]", DatabaseType.Json),
            ["TO_JSONB"] = new("TO_JSONB(7)", "7"u8.ToArray(), DatabaseType.JsonBinary),
            ["JSONB_BUILD_OBJECT"] = new("JSONB_BUILD_OBJECT('n', 7)", """{"n": 7}"""u8.ToArray(), DatabaseType.JsonBinary),
            ["JSONB_BUILD_ARRAY"] = new("JSONB_BUILD_ARRAY(7, NULL)", "[7, null]"u8.ToArray(), DatabaseType.JsonBinary),
            ["JSON_OBJECT"] = new("JSON_OBJECT('n' VALUE 7)", """{"n" : 7}""", DatabaseType.Json),
            ["JSON_ARRAY"] = new("JSON_ARRAY(7, NULL)", "[7]", DatabaseType.Json),
            ["JSONB_AGG"] = new("JSONB_AGG(age ORDER BY id)", "[36, 45, 41]"u8.ToArray(), DatabaseType.JsonBinary),
            ["JSONB_OBJECT_AGG"] = new("JSONB_OBJECT_AGG(id, age)", """{"1": 36, "2": 45, "3": 41}"""u8.ToArray(), DatabaseType.JsonBinary),
            ["JSON_OBJECTAGG"] = new("JSON_OBJECTAGG(id : age WITH UNIQUE KEYS RETURNING JSONB)", """{"1": 36, "2": 45, "3": 41}"""u8.ToArray(), DatabaseType.JsonBinary),
            ["JSON_ARRAYAGG"] = new("JSON_ARRAYAGG(age ORDER BY id)", "[36, 45, 41]", DatabaseType.Json),
            ["NEXTVAL"] = new("nextval('function_sequence')", 100L, DatabaseType.Int64, "scalar_rows"),
            ["CURRVAL"] = new("currval('function_sequence')", 100L, DatabaseType.Int64, "scalar_rows"),
            ["SETVAL"] = new("setval('function_sequence', 200)", 200L, DatabaseType.Int64, "scalar_rows"),
            ["LASTVAL"] = new("lastval()", 200L, DatabaseType.Int64, "scalar_rows"),
            ["ROW_NUMBER"] = new("ROW_NUMBER() OVER()", 1L, DatabaseType.Int64, "scalar_rows"),
            ["RANK"] = new("RANK() OVER()", 1L, DatabaseType.Int64, "scalar_rows"),
            ["DENSE_RANK"] = new("DENSE_RANK() OVER()", 1L, DatabaseType.Int64, "scalar_rows"),
            ["PERCENT_RANK"] = new("PERCENT_RANK() OVER()", 0d, DatabaseType.Float64, "scalar_rows"),
            ["CUME_DIST"] = new("CUME_DIST() OVER()", 1d, DatabaseType.Float64, "scalar_rows"),
            ["NTILE"] = new("NTILE(3) OVER()", 1, DatabaseType.Int32, "scalar_rows"),
            ["LAG"] = new("LAG(i,0) OVER()", -2L, DatabaseType.Int64, "scalar_rows"),
            ["LEAD"] = new("LEAD(i,0) OVER()", -2L, DatabaseType.Int64, "scalar_rows"),
            ["FIRST_VALUE"] = new("FIRST_VALUE(i) OVER()", -2L, DatabaseType.Int64, "scalar_rows"),
            ["LAST_VALUE"] = new("LAST_VALUE(i) OVER()", -2L, DatabaseType.Int64, "scalar_rows"),
            ["NTH_VALUE"] = new("NTH_VALUE(i,1) OVER()", -2L, DatabaseType.Int64, "scalar_rows"),
            ["COALESCE"] = new("COALESCE(NULL, 7)", 7L),
            ["GREATEST"] = new("GREATEST(NULL, 3, 7)", 7),
            ["LEAST"] = new("LEAST(3, NULL, 7)", 3),
            ["CAST"] = new("CAST('42' AS INT)", 42),
            ["UPPER"] = new("UPPER('Ada')", "ADA"),
            ["LOWER"] = new("LOWER('Ada')", "ada"),
            ["LENGTH"] = new("LENGTH('Ada')", 3),
            ["REGEXP_LIKE"] = new("regexp_like('Ada', '^a', 'i')", true),
            ["REGEXP_COUNT"] = new("regexp_count('Ada', 'a', 1, 'i')", 2),
            ["REGEXP_INSTR"] = new("regexp_instr('Ada', 'd')", 2),
            ["REGEXP_REPLACE"] = new("regexp_replace('Ada', 'a', '!', 'ig')", "!d!"),
            ["REGEXP_SUBSTR"] = new("regexp_substr('Ada', '(d)a', 1, 1, '', 1)", "d"),
            ["CARDINALITY"] = new("cardinality(ARRAY[1,NULL])", 2),
            ["ARRAY_LENGTH"] = new("array_length(ARRAY[1,2],1)", 2),
            ["ARRAY_POSITION"] = new("array_position(ARRAY[2,1,2],2,2)", 3),
            ["ARRAY_POSITIONS"] = new("array_positions(ARRAY[2,1,2],2)::TEXT", "{1,3}"),
            ["ARRAY_APPEND"] = new("array_append(ARRAY[1],2)::TEXT", "{1,2}"),
            ["ARRAY_PREPEND"] = new("array_prepend(1,ARRAY[2])::TEXT", "{1,2}"),
            ["ARRAY_CAT"] = new("array_cat(ARRAY[1],ARRAY[2])::TEXT", "{1,2}"),
            ["ARRAY_REMOVE"] = new("array_remove(ARRAY[1,NULL,2],NULL)::TEXT", "{1,2}"),
            ["ARRAY_REPLACE"] = new("array_replace(ARRAY[1,NULL],NULL,2)::TEXT", "{1,2}"),
            ["ARRAY_TO_STRING"] = new("array_to_string(ARRAY[1,NULL,2],',','-')", "1,-,2"),
            ["STRING_TO_ARRAY"] = new("string_to_array('a,b',',')::TEXT", "{a,b}"),
            ["ABS"] = new("ABS(-2)", 2),
        };
        foreach (var item in SqlT1ScalarTests.Cases())
        {
            cases[(string)item[0]!] = new FunctionCase((string)item[1]!, item[2], (DatabaseType)item[4]!, "scalar_rows");
        }
        return cases;
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Functions: every declared function has passing live evidence")]
    public async Task Profile_DeclaredFunctions_ShouldExecuteEveryCase()
    {
        // Arrange
        RequireFunctionCoverage(DeclaredFunctionNames(), _functionCases.Keys);
        await using var engine = SqlDatabaseEngine.Create("sql-functions", new() { TimeProvider = new ScalarClock(SqlT1ScalarTests.Instant) });
        var database = await engine.CreateDatabaseAsync("functions", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string setup in _seed) { await ExecuteAsync(session, setup); }

        await ExecuteAsync(session, "CREATE TYPE direction AS ENUM ('north', 'east');");
        await ExecuteAsync(session, "CREATE SEQUENCE function_sequence START 100;");
        await ExecuteAsync(session, "CREATE TABLE scalar_rows (s TEXT, i BIGINT, n DECIMAL, d DATE);");
        await ExecuteAsync(session, "INSERT INTO scalar_rows VALUES ('A😀b', -2, 2.5, DATE '2024-03-04');");

        // Act / Assert
        foreach (string name in DeclaredFunctionNames())
        {
            var execution = _functionCases[name];
            await using var result = (await ExecuteAsync(session, $"SELECT {execution.Expression} FROM {execution.Source}")).ShouldBeAssignableTo<DatabaseResultSet>();
            result.Columns[0].Type.ShouldBe(execution.Type ?? SqlValue.FromObject(execution.Expected).Type, name);
            var rows = await ReadRowsAsync(result);
            rows.ShouldNotBeEmpty(name);
            foreach (var row in rows)
            {
                if (execution.Expected is byte[] bytes) { row[0].ShouldBeOfType<byte[]>().ShouldBe(bytes); }
                else { SqlT1ScalarTests.VerifyValue(row[0], execution.Expected); }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Functions: coverage fails for an unmeasured declaration or a retired case")]
    [InlineData(true)]
    [InlineData(false)]
    public void Profile_FunctionCoverageMismatch_ShouldFail(bool addedDeclaration)
    {
        // Arrange
        var declarations = DeclaredFunctionNames();
        var cases = _functionCases.Keys;
        // Act / Assert
        Should.Throw<ShouldAssertException>(() => RequireFunctionCoverage(
            addedDeclaration ? declarations.Append("FUTURE") : declarations,
            addedDeclaration ? cases : cases.Append("RETIRED")));
    }

    // Ordinary identifier calls can be executable without belonging to the lexer's function vocabulary.
    private static string[] DeclaredFunctionNames() => SqlLanguageProfile.Instance.Functions.ToArray()
        .Union(SqlFunctionCatalog.Standard.Select(function => function.Name), StringComparer.OrdinalIgnoreCase)
        .Union(SqlTableFunctions.Names, StringComparer.OrdinalIgnoreCase).ToArray();

    private static void RequireFunctionCoverage(IEnumerable<string> declarations, IEnumerable<string> cases)
    {
        declarations.Except(cases, StringComparer.OrdinalIgnoreCase).ShouldBeEmpty("Declared functions need live cases.");
        cases.Except(declarations, StringComparer.OrdinalIgnoreCase).ShouldBeEmpty("Retired functions cannot retain positive cases.");
    }

    private sealed record FunctionCase(string Expression, object? Expected, DatabaseType? Type = null, string Source = "t");

    private static Dictionary<string, ExecutionCase> CreateCases() => new(StringComparer.Ordinal)
    {
        [SqlClauses.Explain] = new("EXPLAIN SELECT id FROM t WHERE age = 36;",
            [.. _seed, "CREATE INDEX by_age ON t (age);"], expression => expression is SqlExplainExpression,
            async (_, result) =>
            {
                var rows = await ReadRowsAsync(result);
                var seek = rows.Single(row => Equals(row[2], "IndexSeek"));
                seek[4].ShouldBe("by_age");
                seek[5].ShouldBe("age = 36; estimate_kind=exact_probe; probe_entries=2; probe_pages=1");
                seek[6].ShouldBe(1L);
                seek[7].ShouldBeNull();
            }),
        [SqlClauses.Merge] = new("MERGE INTO t USING t AS s ON t.id=s.id WHEN MATCHED THEN DELETE RETURNING merge_action();",
            _seed, expression => expression is SqlMergeExpression,
            async (session, result) =>
            {
                (await ReadRowsAsync(result)).Select(row => row[0]).ShouldBe(["DELETE", "DELETE", "DELETE"]);
                await ExpectRowsAsync(session, "SELECT id FROM t", []);
            }),
        [SqlClauses.All] = Query("SELECT ALL 1 FROM t;", expression => expression is SqlSelectExpression { IsDistinct: false }
            && expression.Text!.Contains("SELECT ALL", StringComparison.OrdinalIgnoreCase), [[1L], [1L], [1L]]),
        [SqlClauses.Select] = new("SELECT id, age + 1 AS next_age FROM t ORDER BY id;", _seed,
            expression => expression is SqlSelectExpression,
            async (session, result) =>
            {
                CheckRows(await ReadRowsAsync(result), [[1, 37L], [2, 46L], [3, 42L]]);
                await ExpectRowsAsync(session, "SELECT (SELECT 42) AS answer WHERE 1 IN (SELECT 1) AND EXISTS (SELECT NULL);", [[42]]);
                await ExpectRowsAsync(session, "SELECT COUNT(*) WHERE FALSE;", [[0L]]);
            }),
        [SqlClauses.From] = Query("SELECT u.name FROM dbo.t AS u WHERE id = 1;", expression => expression is SqlSelectExpression { From.Count: 1 },
            [["Ada"]]),
        [SqlClauses.SetOperation] = Query("SELECT id FROM t WHERE id = 1 UNION SELECT id FROM t WHERE id = 2 ORDER BY id;",
            expression => expression is SqlSetOperationExpression { Operator: SqlSetOperator.Union }, [[1], [2]]),
        [SqlClauses.Intersect] = Query("SELECT id FROM t INTERSECT SELECT id FROM t WHERE id = 2;",
            expression => expression is SqlSetOperationExpression { Operator: SqlSetOperator.Intersect }, [[2]]),
        [SqlClauses.Except] = Query("SELECT id FROM t EXCEPT SELECT id FROM t WHERE id <> 2;",
            expression => expression is SqlSetOperationExpression { Operator: SqlSetOperator.Except }, [[2]]),
        [SqlClauses.Recursive] = new("WITH RECURSIVE a AS (SELECT 7 AS n) SELECT n FROM a;", [],
            expression => expression is SqlQueryBodyExpression { CommonTables: [{ IsRecursiveScope: true }] },
            async (session, result) =>
            {
                (await ReadRowsAsync((DatabaseResultSet)result)).ShouldHaveSingleItem().ShouldBe([7L]);
                await ExpectRowsAsync(session,
                    "WITH RECURSIVE a(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM a) SELECT n FROM a LIMIT 3;", [[1L], [2L], [3L]]);
                await ExpectRowsAsync(session,
                    "WITH RECURSIVE a(n) AS (SELECT 1 UNION SELECT n FROM a) SELECT n FROM a;", [[1L]]);
                await ExpectRowsAsync(session,
                    "WITH RECURSIVE a(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM a WHERE n<3) SELECT ROW_NUMBER() OVER() FROM a;", [[1L], [2L], [3L]]);
                await ExpectRowsAsync(session,
                    "WITH RECURSIVE a(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM a) SELECT v IN (SELECT n FROM a WHERE n>=t.v),v=ANY(SELECT n FROM a WHERE n>=t.v),v=SOME(SELECT n FROM a WHERE n>=t.v),v>ALL(SELECT n FROM a WHERE n>=t.v) FROM (SELECT 1 AS v) t;", [[true, true, true, false]]);
            }),
        [SqlClauses.Cte] = new("WITH a AS (SELECT id FROM t WHERE age > 40), b AS (SELECT id FROM a) SELECT id FROM b ORDER BY id;", _seed,
            expression => expression is SqlSelectExpression { CommonTables.Count: 2 },
            async (session, result) =>
            {
                CheckRows(await ReadRowsAsync(result), [[2], [3]]);
                (await session.ExecuteAsync("WITH a AS (SELECT id FROM t WHERE age > 40) DELETE FROM t WHERE id IN (SELECT id FROM a);", cancellationToken: CancellationToken.None)).AffectedCount.ShouldBe(2);
                await ExpectRowsAsync(session, "SELECT id FROM t;", [[1]]);
            }),
        [SqlClauses.SimilarTo] = Query("SELECT id FROM t WHERE name NOT SIMILAR TO '(Alan|Grace)' ESCAPE '!' ORDER BY id;",
            expression => expression is SqlSelectExpression { Where: SqlLikeExpression { IsSimilar: true, IsNegated: true, Escape: not null } }, [[1]]),
        [SqlClauses.QuantifiedComparison] = Query("SELECT id FROM t WHERE age >= ALL (SELECT age FROM t) AND id = SOME (SELECT id FROM t) AND id = ANY (SELECT id FROM t) ORDER BY id;",
            expression => expression is SqlSelectExpression { Where: SqlLogicalExpression }, [[2]]),
        [SqlClauses.Subquery] = new("SELECT id, (SELECT MAX(age) FROM t) AS oldest FROM t WHERE id IN (SELECT id FROM t WHERE age > 40) AND EXISTS (SELECT id FROM t WHERE age = 36) ORDER BY id;", _seed,
            expression => expression is SqlSelectExpression select && select.Columns.Any(column => column.Expression is SqlSubqueryExpression),
            async (session, result) =>
            {
                CheckRows(await ReadRowsAsync(result), [[2, 45], [3, 45]]);
                await ExpectRowsAsync(session, "SELECT d.id FROM (SELECT id FROM t WHERE age > 40 ORDER BY id LIMIT 1) d;", [[2]]);
                await ExpectRowsAsync(session, "SELECT outer_t.id FROM t outer_t WHERE EXISTS (SELECT inner_t.id FROM t inner_t WHERE inner_t.id = outer_t.id AND inner_t.age > 40) ORDER BY outer_t.id;", [[2], [3]]);
                (await session.ExecuteAsync("UPDATE t SET age = age WHERE id IN (SELECT id FROM t WHERE id = 2);", cancellationToken: CancellationToken.None)).AffectedCount.ShouldBe(1);
            }),
        [SqlClauses.Join] = new("SELECT t.name, p.email FROM t INNER JOIN t copy ON t.id = copy.id LEFT JOIN profiles p ON t.id = p.user_id ORDER BY t.id;",
            [.. _seed, "CREATE TABLE profiles (user_id INT REFERENCES t(id), email TEXT);",
                "INSERT INTO profiles VALUES (1, 'ada@example.test'), (3, 'alan@example.test');"],
            expression => expression is SqlSelectExpression { From.Count: 1 } select && select.From[0].Joins.Count == 2 && select.From[0].Joins[1].JoinType == SqlJoinType.LeftOuter,
            async (session, result) =>
            {
                CheckRows(await ReadRowsAsync(result), [["Ada", "ada@example.test"], ["Grace", null], ["Alan", "alan@example.test"]]);
                await ExpectRowsAsync(session, "SELECT t.name, p.email FROM profiles p JOIN t ON p.user_id = t.id WHERE t.id = 1;",
                    [["Ada", "ada@example.test"]]);
                await ExpectRowsAsync(session, "SELECT t.id FROM t LEFT JOIN profiles p ON t.id = p.user_id WHERE p.user_id IS NULL;", [[2]]);
                await ExpectRowsAsync(session, "SELECT t.id, p.email FROM profiles p RIGHT OUTER JOIN t ON p.user_id = t.id ORDER BY t.id;",
                    [[1, "ada@example.test"], [2, null], [3, "alan@example.test"]]);
                await ExpectRowsAsync(session, "SELECT id FROM (t RIGHT JOIN t copy USING (id)) ORDER BY id;", [[1], [2], [3]]);
                await ExpectRowsAsync(session, "SELECT id FROM t FULL OUTER JOIN t copy USING (id) ORDER BY id;", [[1], [2], [3]]);
                await ExpectRowsAsync(session, "SELECT id FROM t FULL JOIN (SELECT 4 AS id) copy USING (id) ORDER BY id;", [[1], [2], [3], [4]]);
                await ExpectRowsAsync(session, "SELECT d.id, p.email FROM ((SELECT id FROM t) d LEFT JOIN profiles p ON d.id = p.user_id) ORDER BY d.id;",
                    [[1, "ada@example.test"], [2, null], [3, "alan@example.test"]]);
                await ExpectRowsAsync(session, "SELECT c.COLUMN_NAME FROM INFORMATION_SCHEMA.TABLES t " +
                    "JOIN INFORMATION_SCHEMA.COLUMNS c ON t.TABLE_NAME = c.TABLE_NAME WHERE t.TABLE_NAME = 'profiles' ORDER BY c.ORDINAL_POSITION;",
                    [["user_id"], ["email"]]);
            }),
        [SqlClauses.Using] = Query("SELECT id FROM t LEFT JOIN t copy USING (id) ORDER BY id;",
            expression => expression is SqlSelectExpression select && select.From[0].Joins[0].UsingColumns.Count == 1,
            [[1], [2], [3]]),
        ["LATERAL"] = Query("SELECT d.v FROM t CROSS JOIN LATERAL (SELECT t.id) d(v) ORDER BY t.id;",
            expression => expression is SqlSelectExpression select && select.From[0].Joins[0].Table is SqlDerivedTableReference { IsLateral: true },
            [[1], [2], [3]]),
        [SqlClauses.Natural] = Query("SELECT t.* FROM t NATURAL LEFT JOIN t copy ORDER BY t.id;",
            expression => expression is SqlSelectExpression select && select.From[0].Joins[0].IsNatural,
            [[1, "Ada", 36], [2, "Grace", 45], [3, "Alan", 41]]),
        [SqlClauses.Where] = new("SELECT id FROM t WHERE age > 40 AND name LIKE 'G%' ORDER BY id;", _seed,
            expression => expression is SqlSelectExpression { Where: not null },
            async (session, result) =>
            {
                CheckRows(await ReadRowsAsync(result), [[2]]);
                await ExpectRowsAsync(session, "SELECT id FROM t WHERE NULL;", []);
                foreach (string sql in new[] { "SELECT id FROM t WHERE age", "SELECT COUNT(*) FROM t HAVING SUM(age)",
                    "SELECT t.id FROM t JOIN t u ON t.age", "SELECT CASE WHEN age THEN 1 END FROM t",
                    "SELECT TRUE OR age FROM t", "SELECT FALSE AND age FROM t", "SELECT NOT age FROM t" })
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None));
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02003");
                }
            }),
        [SqlClauses.Collate] = Query("SELECT id FROM t WHERE name = 'ada' COLLATE case_insensitive;",
            expression => expression is SqlSelectExpression { Where: SqlBinaryExpression { Right: SqlCollateExpression } }, [[1]]),
        [SqlClauses.GroupBy] = Query("SELECT age > 40, COUNT(*), SUM(age) FROM t GROUP BY age > 40 ORDER BY age > 40;",
            expression => expression is SqlSelectExpression { GroupBy.Count: 1 }, [[false, 1L, 36m], [true, 2L, 86m]]),
        [SqlClauses.GroupingSets] = Query("SELECT GROUPING(age), COUNT(*) FROM t GROUP BY GROUPING SETS ((age), ()) ORDER BY GROUPING(age), age;",
            expression => expression is SqlSelectExpression { GroupBy: [SqlGroupingSetExpression] }, [[0, 1L], [0, 1L], [0, 1L], [1, 3L]]),
        [SqlClauses.Rollup] = Query("SELECT GROUPING(age), COUNT(*) FROM t GROUP BY ROLLUP(age) ORDER BY GROUPING(age), age;",
            expression => expression is SqlSelectExpression { GroupBy: [SqlGroupingSetExpression { Kind: SqlGroupingSetKind.Rollup }] }, [[0, 1L], [0, 1L], [0, 1L], [1, 3L]]),
        [SqlClauses.Cube] = Query("SELECT GROUPING(age), COUNT(*) FROM t GROUP BY CUBE(age) ORDER BY GROUPING(age), age;",
            expression => expression is SqlSelectExpression { GroupBy: [SqlGroupingSetExpression { Kind: SqlGroupingSetKind.Cube }] }, [[0, 1L], [0, 1L], [0, 1L], [1, 3L]]),
        [SqlClauses.Filter] = Query("SELECT COUNT(*) FILTER (WHERE age > 40), SUM(age) FILTER (WHERE age > 40), " +
            "VAR_POP(COALESCE(CASE WHEN id=1 THEN 16777217 ELSE CAST(16777216 AS REAL) END, CAST(0 AS DOUBLE PRECISION))) FILTER (WHERE id > 0) FROM t;",
            expression => expression is SqlSelectExpression select && select.Columns[0].Expression is SqlFunctionCallExpression { Filter: not null }, [[2L, 86m, 0d]]),
        [SqlClauses.Over] = Query("SELECT ROW_NUMBER() OVER(ORDER BY id) FROM t ORDER BY id;",
            expression => expression is SqlSelectExpression { Columns.Count: 1 }, [[1L], [2L], [3L]]),
        [SqlClauses.Partition] = Query("SELECT RANK() OVER(PARTITION BY id ORDER BY age) FROM t ORDER BY id;",
            expression => expression is SqlSelectExpression { Columns.Count: 1 }, [[1L], [1L], [1L]]),
        [SqlClauses.Window] = Query("SELECT ROW_NUMBER() OVER w FROM t WINDOW w AS(ORDER BY id) ORDER BY id;",
            expression => expression is SqlSelectExpression { Windows.Count: 1 }, [[1L], [2L], [3L]]),
        [SqlClauses.WindowRows] = Query("SELECT SUM(age ORDER BY id DESC) FILTER(WHERE age>0) OVER(ORDER BY id ROWS 1 PRECEDING) FROM t ORDER BY id;",
            expression => expression is SqlSelectExpression { Columns: var columns } && columns[0].Expression is SqlWindowExpression { Specification.Frame.Mode: SqlWindowFrameMode.Rows }, [[36m], [81m], [86m]]),
        [SqlClauses.WindowGroups] = Query("SELECT SUM(age) OVER(ORDER BY id GROUPS 1 PRECEDING) FROM t ORDER BY id;",
            expression => expression is SqlSelectExpression { Columns.Count: 1 }, [[36m], [81m], [86m]]),
        [SqlClauses.WindowExclude] = Query("SELECT SUM(age) OVER(ORDER BY id ROWS 1 PRECEDING EXCLUDE CURRENT ROW) FROM t ORDER BY id;",
            expression => expression is SqlSelectExpression { Columns.Count: 1 }, [[null], [36m], [45m]]),
        [SqlClauses.WindowNullTreatment] = Query("SELECT LAG(age) IGNORE NULLS OVER(ORDER BY id) FROM t ORDER BY id;",
            expression => expression is SqlSelectExpression { Columns.Count: 1 }, [[null], [36], [45]]),
        [SqlClauses.WindowRange] = Query("SELECT LAST_VALUE(age) OVER(ORDER BY id RANGE 1 PRECEDING) FROM t ORDER BY id;",
            expression => expression is SqlSelectExpression { Columns: var columns } && columns[0].Expression is SqlWindowExpression { Specification.Frame.Mode: SqlWindowFrameMode.Range }, [[36], [45], [41]]),
        [SqlClauses.Having] = Query("SELECT age > 40, COUNT(*), SUM(age) FROM t WHERE age > 35 GROUP BY age > 40 HAVING SUM(age) > 50;",
            expression => expression is SqlSelectExpression { Having: not null }, [[true, 2L, 86m]]),
        [SqlClauses.OrderBy] = new("SELECT id, age AS years FROM ordering_rows ORDER BY years + 1 ASC NULLS LAST, 1 DESC;",
            ["CREATE TABLE ordering_rows (id INT PRIMARY KEY, age INT);",
             "INSERT INTO ordering_rows VALUES (40, 20), (10, NULL), (50, 20), (20, NULL), (30, 10);"],
            expression => expression is SqlSelectExpression { OrderBy.Count: 2 } select && select.OrderBy[0].NullPlacement == SqlNullPlacement.Last,
            async (session, result) =>
            {
                object?[][] expected = [[30, 10], [50, 20], [40, 20], [20, null], [10, null]];
                RequireReordering(await RowsAsync(session, "SELECT id, age FROM ordering_rows;"),
                    [[40, 20], [10, null], [50, 20], [20, null], [30, 10]], expected);
                CheckRows(await ReadRowsAsync(result), expected);
                await ExpectRowsAsync(session, "SELECT id, age FROM ordering_rows ORDER BY age + 1 ASC NULLS LAST, id DESC;", expected);
            }),
        [SqlClauses.Limit] = Query("SELECT id FROM t ORDER BY id LIMIT 2;", expression => expression is SqlSelectExpression { LimitSyntaxKind: SqlLimitSyntaxKind.Limit },
            [[1], [2]]),
        [SqlClauses.Fetch] = Query("SELECT id FROM t ORDER BY id OFFSET 1 ROW FETCH NEXT 2 ROWS ONLY;",
            expression => expression is SqlSelectExpression { LimitSyntaxKind: SqlLimitSyntaxKind.Fetch }, [[2], [3]]),
        [SqlClauses.Top] = Query("SELECT TOP (2) id FROM t ORDER BY id;",
            expression => expression is SqlSelectExpression { LimitSyntaxKind: SqlLimitSyntaxKind.Top }, [[1], [2]]),
        [SqlClauses.Offset] = Query("SELECT id FROM t ORDER BY id OFFSET 1;", expression => expression is SqlSelectExpression { Offset: not null },
            [[2], [3]]),
        [SqlClauses.Case] = Query("SELECT CASE WHEN age > 40 THEN 'senior' ELSE 'junior' END, CASE id WHEN 1 THEN 'first' ELSE 'later' END FROM t ORDER BY id;",
            expression => expression is SqlSelectExpression select && select.Columns.All(column => column.Expression is SqlCaseExpression),
            [["junior", "first"], ["senior", "later"], ["senior", "later"]]),
        [SqlClauses.JsonValue] = new("SELECT JSON_VALUE('2', '$' RETURNING INT), JSON_VALUE('\"hello\"', '$' RETURNING json_domain);",
            ["CREATE DOMAIN json_domain AS JSON;"], expression => expression is SqlSelectExpression,
            async (session, result) =>
            {
                CheckRows(await ReadRowsAsync(result), [[2, null]]);
                var parameterResult = await session.ExecuteAsync(SqlQueryRequest.FromSql(
                    "SELECT JSON_VALUE('{\"a\":1}', $1)", new Dictionary<string, object?> { ["1"] = "$.a" }), CancellationToken.None);
                CheckRows(await ReadRowsAsync(parameterResult), [["1"]]);
            }),
        [SqlClauses.JsonQuery] = Query("SELECT JSON_QUERY('[1,2]', '$[*]' RETURNING TEXT WITH WRAPPER);", expression => expression is SqlSelectExpression, [["[1, 2]"]]),
        [SqlClauses.JsonExists] = Query("SELECT JSON_EXISTS('{}', '$.a'),JSON_EXISTS('null', '$');", expression => expression is SqlSelectExpression, [[false, true]]),
        [SqlClauses.Cast] = new("SELECT CAST('42' AS INT), CAST(age AS TEXT) FROM t ORDER BY id;", _seed,
            expression => expression is SqlSelectExpression select && select.Columns.All(column => column.Expression is SqlCastExpression),
            async (_, result) =>
            {
                var resultSet = result.ShouldBeAssignableTo<DatabaseResultSet>();
                resultSet.Columns[0].Type.ShouldBe(DatabaseType.Int32);
                resultSet.Columns[1].Type.ShouldBe(DatabaseType.String);
                CheckRows(await ReadRowsAsync(resultSet), [[42, "36"], [42, "45"], [42, "41"]]);
            }),
        [SqlClauses.Insert] = new("INSERT INTO t (id, name, age) VALUES (4, 'Barbara', 33);", _seed,
            expression => expression is SqlInsertExpression,
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(1);
                await ExpectRowsAsync(session, "SELECT name, age FROM t WHERE id = 4;", [["Barbara", 33]]);
            }),
        [SqlClauses.OnConflict] = new("INSERT INTO t VALUES (1, 'Ada', 37), (4, 'Barbara', 33) ON CONFLICT (id) DO UPDATE SET age = EXCLUDED.age;", _seed,
            expression => expression is SqlInsertExpression { OnConflict: not null },
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(2);
                await ExpectRowsAsync(session, "SELECT name, age FROM t WHERE id IN (1, 4) ORDER BY id;", [["Ada", 37], ["Barbara", 33]]);
            }),
        [SqlClauses.Values] = new("INSERT INTO t VALUES (4, 'Barbara', 33), (5, 'Edsger', 42);", _seed,
            expression => expression is SqlInsertExpression { Values.Count: 2 },
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(2);
                await ExpectRowsAsync(session, "SELECT name FROM t WHERE id > 3 ORDER BY id;", [["Barbara"], ["Edsger"]]);
            }),
        [SqlClauses.Update] = new("UPDATE t SET age = age + 10 WHERE id = 1;", _seed,
            expression => expression is SqlUpdateExpression,
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(1);
                await ExpectRowsAsync(session, "SELECT age FROM t ORDER BY id;", [[46], [45], [41]]);
            }),
        [SqlClauses.UpdateFrom] = new("UPDATE t SET age=s.age FROM t AS s WHERE t.id=1 AND s.id=2 RETURNING t.age,s.name;", _seed,
            expression => expression is SqlUpdateExpression { From.Count: > 0 },
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(1);
                session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBe(2);
                CheckRows(await ReadRowsAsync(result), [[45, "Grace"]]);
                await ExpectRowsAsync(session, "SELECT age FROM t ORDER BY id;", [[45], [45], [41]]);
            }),
        [SqlClauses.Returning] = new("UPDATE t SET age = age + 1 WHERE id = 1 RETURNING id, age;", _seed,
            expression => expression is SqlUpdateExpression { Returning: not null },
            async (_, result) =>
            {
                result.ShouldBeAssignableTo<DatabaseResultSet>().Columns.Select(column => (column.Name, column.Type))
                    .ShouldBe([("id", DatabaseType.Int32), ("age", DatabaseType.Int32)]);
                result.AffectedCount.ShouldBe(1);
                CheckRows(await ReadRowsAsync(result), [[1, 37]]);
            }),
        [SqlClauses.Delete] = new("DELETE FROM t WHERE id = 2;", _seed,
            expression => expression is SqlDeleteExpression,
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(1);
                await ExpectRowsAsync(session, "SELECT id FROM t ORDER BY id;", [[1], [3]]);
            }),
        [SqlClauses.DeleteUsing] = new("DELETE FROM t USING t AS s WHERE t.id=s.id AND s.id=2 RETURNING t.id,s.name;", _seed,
            expression => expression is SqlDeleteExpression { Using.Count: > 0 },
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(1);
                session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBe(2);
                CheckRows(await ReadRowsAsync(result), [[2, "Grace"]]);
                await ExpectRowsAsync(session, "SELECT id FROM t ORDER BY id;", [[1], [3]]);
            }),
        [SqlClauses.CreateSequence] = new("CREATE SEQUENCE seq START 7;", [],
            expression => expression is SqlCreateSequenceExpression,
            async (session, _) => await ExpectRowsAsync(session, "SELECT nextval('seq');", [[7L]])),
        [SqlClauses.AlterSequence] = new("ALTER SEQUENCE seq RESTART WITH 9;", ["CREATE SEQUENCE seq;"],
            expression => expression is SqlAlterSequenceExpression,
            async (session, _) => await ExpectRowsAsync(session, "SELECT nextval('seq');", [[9L]])),
        [SqlClauses.DropSequence] = new("DROP SEQUENCE seq;", ["CREATE SEQUENCE seq;"],
            expression => expression is SqlDropSequenceExpression,
            async (session, _) => await ExpectRowsAsync(session, "SELECT SEQUENCE_NAME FROM INFORMATION_SCHEMA.SEQUENCES;", [])),
        [SqlClauses.NextValue] = new("SELECT NEXT VALUE FOR seq, (SELECT u.id FROM t u WHERE u.id=t.id), NEXT VALUE FOR seq FROM t ORDER BY id;",
            ["CREATE SEQUENCE seq;", "CREATE TABLE t(id INT);", "INSERT INTO t VALUES (1),(2);"],
            expression => expression is SqlSelectExpression select && select.Columns[0].Expression is SqlNextValueExpression,
            async (session, result) =>
            {
                CheckRows(await ReadRowsAsync(result), [[1L, 1, 1L], [2L, 2, 2L]]);
                var error = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session,
                    "UPDATE t SET id = NEXT VALUE FOR seq RETURNING NEXT VALUE FOR seq;"));
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03076");
                await ExpectRowsAsync(session, "SELECT nextval('seq'), id FROM t ORDER BY id LIMIT 1 OFFSET 1;", [[4L, 2]]);
                await ExpectRowsAsync(session, "SELECT nextval('seq');", [[5L]]);
                foreach (string clauses in new[] { "", " GROUP BY id",
                    " WHERE EXISTS (SELECT 1 FROM t u WHERE u.id=t.id)",
                    " WHERE EXISTS (SELECT 1 FROM t u WHERE u.id=t.id) GROUP BY id" })
                {
                    await ExecuteAsync(session, "ALTER SEQUENCE seq RESTART WITH 1;");
                    await ExpectRowsAsync(session, "SELECT NEXT VALUE FOR seq, NEXT VALUE FOR seq, id FROM t" +
                        clauses + " LIMIT 1 OFFSET 1;", [[2L, 2L, 2]]);
                    await ExpectRowsAsync(session, "SELECT nextval('seq');", [[3L]]);
                }
                foreach (string grouping in new[] { "ROLLUP(id)", "CUBE(id)", "GROUPING SETS ((id), ())" })
                {
                    await ExecuteAsync(session, "ALTER SEQUENCE seq RESTART WITH 1;");
                    await ExpectRowsAsync(session, "SELECT NEXT VALUE FOR seq, NEXT VALUE FOR seq, id, GROUPING(id) FROM t GROUP BY " +
                        grouping + " ORDER BY GROUPING(id), id LIMIT 1 OFFSET 1;", [[2L, 2L, 2, 0]]);
                    await ExpectRowsAsync(session, "SELECT nextval('seq');", [[3L]]);
                }
            }),
        [SqlClauses.AlterIdentity] = new("ALTER TABLE ids ALTER id RESTART WITH 7;", ["CREATE TABLE ids(id SERIAL);"],
            expression => expression is SqlAlterTableExpression { Action: SqlAlterIdentityAction },
            async (session, _) =>
            {
                await ExecuteAsync(session, "ALTER TABLE ids ALTER id TYPE BIGINT;");
                await ExecuteAsync(session, "INSERT INTO ids DEFAULT VALUES;");
                await ExpectRowsAsync(session, "SELECT id FROM ids;", [[7L]]);
            }),
        [SqlClauses.Serial] = new("CREATE TABLE ids(id SERIAL);", [],
            expression => expression is SqlCreateTableExpression create && create.Columns[0].Identity is { IsAlways: false },
            async (session, _) => { await ExecuteAsync(session, "INSERT INTO ids DEFAULT VALUES;"); await ExpectRowsAsync(session, "SELECT id FROM ids;", [[1]]); }),
        [SqlClauses.Overriding] = new("INSERT INTO ids OVERRIDING SYSTEM VALUE VALUES(9);", ["CREATE TABLE ids(id INT GENERATED ALWAYS AS IDENTITY);"],
            expression => expression is SqlInsertExpression { Overriding: SqlIdentityOverride.System },
            async (session, _) =>
            {
                await ExpectRowsAsync(session, "SELECT id FROM ids;", [[9]]);
                var error = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session,
                    "INSERT INTO ids OVERRIDING USER VALUE SELECT DATE '2026-01-01';"));
                error.Diagnostics[0].Code.ShouldBe("CS05013");
                await ExecuteAsync(session, "INSERT INTO ids OVERRIDING USER VALUE VALUES(99);");
                await ExpectRowsAsync(session, "SELECT id FROM ids ORDER BY id;", [[1], [9]]);
            }),
        [SqlClauses.OwnedBy] = new("CREATE SEQUENCE owned OWNED BY ids.id;", ["CREATE TABLE ids(id INT);"],
            expression => expression is SqlCreateSequenceExpression,
            async (session, _) => { await ExecuteAsync(session, "DROP TABLE ids;"); await ExpectRowsAsync(session, "SELECT SEQUENCE_NAME FROM INFORMATION_SCHEMA.SEQUENCES;", []); }),
        [SqlClauses.Identity] = new("CREATE TABLE identities (id BIGINT GENERATED BY DEFAULT AS IDENTITY (START WITH 100 INCREMENT BY 5), label TEXT);", [],
            expression => expression is SqlCreateTableExpression create && create.Columns.Any(column => column.Identity is not null),
            async (session, _) =>
            {
                await ExecuteAsync(session, "INSERT INTO identities (label) VALUES ('a'), ('b');");
                await using var rows = (DatabaseResultSet)await ExecuteAsync(session, "SELECT id FROM identities ORDER BY id;");
                (await ReadRowsAsync(rows)).ShouldBe(new object?[][] { [100L], [105L] });
            }),
        [SqlClauses.CreateTable] = new("CREATE TABLE created (id INT PRIMARY KEY, label NVARCHAR(MAX) DEFAULT 'new', f DOUBLE PRECISION, n NATIONAL CHARACTER(3), stamp TIMESTAMP WITH TIME ZONE);", [],
            expression => expression is SqlCreateTableExpression,
            async (session, _) =>
            {
                await ExecuteAsync(session, "INSERT INTO created (id) VALUES (7);");
                await ExpectRowsAsync(session, "SELECT id, label FROM created;", [[7, "new"]]);
                await ExecuteAsync(session, "UPDATE created SET n = 'ab', f = 1.5;");
                await ExpectRowsAsync(session, "SELECT n, f FROM created;", [["ab ", 1.5d]]);
                await ExpectRowsAsync(session, "SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'created' ORDER BY ORDINAL_POSITION;",
                    [["INTEGER"], ["CHARACTER VARYING"], ["DOUBLE PRECISION"], ["CHARACTER"], ["TIMESTAMP WITH TIME ZONE"]]);
            }),
        [SqlClauses.CreateTableAs] = new("CREATE TABLE copied (key,label) AS SELECT id,name FROM t WITH DATA;", _seed,
            expression => expression is SqlCreateTableAsExpression,
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(3);
                await ExpectRowsAsync(session, "SELECT key, label FROM copied ORDER BY key;", [[1, "Ada"], [2, "Grace"], [3, "Alan"]]);
            }),
        [SqlClauses.AlterTable] = new("ALTER TABLE t ADD COLUMN extra INT NOT NULL DEFAULT 7;", _seed,
            expression => expression is SqlAlterTableExpression { Action: SqlAlterAddColumnAction }, VerifyAlterAsync),
        [SqlClauses.DropTable] = new("DROP TABLE t;", _seed,
            expression => expression is SqlDropTableExpression,
            async (session, _) =>
            {
                session.Database.Catalog.TryGetTable("dbo", "t", out var dropped).ShouldBeFalse();
                dropped.ShouldBeNull();
                (await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "SELECT * FROM t;")))
                    .Message.ShouldContain("does not exist", Case.Sensitive);
                (await ExecuteAsync(session, "DROP TABLE IF EXISTS t;")).Status.ShouldBe(DatabaseResultStatus.Success);
            }),
        [SqlClauses.Truncate] = new("TRUNCATE TABLE ONLY t CONTINUE IDENTITY RESTRICT;", _seed,
            expression => expression is SqlTruncateExpression,
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(0);
                await ExpectRowsAsync(session, "SELECT * FROM t;", []);
                await ExecuteAsync(session, "INSERT INTO t VALUES (9, 'after', 99);");
                await ExpectRowsAsync(session, "SELECT id FROM t;", [[9]]);
            }),
        [SqlClauses.CopyTo] = new("COPY t(name,id) TO STDOUT (FORMAT csv, HEADER);", _seed,
            expression => expression is SqlCopyToExpression { Columns.Count: 2, Options.IsCsv: true },
            static (_, result) => { result.AffectedCount.ShouldBe(3); return Task.CompletedTask; },
            static async (session, statement) =>
            {
                using var output = new MemoryStream();
                long rows = await session.CopyToAsync(statement, output, CancellationToken.None);
                Encoding.UTF8.GetString(output.ToArray()).ShouldBe("name,id\nAda,1\nGrace,2\nAlan,3\n");
                return new SqlQueryResult(DatabaseResultStatus.Success, rows);
            }),
        [SqlClauses.CreateView] = new("CREATE VIEW v AS SELECT id FROM t;", _seed,
            expression => expression is SqlCreateViewExpression,
            async (session, _) => await ExpectRowsAsync(session, "SELECT id FROM v ORDER BY id LIMIT 1;", [[1]])),
        [SqlClauses.DropView] = new("DROP VIEW v;", ["CREATE TABLE t (id INT);", "INSERT INTO t VALUES (1);", "CREATE VIEW v AS SELECT id FROM t;"],
            expression => expression is SqlDropViewExpression,
            async (session, _) =>
            {
                session.Database.Catalog.TryGetView("dbo", "v", out var absentView).ShouldBeFalse();
                await ExpectRowsAsync(session, "SELECT id FROM t;", [[1]]);
            }),
        [SqlClauses.CreateSchema] = new("CREATE SCHEMA sales;", [],
            expression => expression is SqlCreateSchemaExpression,
            async (session, _) =>
            {
                session.Database.Catalog.Namespaces.ShouldContain(schema => schema.Name == "sales");
                await ExecuteAsync(session, "CREATE TABLE sales.orders(id INT);");
                await ExpectRowsAsync(session, "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = 'sales';", [["sales"]]);
            }),
        [SqlClauses.DropSchema] = new("DROP SCHEMA sales CASCADE;", ["CREATE SCHEMA sales;", "CREATE TABLE sales.orders(id INT);"],
            expression => expression is SqlDropSchemaExpression { Cascade: true },
            async (session, _) =>
            {
                session.Database.Catalog.Namespaces.ShouldNotContain(schema => schema.Name == "sales");
                session.Database.Catalog.TryGetTable("sales", "orders", out var droppedTable).ShouldBeFalse();
                await ExecuteAsync(session, "DROP SCHEMA IF EXISTS sales;");
            }),
        [SqlClauses.PartialIndex] = new("CREATE UNIQUE INDEX ix_positive ON t(name) WHERE age > 0;", _seed,
            expression => expression is SqlCreateIndexExpression { Predicate: not null },
            async (session, _) =>
            {
                await ExecuteAsync(session, "INSERT INTO t VALUES(4,'Ada',-1);");
                await ExpectRowsAsync(session, "SELECT id FROM t WHERE name='Ada' ORDER BY id+0;", [[1], [4]]);
                session.LastStatementMetrics!.AccessPath.ShouldBe("scan");
                await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "UPDATE t SET age=1 WHERE id=4;"));
            }),
        [SqlClauses.IndexInclude] = new("CREATE INDEX IF NOT EXISTS ix_payload ON t(age) INCLUDE (name);", _seed,
            expression => expression is SqlCreateIndexExpression { IncludedColumns: ["name"] },
            async (session, _) =>
            {
                await ExecuteAsync(session, "CREATE INDEX IF NOT EXISTS ix_payload ON t(age) INCLUDE (id);");
                await ExpectRowsAsync(session, "SELECT column_name, direction FROM cohesion_schema.indexes WHERE index_name='ix_payload' ORDER BY ordinal_position;",
                    [["age", null], ["name", "INCLUDE"]]);
            }),
        [SqlClauses.IndexKeyOrder] = new("CREATE INDEX ix_order ON t(age DESC,name);", _seed,
            expression => expression is SqlCreateIndexExpression create && create.KeyOrders[0] == SqlIndexKeyOrder.DescendingNullsLast &&
                create.KeyOrders[1] == SqlIndexKeyOrder.AscendingNullsFirst,
            async (session, _) =>
            {
                await ExpectRowsAsync(session, "SELECT id FROM t WHERE age=36 ORDER BY name;", [[1]]);
                session.LastStatementMetrics!.AccessPath.ShouldBe("ordered:ix_order:forward");
                session.LastStatementMetrics.PeakOrderedRows.ShouldBe(0);
                await ExpectRowsAsync(session, "SELECT id FROM t WHERE age=36 ORDER BY name DESC NULLS LAST LIMIT 1;", [[1]]);
                session.LastStatementMetrics!.AccessPath.ShouldBe("ordered:ix_order:backward");
                session.LastStatementMetrics.PeakOrderedRows.ShouldBe(0);
                await ExpectRowsAsync(session, "SELECT id FROM t ORDER BY id LIMIT 2;", [[1], [2]]);
                session.LastStatementMetrics!.RecordsExamined.ShouldBe(2);
                session.LastStatementMetrics.PeakOrderedRows.ShouldBe(0);
                await ExecuteAsync(session, "CREATE INDEX ix_age_default ON t(age);");
                await ExpectRowsAsync(session, "SELECT id FROM t WHERE age>35 ORDER BY age LIMIT 2;", [[1], [3]]);
                session.LastStatementMetrics!.PeakOrderedRows.ShouldBe(0);
            }),
        [SqlClauses.CreateIndex] = new("CREATE UNIQUE INDEX ix_name ON t(name);", _seed,
            expression => expression is SqlCreateIndexExpression { IsUnique: true },
            async (session, _) =>
            {
                var catalog = session.Database.Catalog;
                catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
                catalog.GetIndexes(table!.ObjectId).ShouldContain(index => index.Name == "ix_name" && index.IsUnique);
                await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "INSERT INTO t VALUES (4, 'Ada', 1);"));
                await ExpectRowsAsync(session, "SELECT id FROM t WHERE name = 'Ada';", [[1]]);
            }),
        [SqlClauses.DropIndex] = new("DROP INDEX ix_age ON t;", [.. _seed, "CREATE INDEX ix_age ON t(age);"],
            expression => expression is SqlDropIndexExpression,
            async (session, _) =>
            {
                var catalog = session.Database.Catalog;
                catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
                catalog.GetIndexes(table!.ObjectId).ShouldNotContain(index => index.Name == "ix_age");
                await ExpectRowsAsync(session, "SELECT id FROM t WHERE age = 36;", [[1]]);
                (await ExecuteAsync(session, "DROP INDEX IF EXISTS ix_age ON t;")).Status.ShouldBe(DatabaseResultStatus.Success);
            }),
        [SqlClauses.Constraint] = new("CREATE TABLE c (code INT, CONSTRAINT uq_code UNIQUE(code));", [],
            expression => expression is SqlCreateTableExpression create && create.Constraints.Any(constraint => constraint.Name == "uq_code"), VerifyUniqueAsync),
        [SqlClauses.UniqueConstraint] = new("CREATE TABLE c (code INT UNIQUE);", [],
            expression => HasConstraint(expression, SqlConstraintKind.Unique), VerifyUniqueAsync),
        [SqlClauses.Check] = new("CREATE TABLE c (code INT CHECK(code > 0));", [],
            expression => HasConstraint(expression, SqlConstraintKind.Check),
            async (session, _) =>
            {
                await ExecuteAsync(session, "INSERT INTO c VALUES (1), (NULL);");
                var error = await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "INSERT INTO c VALUES (0);"));
                error.ConstraintKind.ShouldBe("CHECK");
                await ExpectRowsAsync(session, "SELECT COUNT(*) FROM c;", [[2L]]);
            }),
        [SqlClauses.ForeignKey] = ForeignKeyCase("CREATE TABLE c (pid INT, CONSTRAINT fk_parent FOREIGN KEY(pid) REFERENCES t(id));", SqlReferentialAction.NoAction, VerifyReferenceAsync),
        [SqlClauses.OnUpdate] = new("CREATE TABLE c (pid INT REFERENCES t(id) ON UPDATE CASCADE);", _seed,
            expression => expression is SqlCreateTableExpression create && create.Constraints.Single().OnUpdate == SqlReferentialAction.Cascade,
            async (session, _) =>
            {
                await ExecuteAsync(session, "INSERT INTO c VALUES (1);");
                await ExecuteAsync(session, "UPDATE t SET id=9 WHERE id=1;");
                await ExpectRowsAsync(session, "SELECT pid FROM c;", [[9]]);
                await ExpectRowsAsync(session, "SELECT UPDATE_RULE FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS;", [["CASCADE"]]);
                await ExecuteAsync(session, "TRUNCATE t,c;");
                await ExecuteAsync(session, "INSERT INTO t VALUES(1,'replacement',1);");
                await ExecuteAsync(session, "INSERT INTO c VALUES(1);");
                await ExecuteAsync(session, "UPDATE t SET id=2;");
                await ExpectRowsAsync(session, "SELECT pid FROM c;", [[2]]);
                await ExecuteAsync(session, "CREATE TABLE p_image(id TEXT COLLATE case_insensitive PRIMARY KEY);");
                await ExecuteAsync(session, "CREATE TABLE c_image(pid TEXT COLLATE case_insensitive REFERENCES p_image(id) ON UPDATE CASCADE);");
                await ExecuteAsync(session, "INSERT INTO p_image VALUES('Ada');");
                await ExecuteAsync(session, "INSERT INTO c_image VALUES('Ada');");
                await ExecuteAsync(session, "UPDATE p_image SET id='ADA';");
                await ExpectRowsAsync(session, "SELECT id FROM p_image;", [["ADA"]]);
                await ExpectRowsAsync(session, "SELECT pid FROM c_image;", [["ADA"]]);
                await ExecuteAsync(session, "CREATE TABLE self_update(id INT PRIMARY KEY,pid INT REFERENCES self_update(id) ON UPDATE CASCADE);");
                await ExecuteAsync(session, "INSERT INTO self_update VALUES(1,NULL),(2,1);");
                await ExpectRowsAsync(session, "UPDATE self_update SET id=id+10,pid=pid RETURNING id,pid;", [[11, null], [12, 1]]);
                await ExpectRowsAsync(session, "SELECT id,pid FROM self_update ORDER BY id;", [[11, null], [12, 11]]);
                string[] actions = ["SET NULL", "SET DEFAULT", "RESTRICT", "NO ACTION"];
                for (int index = 0; index < actions.Length; index++)
                {
                    string parent = "update_rule_p_" + index, child = "update_rule_c_" + index;
                    await ExecuteAsync(session, $"CREATE TABLE {parent}(id INT PRIMARY KEY);");
                    await ExecuteAsync(session, $"INSERT INTO {parent} VALUES(1),(2);");
                    await ExecuteAsync(session, $"CREATE TABLE {child}(pid INT DEFAULT 2 REFERENCES {parent}(id) ON UPDATE {actions[index]});");
                    await ExecuteAsync(session, $"INSERT INTO {child} VALUES(1);");
                    if (index < 2)
                    {
                        await ExecuteAsync(session, $"UPDATE {parent} SET id=9 WHERE id=1;");
                        await ExpectRowsAsync(session, $"SELECT pid FROM {child};", index == 0 ? [[null]] : [[2]]);
                    }
                    else if (index == 2)
                    {
                        var restrict = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, $"UPDATE {parent} SET id=3-id;"));
                        restrict.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03039");
                    }
                    else
                    {
                        await ExecuteAsync(session, $"UPDATE {parent} SET id=3-id;");
                        await ExpectRowsAsync(session, $"SELECT pid FROM {child};", [[1]]);
                    }
                }
            }),
        [SqlClauses.References] = ForeignKeyCase("CREATE TABLE c (pid INT REFERENCES t(id));", SqlReferentialAction.NoAction, VerifyReferenceAsync),
        [SqlClauses.Cascade] = ForeignKeyCase("CREATE TABLE c (pid INT REFERENCES t(id) ON DELETE CASCADE);", SqlReferentialAction.Cascade,
            async (session, result) =>
            {
                await VerifyReferenceAsync(session, result);
                await ExecuteAsync(session, "DELETE FROM t WHERE id = 1;");
                await ExpectRowsAsync(session, "SELECT COUNT(*) FROM c WHERE pid = 1;", [[0L]]);
                await ExpectRowsAsync(session, "SELECT pid FROM c;", [[null]]);
                await ExpectRowsAsync(session, "SELECT COUNT(*) FROM t;", [[2L]]);
            }),
        [SqlClauses.Restrict] = ForeignKeyCase("CREATE TABLE c (pid INT REFERENCES t(id) ON DELETE RESTRICT);", SqlReferentialAction.Restrict,
            async (session, result) =>
            {
                await VerifyReferenceAsync(session, result);
                var error = await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "DELETE FROM t WHERE id = 1;"));
                error.ConstraintKind.ShouldBe("FOREIGN KEY");
                await ExpectRowsAsync(session, "SELECT pid FROM c WHERE pid = 1;", [[1]]);
                await ExpectRowsAsync(session, "SELECT id FROM t WHERE id = 1;", [[1]]);
            }),
        [SqlClauses.SetNull] = ForeignKeyCase("CREATE TABLE c (pid INT REFERENCES t(id) ON DELETE SET NULL);", SqlReferentialAction.SetNull,
            async (session, result) =>
            {
                await VerifyReferenceAsync(session, result);
                await ExecuteAsync(session, "DELETE FROM t WHERE id = 1;");
                await ExpectRowsAsync(session, "SELECT COUNT(*) FROM c WHERE pid IS NULL;", [[2L]]);
            }),
        [SqlClauses.SetDefault] = ForeignKeyCase("CREATE TABLE c (pid INT DEFAULT 2 REFERENCES t(id) ON DELETE SET DEFAULT);", SqlReferentialAction.SetDefault,
            async (session, result) =>
            {
                await VerifyReferenceAsync(session, result);
                await ExecuteAsync(session, "DELETE FROM t WHERE id = 1;");
                await ExpectRowsAsync(session, "SELECT pid FROM c WHERE pid IS NOT NULL;", [[2]]);
            }),
        [SqlClauses.NoAction] = ForeignKeyCase("CREATE TABLE c (pid INT REFERENCES t(id) ON DELETE NO ACTION);", SqlReferentialAction.NoAction,
            async (session, result) =>
            {
                await VerifyReferenceAsync(session, result);
                await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "DELETE FROM t WHERE id = 1;"));
                await ExpectRowsAsync(session, "SELECT pid FROM c WHERE pid = 1;", [[1]]);
            }),
        [SqlClauses.DeferrableForeignKey] = new("CREATE TABLE c (pid INT REFERENCES t(id) DEFERRABLE INITIALLY DEFERRED);", _seed,
            expression => expression is SqlCreateTableExpression create && create.Constraints.Single().InitiallyDeferred,
            async (session, _) =>
            {
                await ExecuteAsync(session, "BEGIN;");
                await ExecuteAsync(session, "INSERT INTO c VALUES(4);");
                await ExecuteAsync(session, "INSERT INTO t VALUES(4, 'parent', 40);");
                await ExecuteAsync(session, "COMMIT;");
                await ExpectRowsAsync(session, "SELECT pid FROM c;", [[4]]);
            }),
        [SqlClauses.SetConstraints] = new("SET CONSTRAINTS fk DEFERRED;",
            [.. _seed, "CREATE TABLE c (pid INT CONSTRAINT fk REFERENCES t(id) DEFERRABLE);", "BEGIN;"],
            expression => expression is SqlTransactionExpression { CommandType: SqlQueryCommandType.SetConstraints, DeferConstraints: true },
            async (session, _) =>
            {
                await ExecuteAsync(session, "INSERT INTO c VALUES(4);");
                await ExecuteAsync(session, "INSERT INTO t VALUES(4, 'parent', 40);");
                await ExecuteAsync(session, "SET CONSTRAINTS fk IMMEDIATE;");
                await ExecuteAsync(session, "COMMIT;");
                await ExpectRowsAsync(session, "SELECT pid FROM c;", [[4]]);
            }),
        [SqlClauses.Begin] = new("BEGIN;", _seed,
            expression => expression is SqlTransactionExpression { CommandType: SqlQueryCommandType.Begin }, VerifyBeginAsync),
        [SqlClauses.IsolationLevel] = new("BEGIN ISOLATION LEVEL READ COMMITTED;", _seed,
            expression => expression is SqlTransactionExpression { IsolationLevels.Count: 1 },
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(0);
                session.CurrentTransaction.ShouldNotBeNull().IsolationLevel.ShouldBe(IsolationLevel.ReadCommitted);
                await ExecuteAsync(session, "ROLLBACK;");
            }),
        [SqlClauses.SetTransaction] = new("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ;", [.. _seed, "BEGIN ISOLATION LEVEL READ COMMITTED;"],
            expression => expression is SqlTransactionExpression { CommandType: SqlQueryCommandType.SetTransaction },
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(0);
                session.CurrentTransaction.ShouldNotBeNull().IsolationLevel.ShouldBe(IsolationLevel.Snapshot);
                await ExecuteAsync(session, "COMMIT;");
            }),
        [SqlClauses.DiscardAll] = new("DISCARD ALL;", ["CREATE SEQUENCE seq;", "SELECT nextval('seq');"],
            expression => expression is SqlTransactionExpression { CommandType: SqlQueryCommandType.Discard },
            async (session, result) =>
            {
                result.AffectedCount.ShouldBe(0);
                var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                    await session.ExecuteAsync("SELECT currval('seq')", cancellationToken: CancellationToken.None));
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04068");
            }),
        [SqlClauses.Commit] = new("COMMIT;", [.. _seed, "BEGIN;", "INSERT INTO t VALUES (4, 'new', 1);"],
            expression => expression is SqlTransactionExpression { CommandType: SqlQueryCommandType.Commit },
            async (session, _) =>
            {
                session.CurrentTransaction.ShouldBeNull();
                await using var observer = await session.Database.CreateSessionAsync();
                await ExpectRowsAsync(observer, "SELECT id FROM t WHERE id = 4;", [[4]]);
            }),
        [SqlClauses.Savepoint] = new("SAVEPOINT scope;", [.. _seed, "BEGIN;"],
            expression => expression is SqlTransactionExpression { CommandType: SqlQueryCommandType.Savepoint },
            async (session, _) => { await ExecuteAsync(session, "ROLLBACK TO scope;"); await ExecuteAsync(session, "COMMIT;"); }),
        [SqlClauses.ReleaseSavepoint] = new("RELEASE scope;", [.. _seed, "BEGIN;", "SAVEPOINT scope;", "INSERT INTO t VALUES (4, 'new', 1);"],
            expression => expression is SqlTransactionExpression { CommandType: SqlQueryCommandType.ReleaseSavepoint },
            async (session, _) => { await ExecuteAsync(session, "COMMIT;"); await ExpectRowsAsync(session, "SELECT id FROM t ORDER BY id;", [[1], [2], [3], [4]]); }),
        [SqlClauses.RollbackToSavepoint] = new("ROLLBACK TO scope;", [.. _seed, "BEGIN;", "SAVEPOINT scope;", "INSERT INTO t VALUES (4, 'new', 1);"],
            expression => expression is SqlTransactionExpression { CommandType: SqlQueryCommandType.RollbackToSavepoint },
            async (session, _) => { await ExecuteAsync(session, "COMMIT;"); await ExpectRowsAsync(session, "SELECT id FROM t ORDER BY id;", [[1], [2], [3]]); }),
        [SqlClauses.Rollback] = new("ROLLBACK;", [.. _seed, "BEGIN;", "INSERT INTO t VALUES (4, 'new', 1);", "DELETE FROM t WHERE id = 2;"],
            expression => expression is SqlTransactionExpression { CommandType: SqlQueryCommandType.Rollback },
            async (session, _) =>
            {
                session.CurrentTransaction.ShouldBeNull();
                await using var observer = await session.Database.CreateSessionAsync();
                await ExpectRowsAsync(observer, "SELECT id FROM t ORDER BY id;", [[1], [2], [3]]);
            }),
        [SqlClauses.Transaction] = new("BEGIN TRANSACTION;", _seed,
            expression => expression is SqlTransactionExpression { CommandType: SqlQueryCommandType.Begin } && expression.Text!.Contains("TRANSACTION", StringComparison.Ordinal),
            async (session, _) =>
            {
                session.CurrentTransaction.ShouldNotBeNull().State.ShouldBe(TransactionState.Active);
                await ExecuteAsync(session, "INSERT INTO t VALUES (4, 'new', 1);");
                await ExecuteAsync(session, "COMMIT TRANSACTION;");
                await ExecuteAsync(session, "BEGIN TRANSACTION;");
                await ExecuteAsync(session, "DELETE FROM t WHERE id = 4;");
                await ExecuteAsync(session, "ROLLBACK TRANSACTION;");
                session.CurrentTransaction.ShouldBeNull();
                await ExpectRowsAsync(session, "SELECT id FROM t WHERE id = 4;", [[4]]);
                await using var observer = await session.Database.CreateSessionAsync();
                await ExecuteAsync(session, "START TRANSACTION;");
                await ExecuteAsync(session, "INSERT INTO t VALUES (5, 'start', 2);");
                await ExpectRowsAsync(observer, "SELECT id FROM t WHERE id = 5;", []);
                await ExecuteAsync(session, "END;");
                await ExpectRowsAsync(observer, "SELECT id FROM t WHERE id = 5;", [[5]]);
                await ExecuteAsync(session, "BEGIN WORK;");
                await ExecuteAsync(session, "UPDATE t SET name = 'changed' WHERE id = 5;");
                await ExecuteAsync(session, "DELETE FROM t WHERE id = 4;");
                await ExecuteAsync(session, "INSERT INTO t VALUES (6, 'rolled back', 3);");
                await ExecuteAsync(session, "ROLLBACK WORK;");
                session.CurrentTransaction.ShouldBeNull();
                await ExpectRowsAsync(observer, "SELECT id, name FROM t WHERE id >= 4 ORDER BY id;", [[4, "new"], [5, "start"]]);
            }),
    };

    private static ExecutionCase Query(string statement, Func<SqlQueryExpression, bool> containsClause, object?[][] expected)
        => new(statement, _seed, containsClause, async (_, result) => CheckRows(await ReadRowsAsync(result), expected));

    private static ExecutionCase ForeignKeyCase(string statement, SqlReferentialAction action, Func<SqlDatabaseSession, DatabaseResult, Task> verify)
        => new(statement, _seed, expression => expression is SqlCreateTableExpression create &&
            create.Constraints.Any(constraint => constraint.Kind == SqlConstraintKind.ForeignKey && constraint.ReferencedTable is not null && constraint.OnDelete == action), verify);

    private static bool HasConstraint(SqlQueryExpression expression, SqlConstraintKind kind)
        => expression is SqlCreateTableExpression create && create.Constraints.Any(constraint => constraint.Kind == kind);

    private static async Task VerifyAlterAsync(SqlDatabaseSession session, DatabaseResult result)
    {
        result.Status.ShouldBe(DatabaseResultStatus.Success);
        await ExpectRowsAsync(session, "SELECT id, name, age, extra FROM t ORDER BY id;",
            [[1, "Ada", 36, 7], [2, "Grace", 45, 7], [3, "Alan", 41, 7]]);
        await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN nullable_extra INT;");
        await ExpectRowsAsync(session, "SELECT nullable_extra FROM t ORDER BY id;", [[null], [null], [null]]);
        await ExecuteAsync(session, "ALTER TABLE t DROP COLUMN nullable_extra;");
        await ExecuteAsync(session, "INSERT INTO t (id, name, age) VALUES (4, 'new', 1);");
        await ExpectRowsAsync(session, "SELECT id, name, age, extra FROM t WHERE id = 4;", [[4, "new", 1, 7]]);
        await ExecuteAsync(session, "ALTER TABLE t ADD CONSTRAINT positive CHECK(extra > 0);");
        (await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "UPDATE t SET extra = 0 WHERE id = 1;")))
            .ConstraintKind.ShouldBe("CHECK");
        await ExecuteAsync(session, "ALTER TABLE t DROP CONSTRAINT positive;");
        await ExecuteAsync(session, "UPDATE t SET extra = 0 WHERE id = 1;");
        await ExpectRowsAsync(session, "SELECT extra FROM t WHERE id = 1;", [[0]]);
        await ExecuteAsync(session, "ALTER TABLE t DROP COLUMN extra;");
        await ExpectRowsAsync(session, "SELECT * FROM t WHERE id = 1;", [[1, "Ada", 36]]);
    }

    private static async Task VerifyUniqueAsync(SqlDatabaseSession session, DatabaseResult result)
    {
        result.Status.ShouldBe(DatabaseResultStatus.Success);
        await ExecuteAsync(session, "INSERT INTO c VALUES (1), (NULL);");
        (await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "INSERT INTO c VALUES (1);")))
            .ConstraintKind.ShouldBe("UNIQUE");
        // This dialect's unique index treats NULL as a key, so a second NULL is also a duplicate.
        (await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "INSERT INTO c VALUES (NULL);")))
            .ConstraintKind.ShouldBe("UNIQUE");
        await ExpectRowsAsync(session, "SELECT COUNT(*) FROM c;", [[2L]]);
    }

    private static async Task VerifyReferenceAsync(SqlDatabaseSession session, DatabaseResult result)
    {
        result.Status.ShouldBe(DatabaseResultStatus.Success);
        await ExecuteAsync(session, "INSERT INTO c VALUES (1), (NULL);");
        (await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "INSERT INTO c VALUES (99);")))
            .ConstraintKind.ShouldBe("FOREIGN KEY");
        (await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "UPDATE t SET id = 99 WHERE id = 1;")))
            .ConstraintKind.ShouldBe("FOREIGN KEY");
        await ExpectRowsAsync(session, "SELECT COUNT(*) FROM c;", [[2L]]);
    }

    private static async Task VerifyBeginAsync(SqlDatabaseSession session, DatabaseResult result)
    {
        result.Status.ShouldBe(DatabaseResultStatus.Success);
        session.CurrentTransaction.ShouldNotBeNull().State.ShouldBe(TransactionState.Active);
        await ExecuteAsync(session, "INSERT INTO t VALUES (4, 'new', 1);");
        await using var observer = await session.Database.CreateSessionAsync();
        await ExpectRowsAsync(observer, "SELECT COUNT(*) FROM t;", [[3L]]);
        await ExpectRowsAsync(session, "SELECT COUNT(*) FROM t;", [[4L]]);
        await ExecuteAsync(session, "ROLLBACK;");
        await ExpectRowsAsync(observer, "SELECT COUNT(*) FROM t;", [[3L]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Index INCLUDE binds live, distinct non-key columns")]
    [InlineData("k", "CS03086")]
    [InlineData("v,V", "CS03086")]
    [InlineData("absent", "CS01015")]
    public async Task ExecuteAsync_InvalidIncludedColumn_ShouldRefuseBeforeBuilding(string columns, string code)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("include-admission", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(k INT, v TEXT)");
        await ExecuteAsync(session, "CREATE INDEX existing ON t(k)");

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "CREATE INDEX ix ON t(k) INCLUDE (" + columns + ")"));
        var guarded = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "CREATE INDEX IF NOT EXISTS existing ON t(k) INCLUDE (" + columns + ")"));

        // Assert
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == code);
        guarded.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == code);
        await ExpectRowsAsync(session, "SELECT column_name FROM cohesion_schema.indexes WHERE index_name='ix'", []);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Index INCLUDE admits up to 32 key and payload columns together")]
    public async Task ExecuteAsync_IncludeColumnLimit_ShouldCountKeysAndIncludedColumns()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("include-width", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string[] names = Enumerable.Range(1, 33).Select(i => "c" + i).ToArray();
        await ExecuteAsync(session, "CREATE TABLE t(" + string.Join(", ", names.Select(column => column + " INT")) + ")");

        // Act
        await ExecuteAsync(session, "CREATE INDEX ix ON t(c1) INCLUDE (" + string.Join(", ", names.Skip(1).Take(31)) + ")");
        await ExecuteAsync(session, "CREATE INDEX keys_only ON t(" + string.Join(", ", names) + ")");
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session,
            "CREATE INDEX too_wide ON t(c1, c2) INCLUDE (" + string.Join(", ", names.Skip(2)) + ")"));

        // Assert
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03086");
        await ExpectRowsAsync(session, "SELECT COUNT(*) FROM cohesion_schema.indexes WHERE index_name='ix'", [[32L]]);
    }

    private static Task<DatabaseResult> ExecuteAsync(SqlDatabaseSession session, string statement)
        => session.ExecuteAsync(statement, cancellationToken: CancellationToken.None).AsTask();

    private static async Task ExpectRowsAsync(SqlDatabaseSession session, string statement, object?[][] expected)
        => CheckRows(await RowsAsync(session, statement), expected);

    /// <summary>Prevents correct-order expectations from passing when the executor merely preserves input order.</summary>
    private static void RequireReordering(List<object?[]> scanned, object?[][] inserted, object?[][] expected)
    {
        static bool SameRows(IEnumerable<object?[]> left, IEnumerable<object?[]> right)
            => left.Count() == right.Count() && left.Zip(right).All(pair => pair.First.SequenceEqual(pair.Second));

        SameRows(expected, scanned).ShouldBeFalse("The expected order must differ from the observed storage scan order.");
        SameRows(expected, inserted).ShouldBeFalse("The expected order must differ from insertion order.");
    }

    private static void CheckRows(List<object?[]> actual, object?[][] expected)
    {
        actual.Count.ShouldBe(expected.Length);
        for (int i = 0; i < expected.Length; i++) { actual[i].ShouldBe(expected[i]); }
    }

    private static async Task<List<object?[]>> RowsAsync(SqlDatabaseSession session, string statement)
        => await ReadRowsAsync(await ExecuteAsync(session, statement));

    private static async Task<List<object?[]>> ReadRowsAsync(DatabaseResult databaseResult)
    {
        await using var result = databaseResult.ShouldBeAssignableTo<DatabaseResultSet>();
        result.Status.ShouldBe(DatabaseResultStatus.Success);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            var values = new object?[row.FieldCount];
            for (int i = 0; i < row.FieldCount; i++)
            {
                values[i] = row.GetValue(i);
            }
            rows.Add(values);
        }
        return rows;
    }

    private sealed record ExecutionCase(
        string Statement,
        string[] Setup,
        Func<SqlQueryExpression, bool> ContainsClause,
        Func<SqlDatabaseSession, DatabaseResult, Task> Verify,
        Func<SqlDatabaseSession, string, Task<DatabaseResult>>? Execute = null);
}
