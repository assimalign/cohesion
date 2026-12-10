using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal static class SqlDmlSourceMemoryFixture
{
    internal static async Task SeedAsync(SqlDatabaseSession session, int sourceRows)
    {
        foreach (string sql in new[]
        {
            "CREATE TABLE s(k INT)",
            "CREATE TABLE target(id INT PRIMARY KEY, v INT NOT NULL UNIQUE)",
            "CREATE TABLE child(id INT PRIMARY KEY, parent INT REFERENCES target(id) ON DELETE CASCADE)",
            "INSERT INTO target VALUES(-1,11)",
            "INSERT INTO child VALUES(1,-1)",
        })
        {
            await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        }
        for (int first = 1; first <= sourceRows; first += 512)
        {
            string rows = string.Join(',', Enumerable.Range(first, Math.Min(512, sourceRows - first + 1)).Select(k => $"({k})"));
            await session.ExecuteAsync("INSERT INTO s VALUES" + rows, cancellationToken: CancellationToken.None);
        }
        await session.ExecuteAsync("BEGIN", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO target VALUES(-2,12)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO child VALUES(2,-2)", cancellationToken: CancellationToken.None);
    }

    internal static async Task VerifyTransactionAsync(SqlDatabaseSession session, SqlDatabase database)
    {
        session.CurrentTransaction.ShouldNotBeNull();
        (await ReadAsync(session, "SELECT id,v FROM target ORDER BY id")).ShouldBe(new int[][] { [-2,12], [-1,11] });
        (await ReadAsync(session, "SELECT id,parent FROM child ORDER BY id")).ShouldBe(new int[][] { [1,-1], [2,-2] });
        (await ReadAsync(session, "SELECT v FROM target WHERE id=-2")).ShouldBe(new int[][] { [12] });
        session.LastStatementMetrics!.AccessPath.ShouldStartWith("seek:", Case.Sensitive);
        (await ReadAsync(session, "SELECT id FROM target WHERE v=11")).ShouldBe(new int[][] { [-1] });
        session.LastStatementMetrics!.AccessPath.ShouldStartWith("seek:", Case.Sensitive);
        (await ReadAsync(session, "SELECT id FROM target WHERE v=101")).ShouldBeEmpty();
        session.LastStatementMetrics!.AccessPath.ShouldStartWith("seek:", Case.Sensitive);

        // Reuse the first proposed primary and unique keys after a rollback inside apply.
        var inserted = await session.ExecuteAsync("INSERT INTO target VALUES(1,101)", cancellationToken: CancellationToken.None);
        inserted.AffectedCount.ShouldBe(1);
        await session.ExecuteAsync("COMMIT", cancellationToken: CancellationToken.None);
        await using var observer = await database.CreateSessionAsync(CancellationToken.None);
        (await ReadAsync(observer, "SELECT id,v FROM target ORDER BY id")).ShouldBe(new int[][] { [-2,12], [-1,11], [1,101] });
        (await ReadAsync(observer, "SELECT parent FROM child ORDER BY id")).ShouldBe(new int[][] { [-1], [-2] });
    }

    internal static async Task<int[][]> ReadAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        var rows = new List<int[]>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(i => Convert.ToInt32(row.GetValue(i))).ToArray());
        }
        return rows.ToArray();
    }
}
