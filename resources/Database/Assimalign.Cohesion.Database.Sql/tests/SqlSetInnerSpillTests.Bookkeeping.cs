using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSetInnerSpillTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Execution buffers and statement metrics have no weak spill registry (#1872)")]
    public void ExecuteAsync_SpillStorage_ShouldKeepWeakTablesOffFittingPaths()
    {
        // Check the declarations as well as exercising the paths below. A missed
        // TryGetValue allocates nothing, so an allocation pin alone cannot detect it.
        static string ExecutionDirectory([CallerFilePath] string file = "")
            => Path.Combine(Path.GetDirectoryName(file)!, "..", "src", "Internal", "Execution");

        var owners = new List<string>();
        foreach (var file in Directory.EnumerateFiles(ExecutionDirectory(), "*.cs"))
        {
            foreach (string line in File.ReadLines(file))
            {
                if (line.Contains("ConditionalWeakTable<", StringComparison.Ordinal)) { owners.Add(Path.GetFileName(file)); }
            }
        }

        owners.Sort(StringComparer.Ordinal);
        owners.ShouldBe([
            "SqlDeferredForeignKeys.cs", "SqlJsonPathExecution.cs",
            "SqlPlanExecutor.Cardinality.cs", // looks at an index, taken only by a join search that needs them
            "SqlPlanExecutor.DistinctOn.cs",
            "SqlPlanExecutor.cs", "SqlPlanExecutor.cs", // partial indexes and null-key deletes
            "SqlSpillLifetime.cs", "SqlSpillLifetime.cs", // session and engine cleanup
            "SqlSpilledResultSet.cs", // retained relation lists, gated by this statement
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Fitting scan, loop, UNION ALL and sort keep their allocations and empty spill state before and after spills (#1872)")]
    public async Task ExecuteAsync_FittingShapes_ShouldIgnoreEarlierSpills()
    {
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, ExecuteAsync_FittingShapes_ShouldIgnoreEarlierSpills);
            return;
        }

        // Use the same prepared plan and fresh context per execution as the archived set/inner pins.
        var builder = SqlDatabaseEngine.CreateBuilder("fitting-spill-state");
        builder.Options.TempDirectory = Path.Combine(_root, "temp");
        builder.Options.StatementMemoryBudget = 262144;
        await using var engine = await builder.BuildAsync();
        SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db");
        database.Catalog.ForceValueSortForTest = true;
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session, 64);
        await session.ExecuteAsync("CREATE TABLE big(id INT)");
        for (int start = 0; start < 4096; start += 128)
        {
            await session.ExecuteAsync("INSERT INTO big VALUES" + string.Join(',', Enumerable.Range(start, 128).Select(i => $"({i})")));
        }

        await CheckFittingAsync();
        foreach (string sql in new[] { "SELECT o.id,big.id FROM o CROSS JOIN big", "SELECT id FROM big UNION ALL SELECT id FROM big",
            "SELECT id FROM big ORDER BY id DESC", "SELECT id FROM big" })
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
            result.ShouldBeOfType<SqlSpilledResultSet>();
            session.LastStatementMetrics!.Spill.ShouldNotBeNull();
        }
        await CheckFittingAsync();

        async Task CheckFittingAsync()
        {
            var transaction = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
            try
            {
                Check("SELECT id FROM t", 64, 13176000);
                Check("SELECT o.id,t.id FROM o CROSS JOIN t", 192, 36808000);
                Check("SELECT id FROM t UNION ALL SELECT id FROM t", 128, 47800000);
                Check("SELECT id FROM t ORDER BY id DESC", 64, 18568000);
            }
            finally { await database.Coordinator.RollbackAsync(transaction, CancellationToken.None); }

            void Check(string sql, int expectedRows, long pin)
            {
                var request = SqlQueryRequest.FromSql(sql);
                var plan = new SqlPlanner(database.Catalog, null, database.Definitions.Functions).Plan(request.Statement.SqlExpression);
                Measure(100);
#if !DEBUG
                long minimum = long.MaxValue;
                for (int round = 0; round < 3; round++) { minimum = Math.Min(minimum, Measure(1000)); }
                minimum.ShouldBe(pin, sql);
#endif
                long Measure(int count)
                {
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 0; i < count; i++)
                    {
                        var context = new SqlStatementContext(transaction, database.Coordinator).WithSession(session);
                        var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
                        var pending = executor.ExecuteRootAsync(plan, context, CancellationToken.None, session);
                        if (!pending.IsCompletedSuccessfully) { throw new InvalidOperationException(sql); }
                        var result = (SqlMaterializedResultSet)pending.GetAwaiter().GetResult();
                        if (result.Rows.Count != expectedRows) { throw new InvalidOperationException(sql); }
                        result.DisposeAsync().GetAwaiter().GetResult();
                        if (context.Metrics.Spill is not null || context.Metrics.HashMemoryBytes != 0)
                        { throw new InvalidOperationException(sql); }
                    }
                    return GC.GetAllocatedBytesForCurrentThread() - before;
                }
            }
        }
    }
}
