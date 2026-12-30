using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks which inner rows a loop with a LIMIT keeps for its next outer row, and that it returns its rows when they do not fit into memory.
/// </summary>
public sealed class SqlLimitedLoopTests : IDisposable
{
    // About 42 rows of the wide table fill the memory of a statement.
    private const long budget = 262144;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "limited-loop-" + Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(_root)) { Directory.Delete(_root, true); }
    }

    /// <summary>
    /// Joins the first rows of a narrow table with the rows of a wide one that have a greater id. The first outer row finds its partners while
    /// the loop reads the wide rows.
    /// </summary>
    /// <param name="wide">The number of wide rows that the join reads.</param>
    /// <param name="hasFiles">Whether the statement can use temporary files.</param>
    /// <param name="limit">The number of joined rows.</param>
    /// <param name="least">The least number of rows that the statement reads.</param>
    /// <param name="most">The greatest number of rows that the statement reads.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Limited loop: the inner rows are kept, read once more or read for each outer row")]
    [InlineData(20, false, 50, 23, 23)]
    [InlineData(30, false, 80, 203, 203)]
    [InlineData(100, true, 250, 203, 203)]
    [InlineData(100, false, 250, 280, 320)]
    [InlineData(100, false, 90, 92, 92)]
    public async Task ExecuteAsync_LimitedLoop_ShouldKeepTheRowsThatFit(int wide, bool hasFiles, int limit, long least, long most)
    {
        // Arrange
        await using var engine = Create(hasFiles);
        await using var session = await SeedAsync(engine);

        // Act
        var rows = await ReadAsync(session, $"SELECT n.id,w.id FROM n LEFT JOIN w ON w.id>n.id AND w.id<={wide} AND w.t<>'' WHERE n.id<=9 LIMIT {limit}");

        // Assert. The outer rows come in the order of their key.
        var pairs = from outer in Enumerable.Range(1, 9) from inner in Enumerable.Range(1, wide) where inner > outer select outer;
        rows.Select(row => (int)row[0]!).ShouldBe(pairs.Take(limit));
        rows.ShouldAllBe(row => (int)row[1]! > (int)row[0]! && (int)row[1]! <= wide);
        rows.Select(row => (row[0], row[1])).Distinct().Count().ShouldBe(limit);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.RecordsExamined.ShouldBeInRange(least, most);
        (SqlSortSpillMetrics.For(metrics)?.Runs > 0).ShouldBe(hasFiles);
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Limited loop: a join whose inner rows do not fit returns its rows")]
    [InlineData("n CROSS JOIN w", "0", 150)]
    [InlineData("w CROSS JOIN n", "0", 150)]
    [InlineData("n JOIN w ON w.id>n.v", "0", 150)]
    [InlineData("w JOIN n ON w.id>n.v", "0", 150)]
    [InlineData("n LEFT JOIN w ON w.id>n.v LEFT JOIN w AS x ON x.id>n.v", "x.id", 250)]
    public async Task ExecuteAsync_LargeInner_ShouldReturnItsRows(string from, string third, int limit)
    {
        // Arrange
        await using var engine = Create(hasFiles: false);
        await using var session = await SeedAsync(engine);

        // Act
        var rows = await ReadAsync(session, $"SELECT n.id,w.id,{third},CHAR_LENGTH(w.t) FROM {from} LIMIT {limit}");

        // Assert
        rows.Count.ShouldBe(limit);
        rows.Select(row => (row[0], row[1], row[2])).Distinct().Count().ShouldBe(limit);
        rows.ShouldAllBe(row => (int)row[3]! == 3000);
        session.LastStatementMetrics.ShouldNotBeNull().HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Limited loop: the kept inner rows make room for the rows of the result")]
    public async Task ExecuteAsync_WideResult_ShouldTakeTheMemoryOfTheInner()
    {
        // Arrange
        await using var engine = Create(hasFiles: false);
        await using var session = await SeedAsync(engine);

        // Act. The result takes two thirds of the memory, and each of its rows is twice as wide as an inner row.
        var rows = await ReadAsync(session, "SELECT n.id,w.t||w.t FROM n LEFT JOIN w ON w.id>n.v LIMIT 15");

        // Assert
        rows.Count.ShouldBe(15);
        rows.ShouldAllBe(row => ((string)row[1]!).Length == 6000);
        session.LastStatementMetrics.ShouldNotBeNull().HashMemoryBytes.ShouldBe(0);
    }

    private SqlDatabaseEngine Create(bool hasFiles)
    {
        var options = new SqlDatabaseEngineOptions { StatementMemoryBudget = budget };
        if (hasFiles) { options.TempDirectory = _root; }
        return SqlDatabaseEngine.Create("limited-loop", options);
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE n(id INT PRIMARY KEY,v INT)");
        await session.ExecuteAsync("INSERT INTO n SELECT s.n,s.n%7 FROM generate_series(1,200) AS s(n)");
        await session.ExecuteAsync("CREATE TABLE w(id INT PRIMARY KEY,t VARCHAR(4000))");
        await session.ExecuteAsync("INSERT INTO w SELECT s.n,RPAD('x',3000,'y') FROM generate_series(1,100) AS s(n)");
        return session;
    }

    private static async Task<List<object?[]>> ReadAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync())
        {
            rows.Add([.. Enumerable.Range(0, result.Columns.Count).Select(row.GetValue)]);
        }
        return rows;
    }
}
