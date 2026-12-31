using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Compares the search for the order of a join with costs worked out by hand and with every order that is possible.
/// </summary>
public sealed class SqlLinearJoinSearchTests
{
    private const int loop = SqlLinearJoinSearch.Loop;
    private const int hash = SqlLinearJoinSearch.Hash;

    /// <summary>
    /// Adds up the cost of two tables of 100 and 1,000 rows whose columns have 100 and 50 values, so that 1,000 pairs match.
    /// </summary>
    /// <param name="first">The first table.</param>
    /// <param name="method">How the join finds the rows of the second table.</param>
    /// <param name="expected">The cost.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: the cost adds the reads, the compared pairs and the joined rows")]
    [InlineData(0, hash, 500 + 100 + (5000 + 6000 + 400) + 5000)]
    [InlineData(0, loop, 500 + 100 + (5000 + 350_000) + 5000)]
    [InlineData(0, 0, 500 + 100 + 100 * (11 + 20 * 13) + 5000)]
    [InlineData(1, hash, 5000 + 1000 + (500 + 600 + 4000) + 5000)]
    public void Cost_TwoTables_ShouldAddReadsPairsAndRows(int first, int method, double expected)
    {
        // Arrange
        var graph = Graph([Table(100, partners: 2), Table(1000, partners: 1, indexes: Index(1, 20))], [Equal((0, 100), (1, 50))]);

        // Act
        double cost = SqlLinearJoinSearch.Cost(graph, [new(first, loop), new(1 - first, method)]);

        // Assert
        cost.ShouldBe(expected, 1e-6 * expected);
    }

    /// <summary>
    /// Adds a condition that keeps a quarter of the 1,000 pairs with equal keys. The other 750 are compared all the same.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sql] - Linear join search: a hash pays for the pairs that another condition refuses")]
    public void Cost_ConditionBesideTheKey_ShouldCountTheRefusedPairs()
    {
        // Arrange
        var graph = Graph([Table(100, partners: 2), Table(1000, partners: 1)], [Equal((0, 100), (1, 50))], [new(3, Math.Log(0.25))]);

        // Act
        double cost = SqlLinearJoinSearch.Cost(graph, [new(0, loop), new(1, hash)]);

        // Assert
        cost.ShouldBe(500 + 100 + (5000 + 6000 + 400 + 750 * 3.5) + 250 * 5, 0.01);
    }

    /// <summary>
    /// Joins tables of 100, 1,000 and 10,000 rows by one value. The first and the last are related only over the middle one.
    /// </summary>
    /// <param name="order">The tables in the order of the join.</param>
    /// <param name="methods">How the join finds the rows of each table.</param>
    /// <param name="expected">The cost without the reads.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: equal columns relate only the tables whose link is in the join")]
    [InlineData(new[] { 0, 1, 2 }, new[] { loop, hash, hash }, 100 + (6000 + 400) + 500 + (60_000 + 400) + 500)]
    [InlineData(new[] { 0, 2, 1 }, new[] { loop, loop, hash }, 100 + 3_500_000 + 5_000_000 + (6000 + 4_000_000) + 500)]
    [InlineData(new[] { 2, 1, 0 }, new[] { loop, hash, hash }, 10_000 + (6000 + 40_000) + 5000 + (600 + 4000) + 500)]
    public void Cost_ThreeEqualColumns_ShouldFollowTheirLinks(int[] order, int[] methods, double expected)
    {
        // Arrange
        var tables = new[] { Table(100, partners: 2), Table(1000, partners: 5), Table(10_000, partners: 2) };
        for (int i = 0; i < tables.Length; i++) { tables[i] = tables[i] with { ReadCost = 0 }; }
        var graph = Graph(tables, [new([0, 1, 2], [Math.Log(100), Math.Log(1000), Math.Log(10_000)], [0b010, 0b101, 0b010])]);

        // Act
        double cost = SqlLinearJoinSearch.Cost(graph, order.Zip(methods, static (input, method) => new SqlLinearJoinStep(input, method)).ToArray());

        // Assert
        cost.ShouldBe(expected, 1e-6 * expected);
    }

    /// <summary>
    /// Reads a part of 1,000 joined rows. The first table and the work on each row end early, the hash is built whole.
    /// </summary>
    /// <param name="limit">The rows that the statement reads.</param>
    /// <param name="part">The part of the join that counts.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: EXISTS pays for the hash and for at least half of the join")]
    [InlineData(1, 0.5)]
    [InlineData(500, 0.5)]
    [InlineData(800, 0.8)]
    [InlineData(5000, 1)]
    public void Cost_LimitedJoin_ShouldCountThePartThatIsRead(double limit, double part)
    {
        // Arrange
        var graph = Graph([Table(100, partners: 2), Table(1000, partners: 1)], [Equal((0, 100), (1, 50))], limit: limit);

        // Act
        double cost = SqlLinearJoinSearch.Cost(graph, [new(0, loop), new(1, hash)], exists: true);

        // Assert
        cost.ShouldBe(part * (500 + 100) + (5000 + 6000 + part * 400) + part * 5000, 1e-6);
    }

    /// <summary>
    /// Runs a join for each row of another query. The hash of a table stays, so each run pays a part of its build.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sql] - Linear join search: a hash that several runs share costs each run a part of its build")]
    public void Cost_SharedHash_ShouldCountAPartOfTheBuild()
    {
        // Arrange
        var graph = Graph([Table(100, partners: 2), Table(1000, partners: 1) with { BuildShare = 0.1 }], [Equal((0, 100), (1, 50))]);

        // Act
        double cost = SqlLinearJoinSearch.Cost(graph, [new(0, loop), new(1, hash)]);

        // Assert
        cost.ShouldBe(500 + 100 + (0.1 * (5000 + 6000) + 400) + 5000, 1e-6);
    }

