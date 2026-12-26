using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphWriteTableTests
{
    private const int rows = 50;

    [Fact(DisplayName = "Cohesion Test [Graph] - Write table: Should give back the memory of each row when the reader moves on")]
    public async Task DrainAsync_ReaderMovesOn_ShouldReleaseTheRowAsync()
    {
        // Arrange
        var budget = new GraphPlanExecutor.ExpansionBudget();
        using var table = new GraphWriteTable(budget, CancellationToken.None);
        await table.ReplaceAsync(budget, CancellationToken.None, ReadRowsAsync());
        var retained = new List<long>();

        // Act
        await foreach (var row in table.DrainAsync(CancellationToken.None)) { retained.Add(budget.Memory.RetainedBytes); }
        retained.Add(budget.Memory.RetainedBytes);

        // Assert: every row but the last gives back the same number of bytes, and nothing stays after the last one.
        long weight = retained[0] - retained[1];
        weight.ShouldBeGreaterThan(64);
        retained.Take(rows).ShouldBe(Enumerable.Range(0, rows).Select(read => retained[0] - (read * weight)));
        retained[rows].ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Write table: Should build the next table while the last one gives way")]
    public async Task ReplaceAsync_RowsOfTheTableItself_ShouldHoldOneTableAsync()
    {
        // Arrange
        var budget = new GraphPlanExecutor.ExpansionBudget();
        using var table = new GraphWriteTable(budget, CancellationToken.None);
        await table.ReplaceAsync(budget, CancellationToken.None, ReadRowsAsync());
        long one = budget.Memory.RetainedBytes;

        // Act
        await table.ReplaceAsync(budget, CancellationToken.None, table.DrainAsync(CancellationToken.None));

        // Assert: only the row that is being copied is in both tables.
        budget.Memory.PeakRetainedBytes.ShouldBeInRange(one + 1, one + (2 * one / rows));
        budget.Memory.RetainedBytes.ShouldBe(one);
        table.Bindings.Select(row => row["k"]).ShouldBe(Enumerable.Range(0, rows).Select(k => (object?)(long)k));
    }

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> ReadRowsAsync()
    {
        for (int k = 0; k < rows; k++)
        {
            await Task.CompletedTask;
            yield return new Dictionary<string, object?>(StringComparer.Ordinal) { ["k"] = (long)k, ["text"] = "a text of the row" };
        }
    }
}
