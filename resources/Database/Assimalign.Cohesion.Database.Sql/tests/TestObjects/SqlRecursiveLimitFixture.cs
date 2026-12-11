using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal sealed class SqlRecursiveLimitFixture : IAsyncDisposable
{
    private readonly SqlDatabaseEngine _engine;
    private readonly string _tempDirectory;

    private SqlRecursiveLimitFixture(SqlDatabaseEngine engine, SqlDatabaseSession session, string tempDirectory, int count)
    {
        _engine = engine;
        Session = session;
        _tempDirectory = tempDirectory;
        // A single reader can release earlier generations of a linear UNION ALL.
        // The larger series keeps 50,000 padded anchor rows live for the second generation.
        Recursive = count == 100000
            ? "WITH RECURSIVE r(n,pad) AS (" +
                "SELECT n, RPAD(CAST(n AS TEXT),256,'x') FROM dbo.r WHERE n <= 50000 UNION ALL " +
                "SELECT n + 50000, pad FROM r WHERE n <= 50000) "
            : $"WITH RECURSIVE r(n) AS (SELECT CAST(1 AS BIGINT) UNION ALL SELECT n+1 FROM r WHERE n < {count}) ";
    }

    internal SqlDatabaseSession Session { get; }

    internal string Recursive { get; }

    internal static async Task<SqlRecursiveLimitFixture> CreateAsync(int count, long grant)
    {
        string directory = Path.Combine(Path.GetTempPath(), "recursive-limit-" + Guid.NewGuid().ToString("N"));
        var engine = SqlDatabaseEngine.Create("recursive-limit", new()
        {
            TempDirectory = directory,
            StatementMemoryBudget = grant,
            StatementTempSpaceQuota = 256 * 1024 * 1024,
        });
        try
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            var session = await database.CreateSessionAsync(CancellationToken.None);
            await session.ExecuteAsync("CREATE TABLE r(n BIGINT)", cancellationToken: CancellationToken.None);
            for (int first = 1; first <= count; first += 1000)
            {
                int length = Math.Min(1000, count - first + 1);
                string values = string.Join(',', Enumerable.Range(first, length).Select(n => $"({n})"));
                var insert = await session.ExecuteAsync("INSERT INTO r VALUES " + values, cancellationToken: CancellationToken.None);
                insert.AffectedCount.ShouldBe((long)length);
            }
            return new SqlRecursiveLimitFixture(engine, session, directory, count);
        }
        catch
        {
            await engine.DisposeAsync();
            if (Directory.Exists(directory)) { Directory.Delete(directory, true); }
            throw;
        }
    }

    internal async Task<object?[][]> ReadAsync(string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var result = await Session.ExecuteAsync(sql, parameters, CancellationToken.None);
        result.Status.ShouldBe(DatabaseResultStatus.Success, string.Join(", ", result.Diagnostics.Select(d => d.Message)));
        await using var set = result.ShouldBeAssignableTo<DatabaseResultSet>();
        var rows = new List<object?[]>();
        await foreach (var row in set.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
        }
        return rows.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await Session.DisposeAsync();
        await _engine.DisposeAsync();
        if (Directory.Exists(_tempDirectory)) { Directory.Delete(_tempDirectory, true); }
    }
}
