using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal static class SqlDmlSourceCorpus
{
    internal static IEnumerable<(string Name, string Sql)> Statements()
    {
        const string insert = "INSERT INTO dst(id,v) ";
        const string source = "SELECT i,label(i) FROM src";
        yield return ("plain", insert + source);
        yield return ("ordered", insert + source + " ORDER BY i DESC");
        yield return ("distinct", insert + "SELECT DISTINCT i,label(i) FROM src");
        yield return ("group", insert + "SELECT i,MAX(label(i)) FROM src GROUP BY i");
        yield return ("hash", insert + "SELECT s.i,label(s.i) FROM src s JOIN gate g ON s.k=g.k");
        yield return ("loop", insert + "SELECT s.i,label(s.i) FROM gate g CROSS JOIN src s WHERE g.k=0");
        yield return ("window", insert + "SELECT ROW_NUMBER() OVER (ORDER BY i DESC),label(i) FROM src");
        yield return ("window-projection", insert + "SELECT i,label(CAST(n AS INT)) FROM (SELECT i,ROW_NUMBER() OVER (ORDER BY i DESC) AS n FROM src) q");
        yield return ("union", insert + source + " UNION SELECT 1,label(1)");
        yield return ("intersect", insert + source + " INTERSECT SELECT i,label(i) FROM src");
        yield return ("except", insert + source + " EXCEPT SELECT 1,label(1)");
        yield return ("cte", insert + "WITH q AS (SELECT i,label(i) AS v FROM src) SELECT i,v FROM q");
        yield return ("recursive", insert + "WITH RECURSIVE q(i) AS (SELECT CAST(i AS BIGINT) FROM src UNION ALL SELECT i+1 FROM q WHERE i=1) SELECT i,label(CAST(i AS INT)) FROM q");
        yield return ("self", insert + "SELECT id+100000,label(id) FROM dst");
        yield return ("conflict", insert + source + " ON CONFLICT(id) DO NOTHING");
        yield return ("returning", insert + source + " ORDER BY i DESC RETURNING id,v");
        yield return ("defaults", "INSERT INTO generated(v) SELECT label(i) FROM src ORDER BY i DESC RETURNING id,n,v");
        yield return ("overriding", "INSERT INTO generated(id,v) OVERRIDING USER VALUE SELECT observe(i),label(i) FROM src ORDER BY i DESC RETURNING id,n,v");
        yield return ("system", "INSERT INTO generated(id,v) OVERRIDING SYSTEM VALUE SELECT observe(i)+100,label(i) FROM src ORDER BY i DESC RETURNING id,n,v");
        yield return ("merge", "MERGE INTO dst USING (SELECT i,label(i) AS v FROM src) AS s ON dst.id=s.i " +
            "WHEN MATCHED THEN UPDATE SET v=s.v WHEN NOT MATCHED THEN INSERT(id,v) VALUES(s.i,s.v)");
        yield return ("insert-scalar", "INSERT INTO dst(id,v) SELECT 9,(SELECT v FROM (SELECT i,label(i) AS v FROM src ORDER BY i DESC) q WHERE i=1)");

        foreach (bool correlated in new[] { false, true })
        {
            string filter = correlated ? " WHERE t.id>=0" : string.Empty;
            string values = "(SELECT label(i) FROM src" + filter + ")";
            string ordered = "(SELECT i,label(i) AS v FROM src" + filter + " ORDER BY i DESC) q";
            string scalar = "(SELECT v FROM " + ordered + " WHERE i=1)";
            string suffix = correlated ? "-correlated" : string.Empty;
            yield return ("update-in" + suffix, "UPDATE dst AS t SET v='changed' WHERE t.v IN " + values);
            yield return ("update-exists" + suffix, "UPDATE dst AS t SET v='changed' WHERE EXISTS(SELECT v FROM " + ordered + " WHERE i=1)");
            yield return ("update-scalar" + suffix, "UPDATE dst AS t SET v='changed' WHERE t.v=" + scalar);
            yield return ("update-any" + suffix, "UPDATE dst AS t SET v='changed' WHERE t.v >= ANY " + values);
            yield return ("delete-in" + suffix, "DELETE FROM dst AS t WHERE t.v IN " + values);
            yield return ("delete-exists" + suffix, "DELETE FROM dst AS t WHERE EXISTS(SELECT v FROM " + ordered + " WHERE i=1)");
            yield return ("delete-scalar" + suffix, "DELETE FROM dst AS t WHERE t.v=" + scalar);
            yield return ("delete-all" + suffix, "DELETE FROM dst AS t WHERE t.v <= ALL " + values);
        }
    }

    internal static async Task SeedAsync(SqlDatabaseSession session, string name, int count, CancellationToken cancellationToken)
    {
        foreach (string sql in new[]
        {
            "CREATE TABLE src(i INT,k INT)", "CREATE TABLE gate(k INT)", "INSERT INTO gate VALUES(0),(1)",
            "CREATE SEQUENCE seq", "CREATE TABLE generated(id BIGINT GENERATED ALWAYS AS IDENTITY,n BIGINT DEFAULT nextval('seq'),v TEXT)",
            name == "conflict" ? "CREATE TABLE dst(id INT PRIMARY KEY,v TEXT)" : "CREATE TABLE dst(id INT,v TEXT)",
        })
        {
            await session.ExecuteAsync(sql, cancellationToken: cancellationToken);
        }
        for (int first = 1; first <= count; first += 200)
        {
            var batch = Enumerable.Range(first, Math.Min(200, count - first + 1));
            string sourceRows = string.Join(',', batch.Select(i => FormattableString.Invariant($"({i},{i % 2})")));
            await session.ExecuteAsync("INSERT INTO src VALUES " + sourceRows, cancellationToken: cancellationToken);
            if (name == "self")
            {
                string targetRows = string.Join(',', batch.Select(i => FormattableString.Invariant($"({i})")));
                await session.ExecuteAsync("INSERT INTO dst(id) VALUES " + targetRows, cancellationToken: cancellationToken);
            }
        }
        if (name.StartsWith("update-", StringComparison.Ordinal) || name.StartsWith("delete-", StringComparison.Ordinal) ||
            name is "conflict" or "merge")
        {
            await session.ExecuteAsync("INSERT INTO dst VALUES(1,label(1)),(0,'z')", cancellationToken: cancellationToken);
        }
    }

    internal static async Task<string> FittingSnapshotAsync(string name, string sql, long grant, CancellationToken cancellationToken)
    {
        var calls = new List<int>();
        var builder = SqlDatabaseEngine.CreateBuilder("dml-corpus");
        builder.Options.StatementMemoryBudget = grant;
        builder.Functions.Add(SqlScalarFunction.Create("label", (int i) => i.ToString(CultureInfo.InvariantCulture).PadRight(8, 'x')));
        builder.Functions.Add(SqlScalarFunction.Create("observe", (int i) => { calls.Add(i); return i; }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(cancellationToken);
        await using var session = await (await engine.CreateDatabaseAsync("db", cancellationToken)).CreateSessionAsync(cancellationToken);
        await SeedAsync(session, name, 3, cancellationToken);
        string plan = await QueryAsync("EXPLAIN " + sql);
        string outcome;
        string returned = "";
        try
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: cancellationToken);
            outcome = result.AffectedCount.ToString(CultureInfo.InvariantCulture);
            if (result is DatabaseResultSet rows) { returned = await CellsAsync(rows, cancellationToken); }
        }
        catch (DatabaseException failure)
        {
            outcome = failure.Diagnostics[0].Code + "=" + failure.Message;
        }
        long examined = session.LastStatementMetrics!.RecordsExamined;
        string stored = await QueryAsync("SELECT id,v FROM dst ORDER BY id,v");
        string generated = await QueryAsync("SELECT id,n,v FROM generated ORDER BY id");
        string next = await QueryAsync("SELECT nextval('seq')");
        return FormattableString.Invariant($"{outcome};{returned};{stored};{generated};{next};{examined};{string.Join(',', calls)};") +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan)));

        async Task<string> QueryAsync(string query) =>
            await CellsAsync((DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: cancellationToken), cancellationToken);
    }

    private static async Task<string> CellsAsync(DatabaseResultSet result, CancellationToken cancellationToken)
    {
        var values = new StringBuilder();
        await using (result)
        {
            await foreach (var row in result.GetRowsAsync(cancellationToken))
            {
                if (values.Length > 0) { values.Append('|'); }
                for (int i = 0; i < row.FieldCount; i++)
                {
                    if (i > 0) { values.Append(','); }
                    object? value = row.GetValue(i);
                    string type = value switch
                    {
                        null => "",
                        int => nameof(Int32),
                        long => nameof(Int64),
                        string => nameof(String),
                        _ => throw new InvalidOperationException("Unexpected corpus cell type."),
                    };
                    values.Append(type).Append('=').Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                }
            }
        }
        return values.ToString();
    }
}
