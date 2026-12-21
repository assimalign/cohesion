using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlCollationConflictTests
{
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Collation: consumers refuse conflicting declared inputs in either order")]
    [InlineData("SELECT 1 FROM a, b WHERE {0}.n = {1}.n")]
    [InlineData("SELECT {0}.n <> {1}.n FROM a, b")]
    [InlineData("SELECT {0}.n < {1}.n FROM a, b")]
    [InlineData("SELECT {0}.n IS DISTINCT FROM {1}.n FROM a, b")]
    [InlineData("SELECT {0}.n IN ({1}.n, 'y') FROM a, b")]
    [InlineData("SELECT {0}.n LIKE {1}.n FROM a, b")]
    [InlineData("SELECT {0}.n ILIKE {1}.n FROM a, b")]
    [InlineData("SELECT {0}.n SIMILAR TO {1}.n FROM a, b")]
    [InlineData("SELECT {0}.n ~ {1}.n FROM a, b")]
    [InlineData("SELECT regexp_like({0}.n, {1}.n) FROM a, b")]
    [InlineData("SELECT {0}.n BETWEEN {1}.n AND 'z' FROM a, b")]
    [InlineData("SELECT {0}.n BETWEEN 'a' AND {1}.n FROM a, b")]
    [InlineData("SELECT CASE {0}.n WHEN {1}.n THEN 1 END FROM a, b")]
    [InlineData("SELECT NULLIF({0}.n, {1}.n) FROM a, b")]
    [InlineData("SELECT COALESCE({0}.n, {1}.n) = 'x' FROM a, b")]
    [InlineData("SELECT GREATEST({0}.n, {1}.n) FROM a, b")]
    [InlineData("SELECT LEAST({0}.n, {1}.n) FROM a, b")]
    [InlineData("SELECT 1 FROM a, b ORDER BY {0}.n || {1}.n")]
    [InlineData("SELECT {0}.n || {1}.n AS label FROM a, b ORDER BY label")]
    [InlineData("SELECT COUNT(*) FROM a, b GROUP BY {0}.n || {1}.n")]
    [InlineData("SELECT COUNT(*) FROM a, b GROUP BY GROUPING SETS (({0}.n || {1}.n), ())")]
    [InlineData("SELECT STRING_AGG({0}.n, ',' ORDER BY {0}.n || {1}.n) FROM a, b")]
    [InlineData("SELECT 1 FROM a,b ORDER BY COALESCE({0}.n, {1}.n, {0}.n)")]
    [InlineData("SELECT {0}.n || {1}.n FROM a,b ORDER BY 1")]
    [InlineData("SELECT LOWER({0}.n || {1}.n) = 'xx' FROM a, b")]
    [InlineData("SELECT DISTINCT CASE WHEN TRUE THEN {0}.n ELSE {1}.n END FROM a, b")]
    [InlineData("SELECT DISTINCT ON ({0}.n || {1}.n) 1 FROM a, b")]
    [InlineData("SELECT COUNT(DISTINCT {0}.n || {1}.n) FROM a, b")]
    [InlineData("SELECT MIN({0}.n || {1}.n) FROM a, b")]
    [InlineData("SELECT MAX(COALESCE({0}.n, {1}.n)) OVER () FROM a, b")]
    [InlineData("SELECT ROW_NUMBER() OVER (PARTITION BY {0}.n || {1}.n) FROM a, b")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY {0}.n || {1}.n) FROM a, b")]
    [InlineData("SELECT n FROM {0} UNION SELECT n FROM {1}")]
    [InlineData("SELECT n FROM {0} INTERSECT ALL SELECT n FROM {1}")]
    [InlineData("SELECT n FROM {0} EXCEPT SELECT n FROM {1}")]
    [InlineData("SELECT n FROM {0} UNION ALL SELECT n FROM {1} ORDER BY 1")]
    [InlineData("SELECT n FROM {0} UNION ALL SELECT n FROM {1} ORDER BY n")]
    [InlineData("SELECT n FROM {0} UNION ALL SELECT n FROM {1} UNION SELECT 'x'")]
    [InlineData("SELECT * FROM {0} JOIN {1} USING (n)")]
    [InlineData("SELECT * FROM {0} NATURAL JOIN {1}")]
    [InlineData("SELECT * FROM {0} JOIN {1} ON {0}.n = {1}.n")]
    [InlineData("SELECT n FROM {0} WHERE EXISTS (SELECT 1 FROM {1} WHERE {0}.n = {1}.n)")]
    [InlineData("SELECT n = (SELECT n FROM {1}) FROM {0}")]
    [InlineData("SELECT n = ANY (SELECT n FROM {1}) FROM {0}")]
    [InlineData("SELECT n IN (SELECT n FROM {1}) FROM {0}")]
    [InlineData("SELECT n NOT IN (SELECT n FROM {1} WHERE FALSE) FROM {0}")]
    [InlineData("SELECT n = ALL (SELECT n FROM {1} WHERE FALSE) FROM {0}")]
    [InlineData("SELECT {0}.n = ANY (ARRAY[{1}.n]) FROM a, b")]
    [InlineData("SELECT ARRAY_POSITION(ARRAY[{0}.n], {1}.n) FROM a, b")]
    [InlineData("SELECT ARRAY[{0}.n] @> ARRAY[{1}.n] FROM a, b")]
    [InlineData("SELECT ARRAY[{0}.n] && ARRAY[{1}.n] FROM a, b")]
    [InlineData("SELECT 'xx' = (SELECT {0}.n || {1}.n FROM a, b)")]
    [InlineData("SELECT s.n = {1}.n FROM (SELECT n FROM {0}) s, {1}")]
    [InlineData("WITH s AS (SELECT n FROM {0}) SELECT s.n = {1}.n FROM s, {1}")]
    public async Task Compare_ConflictingColumns_ShouldRefuseBothOrders(string template)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SetupAsync(session);

        // Act / Assert
        await RefuseAsync(session, string.Format(template, "a", "b"));
        await RefuseAsync(session, string.Format(template, "b", "a"));
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Collation: conflicts name both collations and locate the second operand")]
    [InlineData("a.n", "b.n", "CS02101")]
    [InlineData("b.n", "a.n", "CS02101")]
    [InlineData("a.n COLLATE binary", "b.n COLLATE case_insensitive", "CS02100")]
    [InlineData("b.n COLLATE case_insensitive", "a.n COLLATE binary", "CS02100")]
    public async Task Compare_MismatchedOperands_ShouldLocateSecondOperand(string left, string right, string code)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SetupAsync(session);
        string sql = $"SELECT 1 FROM a, b WHERE FALSE AND {left} = {right}";

        // Act
        var error = await RefuseAsync(session, sql, code);

        // Assert
        sql[error.Start!.Value..error.End!.Value].ShouldBe(right);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Collation: projections, stronger candidates and independent comparisons remain valid")]
    [InlineData("a", "b", "X", "x")]
    [InlineData("b", "a", "x", "X")]
    public async Task Project_MixedColumns_ShouldDeferUntilCompared(string first, string second, string x, string y)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SetupAsync(session);
        await ExecuteAsync(session, "CREATE TABLE d (n TEXT)");
        await ExecuteAsync(session, "INSERT INTO d VALUES ('X')");
        string left = first + ".n";
        string right = second + ".n";
        string pair = $"{left} || {right}";

        // Act / Assert
        (await RowsAsync(session, $"SELECT {left}, {right}, {pair}, CASE WHEN TRUE THEN {left} ELSE {right} END, " +
            $"COALESCE({left}, {right}), ({pair}) IS NULL FROM a, b"))
            .ShouldHaveSingleItem().ShouldBe([x, y, x + y, x, x, false]);
        var appended = await RowsAsync(session, $"SELECT n FROM {first} UNION ALL SELECT n FROM {second}");
        appended.Count.ShouldBe(2);
        appended[0][0].ShouldBe(x);
        appended[1][0].ShouldBe(y);
        (await RowsAsync(session, $"SELECT 1 AS id, n FROM {first} UNION ALL SELECT 2, n FROM {second} ORDER BY 1"))
            .Count.ShouldBe(2);
        (await RowsAsync(session, $"SELECT {left} = {right} COLLATE case_insensitive, {left} COLLATE binary = {right}, " +
            $"{left} COLLATE case_insensitive = {right} COLLATE case_insensitive, " +
            $"({pair}) COLLATE case_insensitive = 'xx', 'xx' COLLATE binary = ({pair}), " +
            $"d.n BETWEEN {left} AND {right}, LOWER(d.n) BETWEEN {left} AND {right}, d.n = b.n, b.n = d.n, " +
            $"({left} = 'x') = ({right} = 'x'), LENGTH({left}) = LENGTH({right}) FROM a, b, d"))
            .ShouldHaveSingleItem().ShouldBe([true, false, true, true, false, true, first == "a", true, true, false, true]);
        (await RowsAsync(session, $"SELECT COUNT({pair}) FROM a, b")).ShouldHaveSingleItem()[0].ShouldBe(1L);
        (await RowsAsync(session, $"SELECT DISTINCT ({pair}) COLLATE case_insensitive FROM a, b"))
            .ShouldHaveSingleItem()[0].ShouldBe(x + y);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Collation: explicit peers must agree even in value expressions")]
    [InlineData("SELECT {0} || {1}")]
    [InlineData("SELECT COALESCE({0}, {1})")]
    [InlineData("SELECT CASE WHEN TRUE THEN {0} ELSE {1} END")]
    [InlineData("SELECT {0} UNION ALL SELECT {1}")]
    public async Task Project_ConflictingClauses_ShouldRejectBothOrders(string template)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string x = "'X' COLLATE binary";
        const string y = "'x' COLLATE case_insensitive";

        // Act / Assert
        await RefuseAsync(session, string.Format(template, x, y), "CS02100");
        await RefuseAsync(session, string.Format(template, y, x), "CS02100");
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Collation: predicates and numeric values do not pass on a text conflict")]
    public async Task Compare_NonTextResults_ShouldIgnoreInputCollations()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SetupAsync(session);

        // Act
        var rows = await RowsAsync(session, "SELECT ('X' IN (SELECT n FROM a)) = ('X' IN (SELECT n FROM b)), " +
            "CAST('1' COLLATE binary AS INT) = CAST('1' COLLATE case_insensitive AS INT), " +
            "LENGTH(a.n || b.n) = 2, (a.n = 'X' AND b.n = 'X'), " +
            "NULLIF('X' IN (SELECT n FROM a), 'X' IN (SELECT n FROM b)) IS NULL, " +
            "ARRAY['X' IN (SELECT n FROM a)] = ARRAY['X' IN (SELECT n FROM b)] FROM a, b");

        // Assert
        rows.ShouldHaveSingleItem().ShouldBe([true, true, true, true, true, true]);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Collation: matching declarations agree and a binary declaration beats an inherited default")]
    public async Task Compare_FoldedDefault_ShouldRespectDeclaredStrength()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test", Collation.CaseInsensitive);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SetupAsync(session);
        await ExecuteAsync(session, "CREATE TABLE d (n TEXT, folded TEXT COLLATE case_insensitive)");
        await ExecuteAsync(session, "INSERT INTO d VALUES ('x', 'X')");

        // Act
        var rows = await RowsAsync(session, "SELECT a.n = d.n, d.n = a.n, b.n = d.folded, d.folded = b.n, " +
            "s.c = 'xx', 'xx' = s.c FROM a, b, d, (SELECT a.n || b.n AS c FROM a, b) s");

        // Assert
        rows.ShouldHaveSingleItem().ShouldBe([false, false, true, true, true, true]);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Collation: derived, CTE and view outputs expose only determinate declarations")]
    [InlineData("a.n || b.n")]
    [InlineData("b.n || a.n")]
    public async Task Bind_MixedOutput_ShouldUseDefaultOutsideRelation(string pair)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SetupAsync(session);
        string query = $"SELECT {pair} AS c, b.n AS folded FROM a, b";
        await ExecuteAsync(session, $"CREATE VIEW v AS {query}");

        // Act / Assert
        foreach (string sql in new[] { $"SELECT * FROM ({query}) s", $"WITH s AS ({query}) SELECT * FROM s", "SELECT * FROM v" })
        {
            (await RowsAsync(session, $"{sql} WHERE c = 'xx'")).ShouldBeEmpty();
            (await RowsAsync(session, $"{sql} WHERE 'xx' = c")).ShouldBeEmpty();
            (await RowsAsync(session, $"{sql} WHERE folded = 'X'")).Count.ShouldBe(1);
            (await RowsAsync(session, $"{sql} WHERE 'X' = folded")).Count.ShouldBe(1);
        }
        await RefuseAsync(session, "SELECT * FROM v, a WHERE folded = a.n");
        await RefuseAsync(session, "SELECT * FROM v, a WHERE a.n = folded");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Collation: deferred IN contributes the materialized column only with rows")]
    [InlineData("a", "b")]
    [InlineData("b", "a")]
    public async Task Compare_DeferredMembership_ShouldCheckResolvedCandidates(string first, string second)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SetupAsync(session);
        string term = $"('x' IN (SELECT n FROM {second} WHERE {{0}}))";

        // Act / Assert
        foreach (string key in new[] { $"n || {term}", $"{term} || n" })
        {
            string sql = $"SELECT n FROM {first} ORDER BY {key}";
            (await RowsAsync(session, string.Format(sql, "FALSE"))).Count.ShouldBe(1);
            await RefuseAsync(session, string.Format(sql, "TRUE"));
            (await RowsAsync(session, $"SELECT {string.Format(key, "TRUE")} FROM {first}")).Count.ShouldBe(1);
            (await RowsAsync(session, string.Format(sql, "TRUE") + " COLLATE binary")).Count.ShouldBe(1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Collation: a cache hit preserves a projected conflict and a declared comparison")]
    public async Task Execute_CachedComparison_ShouldKeepDeclaredCollation()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SetupAsync(session);
        const string sql = "SELECT a.n || b.n FROM a,b WHERE b.n='X'";
        bool cached = false;
        database.PlanCache.Planned = (_, hit) => cached = hit;

        // Act / Assert
        (await RowsAsync(session, sql)).ShouldHaveSingleItem()[0].ShouldBe("Xx");
        cached.ShouldBeFalse();
        (await RowsAsync(session, sql)).ShouldHaveSingleItem()[0].ShouldBe("Xx");
        cached.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Collation: DDL refuses a conflict at definition time")]
    [InlineData("CREATE VIEW bad AS SELECT a.n FROM a,b WHERE a.n=b.n")]
    [InlineData("CREATE TABLE bad (x TEXT COLLATE binary, y TEXT COLLATE case_insensitive, CHECK (x=y))")]
    [InlineData("CREATE TABLE bad (x TEXT COLLATE binary, y TEXT COLLATE case_insensitive, z BOOLEAN GENERATED ALWAYS AS (x=y) STORED)")]
    [InlineData("CREATE TABLE bad (x TEXT COLLATE binary, y TEXT COLLATE case_insensitive, z BOOLEAN GENERATED ALWAYS AS (x=y) VIRTUAL)")]
    [InlineData("CREATE INDEX bad ON t(x) WHERE x=y")]
    [InlineData("CREATE FUNCTION bad() RETURNS BOOLEAN STABLE RETURN (SELECT a.n=b.n FROM a,b)")]
    [InlineData("CREATE FUNCTION bad(p TEXT) RETURNS BOOLEAN RETURN p COLLATE binary = p COLLATE case_insensitive", "CS02100")]
    public async Task Create_ConflictingDefinition_ShouldRefuseBeforeStorage(string sql, string code = "CS02101")
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SetupAsync(session);
        await ExecuteAsync(session, "CREATE TABLE t (x TEXT COLLATE binary, y TEXT COLLATE case_insensitive)");

        // Act
        var error = await RefuseAsync(session, sql, code);

        // Assert
        var second = code == "CS02100" ? "p COLLATE case_insensitive" : sql.Contains("b.n") ? "b.n" : "y";
        sql[error.Start!.Value..error.End!.Value].ShouldBe(second, sql);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Collation: even differing inherited candidates conflict")]
    public void Bind_DifferentInheritedCandidates_ShouldRequireAnOverride()
    {
        // A single database cannot supply two defaults, so exercise the rule directly.
        var first = new SqlCollationCandidate(Collation.Binary, 1);
        var second = new SqlCollationCandidate(Collation.CaseInsensitive, 1);
        var candidate = SqlCollationCandidate.Fold(first, second);
        candidate.IsIndeterminate.ShouldBeTrue();
        Should.Throw<SqlPlanningException>(() => candidate.Require()).Diagnostics[0].Code.ShouldBe("CS02101");
        SqlCollationCandidate.Fold(candidate, new(Collation.Binary, 2)).Require().ShouldBe(Collation.Binary);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Collation: old definitions fail when bound, even before a row is evaluated")]
    public async Task Bind_StoredConflicts_ShouldPreserveDiagnostics()
    {
        // Arrange: construct the catalog objects directly since DDL now refuses them.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        var functions = database.Definitions.Functions;
        var cache = new SqlBoundTableCache(database.Catalog, functions);
        SqlCatalogColumn x = new("x", SqlType.Text.Storage, collation: Collation.Binary);
        SqlCatalogColumn y = new("y", SqlType.Text.Storage, collation: Collation.CaseInsensitive);
        var check = new SqlCatalogConstraint("ck", SqlCatalogConstraintKind.Check, [], checkExpression: "x = y");
        var table = new SqlCatalogTable(1, "dbo", "bad", [x, y], constraints: [check]);
        var generated = new SqlCatalogColumn("g", SqlType.Boolean.Storage) { Generation = new SqlStoredGeneration("x = y", [], false) };
        var index = new SqlCatalogIndex(1, "ix", ["x"], false, predicate: "x = y", predicateColumns: ["x", "y"]);
        var function = new SqlCatalogFunction("bad", SqlDefinitionBinder.Signature("bad", []),
            [], [], "BOOLEAN", "IMMUTABLE", false, "'a' COLLATE binary = 'A' COLLATE case_insensitive", [], DatabaseObjectOwner.Adhoc, null);
        var view = new SqlCatalogView("dbo", "bad_view", "SELECT 'a' COLLATE binary = 'A' COLLATE case_insensitive AS eq",
            [new SqlCatalogColumn("eq", SqlType.Boolean.Storage)], [], [], []);
        await database.Catalog.CreateViewAsync(view, cancellationToken: CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act / Assert
        Should.Throw<SqlPlanningException>(() => cache.Get(table)).Diagnostics[0].Code.ShouldBe("CS02101");
        Should.Throw<SqlPlanningException>(() => cache.Get(new SqlCatalogTable(2, "dbo", "g", [x, y, generated])))
            .Diagnostics[0].Code.ShouldBe("CS02101");
        Should.Throw<SqlPlanningException>(() => SqlPartialIndexPredicate.Bind(table, index, Collation.Binary, functions, CancellationToken.None))
            .Diagnostics[0].Code.ShouldBe("CS02101");
        Should.Throw<SqlPlanningException>(() => SqlDefinitionBinder.Bind(function, functions, Collation.Binary, CancellationToken.None)
            .PrepareBody(Collation.Binary, CancellationToken.None)).Diagnostics[0].Code.ShouldBe("CS02100");
        await RefuseAsync(session, "SELECT * FROM bad_view", "CS02100");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Collation: the planner and the bound tree agree on operand conflicts")]
    [InlineData("x = y", "CS02101")]
    [InlineData("y = x", "CS02101")]
    [InlineData("x COLLATE binary = y COLLATE case_insensitive", "CS02100")]
    [InlineData("COALESCE(y,x) = 'x'", "CS02101")]
    public void ResolveCollation_UnboundOperands_ShouldMatchBinding(string sql, string code)
    {
        // Arrange
        var scope = new SqlExpressionEvaluator(
            [new("x", SqlType.Text.Storage, collation: Collation.Binary),
             new("y", SqlType.Text.Storage, collation: Collation.CaseInsensitive)], null);
        var comparison = SqlQueryRequest.FromSql("SELECT " + sql).Statement.SqlExpression
            .ShouldBeOfType<SqlSelectExpression>().Columns[0].Expression.ShouldBeOfType<SqlBinaryExpression>();

        // Act
        var planner = Should.Throw<SqlPlanningException>(() => scope.ResolveCollation(comparison.Left, comparison.Right));
        var bound = Should.Throw<SqlPlanningException>(() => scope.Bind(comparison));

        // Assert
        planner.Diagnostics[0].Code.ShouldBe(code);
        bound.Diagnostics[0].Code.ShouldBe(code);
        planner.Diagnostics[0].Start.ShouldBe(bound.Diagnostics[0].Start);
        planner.Diagnostics[0].End.ShouldBe(bound.Diagnostics[0].End);
    }

    private static async Task SetupAsync(SqlDatabaseSession session)
    {
        await ExecuteAsync(session, "CREATE TABLE a (n TEXT COLLATE binary)");
        await ExecuteAsync(session, "CREATE TABLE b (n TEXT COLLATE case_insensitive)");
        await ExecuteAsync(session, "INSERT INTO a VALUES ('X')");
        await ExecuteAsync(session, "INSERT INTO b VALUES ('x')");
    }

    private static async Task<Diagnostic> RefuseAsync(SqlDatabaseSession session, string sql, string code = "CS02101")
    {
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql), sql);
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code, sql);
        var message = diagnostic.Message.ShouldNotBeNull();
        message.ShouldContain("binary", Case.Sensitive);
        message.ShouldContain("case_insensitive", Case.Sensitive);
        message.ShouldContain(code == "CS02101" ? "42P22" : "42P21", Case.Sensitive);
        if (code == "CS02101") { message.ShouldContain("COLLATE", Case.Sensitive); }
        diagnostic.Start.ShouldNotBeNull();
        return diagnostic;
    }
}
