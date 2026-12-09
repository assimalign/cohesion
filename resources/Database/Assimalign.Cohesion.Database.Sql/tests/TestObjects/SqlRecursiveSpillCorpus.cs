using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal static class SqlRecursiveSpillCorpus
{
    internal const long SmallGrant = 262_144;
    internal const long FittingGrant = 16_777_216;
    internal const long AmpleQuota = 67_108_864;
    internal const int Population = 8192;

    internal static IEnumerable<(string Name, string Sql)> Statements()
    {
        const string source = "(SELECT k FROM vals)";
        const string present = "(SELECT k FROM vals WHERE k IS NOT NULL)";
        const string outer = " FROM probes AS p ORDER BY p.i";
        foreach (string comparison in new[] { "IN", "NOT IN", "= ANY", "<> ANY", "!= ANY", "< ANY", "<= ANY", "> ANY", ">= ANY",
            "= SOME", "<> SOME", "!= SOME", "< SOME", "<= SOME", "> SOME", ">= SOME",
            "= ALL", "<> ALL", "!= ALL", "< ALL", "<= ALL", "> ALL", ">= ALL" })
        {
            yield return (comparison, $"SELECT p.k {comparison} {source}" + outer);
            yield return ("correlated " + comparison, $"SELECT p.k {comparison} (SELECT v.k FROM vals AS v WHERE p.i>0)" + outer);
        }
        yield return ("nonnull", $"SELECT p.k IN {present},p.k NOT IN {present}" + outer);
        yield return ("empty", "SELECT p.k IN (SELECT k FROM vals WHERE i<0),p.k NOT IN (SELECT k FROM vals WHERE i<0)" + outer);
        yield return ("only-null", "SELECT p.k NOT IN (SELECT CAST(NULL AS INT) FROM vals)" + outer);
        yield return ("constant", "SELECT p.k = ALL (SELECT 2 FROM vals),p.k <> ANY (SELECT 2 FROM vals)" + outer);
        yield return ("materialized-child", "SELECT p.k IN (SELECT k FROM vals WHERE i<2600)" + outer);
        yield return ("ordered-child", "SELECT p.k >= ALL (SELECT k FROM vals WHERE i<2600)" + outer);
        yield return ("mixed", "SELECT CAST(p.k AS DECIMAL(12,2)) IN (SELECT CAST(k AS BIGINT) FROM vals)" + outer);
        yield return ("collation", "SELECT 'ALPHA' IN (SELECT label COLLATE case_insensitive FROM vals)," +
            "'ALPHA' COLLATE binary IN (SELECT label COLLATE case_insensitive FROM vals)");
        yield return ("where", $"SELECT p.i FROM probes AS p WHERE p.k IN {source} ORDER BY p.i");
        yield return ("having", $"SELECT p.k,COUNT(*) FROM probes AS p GROUP BY p.k HAVING p.k IN {source} ORDER BY p.k");
        yield return ("on", $"SELECT p.i FROM probes AS p JOIN gates AS g ON g.v=1 AND p.k IN {source} ORDER BY p.i");
        yield return ("case", $"SELECT CASE WHEN p.k NOT IN {present} THEN 1 WHEN p.k IS NULL THEN 2 ELSE 3 END" + outer);
        yield return ("correlated", "SELECT p.k IN (SELECT observe(v.k) FROM vals AS v WHERE p.i>0 AND v.k IS NOT NULL)" + outer);
        yield return ("sequence", "SELECT p.k IN (SELECT CASE WHEN v.i%256=0 THEN nextval('s') ELSE CAST(v.k AS BIGINT) END " +
            "FROM vals AS v WHERE p.i>0)" + outer);
        yield return ("update", $"UPDATE probes SET k=20 WHERE k IN {source}");
        yield return ("delete", $"DELETE FROM probes WHERE k NOT IN {present}");
        yield return ("correlated-where", "SELECT p.i FROM probes AS p WHERE p.k IN (SELECT v.k FROM vals AS v WHERE p.i>0) ORDER BY p.i");
        yield return ("correlated-having", "SELECT p.k,COUNT(*) FROM probes AS p GROUP BY p.k " +
            "HAVING p.k IN (SELECT v.k FROM vals AS v WHERE p.k IS NOT NULL) ORDER BY p.k");
        yield return ("correlated-on", "SELECT p.i FROM probes AS p JOIN gates AS g ON g.v=1 AND " +
            "p.k IN (SELECT v.k FROM vals AS v WHERE p.i>0 AND g.v=1) ORDER BY p.i");
        yield return ("correlated-case", "SELECT CASE WHEN p.k NOT IN (SELECT v.k FROM vals AS v WHERE v.k IS NOT NULL AND p.i>0) " +
            "THEN 1 WHEN p.k IS NULL THEN 2 ELSE 3 END" + outer);
        yield return ("correlated-update", "UPDATE probes AS p SET k=20 WHERE k IN (SELECT v.k FROM vals AS v WHERE p.i>0)");
        yield return ("correlated-delete", "DELETE FROM probes AS p WHERE k NOT IN (SELECT v.k FROM vals AS v WHERE v.k IS NOT NULL AND p.i>0)");

        const string series = "WITH RECURSIVE r(n) AS (SELECT 1 UNION SELECT n+1 FROM r WHERE n<1500) ";
        yield return ("deep", series + "SELECT COUNT(*),SUM(n) FROM r");
        yield return ("cycle", "WITH RECURSIVE r(n) AS (SELECT 0 UNION SELECT (n+1)%1500 FROM r) SELECT COUNT(*),SUM(n) FROM r");
        yield return ("anchors", "WITH RECURSIVE r(n) AS ((SELECT 3 UNION ALL SELECT 1) UNION ALL SELECT n+2 FROM r WHERE n<9) SELECT n FROM r");
        yield return ("breadth", "WITH RECURSIVE r(n) AS (SELECT CAST(i AS BIGINT) FROM vals UNION ALL SELECT n+4096 FROM r WHERE n<3) " +
            "SELECT COUNT(*),SUM(n) FROM r");
        yield return ("join", "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT r.n*2+g.v FROM r CROSS JOIN gates g WHERE r.n<4096) " +
            "SELECT COUNT(*),SUM(n) FROM r");
        yield return ("window", series + "SELECT n,ROW_NUMBER() OVER (ORDER BY n DESC) FROM r WHERE n<5 ORDER BY n");
        yield return ("order", "WITH RECURSIVE r(n) AS (SELECT CAST(i AS BIGINT) FROM vals UNION ALL SELECT n+4096 FROM r WHERE n<3) " +
            "SELECT n FROM r WHERE n<4 OR n BETWEEN 4096 AND 4098");
        yield return ("oversize-vector", "SELECT 'abc' IN (SELECT RPAD(CAST(i AS TEXT),17000,'x') FROM vals WHERE i<24)");
        yield return ("oversize-recursive", "WITH RECURSIVE r(n,s) AS (SELECT 0,RPAD('a',17000,'x') " +
            "UNION SELECT n+1,RPAD(CAST(n AS TEXT),17000,'x') FROM r WHERE n<24) SELECT COUNT(*) FROM r");
        yield return ("plan-membership", "EXPLAIN SELECT p.k IN (SELECT k FROM vals WHERE i<2600)" + outer);
        yield return ("plan-recursion", "EXPLAIN " + series + "SELECT COUNT(*),SUM(n) FROM r");
    }

    internal static async Task SeedAsync(SqlDatabaseSession session)
    {
        foreach (string sql in new[] { "CREATE TABLE vals(i INT,k INT,label TEXT)", "CREATE TABLE probes(i INT,k INT)",
            "CREATE TABLE gates(v INT)", "INSERT INTO probes VALUES (1,NULL),(2,-3),(3,2),(4,3),(5,8),(6,-2),(7,5)",
            "INSERT INTO gates VALUES (0),(1)", "CREATE SEQUENCE s" })
        {
            await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        }
        for (int first = 0; first < Population; first += 64)
        {
            string values = string.Join(',', Enumerable.Range(first, 64).Select(i => FormattableString.Invariant(
                $"({i},{(i % 4 == 0 ? "NULL" : i % 4 == 1 ? "-2" : i % 4 == 2 ? "2" : "5")},'{(i % 2 == 0 ? "alpha" : "beta")}')")));
            await session.ExecuteAsync("INSERT INTO vals VALUES " + values, cancellationToken: CancellationToken.None);
        }
    }

    internal static async Task<(string Code, string Values, long Examined)> ObserveAsync(SqlDatabaseSession session, string sql)
    {
        try
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
            if (result.Status == DatabaseResultStatus.Error)
            {
                return (result.Diagnostics[0].Code!, result.Diagnostics[0].Message!, session.LastStatementMetrics!.RecordsExamined);
            }
            if (result is not DatabaseResultSet rows)
            {
                long examined = session.LastStatementMetrics!.RecordsExamined;
                var state = await ObserveAsync(session, "SELECT i,k FROM probes ORDER BY i");
                return ("ok", result.AffectedCount.ToString(CultureInfo.InvariantCulture) + ":" + state.Values, examined);
            }
            await using (rows)
            {
                var values = new StringBuilder();
                await foreach (var row in rows.GetRowsAsync(CancellationToken.None))
                {
                    if (values.Length > 0) { values.Append('|'); }
                    for (int column = 0; column < rows.Columns.Count; column++)
                    {
                        if (column > 0) { values.Append(','); }
                        var value = row.GetValue(column);
                        values.Append(value is null ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture));
                    }
                }
                long examined = session.LastStatementMetrics!.RecordsExamined;
                if (sql.Contains("nextval('s')", StringComparison.Ordinal))
                {
                    var current = await ObserveAsync(session, "SELECT currval('s')");
                    values.Append(':').Append(current.Values);
                }
                return ("ok", values.ToString(), examined);
            }
        }
        catch (DatabaseException exception)
        {
            return (exception.Diagnostics[0].Code!, exception.Diagnostics[0].Message!, session.LastStatementMetrics!.RecordsExamined);
        }
    }

    internal static async Task<long> MeasureAllocationsAsync(SqlDatabase database, SqlDatabaseSession session, string sql)
    {
        var request = SqlQueryRequest.FromSql(sql);
        var plan = new SqlPlanner(database.Catalog, null, database.Definitions.Functions).Plan(request.Statement.SqlExpression);
        var transaction = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        try
        {
            Measure(32);
            long minimum = long.MaxValue;
            for (int round = 0; round < 3; round++) { minimum = Math.Min(minimum, Measure(64)); }
            return minimum;
        }
        finally { await database.Coordinator.RollbackAsync(transaction, CancellationToken.None); }

        long Measure(int count)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int index = 0; index < count; index++)
            {
                var context = new SqlStatementContext(transaction, database.Coordinator).WithSession(session);
                var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
                var pending = executor.ExecuteRootAsync(plan, context, CancellationToken.None, session);
                if (!pending.IsCompletedSuccessfully) { throw new InvalidOperationException("Prepared execution suspended."); }
                var result = (DatabaseResultSet)pending.GetAwaiter().GetResult();
                var dispose = result.DisposeAsync();
                if (!dispose.IsCompletedSuccessfully) { throw new InvalidOperationException("Result disposal suspended."); }
                dispose.GetAwaiter().GetResult();
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }
}
