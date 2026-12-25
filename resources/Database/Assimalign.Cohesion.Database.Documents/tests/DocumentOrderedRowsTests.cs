using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// The rows that are kept for a page are the first rows of the whole input in its order.
/// </summary>
public sealed class DocumentOrderedRowsTests
{
    private static readonly OqlOrdering[] _ordering = [new(new OqlLiteralExpression(1), false), new(new OqlLiteralExpression(2), true)];

    [Theory(DisplayName = "Cohesion Test [Documents] - Ordered rows: a page holds the first rows of a stable sort")]
    [InlineData(1, null)]
    [InlineData(2, 1)]
    [InlineData(3, 7)]
    [InlineData(4, 40)]
    [InlineData(5, 500)]
    public void Add_RandomKeys_ShouldKeepTheFirstRows(int seed, int? capacity)
    {
        // Arrange: the few values make many keys equal.
        var random = new Random(seed);
        var rows = new DocumentOrderedRows<int>(_ordering, capacity);
        var arrived = new List<(int Row, decimal First, decimal Second)>();

        for (int row = 0; row < 400; row++)
        {
            var (first, second) = ((decimal)random.Next(5), (decimal)random.Next(5));
            arrived.Add((row, first, second));
            int[] expected = [.. arrived.OrderBy(entry => entry.First).ThenByDescending(entry => entry.Second)
                .Take(capacity ?? int.MaxValue).Select(entry => entry.Row)];

            // Act
            bool isAdmitted = rows.Admits([first, second]);
            if (isAdmitted)
            {
                rows.TryRemoveLast(out _);
                rows.Add(row, [first, second]);
            }

            // Assert
            isAdmitted.ShouldBe(expected.Contains(row));
            rows.Count.ShouldBe(expected.Length);
            if (row == 399) { rows.ToOrderedList().ShouldBe(expected); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Ordered rows: each comparison is announced, and its failure is reported as it is")]
    [InlineData(null)]
    [InlineData(3)]
    public void ToOrderedList_ComparisonFails_ShouldThrowTheFailure(int? capacity)
    {
        // Arrange
        int comparisons = 0;
        bool fails = false;
        var rows = new DocumentOrderedRows<int>(_ordering, capacity, () =>
        {
            comparisons++;
            if (fails) { throw new DocumentPlanningException("CD05020", "no work left"); }
        });
        for (int row = 0; row < 3; row++) { rows.Add(row, [(decimal)-row, 0m]); }

        // Act
        fails = true;
        var failure = Should.Throw<DocumentPlanningException>(() => rows.ToOrderedList());

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05020");
        comparisons.ShouldBeGreaterThan(0);
    }
}
