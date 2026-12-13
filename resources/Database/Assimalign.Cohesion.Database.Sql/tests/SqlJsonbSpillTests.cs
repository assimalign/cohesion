using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonbSpillTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB sort and hash spills preserve structural order and representative scale")]
    public async Task Execute_SpilledSortAndAggregate_ShouldPreserveOrderEqualityAndScaleAsync()
    {
        // Arrange two passes over a heap in descending numeric order. Each second spelling
        // has the same structural identity, after the first pass has already forced spill.
        const int groups = 1650;
        string directory = Path.Combine(Path.GetTempPath(), "sql-jsonb-spill-" + Guid.NewGuid().ToString("N"));
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("jsonb-spill");
            builder.Options.StatementMemoryBudget = 262144;
            builder.Options.TempDirectory = directory;
            builder.Options.StatementTempSpaceQuota = 8 * 1024 * 1024;
            await using var engine = await builder.BuildAsync();
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await session.ExecuteAsync("CREATE TABLE docs(id INT, doc JSONB)", cancellationToken: CancellationToken.None);
            for (int start = 0; start < 2 * groups; start += 100)
            {
                var rows = Enumerable.Range(start, Math.Min(100, 2 * groups - start)).Select(id =>
                    $"({id},'{Document(groups - 1 - id % groups, second: id >= groups)}')");
                await session.ExecuteAsync("INSERT INTO docs VALUES" + string.Join(',', rows), cancellationToken: CancellationToken.None);
            }

            // Act / Assert the sorter emits both stored spellings, with their numeric key
            // as the major order and the integer ID as an explicit tie breaker.
            await using (var ordered = (DatabaseResultSet)await session.ExecuteAsync(
                "SELECT doc,id FROM docs ORDER BY doc,id", cancellationToken: CancellationToken.None))
            {
                int count = 0;
                await foreach (var row in ordered.GetRowsAsync(CancellationToken.None))
                {
                    int number = count / 2;
                    bool second = count % 2 == 1;
                    row.GetInt32(1).ShouldBe(groups - 1 - number + (second ? groups : 0));
                    Encoding.UTF8.GetString(row.GetBytes(0).Span).ShouldBe(Document(number, second));
                    count++;
                }
                count.ShouldBe(2 * groups);
                var spill = SqlSortSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull();
                spill.Runs.ShouldBeGreaterThan(1);
                spill.PeakBytes.ShouldBeGreaterThan(0);
            }

            // Act / Assert hash replay combines equals across spills and returns the
            // canonical text of the first occurrence. Validate the entire group set.
            var expected = Enumerable.Range(0, groups).Select(number => Document(number, second: false)).ToHashSet(StringComparer.Ordinal);
            await using var aggregated = (DatabaseResultSet)await session.ExecuteAsync(
                "SELECT doc,COUNT(*) FROM docs GROUP BY doc", cancellationToken: CancellationToken.None);
            await foreach (var row in aggregated.GetRowsAsync(CancellationToken.None))
            {
                row.GetInt64(1).ShouldBe(2L);
                expected.Remove(Encoding.UTF8.GetString(row.GetBytes(0).Span)).ShouldBeTrue();
            }
            expected.ShouldBeEmpty();
            var hash = SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull();
            hash.Batches.ShouldBeGreaterThan(0L);
            hash.PeakBytes.ShouldBeGreaterThan(0L);
        }
        finally
        {
            if (Directory.Exists(directory)) { Directory.Delete(directory, recursive: true); }
        }
    }

    private static string Document(int number, bool second)
        => "{\"n\": " + number.ToString(CultureInfo.InvariantCulture) + (second ? ".500}" : ".50}");
}
