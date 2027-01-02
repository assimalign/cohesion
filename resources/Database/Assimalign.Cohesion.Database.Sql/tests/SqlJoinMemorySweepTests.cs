using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks admission across the transition from a file to a resident first input.
/// The next hash may still need a file and space for the sorter that builds it.
/// </summary>
public sealed class SqlJoinMemorySweepTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - More statement memory keeps a join executable")]
    [InlineData("FULL", false)]
    [InlineData("FULL", true)]
    [InlineData("RIGHT", false)]
    [InlineData("RIGHT", true)]
    [InlineData("INNER", false)]
    [InlineData("INNER", true)]
    public async Task Execute_IncreasingGrants_ShouldKeepEveryRow(string kind, bool wide)
    {
        // Arrange. The small driver keeps the low-memory loop cases bounded. All builds
        // read 500 rows. The aggregate consumes each payload without retaining the result.
        string from = kind switch
        {
            "FULL" => "r a FULL JOIN r b ON a.k = b.k",
            "RIGHT" => "r a RIGHT JOIN r b ON a.k = b.k WHERE b.k <= 24",
            _ => "r a JOIN r b ON a.k = b.k JOIN r c ON b.k = c.k JOIN r d ON c.k = d.k " +
                "WHERE a.k <= 24",
        };
        // Every suspended probe of the wide chain must still see its second
        // match after the row at key 1 moves to a file. Two copies in each
        // of four inputs give 16 matches for that key.
        bool duplicates = kind == "INNER" && wide;
        int count = kind == "FULL" ? 500 : duplicates ? 39 : 24;
        string names = kind == "INNER" ? "abcd" : "ab";
        string sum = string.Join(" + ", names.Select(t => wide ? $"LENGTH({t}.body)" : $"{t}.k"));
        long total = names.Length * (wide ? 200 * count : count * (count + 1) / 2);
        var request = SqlQueryRequest.FromSql($"SELECT COUNT(*), SUM({sum}) FROM {from}");
        var folder = Directory.CreateTempSubdirectory("join-grants-");
        try
        {
            await using var engine = SqlDatabaseEngine.Create("join-grants",
                new() { TempDirectory = folder.FullName, StatementTempSpaceQuota = 64 << 20 });
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await session.ExecuteAsync("CREATE TABLE r(k INT, body TEXT)", cancellationToken: CancellationToken.None);
            await session.ExecuteAsync("INSERT INTO r SELECT n, RPAD('x',200,'x') " +
                "FROM GENERATE_SERIES(1,500) AS s(n)", cancellationToken: CancellationToken.None);
            if (duplicates)
            {
                await session.ExecuteAsync("INSERT INTO r VALUES (1,RPAD('x',200,'x'))",
                    cancellationToken: CancellationToken.None);
            }
            var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted,
                CancellationToken.None);
            try
            {
                // Act. Look upwards for the first success. A binary search across the whole
                // range could miss a successful interval followed by a refusal.
                const int spillFloor = 262144;
                int low = 0, first = 4096;
                bool hashed = false, sweeping = false, moved = false;
                var transitions = new System.Collections.Generic.List<string>();
                if (duplicates)
                {
                    SqlPlanExecutor.ObserveHashSpill = (phase, _) => { if (phase == "join-move") { moved = true; } };
                }
                while (!await RunsAsync(first))
                {
                    low = first;
                    first = Next(first);
                    first.ShouldBeLessThanOrEqualTo(4 * spillFloor, from);
                }
                while (first - low > 1)
                {
                    int middle = (low + first) / 2;
                    if (await RunsAsync(middle)) { first = middle; }
                    else { low = middle; }
                }

                // Assert. Loops can run well below the hash spill floor. Include both
                // the interval up to four times the first grant and the hash transitions.
                sweeping = true;
                int last = Math.Max(first * 4, spillFloor * 4);
                for (int grant = first; ; grant = Math.Min(last, Next(grant)))
                {
                    (await RunsAsync(grant)).ShouldBeTrue(
                        $"First success at {first} bytes, refused at {grant} bytes, wide={wide}, {from}");
                    if (grant == last) { break; }
                }
                hashed.ShouldBeTrue(from);
                if (duplicates) { moved.ShouldBeTrue(string.Join(Environment.NewLine, transitions)); }

                static int Next(int grant)
                {
                    int next = grant + Math.Max(1, grant * 3 / 100);
                    return grant < spillFloor ? Math.Min(next, spillFloor) : next;
                }

                async Task<bool> RunsAsync(int grant)
                {
                    // Cost and execute with a fresh grant on the same catalog and snapshot.
                    // Neither the seed statements nor the temporary quota vary with the grant.
                    var bindings = new SqlBoundTableCache(database.Catalog, database.Definitions.NativeFunctions)
                    {
                        Engine = engine,
                        StatementMemoryBudget = grant,
                    };
                    var executor = new SqlQueryExecutor(database.DataStorage, database.Catalog,
                        database.IndexManager, bindings);
                    var statement = new SqlStatementContext(transaction, database.Coordinator);
                    var metrics = statement.Metrics;
                    try
                    {
                        await using var rows = (DatabaseResultSet)await executor.ExecuteAsync(request,
                            statement, CancellationToken.None, session);
                        int seen = 0;
                        await foreach (var row in rows.GetRowsAsync(CancellationToken.None))
                        {
                            seen++;
                            row.GetValue(0).ShouldBe((long)count);
                            Convert.ToInt64(row.GetValue(1), CultureInfo.InvariantCulture).ShouldBe(total);
                        }
                        seen.ShouldBe(1);
                        bool allHashes = metrics.JoinAccessPaths.Count == names.Length - 1 &&
                            metrics.JoinAccessPaths.All(path => path == "join-hash");
                        hashed |= allHashes;
                        if (duplicates && grant >= spillFloor)
                        {
                            transitions.Add($"{grant} {metrics.PeakHashMemoryBytes} {string.Join('|', metrics.JoinAccessPaths)} " +
                                $"spilled={SqlHashSpillMetrics.For(metrics)?.JoinSpilled}");
                        }
                        return true;
                    }
                    catch (SqlExecutionException error) when (error.Diagnostics[0].Code == "CS05067")
                    {
                        if (sweeping)
                        { throw new InvalidOperationException($"First success at {first}, refused at {grant}, {from}", error); }
                        return false;
                    }
                    finally
                    {
                        metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
                        metrics.HashMemoryBytes.ShouldBe(0);
                    }
                }
            }
            finally
            {
                if (duplicates) { SqlPlanExecutor.ObserveHashSpill = null; }
                await database.Coordinator.RollbackAsync(transaction, CancellationToken.None);
            }
        }
        finally { folder.Delete(recursive: true); }
    }
}
