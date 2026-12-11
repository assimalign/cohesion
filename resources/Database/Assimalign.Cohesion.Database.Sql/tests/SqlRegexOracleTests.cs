using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>Replays Boolean matching and numeric power against recorded PostgreSQL results.</summary>
public sealed class SqlRegexOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: PostgreSQL Boolean and power results over ASCII and Unicode")]
    public async Task ExecuteAsync_RecordedPostgresCorpus_ShouldMatchDocumentedResults()
    {
        // Arrange
        var lines = File.ReadAllLines(FixturePath());
        lines[0].ShouldStartWith("# PostgreSQL 16.15 ");
        lines[0].ShouldEndWith(" | UTF8 | C.UTF-8 | C.UTF-8");
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("regex", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var differences = new List<string>();

        // Act
        int cases = 0;
        int departures = 0;
        foreach (string line in lines)
        {
            if (line.StartsWith('#')) { continue; }
            cases++;
            string[] fields = line.Split('\t');
            using var document = JsonDocument.Parse(fields[2]);
            string sql = document.RootElement.GetString()!;
            try
            {
                string[] recorded = fields[1].Split('|');
                string expected = recorded[0];
                if (fields[0] == "power")
                {
                    await using var result = (await SqlPredicateExecutionTests.ExecuteAsync(session, sql)).ShouldBeAssignableTo<DatabaseResultSet>();
                    string type = fields.Length == 4 ? fields[3] : recorded[1];
                    if (fields.Length == 4) { type.ShouldNotBe(recorded[1]); }
                    result.Columns.ShouldHaveSingleItem().Type.ShouldBe(type == "numeric" ? DatabaseType.Decimal : DatabaseType.Float64);
                    int rowCount = 0;
                    await foreach (var row in result.GetRowsAsync(CancellationToken.None))
                    {
                        rowCount++;
                        object? value = row.GetValue(0);
                        if (expected == "NULL") { value.ShouldBeNull(); }
                        else { Convert.ToDecimal(value, CultureInfo.InvariantCulture).ShouldBe(decimal.Parse(expected, CultureInfo.InvariantCulture)); }
                    }
                    rowCount.ShouldBe(1);
                }
                else
                {
                    object? actual = (await SqlPredicateExecutionTests.RowsAsync(session, sql)).ShouldHaveSingleItem()[0];
                    if (fields.Length == 4)
                    {
                        fields[3].ShouldNotBe(expected);
                        expected = fields[3];
                        departures++;
                    }
                    if (expected == "NULL") { actual.ShouldBeNull(); }
                    else { actual.ShouldBe(expected == "t"); }
                }
            }
            catch (Exception error)
            {
                differences.Add(sql + " => " + error.Message);
            }
        }

        // Assert
        cases.ShouldBe(472);
        departures.ShouldBe(2);
        differences.ShouldBeEmpty(string.Join("\n", differences));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Power: operator uses POWER result type")]
    [InlineData("2", "3")]
    [InlineData("2", "-1")]
    [InlineData("2.5::NUMERIC", "2")]
    [InlineData("4::NUMERIC", "0.5::NUMERIC")]
    [InlineData("3::DOUBLE PRECISION", "2")]
    public async Task ExecuteAsync_PowerOperands_ShouldPreserveFunctionValueAndType(string left, string right)
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("powers", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var row = (await SqlPredicateExecutionTests.RowsAsync(session, $"SELECT {left} ^ {right}, POWER({left}, {right})")).ShouldHaveSingleItem();

        // Assert
        row[0].ShouldBe(row[1]);
        row[0]!.GetType().ShouldBe(row[1]!.GetType());
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Power: arithmetic errors keep the POWER diagnostic")]
    [InlineData("0", "-1")]
    [InlineData("10", "100")]
    [InlineData("(-1)", "0.5::DOUBLE PRECISION")]
    public async Task ExecuteAsync_InvalidPower_ShouldKeepFunctionError(string left, string right)
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("powers", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var infix = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, $"SELECT {left} ^ {right}"));
        var call = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, $"SELECT POWER({left}, {right})"));

        // Assert
        infix.Diagnostics[0].Code.ShouldBe("CS02002");
        call.Diagnostics[0].Code.ShouldBe(infix.Diagnostics[0].Code);
    }

    private static string FixturePath([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", "RegexPostgres16_15.tsv");
}