    /// <summary>
    /// Compares 1,000 rows with a table that is expected to have one row, on either side of the loop.
    /// </summary>
    /// <param name="first">The rows of the first table.</param>
    /// <param name="isFirstSmall">Whether the first table is known to be small.</param>
    /// <param name="isSecondSmall">Whether the second table is known to be small.</param>
    /// <param name="limit">The rows that the statement reads.</param>
    /// <param name="pairs">The pairs that the loop counts.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a loop counts at least forty rows on both sides unless one is known to be small")]
    [InlineData(1, false, false, double.PositiveInfinity, 40_000)]
    [InlineData(1, true, false, double.PositiveInfinity, 1000)]
    [InlineData(1, false, true, double.PositiveInfinity, 1000)]
    [InlineData(1000, false, false, double.PositiveInfinity, 40_000)]
    [InlineData(1000, true, false, double.PositiveInfinity, 1000)]
    [InlineData(1000, false, true, double.PositiveInfinity, 1000)]
    [InlineData(1, false, false, 1, 20_000)]
    [InlineData(1000, false, false, 1, 20_000)]
    public void Cost_LoopWithOneRow_ShouldCountAtLeastForty(double first, bool isFirstSmall, bool isSecondSmall, double limit, double pairs)
    {
        // Arrange
        double second = 1000 / first, part = double.IsPositiveInfinity(limit) ? 1 : 0.5, chance = 1 - 0.5 * Math.Exp(-first);
        var graph = Graph([Table(first) with { IsSmall = isFirstSmall }, Table(second) with { IsSmall = isSecondSmall }], [], limit: limit);

        // Act
        double cost = SqlLinearJoinSearch.Cost(graph, [new(0, loop), new(1, loop)], exists: true);

        // Assert
        cost.ShouldBe(part * (first * 5 + first) + chance * (second * 5 + pairs * 3.5 + part * 1000 * 5), 1e-6);
    }

    /// <summary>
    /// Adds a table of 1,000 rows to a join of two tables. A table or a join with ln 2 expected rows is empty half of the time.
    /// </summary>
    /// <param name="first">The rows that are expected in the first table.</param>
    /// <param name="second">The rows that are expected in the second table.</param>
    /// <param name="share">The part of the pairs of these two that match.</param>
    /// <param name="part">The part of the work of the last step that counts.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: half of a step counts, the other half with the chance that a row reaches it")]
    [InlineData(1000, 1000, 1, 1)]
    [InlineData(0.6931471805599453, 1000, 1, 0.75)]
    [InlineData(1000, 0.6931471805599453, 1, 0.75)]
    [InlineData(0.6931471805599453, 0.6931471805599453, 1000, 0.625)]
    [InlineData(1000, 1000, 0.6931471805599453e-6, 0.75)]
    [InlineData(1e-9, 1000, 1, 0.5)]
    public void Cost_TablesThatMayBeEmpty_ShouldCountTheChanceOfARow(double first, double second, double share, double part)
    {
        // Arrange
        var graph = Graph([Table(first), Table(second), Table(1000)], [], [new(0b011, Math.Log(share))]);
        SqlLinearJoinStep[] steps = [new(0, loop), new(1, loop), new(2, hash)];

        // Act
        double last = SqlLinearJoinSearch.Cost(graph, steps) - SqlLinearJoinSearch.Cost(graph, steps.AsSpan(0, 2));

        // Assert
        double rows = first * second * share;
        last.ShouldBe(part * (5000 + 6000 + Math.Max(1, rows) * 4 + Math.Max(1, rows * 1000) * 5), 1e-6 * last);
    }

    /// <summary>
    /// Keeps the rows of a table that does not fit in memory.
    /// </summary>
    /// <param name="method">How the join finds the rows of the table.</param>
    /// <param name="added">What each unit of the weight adds.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a table that does not fit in memory costs more in a hash and in a loop")]
    [InlineData(hash, (1000 + 100) * 270d)]
    [InlineData(loop, (1 + 100) * 1000 * 15d)]
    [InlineData(0, 0d)]
    public void Cost_TableThatDoesNotFit_ShouldAddTheTemporaryFile(int method, double added)
    {
        // Arrange
        SqlLinearJoinStep[] steps = [new(0, loop), new(1, method)];
        double Cost(double memory, double weight) => SqlLinearJoinSearch.Cost(Graph([Table(100, partners: 2),
            Table(1000, partners: 1, indexes: Index(1, 20)) with { Bytes = 5000 }], [Equal((0, 100), (1, 50))])
            with { Memory = memory, Overflow = weight }, steps);

        // Act
        double fits = Cost(5000, SqlLinearJoinSearch.Fails), spills = Cost(4999, SqlLinearJoinSearch.Spills), fails = Cost(4999, SqlLinearJoinSearch.Fails);

        // Assert
        (spills - fits).ShouldBe(added, 1e-3);
        fails.ShouldBe(fits + 1e6 * added, 1e-6 * fails);
    }

