using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Reads tables, derived tables and common tables that hold no recursive query in a statement that has one.
/// </summary>
public sealed class SqlRecursivePlainInputTests
{
    private const string recursion = "WITH RECURSIVE z(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM z WHERE n<3)";

    /// <summary>
    /// Statements that do not read the recursive query beside them.
    /// </summary>
    public static TheoryData<string> PlainStatements => new()
    {
        "SELECT * FROM a WHERE id=5",
        "SELECT * FROM a WHERE k=3 AND id>2",
        "SELECT * FROM a WHERE k IN (1,2) AND s='s1'",
        "SELECT * FROM a ORDER BY k LIMIT 3",
        "SELECT k,COUNT(*) FROM a WHERE k=3 GROUP BY k",
        "SELECT id,SUM(k) OVER (ORDER BY id) FROM a WHERE k=3",
        "SELECT a.id,b.id FROM a JOIN b ON a.v=b.v",
        "SELECT a.id,b.id FROM a JOIN b ON a.v=b.v WHERE a.id=7",
        "SELECT a.id,b.id FROM a LEFT JOIN b ON a.v=b.v AND b.s='s2' WHERE a.s='s1'",
        "SELECT a.id,b.id FROM a FULL JOIN b ON a.v=b.v",
        "SELECT a.id,b.id FROM a JOIN b ON a.k=b.v",
        "SELECT a.id,b.id,c.id FROM a JOIN b ON a.v=b.v JOIN a c ON c.k=b.k WHERE c.id<4",
        "SELECT a.id,d.c FROM a JOIN (SELECT v,COUNT(*) AS c FROM b GROUP BY v) d ON d.v=a.v",
        "SELECT a.id,d.s FROM a JOIN (SELECT v,s FROM b WHERE id>3) d ON d.v=a.v AND d.s='s1'",
        "SELECT id FROM a WHERE EXISTS (SELECT 1 FROM b WHERE b.v=a.v)",
        "SELECT id FROM a WHERE v IN (SELECT v FROM b WHERE id=4)",
        "SELECT id FROM a WHERE k=1 UNION SELECT id FROM b WHERE id=2",
        "SELECT v FROM plain WHERE v=2",
    };

