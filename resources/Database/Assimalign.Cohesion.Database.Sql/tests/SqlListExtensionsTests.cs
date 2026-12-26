using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// The list questions that planning and executing a statement ask without LINQ (#2272), and the
/// places where the answer depends on more than the list: the copy of the catalog's tables and
/// the order of rows with equal sort keys.
/// </summary>
public sealed class SqlListExtensionsTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - List questions: Should answer for an empty list")]
    public void Questions_EmptyList_ShouldFindNothing()
    {
        // Arrange
        IReadOnlyList<int> items = [];

        // Assert
        items.Exists(static _ => true).ShouldBeFalse();
        items.TrueForAll(static _ => false).ShouldBeTrue();
        items.Find(static _ => true).ShouldBe(0);
        items.FindAll(static _ => true).ShouldBeEmpty();
        items.MapToArray(static item => item).ShouldBeEmpty();
        items.MapToArray(static (item, _) => item).ShouldBeEmpty();
        items.CopyToArray().ShouldBeEmpty();
        SqlListExtensions.Ordinals(4, 0).ShouldBeEmpty();
        new HashSet<int>().Exists(static _ => true).ShouldBeFalse();
        new HashSet<int>().TrueForAll(static _ => false).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - List questions: Should keep the order of the list and stop at the first match")]
    public void Questions_SeveralItems_ShouldKeepTheirOrder()
    {
        // Arrange
        IReadOnlyList<int> items = [3, 1, 4, 1, 5];
        var asked = new List<int>();

        // Assert
        items.Find(item => { asked.Add(item); return item > 3; }).ShouldBe(4);
        items.Exists(item => { asked.Add(item); return item == 1; }).ShouldBeTrue();
        items.TrueForAll(item => { asked.Add(item); return item != 4; }).ShouldBeFalse();
        asked.ShouldBe([3, 1, 4, 3, 1, 3, 1, 4]);
        items.Exists(static item => item == 9).ShouldBeFalse();
        items.TrueForAll(static item => item < 9).ShouldBeTrue();
        items.TrueForAll(static item => item != 3, start: 1).ShouldBeTrue();
        items.TrueForAll(static item => item != 5, start: 1).ShouldBeFalse();
        items.FindAll(static item => item < 4).ShouldBe([3, 1, 1]);
        items.MapToArray(static item => item * 2).ShouldBe([6, 2, 8, 2, 10]);
        items.MapToArray(static (item, index) => (item * 10) + index).ShouldBe([30, 11, 42, 13, 54]);
        items.CopyToArray().ShouldBe(items);
        items.CopyToArray().ShouldNotBeSameAs(items);
        SqlListExtensions.Ordinals(4, 3).ShouldBe([4, 5, 6]);
        new HashSet<int>(items).Exists(static item => item == 5).ShouldBeTrue();
        new HashSet<int>(items).TrueForAll(static item => item != 5).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - List questions: Should find a name in any casing and a null in a key")]
    public void ContainsName_OtherCasing_ShouldBeFound()
    {
        // Arrange
        IReadOnlyList<string> names = ["Id", "label"];

        // Assert
        names.ContainsName("ID").ShouldBeTrue();
        names.ContainsName("Label").ShouldBeTrue();
        names.ContainsName("lab").ShouldBeFalse();
        new object?[] { 1, null }.HasNull().ShouldBeTrue();
        new object?[] { null, 1 }.HasNull().ShouldBeTrue();
        new object?[] { 1, "null", 0 }.HasNull().ShouldBeFalse();
        Array.Empty<object?>().HasNull().ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Catalog: Should leave a list of tables that a reader holds as it is when a table arrives")]
    public async Task Tables_CreateTableAfterRead_ShouldNotChangeTheListRead()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lists", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE first (id INT)");
        var read = database.Catalog.Tables;

        // Act
        await session.ExecuteAsync("CREATE TABLE second (id INT)");
        await session.ExecuteAsync("DROP TABLE first");

        // Assert
        read.Select(static table => table.Name).ShouldBe(["first"]);
        database.Catalog.Tables.Select(static table => table.Name).ShouldBe(["second"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Sort: Should keep the input order of rows with equal keys in both directions")]
    [InlineData("ORDER BY a", new[] { 0, 1, 2 }, false)]
    [InlineData("ORDER BY a DESC", new[] { 2, 1, 0 }, false)]
    [InlineData("ORDER BY a % 1", new int[0], false)]
    [InlineData("ORDER BY a, b DESC", new[] { 0, 1, 2 }, true)]
    [InlineData("ORDER BY a DESC, b DESC", new[] { 2, 1, 0 }, true)]
    public async Task ExecuteAsync_EqualSortKeys_ShouldKeepTheInputOrder(string orderBy, int[] groups, bool evenFirst)
    {
        // Arrange: enough rows that an unstable sort does not keep equal ones in order by chance.
        const int count = 200;
        await using var engine = SqlDatabaseEngine.Create("lists", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT, a INT, b INT)");
        await session.ExecuteAsync($"INSERT INTO t SELECT g, g % 3, CASE WHEN g % 2 = 0 THEN 1 ELSE 0 END FROM generate_series(1, {count}) AS g");
        var input = Enumerable.Range(1, count).ToArray();
        var expected = groups.Length == 0 ? input : groups.SelectMany(group => evenFirst
            ? input.Where(id => id % 3 == group && id % 2 == 0).Concat(input.Where(id => id % 3 == group && id % 2 != 0))
            : input.Where(id => id % 3 == group)).ToArray();

        // Act: an ordered aggregate sorts its input rows, and a plain query sorts its result.
        var aggregated = await SqlPartialIndexTests.Rows(session, $"SELECT STRING_AGG(CAST(id AS VARCHAR(8)), ',' {orderBy}) FROM t");
        var rows = await SqlPartialIndexTests.Rows(session, $"SELECT id FROM t {orderBy}");

        // Assert
        ((string)aggregated.Single()[0]!).Split(',').Select(int.Parse).ShouldBe(expected);
        rows.Select(static row => (int)row[0]!).ShouldBe(expected);
    }
}