    /// <summary>
    /// Keeps tables of 5,000 and 100 bytes, the larger one first.
    /// </summary>
    /// <param name="memory">The bytes that both together may take.</param>
    /// <param name="weight">The weight of rows that do not fit.</param>
    /// <param name="added">What the order costs more than with memory for both.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a table has to fit beside the tables that are kept before it")]
    [InlineData(5100, SqlLinearJoinSearch.Spills, 0d)]
    [InlineData(5099, SqlLinearJoinSearch.Spills, (10 + 1000) * 270d)]
    [InlineData(4999, SqlLinearJoinSearch.Spills, (1000 + 100) * 270d)]
    [InlineData(5099, SqlLinearJoinSearch.Fails, (10 + 1000) * 270e6)]
    [InlineData(4999, SqlLinearJoinSearch.Fails, (1000 + 100 + 10 + 1000) * 270e6)]
    public void Cost_SecondKeptTable_ShouldCountTheFirstOne(double memory, double weight, double added)
    {
        // Arrange
        var graph = Graph([Table(100, partners: 0b110), Table(1000, partners: 1) with { Bytes = 5000 }, Table(10, partners: 1) with { Bytes = 100 }],
            [Equal((0, 100), (1, 50)), Equal((0, 10), (2, 10))]);
        SqlLinearJoinStep[] steps = [new(0, loop), new(1, hash), new(2, hash)];

        // Act
        double cost = SqlLinearJoinSearch.Cost(graph with { Memory = memory, Overflow = weight }, steps);

        // Assert
        cost.ShouldBe(SqlLinearJoinSearch.Cost(graph, steps) + added, 1e-9 * cost);
    }

    /// <summary>
    /// Asks an index of three columns for a seek with the values of different sets of tables.
    /// </summary>
    /// <param name="before">The tables that are in the join, as a mask.</param>
    /// <param name="fetched">The rows of a seek, or a negative number when there is none.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a seek uses the leading columns that the join already gives")]
    [InlineData(0b0001, 100)]
    [InlineData(0b0011, 10)]
    [InlineData(0b0111, 1)]
    [InlineData(0b0101, 100)]
    [InlineData(0b1000, 100)]
    [InlineData(0b0110, -1)]
    public void ProbeCost_SetOfTables_ShouldUseTheLeadingColumns(ulong before, double fetched)
    {
        // Arrange
        var index = new SqlLinearJoinIndex([0b1001, 0b0010, 0b0100], [100, 10, 1]);

        // Act
        double cost = index.ProbeCost(before);

        // Assert
        cost.ShouldBe(fetched < 0 ? double.PositiveInfinity : 11 + fetched * 13);
    }

    /// <summary>
    /// Joins tables that are alike. Every order costs the same, so nothing has to change.
    /// </summary>
    /// <param name="count">The number of tables.</param>
    /// <param name="isRelated">Whether every table has to equal the next one.</param>
    /// <param name="isGreedy">Whether the search follows a few starts.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: of equally good orders the written one stays")]
    [InlineData(2, true, false)]
    [InlineData(5, true, false)]
    [InlineData(8, false, false)]
    [InlineData(2, true, true)]
    [InlineData(9, true, true)]
    [InlineData(64, true, true)]
    [InlineData(64, false, true)]
    public void Find_EqualTables_ShouldKeepTheWrittenOrder(int count, bool isRelated, bool isGreedy)
    {
        // Arrange
        ulong all = ulong.MaxValue >> (64 - count);
        var tables = Enumerable.Range(0, count).Select(input => Table(1, partners: isRelated ? all & ~(1ul << input) : 0)).ToArray();
        SqlLinearJoinClass[] classes = isRelated
            ? [new([.. Enumerable.Range(0, count)], new double[count], [.. tables.Select(static table => table.Partners)])] : [];

        // Act
        var found = SqlLinearJoinSearch.Find(Graph(tables, classes), isGreedy, CancellationToken.None);

        // Assert
        found.Steps.Select(static step => step.Input).ShouldBe(Enumerable.Range(0, count));
    }

    /// <summary>
    /// Offers a table of two rows, for which a loop is the least work. Only a proof of its size makes the loop safe.
    /// </summary>
    /// <param name="isSmall">Whether the size is known.</param>
    /// <param name="isRelated">Whether an equality gives a key.</param>
    /// <param name="method">The expected method.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a loop takes the place of a hash only for a table that is known to be small")]
    [InlineData(true, true, loop)]
    [InlineData(false, true, hash)]
    [InlineData(false, false, loop)]
    public void Find_TableOfTwoRows_ShouldLoopOnlyWhenItIsKnownToBeSmall(bool isSmall, bool isRelated, int method)
    {
        // Arrange
        var graph = Graph([Table(1, partners: isRelated ? 2ul : 0), Table(1, partners: isRelated ? 1ul : 0) with { IsSmall = isSmall }],
            isRelated ? [Equal((0, 1), (1, 1))] : []);

        // Act
        var found = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None);

