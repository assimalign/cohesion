using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlArrayAggregateOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Array aggregates, queries and scans agree with PostgreSQL 16.15")]
    public async Task ExecuteAsync_PostgresFixture_ShouldMatch()
    {
        string path = FixturePath();
        var expected = File.ReadLines(path + ".tsv").Select(line => line.Split('\t', 2))
            .ToDictionary(fields => fields[0], fields => fields[1], StringComparer.Ordinal);
        expected.Count.ShouldBe(1335);
        var differences = new List<string>();
        await using var engine = SqlDatabaseEngine.Create("array-aggregate-oracle", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE empty_inputs(n integer)");
        await session.ExecuteAsync("CREATE TABLE array_inputs(id integer, a integer[])");
        await session.ExecuteAsync("""
            INSERT INTO array_inputs VALUES (1,ARRAY[3,NULL,1]),(2,NULL),(3,ARRAY[]::integer[]),
                (4,ARRAY[NULL]::integer[]),(5,ARRAY[2,2,9])
            """);

        foreach (string line in File.ReadLines(path + ".sql").Where(line => line.StartsWith("    ('", StringComparison.Ordinal)))
        {
            var fields = Regex.Matches(line, "'(?:''|[^'])*'", RegexOptions.NonBacktracking);
            fields.Count.ShouldBe(2, line);
            string name = Read(fields[0]), expression = Read(fields[1]);
            expected.Remove(name, out string? reference).ShouldBeTrue(name);
            string observed;
            try
            {
                var value = (await RowsAsync(session, $"SELECT ({expression})::TEXT")).ShouldHaveSingleItem(name)[0];
                observed = value is null ? "NULL" : Convert.ToHexStringLower(Encoding.UTF8.GetBytes((string)value));
            }
            catch (DatabaseException failure)
            {
                if (reference!.StartsWith('!'))
                {
                    string code = reference switch
                    {
                        "!22023" => "CS02089",
                        "!2201B" => "CS02085",
                        "!42601" => "CS05013",
                        "!42725" => "CS01006",
                        "!42883" when name == "refuse-argument" => "CS01095",
                        "!42883" or "!42P10" or "!0A000" => "CS05032",
                        _ => throw new InvalidDataException(name),
                    };
                    failure.Diagnostics.Select(d => d.Code).ShouldContain(code, name);
                    continue;
                }
                observed = "!" + failure.Diagnostics[0].Code + " " + failure.Message;
            }
            if (observed != reference)
            { differences.Add($"{name} ({expression}) expected {Readable(reference!)}, received {Readable(observed)}"); }
        }

        expected.ShouldBeEmpty();
        differences.Count.ShouldBe(0, string.Join('\n', differences.Take(40)));
    }

    private static string Read(Match field) => field.Value[1..^1].Replace("''", "'", StringComparison.Ordinal);
    private static string Readable(string value)
        => value == "NULL" || value.StartsWith('!') ? value : Encoding.UTF8.GetString(Convert.FromHexString(value));

    private static string FixturePath([CallerFilePath] string file = "")
        => Path.Combine(Path.GetDirectoryName(file)!, "TestObjects", "ArrayAggregatesPostgres16");
}