    [Theory(DisplayName = "Cohesion Test [Sql] - Plain inputs beside recursion: Should get the plan they get alone")]
    [MemberData(nameof(PlainStatements))]
    public async Task Explain_StatementReadsNoRecursion_ShouldShowThePlanItGetsAlone(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("recursive-plain-plan", new());
        await using var session = await OpenAsync(engine, 40);

        // Act
        var alone = await ReadAsync(session, "EXPLAIN " + sql);
        var beside = await ReadAsync(session, $"EXPLAIN {recursion} {sql}");

        // Assert: the WITH is the root, and everything below it is the plan of the statement alone.
        beside[0].ShouldBe("0,,With,,,,,");
        beside.Skip(1).Select(row => Outdent(row)).ShouldBe(alone);
        var expected = await ReadAsync(session, sql);
        (await ReadAsync(session, $"{recursion} {sql}")).ShouldBe(expected);

        static string Outdent(string row)
        {
            string[] parts = row.Split(',', 3);
            int parent = int.Parse(parts[1], CultureInfo.InvariantCulture);
            return FormattableString.Invariant($"{int.Parse(parts[0], CultureInfo.InvariantCulture) - 1},{(parent == 0 ? "" : (parent - 1).ToString(CultureInfo.InvariantCulture))},{parts[2]}");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Plain inputs beside recursion: Should read only the rows their restrictions and keys leave")]
    [InlineData("SELECT z.n,a.v FROM z JOIN a ON a.id=z.n", "1,1|2,2|3,3", 3)]
    [InlineData("SELECT z.n,a.v FROM a JOIN z ON a.id=z.n", "1,1|2,2|3,3", 3)]
    [InlineData("SELECT z.n,a.v FROM z LEFT JOIN a ON a.id=z.n AND a.v<3", "1,1|2,2|3,", 3)]
    [InlineData("SELECT z.n,a.id FROM z CROSS JOIN a WHERE a.id=5", "1,5|2,5|3,5", 3)]
    [InlineData("SELECT z.n,a.id FROM z JOIN a ON a.v=z.n WHERE a.id=2", "2,2", 3)]
    [InlineData("SELECT z.n,d.id FROM z JOIN (SELECT id,v FROM a WHERE k=2) d ON d.v=z.n", "2,2", 60)]
    [InlineData("SELECT z.n,d.id FROM z CROSS JOIN (SELECT id FROM a WHERE k>1 ORDER BY id LIMIT 1) d", "1,2|2,2|3,2", 6)]
    [InlineData("SELECT z.n,(SELECT MIN(v) FROM a WHERE id=4) FROM z", "1,4|2,4|3,4", 1)]
    [InlineData("SELECT n FROM z WHERE EXISTS (SELECT 1 FROM a WHERE a.id=z.n AND a.v>1)", "2|3", 3)]
    [InlineData("SELECT n FROM z WHERE n>1 UNION ALL SELECT v FROM a WHERE id=9", "2|3|9", 1)]
    [InlineData("SELECT d.n,a.id FROM (SELECT n FROM z WHERE n>1) d JOIN a ON a.id=d.n", "2,2|3,3", 2)]
    public async Task Execute_StatementReadsRecursion_ShouldSeekItsPlainInputs(string sql, string expected, long mostExamined)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("recursive-plain-seek", new());
        await using var session = await OpenAsync(engine, 100);

        // Act
        var actual = await ReadAsync(session, $"{recursion} {sql}");

        // Assert
        string.Join('|', actual).ShouldBe(expected);
        session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBeLessThanOrEqualTo(mostExamined);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Plain inputs beside recursion: Should keep the written order of a join in a statement that reads the recursion")]
    [InlineData("SELECT z.n,a.id FROM z JOIN a ON a.k=z.n WHERE a.id=3", "3,3", "z,a")]
    [InlineData("SELECT d.n,a.id FROM (SELECT n FROM z) d JOIN a ON a.k=d.n WHERE a.id=3", "3,3", "d,a")]
    [InlineData("SELECT v.x,a.id FROM (VALUES ((SELECT MAX(n) FROM z))) v(x) JOIN a ON a.k=v.x WHERE a.id=3", "3,3", "v,a")]
    [InlineData("SELECT z.n,b.id,c.id FROM z JOIN a ON a.v=z.n JOIN b ON b.v=a.v JOIN a c ON c.v=b.v WHERE c.id=2", "2,2,2", "z,a,b,c")]
    [InlineData("SELECT z.n,d.w FROM z JOIN (SELECT a.id,b.v AS w FROM a JOIN b ON a.v=b.v) d ON d.id=z.n", "1,1|2,2|3,3", "z,d", "a,b")]
    public async Task Explain_StatementReadsRecursion_ShouldKeepTheWrittenJoinOrder(string sql, string expected, params string[] orders)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("recursive-plain-order", new());
        await using var session = await OpenAsync(engine, 40);

        // Act
        string plan = string.Join('|', await ReadAsync(session, $"EXPLAIN {recursion} {sql}"));
        var actual = await ReadAsync(session, $"{recursion} {sql}");

        // Assert: a LIMIT ends the recursion only while the join reads one of its rows at a time.
        plan.Split("chosen_order=").Skip(1).Select(join => join[..join.IndexOf(';', StringComparison.Ordinal)]).ShouldBe(orders);
        plan.ShouldNotContain("reordered=true");
        plan.ShouldNotContain("HashJoin");
        string.Join('|', actual).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Plain inputs beside recursion: Should start a join at the rows of a filtered table only where no recursion is read")]
    public async Task Explain_FilterLeadsToFirstTable_ShouldFollowItWithoutRecursion()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("recursive-plain-way", new());
        await using var session = await OpenAsync(engine, 40);
        await RunAsync(session, "CREATE INDEX a_by_v ON a(v)");
        const string join = "SELECT a.id FROM a LEFT JOIN b ON b.id=a.v WHERE b.id=2";
        const string read = $"{recursion} SELECT z.n,d.id FROM z JOIN ({join}) d ON d.id=z.n";

        // Act
        string beside = string.Join('|', await ReadAsync(session, $"EXPLAIN {recursion} {join}"));
        string inside = string.Join('|', await ReadAsync(session, "EXPLAIN " + read));

        // Assert
        beside.ShouldContain("IndexSeek,dbo.a,a_by_v");
        inside.ShouldContain("join_search=bound");
        (await ReadAsync(session, $"{recursion} {join}")).ShouldBe(["2"]);
        (await ReadAsync(session, read)).ShouldBe(["2,2"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Plain inputs beside recursion: Should keep the index of a join where no hash table can replace it")]
    public async Task Explain_JoinCheaperByHash_ShouldKeepItsIndexInStatementThatReadsRecursion()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("recursive-plain-index", new());
        await using var session = await OpenAsync(engine, 600);
        const string join = "SELECT a.id,COUNT(*) AS c FROM a JOIN b ON b.k=a.v GROUP BY a.id";
        const string read = $"{recursion} SELECT z.n,d.c FROM z JOIN ({join}) d ON d.id=z.n";

        // Act
        string beside = string.Join('|', await ReadAsync(session, $"EXPLAIN {recursion} {join}"));
        string inside = string.Join('|', await ReadAsync(session, "EXPLAIN " + read));

        // Assert
        beside.ShouldContain("HashJoin");
        inside.ShouldNotContain("HashJoin");
        inside.ShouldContain("IndexOnlyScan,dbo.b,b_by_k");
        (await ReadAsync(session, read)).ShouldBe(["1,120", "2,120", "3,120"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Plain inputs beside recursion: Should seek in the recursive term")]
    public async Task Execute_RecursiveTermJoinsIndexedTable_ShouldSeekItForEachRow()
    {
        // Arrange: a tree in which node n has the children 2n and 2n+1.
        await using var engine = SqlDatabaseEngine.Create("recursive-plain-term", new());
        await using var session = await OpenAsync(engine, 1);
        await RunAsync(session, "CREATE TABLE node(id INT PRIMARY KEY,parent INT)");
        await RunAsync(session, "INSERT INTO node SELECT n,n/2 FROM generate_series(1,255) AS g(n)");
        await RunAsync(session, "CREATE INDEX by_parent ON node(parent)");

        foreach (string join in new[] { "node c JOIN tree t ON c.parent=t.id", "tree t JOIN node c ON c.parent=t.id" })
        {
            // Act
            var actual = await ReadAsync(session, $"WITH RECURSIVE tree(id) AS (SELECT id FROM node WHERE id=2 UNION ALL SELECT c.id FROM {join}) SELECT COUNT(*),MIN(id),MAX(id) FROM tree");

            // Assert: the anchor and each of the other 126 nodes once.
            actual.ShouldBe(["127,2,191"]);
            session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBe(127);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Plain inputs beside recursion: Should fold constants as the statement alone does")]
    [InlineData("SELECT id FROM a WHERE id=1 AND (1=1 OR 1/0=1)")]
    [InlineData("SELECT id FROM a WHERE id=1 AND CASE WHEN 1=1 THEN TRUE ELSE CAST('x' AS INT)=1 END")]
    [InlineData("SELECT a.id FROM a JOIN b ON a.v=b.v WHERE b.id=2 AND 10/a.v>1")]
    [InlineData("SELECT a.id FROM a JOIN b ON a.v=b.v WHERE b.id=2 AND a.v-1<>0 AND 10/(a.v-1)>1")]
    public async Task Execute_FailingTermBesideRestriction_ShouldGiveTheRowsOfTheStatementAlone(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("recursive-plain-fold", new());
        await using var session = await OpenAsync(engine, 40);
        var expected = await ReadAsync(session, sql);

        // Act
        var actual = await ReadAsync(session, $"{recursion} {sql}");

        // Assert
        expected.ShouldNotBeEmpty();
        actual.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Plain inputs beside recursion: Should use temporary files as the statement alone does")]
    public async Task Execute_JoinAndSortAboveTheBudget_ShouldSpill()
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), "cohesion-recursive-plain-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var engine = SqlDatabaseEngine.Create("recursive-plain-spill", new() { StatementMemoryBudget = 262_144, TempDirectory = root });
            await using var session = await OpenAsync(engine, 6_000);
            const string sql = "SELECT a.id,b.id,a.s FROM a JOIN b ON a.v=b.v ORDER BY a.s,b.id";

            // Act
            var alone = await ReadAsync(session, sql);
            var beside = await ReadAsync(session, $"{recursion} {sql}");

            // Assert
            beside.Count.ShouldBe(6_000);
            beside.ShouldBe(alone);
            session.LastStatementMetrics.ShouldNotBeNull().HashMemoryBytes.ShouldBe(0);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Plain inputs beside recursion: Should read a LATERAL query below a window whose input is in temporary files")]
    public async Task Execute_LateralBelowSpilledWindowInput_ShouldReadItsOwnRows()
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), "cohesion-recursive-lateral-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var engine = SqlDatabaseEngine.Create("recursive-lateral-spill", new() { StatementMemoryBudget = 200_000, TempDirectory = root });
            await using var session = await OpenAsync(engine, 600);
            const string start = "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n<3) SELECT g,h,SUM(h) OVER (PARTITION BY g ORDER BY h) FROM (SELECT r.n AS g,a.id AS h FROM r CROSS JOIN a";

            // Act
            var expected = await ReadAsync(session, start + ") w");
            var actual = await ReadAsync(session, start + " LEFT JOIN LATERAL (SELECT b.v AS p,b.id AS q FROM b WHERE b.id<=60 AND b.k=r.n) x ON x.p=1) w");

            // Assert
            actual.Count.ShouldBe(1_800);
            actual.ShouldBe(expected, ignoreOrder: true);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Common tables: Should run once for all the queries that read them")]
    [InlineData("WITH c AS (SELECT observe(k) AS u FROM a WHERE k=3 AND id<9) SELECT c.u,v.x FROM c JOIN (VALUES ((SELECT MAX(u) FROM c))) v(x) ON v.x=c.u", "3,3|3,3")]
    [InlineData("WITH c AS (SELECT observe(k) AS u FROM a WHERE k=3 AND id<9) MERGE INTO b USING (SELECT DISTINCT u FROM c) q ON b.id=q.u WHEN MATCHED THEN UPDATE SET v=(SELECT COUNT(*) FROM c) RETURNING b.id,b.v", "3,2")]
    public async Task Execute_CommonTableReadBySubqueryOfRows_ShouldRunOnce(string sql, string expected)
    {
        // Arrange: two rows of a have k=3 and id<9.
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("common-table-once");
        builder.Functions.Add(SqlScalarFunction.Create("observe", (int value) => { calls++; return value; }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await OpenAsync(engine, 40);

        // Act
        var actual = await ReadAsync(session, sql);

        // Assert
        string.Join('|', actual).ShouldBe(expected);
        calls.ShouldBe(2);
    }

    // Row i of both tables holds k = (i - 1) % 5 + 1, v = i and s = 's' || i % 3. Both have an index on k.
    private static async Task<SqlDatabaseSession> OpenAsync(SqlDatabaseEngine engine, int rows)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string table in new[] { "a", "b" })
        {
            await RunAsync(session, $"CREATE TABLE {table}(id INT PRIMARY KEY,k INT,v INT,s TEXT)");
            await RunAsync(session, FormattableString.Invariant($"INSERT INTO {table} SELECT n,(n-1)%5+1,n,'s'||(n%3) FROM generate_series(1,{rows}) AS g(n)"));
            await RunAsync(session, $"CREATE INDEX {table}_by_k ON {table}(k)");
        }
        await RunAsync(session, "CREATE VIEW plain AS SELECT a.v FROM a JOIN b ON a.v=b.v");
        return session;
    }

    private static async Task RunAsync(SqlDatabaseSession session, string sql)
    {
        var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        result.Status.ShouldBe(DatabaseResultStatus.Success, sql);
    }

    private static async Task<List<string>> ReadAsync(SqlDatabaseSession session, string sql)
    {
        var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        await using var set = result.ShouldBeAssignableTo<DatabaseResultSet>();
        var rows = new List<string>();
        await foreach (var row in set.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount).Select(i => Convert.ToString(row.GetValue(i), CultureInfo.InvariantCulture))));
        }
        return rows;
    }
}