        // Assert
        found.Steps.ShouldBe([new(0, loop), new(1, method)]);
    }

    /// <summary>
    /// Joins a table without an expected row with two larger ones. Only the last one is related with both others.
    /// </summary>
    /// <param name="isSmall">Whether the first table is known to be small.</param>
    /// <param name="order">The expected order.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: an unrelated table follows few rows only when they are known to be few")]
    [InlineData(true, new[] { 0, 1, 2 })]
    [InlineData(false, new[] { 0, 2, 1 })]
    public void Find_UnrelatedTableAfterFewRows_ShouldFollowOnlyAProof(bool isSmall, int[] order)
    {
        // Arrange
        var graph = Graph([Table(0.0001, partners: 0b100) with { IsSmall = isSmall }, Table(330, partners: 0b100), Table(330, partners: 0b011)],
            [Equal((0, 1), (2, 330)), Equal((1, 330), (2, 330))]);

        // Act
        var found = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None);

        // Assert
        found.Steps.Select(static step => step.Input).ShouldBe(order);
    }

    /// <summary>
    /// Joins two tables of one row with a table of 6,000 rows that is related with both. To compare all of them with one row is less
    /// work than to put them into a hash, but only a proof tells that there is one row. A table without a proof comes later.
    /// </summary>
    /// <param name="isFirstSmall">Whether the first table is known to be small.</param>
    /// <param name="isSecondSmall">Whether the second table is known to be small.</param>
    /// <param name="order">The expected order.</param>
    /// <param name="last">How the join finds the rows of the last table.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a large table is compared only behind tables that are all known to be small")]
    [InlineData(true, true, new[] { 0, 1, 2 }, loop)]
    [InlineData(true, false, new[] { 0, 2, 1 }, hash)]
    [InlineData(false, true, new[] { 1, 2, 0 }, hash)]
    [InlineData(false, false, new[] { 0, 1, 2 }, hash)]
    public void Find_LargeTableBehindSmallOnes_ShouldLoopOnlyAfterAProof(bool isFirstSmall, bool isSecondSmall, int[] order, int last)
    {
        // Arrange
        var graph = Graph([Table(1, partners: 0b100) with { IsSmall = isFirstSmall }, Table(1, partners: 0b100) with { IsSmall = isSecondSmall },
            Table(6000, partners: 0b011)], [Equal((0, 1), (2, 6000)), Equal((1, 1), (2, 6000))]);

        // Act
        var exact = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None);
        var greedy = SqlLinearJoinSearch.Find(graph, isGreedy: true, CancellationToken.None);

        // Assert
        exact.Steps.ShouldBe([new(order[0], loop), new(order[1], loop), new(order[2], last)]);
        greedy.Steps.ShouldBe(exact.Steps);
    }

    /// <summary>
    /// Joins a large table with two keys. When one of the two rows is missing, nothing has to be read from the large table.
    /// </summary>
    /// <param name="isGreedy">Whether the search follows a few starts.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a large table is read after all rows that may be missing")]
    [InlineData(false)]
    [InlineData(true)]
    public void Find_TwoKeysBesideALargeTable_ShouldReadItLast(bool isGreedy)
    {
        // Arrange
        var graph = Graph([Table(1, partners: 0b010) with { IsSmall = true }, Table(6000, partners: 0b101),
            Table(1, partners: 0b010) with { IsSmall = true }], [Equal((0, 1), (1, 6000)), Equal((1, 6000), (2, 1))]);

        // Act
        var found = SqlLinearJoinSearch.Find(graph, isGreedy, CancellationToken.None);

        // Assert
        found.Steps.Select(static step => step.Input).ShouldBe([0, 2, 1]);
    }

    /// <summary>
    /// Joins two tables of 10,000 rows by a unique index. All seeks together cost more than a hash, half of them cost less.
    /// </summary>
    /// <param name="limit">The rows that the statement reads.</param>
    /// <param name="method">The expected method.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a statement that stops early prefers an index to a hash")]
    [InlineData(1, 0)]
    [InlineData(double.PositiveInfinity, hash)]
    public void Find_LimitedJoin_ShouldPreferTheIndex(double limit, int method)
    {
        // Arrange
        var graph = Graph([Table(10_000, partners: 2), Table(10_000, partners: 1, indexes: Index(1, 1))], [Equal((0, 10_000), (1, 10_000))], limit: limit);

        // Act
        var found = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None);

        // Assert
        found.Steps.ShouldBe([new(0, loop), new(1, method)]);
    }

    /// <summary>
    /// Joins a large and a small table. Both take the same time in a hash, and the small one takes less memory.
    /// </summary>
    /// <param name="first">The rows of the first table.</param>
    /// <param name="second">The rows of the second table.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a hash keeps the smaller table")]
    [InlineData(1000, 100)]
    [InlineData(100, 1000)]
    [InlineData(5000, 4000)]
    [InlineData(4000, 5000)]
    public void Find_TwoTables_ShouldKeepTheSmallerOne(double first, double second)
    {
        // Arrange
        var graph = Graph([Table(first, partners: 2), Table(second, partners: 1)], [Equal((0, first), (1, second))]);
        int larger = first > second ? 0 : 1;

        // Act
        var exact = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None);
        var greedy = SqlLinearJoinSearch.Find(graph, isGreedy: true, CancellationToken.None);

        // Assert
        exact.Steps.ShouldBe([new(larger, loop), new(1 - larger, hash)]);
        greedy.Steps.ShouldBe(exact.Steps);
    }

    /// <summary>
    /// Joins a large table over a second one with one row. The large one comes last and is kept in a hash when it fits. It is
    /// read row by row otherwise.
    /// </summary>
    /// <param name="memory">The bytes that the rows of the large table may take. They need 1,000.</param>
    /// <param name="overflow">The weight of rows that do not fit.</param>
    /// <param name="order">The expected order.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a table that does not fit in memory is read row by row")]
    [InlineData(1000, SqlLinearJoinSearch.Fails, new[] { 2, 1, 0 })]
    [InlineData(999, SqlLinearJoinSearch.Spills, new[] { 0, 1, 2 })]
    [InlineData(999, SqlLinearJoinSearch.Fails, new[] { 0, 1, 2 })]
    public void Find_LargeTable_ShouldReadItRowByRow(double memory, double overflow, int[] order)
    {
        // Arrange
        var graph = Graph([Table(100_000, partners: 0b010) with { Bytes = 1000 }, Table(10_000, partners: 0b101), Table(1, partners: 0b010)],
            [Equal((0, 10_000), (1, 10_000)), Equal((1, 10_000), (2, 1))]) with { Memory = memory, Overflow = overflow };

        // Act
        var exact = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None);
        var greedy = SqlLinearJoinSearch.Find(graph, isGreedy: true, CancellationToken.None);

        // Assert
        exact.Steps.Select(static step => step.Input).ShouldBe(order);
        greedy.Steps.ShouldBe(exact.Steps);
    }

    /// <summary>
    /// Joins a large table with two others that have a unique index. A hash is the better way to both, as long as both fit.
    /// </summary>
    /// <param name="memory">The bytes that all kept rows may take. The two tables need 1,000 and 2,000.</param>
    /// <param name="overflow">The weight of rows that do not fit.</param>
    /// <param name="second">The expected method of the second table.</param>
    /// <param name="third">The expected method of the third table.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: of two tables that fit only alone one is read by its index")]
    [InlineData(3000, SqlLinearJoinSearch.Fails, hash, hash)]
    [InlineData(2999, SqlLinearJoinSearch.Fails, hash, 0)]
    [InlineData(2999, SqlLinearJoinSearch.Spills, hash, 0)]
    [InlineData(1000, SqlLinearJoinSearch.Fails, hash, 0)]
    [InlineData(999, SqlLinearJoinSearch.Fails, 0, 0)]
    public void Find_TwoTablesThatFitAlone_ShouldKeepOneOfThem(double memory, double overflow, int second, int third)
    {
        // Arrange
        var graph = Graph([Table(10_000, partners: 0b110) with { Bytes = 100_000 }, Table(1000, partners: 1, indexes: Index(1, 1)) with { Bytes = 1000 },
            Table(2000, partners: 1, indexes: Index(1, 1)) with { Bytes = 2000 }],
            [Equal((0, 1000), (1, 1000)), Equal((0, 2000), (2, 2000))]) with { Memory = memory, Overflow = overflow };

        // Act
        var exact = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None);
        var greedy = SqlLinearJoinSearch.Find(graph, isGreedy: true, CancellationToken.None);

        // Assert
        exact.Steps.ShouldBe([new(0, loop), new(1, second), new(2, third)]);
        greedy.Steps.ShouldBe(exact.Steps);
    }

    /// <summary>
    /// Joins a chain of three tables. The first one has a row half of the time, and only one of the others fits in memory. A hash of
    /// the last one saves more than a hash of the second one, so the second one is read by its index. Both count with that chance.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sql] - Linear join search: an index step that saves memory counts with the chance of a row")]
    public void Find_IndexStepBeforeAKeptTable_ShouldCountItsChance()
    {
        // Arrange
        var graph = Graph([Table(Math.Log(2), partners: 0b010), Table(1000, partners: 0b101, indexes: Index(0b001, 900)) with { Bytes = 1000 },
            Table(2000, partners: 0b010, indexes: Index(0b010, 1850)) with { Bytes = 2000 }],
            [Equal((0, 1), (1, 1000)), Equal((1, 1000), (2, 2000))]) with { Memory = 2000 };

        // Act
        var found = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None);

        // Assert
        found.Steps.ShouldBe([new(0, loop), new(1, 0), new(2, hash)]);
        CheckOrder(graph, found, "the found order");
    }

    /// <summary>
    /// Joins three tables of 1,000 bytes, and only a hash finds the rows of the first one. The other two are joined fastest by a
    /// hash as well, which leaves no memory for the first one. By the index of the second table they take none.
    /// </summary>
    /// <param name="memory">The bytes that all kept rows may take.</param>
    /// <param name="overflow">The weight of rows that do not fit.</param>
    /// <param name="order">The expected order.</param>
    /// <param name="second">The expected method of the second table in this order.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a dearer way to two tables is taken when it leaves memory for the third")]
    [InlineData(2000, SqlLinearJoinSearch.Fails, new[] { 1, 2, 0 }, hash)]
    [InlineData(1999, SqlLinearJoinSearch.Fails, new[] { 2, 1, 0 }, 0)]
    [InlineData(1999, SqlLinearJoinSearch.Spills, new[] { 2, 1, 0 }, 0)]
    public void Find_TableWithoutIndex_ShouldLeaveMemoryForIt(double memory, double overflow, int[] order, int second)
    {
        // Arrange
        var graph = Graph([Table(140, partners: 0b010) with { Bytes = 1000 }, Table(140, partners: 0b101, indexes: Index(0b100, 1)) with { Bytes = 1000 },
            Table(140, partners: 0b010) with { Bytes = 1000 }],
            [Equal((0, 60), (1, 60)), Equal((1, 140), (2, 25))]) with { Memory = memory, Overflow = overflow };

        // Act
        var found = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None);

        // Assert
        found.Steps.ShouldBe([new(order[0], loop), new(order[1], second), new(order[2], hash)]);
    }

    /// <summary>
    /// Joins a chain of six tables. Only a hash finds the rows of the last one, and it needs all the memory. Each table between has
    /// an index, although a hash is faster, so there are more ways to the first five tables than the search keeps.
    /// </summary>
    /// <param name="memory">The bytes that all kept rows may take. The last table needs 1,000.</param>
    /// <param name="overflow">The weight of rows that do not fit.</param>
    /// <param name="methods">The expected methods.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: the way that keeps the least is never given up")]
    [InlineData(1100, SqlLinearJoinSearch.Fails, new[] { loop, hash, hash, hash, hash, hash })]
    [InlineData(1000, SqlLinearJoinSearch.Fails, new[] { loop, 0, 0, 0, 0, hash })]
    [InlineData(1000, SqlLinearJoinSearch.Spills, new[] { loop, 0, 0, 0, 0, hash })]
    public void Find_ChainBeforeALargeTable_ShouldLeaveAllMemoryForIt(double memory, double overflow, int[] methods)
    {
        // Arrange
        double[] bytes = [1000, 10, 20, 30, 40, 1000];
        var tables = bytes.Select((size, input) => Table(1000, (input == 0 ? 0 : 1ul << input - 1) | (input == 5 ? 0 : 1ul << input + 1),
            input is 0 or 5 ? [] : [Index(1ul << input - 1, 1)]) with { Bytes = size }).ToArray();
        var graph = Graph(tables, [.. Enumerable.Range(1, 5).Select(static input => Equal((input - 1, 1000), (input, 1000)))])
            with { Memory = memory, Overflow = overflow };

        // Act
        var found = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None);

        // Assert
        found.Steps.ShouldBe(methods.Select(static (method, input) => new SqlLinearJoinStep(input, method)));
    }

    /// <summary>
    /// Searches random joins and tries every order of the tables with every method that a step may use.
    /// </summary>
    /// <param name="count">The number of tables.</param>
    /// <param name="graphs">The number of joins.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: the exact search finds the cheapest of all orders")]
    [InlineData(2, 400)]
    [InlineData(3, 400)]
    [InlineData(4, 200)]
    [InlineData(5, 60)]
    [InlineData(6, 12)]
    public void Find_RandomJoins_ShouldFindTheCheapestOrder(int count, int graphs)
    {
        // Arrange
        var random = new Random(1629 + count);
        int dearer = 0;
        for (int number = 0; number < graphs; number++)
        {
            var graph = RandomGraph(random, count);

            // Act
            var found = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None);

            // Assert
            double least = CheapestOrder(graph);
            // In little memory the search keeps four ways to each set of tables, which can miss the best order.
            found.Cost.ShouldBeInRange(least * (1 - 1e-6), least * (count < 4 || Fits(graph) ? 1 + 1e-6 : 2), $"join {number}");
            if (found.Cost > least * (1 + 1e-6)) { dearer++; }
            CheckOrder(graph, found, $"join {number}");
            found.States.ShouldBe((1 << count) - 1);
        }
        dearer.ShouldBeLessThanOrEqualTo(graphs / 100);
    }

    /// <summary>
    /// Follows a few starts through random joins. The result is an order with its cost, and most of the time a good one.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sql] - Linear join search: the greedy search returns an order with its cost, close to the best one")]
    public void Find_RandomJoinsFromFewStarts_ShouldStayCloseToTheCheapestOrder()
    {
        // Arrange
        var random = new Random(1629);
        int equal = 0, close = 0;
        for (int number = 0; number < 300; number++)
        {
            var graph = RandomGraph(random, 3 + number % 6);
            double least = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None).Cost;

            // Act
            var found = SqlLinearJoinSearch.Find(graph, isGreedy: true, CancellationToken.None);

            // Assert
            CheckOrder(graph, found, $"join {number}");
            if (Fits(graph)) { found.Cost.ShouldBeGreaterThanOrEqualTo(least * (1 - 1e-6), $"join {number}"); }
            if (found.Cost <= least * (1 + 1e-6)) { equal++; }
            if (found.Cost <= least * 1.5) { close++; }
        }
        equal.ShouldBeGreaterThan(270);
        close.ShouldBeGreaterThan(290);
    }

    /// <summary>
    /// Joins nine tables by their keys, which the exact search can do as well. Each join needs another start, rule or move of the
    /// greedy search.
    /// </summary>
    /// <param name="isStar">Whether the first table refers to all others. Otherwise each table refers to the next one.</param>
    /// <param name="isIndexed">Whether the columns that refer to a key have an index too.</param>
    /// <param name="rows">The rows of the tables.</param>
    /// <param name="kept">The rows that the conditions of the tables keep.</param>
    /// <param name="order">The expected order.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: the greedy search finds the cheapest order of nine tables")]
    [InlineData(true, true, new[] { 1e5, 1e3, 1e3, 1e2, 1e5, 1e2, 1e2, 1e4, 1e2 }, new[] { 1e5, 1e2, 1e2, 1e1, 1e4, 1, 1e1, 1e4, 1 },
        new[] { 5, 8, 0, 3, 1, 2, 4, 6, 7 })]
    [InlineData(true, true, new[] { 1e5, 1e5, 1e3, 1e4, 1e5, 1e1, 1e5, 1e2, 1e5 }, new[] { 1e4, 1, 1e1, 1e4, 1e5, 1e1, 1e5, 1e2, 1e5 },
        new[] { 2, 0, 1, 5, 3, 4, 6, 7, 8 })]
    [InlineData(true, true, new[] { 1e5, 1e5, 1e5, 1e5, 1e5, 1e3, 1e2, 1e3, 1e1 }, new[] { 1e5, 1e5, 1e5, 1e5, 1e4, 1e3, 1e1, 1, 1 },
        new[] { 7, 0, 8, 6, 4, 2, 5, 1, 3 })]
    [InlineData(true, true, new[] { 1e5, 1e5, 1e3, 1e1, 1e1, 1e4, 1e1, 1e2, 1e2 }, new[] { 1e3, 1, 1e2, 1, 1, 1e4, 1e1, 1e1, 1 },
        new[] { 8, 0, 4, 1, 7, 2, 3, 6, 5 })]
    [InlineData(true, true, new[] { 1e5, 1e2, 1e1, 1e4, 1e1, 1e1, 1e1, 1e5, 1e2 }, new[] { 1e4, 1, 1e1, 1, 1e1, 1, 1, 1e5, 1 },
        new[] { 1, 0, 5, 6, 3, 8, 4, 7, 2 })]
    [InlineData(true, true, new[] { 1e5, 1e4, 1e2, 1e4, 1e3, 1e1, 1e1, 1e1, 1e2 }, new[] { 1e5, 1e3, 1e2, 1, 1e1, 1e1, 1, 1, 1 },
        new[] { 6, 8, 0, 7, 3, 4, 1, 5, 2 })]
    [InlineData(true, true, new[] { 1e5, 1e2, 1e5, 1e5, 1e1, 1e2, 1e5, 1e3, 1e2 }, new[] { 1e3, 1e2, 1e5, 1, 1e1, 1, 1e4, 1e3, 1e2 },
        new[] { 5, 0, 3, 6, 2, 4, 1, 7, 8 })]
    [InlineData(true, false, new[] { 1e5, 1e5, 1e2, 1e5, 1e4, 1e2, 1e1, 1e5, 1e3 }, new[] { 1e4, 1, 1, 1e5, 1, 1, 1e1, 1e3, 1e3 },
        new[] { 2, 5, 4, 0, 1, 3, 6, 7, 8 })]
    [InlineData(false, true, new[] { 1e5, 1e5, 1e4, 1e3, 1e1, 1e5, 1e2, 1e2, 1e4 }, new[] { 1e4, 1e5, 1e4, 1e1, 1e1, 1, 1e2, 1e1, 1e3 },
        new[] { 4, 5, 6, 7, 8, 3, 2, 1, 0 })]
    [InlineData(false, true, new[] { 1e4, 1e3, 1e4, 1e4, 1e4, 1e2, 1e5, 1e1, 1e5 }, new[] { 1e4, 1e3, 1e2, 1, 1e2, 1e2, 1, 1e1, 1e5 },
        new[] { 5, 6, 4, 3, 2, 1, 7, 8, 0 })]
    [InlineData(false, false, new[] { 1e2, 1e3, 1e5, 1e5, 1e3, 1e2, 1e2, 1e3, 1e5 }, new[] { 1e2, 1e3, 1e5, 1e5, 1e3, 1e2, 1e1, 1, 1e5 },
        new[] { 6, 7, 0, 1, 2, 3, 4, 5, 8 })]
    [InlineData(false, false, new[] { 1e4, 1e4, 1e1, 1e1, 1e5, 1e2, 1e3, 1e5, 1e2 }, new[] { 1e4, 1e4, 1e1, 1e1, 1e5, 1, 1, 1e5, 1e2 },
        new[] { 3, 4, 5, 6, 2, 7, 8, 1, 0 })]
    public void Find_NineTablesFromFewStarts_ShouldFindTheCheapestOrder(bool isStar, bool isIndexed, double[] rows, double[] kept, int[] order)
    {
        // Arrange
        var partners = new ulong[rows.Length];
        var indexes = rows.Select(static _ => new List<SqlLinearJoinIndex>()).ToArray();
        var classes = new List<SqlLinearJoinClass>();
        for (int key = 1; key < rows.Length; key++)
        {
            int column = isStar ? 0 : key - 1;
            double values = Math.Min(rows[column], rows[key]);
            classes.Add(Equal((column, values), (key, rows[key])));
            partners[column] |= 1ul << key;
            partners[key] |= 1ul << column;
            indexes[key].Add(Index(1ul << column, 1));
            if (isIndexed) { indexes[column].Add(Index(1ul << key, rows[column] / values)); }
        }
        var graph = Graph([.. rows.Select((count, input) =>
            new SqlLinearJoinInput(count * SqlLinearJoinSearch.ScanCost, kept[input], false, 0, partners[input], [.. indexes[input]]))], [.. classes]);

        // Act
        var found = SqlLinearJoinSearch.Find(graph, isGreedy: true, CancellationToken.None);

        // Assert
        double least = SqlLinearJoinSearch.Find(graph, isGreedy: false, CancellationToken.None).Cost;
        found.Steps.Select(static step => step.Input).ShouldBe(order);
        found.Cost.ShouldBe(least, 1e-6 * least);
    }

    /// <summary>
    /// Joins up to 64 tables of a billion rows, related and unrelated. The product of their rows is no number any more.
    /// </summary>
    /// <param name="count">The number of tables.</param>
    /// <param name="isRelated">Whether every table has to equal the next one.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: huge joins keep a finite cost")]
    [InlineData(8, false)]
    [InlineData(12, true)]
    [InlineData(64, false)]
    [InlineData(64, true)]
    public void Find_HugeTables_ShouldKeepAFiniteCost(int count, bool isRelated)
    {
        // Arrange
        var tables = Enumerable.Range(0, count).Select(input => Table(1e9, partners: isRelated ? Neighbors(input, count) : 0)).ToArray();
        SqlLinearJoinClass[] classes = isRelated
            ? [.. Enumerable.Range(1, count - 1).Select(static input => Equal((input - 1, 1e9), (input, 1e9)))] : [];

        // Act
        var found = SqlLinearJoinSearch.Find(Graph(tables, classes), count > SqlLinearJoinSearch.ExactRelationLimit, CancellationToken.None);

        // Assert
        double.IsFinite(found.Cost).ShouldBeTrue();
        found.Steps.Select(static step => step.Input).Order().ShouldBe(Enumerable.Range(0, count));
        found.Steps.Skip(1).ShouldAllBe(step => step.Method == (isRelated ? hash : loop));

        static ulong Neighbors(int input, int count) => (input == 0 ? 0 : 1ul << input - 1) | (input == count - 1 ? 0 : 1ul << input + 1);
    }

    /// <summary>
    /// Cancels the statement before the search.
    /// </summary>
    /// <param name="isGreedy">Whether the search follows a few starts.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Linear join search: a canceled statement ends the search")]
    [InlineData(false)]
    [InlineData(true)]
    public void Find_CanceledStatement_ShouldStop(bool isGreedy)
    {
        // Arrange
        var graph = RandomGraph(new Random(7), 8);

        // Act
        Action act = () => SqlLinearJoinSearch.Find(graph, isGreedy, new CancellationToken(canceled: true));

        // Assert
        act.ShouldThrow<OperationCanceledException>();
    }

    private static SqlLinearJoinGraph Graph(SqlLinearJoinInput[] tables, SqlLinearJoinClass[] classes, SqlLinearJoinCondition[]? conditions = null,
        double limit = double.PositiveInfinity) => new(tables, classes, conditions ?? [], limit);

    private static SqlLinearJoinInput Table(double rows, ulong partners = 0, params SqlLinearJoinIndex[] indexes)
        => new(rows * SqlLinearJoinSearch.ScanCost, rows, false, 0, partners, indexes);

    private static SqlLinearJoinIndex Index(ulong givers, double fetched) => new([givers], [fetched]);

    private static SqlLinearJoinClass Equal((int Input, double Values) left, (int Input, double Values) right)
        => new([left.Input, right.Input], [Math.Log(left.Values), Math.Log(right.Values)], [0b10, 0b01]);

    private static bool Fits(SqlLinearJoinGraph graph) => graph.Inputs.Sum(static table => table.Bytes) <= graph.Memory;

    // Tables of 1 to 100,000 rows with random equalities, indexes, other conditions and limits. In two of five joins the memory is too
    // small for all tables.
    private static SqlLinearJoinGraph RandomGraph(Random random, int count)
    {
        var sizes = Enumerable.Range(0, count).Select(_ => Math.Exp(random.NextDouble() * Math.Log(1e5))).ToArray();
        var partners = new ulong[count];
        var indexes = Enumerable.Range(0, count).Select(static _ => new List<SqlLinearJoinIndex>()).ToArray();
        var classes = new List<SqlLinearJoinClass>();
        for (int number = random.Next(count + 1); number > 0; number--)
        {
            // One or two columns of each table, every one linked with a random earlier column of another table.
            var inputs = Enumerable.Range(0, count).OrderBy(_ => random.Next()).Take(random.Next(2, count + 1)).ToList();
            if (random.Next(5) == 0) { inputs.Add(inputs[0]); }
            var values = inputs.Select(input => Math.Exp(random.NextDouble() * Math.Log(sizes[input]))).ToArray();
            var links = new ulong[inputs.Count];
            for (int member = 1; member < inputs.Count; member++)
            {
                int other = random.Next(member);
                if (inputs[other] == inputs[member]) { other = 1; }
                links[member] |= 1ul << other;
                links[other] |= 1ul << member;
            }
            classes.Add(new([.. inputs], [.. values.Select(static value => Math.Log(value))], links));
            for (int member = 0; member < inputs.Count; member++)
            {
                ulong givers = 0;
                for (int other = 0; other < inputs.Count; other++) { if ((links[member] >> other & 1) != 0) { givers |= 1ul << inputs[other]; } }
                partners[inputs[member]] |= givers;
                if (random.Next(3) == 0) { indexes[inputs[member]].Add(new([givers], [sizes[inputs[member]] / values[member]])); }
            }
        }
        var conditions = Enumerable.Range(0, random.Next(3)).Select(_ => new SqlLinearJoinCondition(
            Enumerable.Range(0, count).OrderBy(_ => random.Next()).Take(random.Next(2, Math.Min(count, 3) + 1))
                .Aggregate(0ul, static (mask, input) => mask | 1ul << input),
            random.NextDouble() * 4 - 3)).ToArray();
        var tables = sizes.Select((size, input) =>
        {
            double kept = size * random.NextDouble();
            return new SqlLinearJoinInput(size * (1 + random.NextDouble() * 9), kept, random.Next(4) == 0, kept * random.Next(100, 500),
                partners[input], [.. indexes[input]]);
        }).ToArray();
        return new(tables, [.. classes], conditions, random.Next(4) == 0 ? random.Next(1, 100) : double.PositiveInfinity)
        {
            Memory = random.Next(5) < 3 ? double.PositiveInfinity : tables.Sum(static table => table.Bytes) * Math.Exp(-4 * random.NextDouble()),
            Overflow = random.Next(2) == 0 ? SqlLinearJoinSearch.Spills : SqlLinearJoinSearch.Fails,
        };
    }

    // Tries every order with every method of each table, and leaves an order that already costs too much.
    private static double CheapestOrder(SqlLinearJoinGraph graph)
    {
        var steps = new SqlLinearJoinStep[graph.Inputs.Length];
        double least = double.PositiveInfinity;
        Add(0, 0);
        return least;

        void Add(int position, ulong set)
        {
            double cost = SqlLinearJoinSearch.Cost(graph, steps.AsSpan(0, position));
            if (cost >= least) { return; }
            if (position == steps.Length) { least = cost; return; }
            for (int input = 0; input < steps.Length; input++)
            {
                if ((set >> input & 1) != 0) { continue; }
                var table = graph.Inputs[input];
                bool hasKey = (table.Partners & set) != 0;
                List<int> methods = set == 0 ? [loop] : [.. Enumerable.Range(0, table.Indexes.Length)];
                if (set != 0 && hasKey) { methods.Add(hash); }
                if (set != 0 && (!hasKey || table.IsSmall || (set & ~graph.Small) == 0)) { methods.Add(loop); }
                foreach (int method in methods)
                {
                    steps[position] = new(input, method);
                    Add(position + 1, set | 1ul << input);
                }
            }
        }
    }

    private static void CheckOrder(SqlLinearJoinGraph graph, SqlLinearJoinResult found, string message)
    {
        found.Steps.Select(static step => step.Input).Order().ShouldBe(Enumerable.Range(0, graph.Inputs.Length), message);
        double cost = SqlLinearJoinSearch.Cost(graph, found.Steps);
        found.Cost.ShouldBe(cost, 1e-6 * cost, message);
    }
}
