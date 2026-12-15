using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonConstructorOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - JSON constructors and aggregates match PostgreSQL 16.15")]
    public async Task ExecuteAsync_PostgresFixture_ShouldMatchConstructorResults()
    {
        string fixture = FixturePath();
        var expected = File.ReadLines(fixture + ".tsv").Select(line => line.Split('\t', 2))
            .ToDictionary(fields => fields[0], fields => fields[1], StringComparer.Ordinal);
        expected.Count.ShouldBe(935);
        var differences = new List<string>();
        await using var engine = SqlDatabaseEngine.Create("json-constructor-oracle", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();

        foreach (string line in File.ReadLines(fixture + ".sql").Where(line => line.StartsWith("    ('", StringComparison.Ordinal)))
        {
            string[] fields = Regex.Matches(line, "'(?:''|[^'])*'", RegexOptions.NonBacktracking)
                .Select(match => match.Value[1..^1].Replace("''", "'", StringComparison.Ordinal)).ToArray();
            fields.Length.ShouldBeInRange(2, 3);
            string name = fields[0];
            expected.Remove(name, out string? reference).ShouldBeTrue(name);
            string observed;
            try
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(fields[^1]);
                observed = "no rows";
                await foreach (var row in result.GetRowsAsync())
                {
                    observed = row.GetValue(0) switch
                    {
                        null => "NULL",
                        byte[] bytes when result.Columns[0].Type == DatabaseType.Binary => "\\x" + Convert.ToHexStringLower(bytes),
                        byte[] bytes => Encoding.UTF8.GetString(bytes),
                        object value => value.ToString()!,
                    };
                    break;
                }
            }
            catch (DatabaseException failure) { observed = "!" + failure.Diagnostics[0].Code; }

            if (reference!.StartsWith('!') ? !observed.StartsWith('!') : observed != reference)
            {
                differences.Add($"{name} expected {reference}, received {observed} ({fields[^1]})");
            }
        }

        expected.ShouldBeEmpty();
        differences.ShouldBeEmpty(string.Join('\n', differences.Take(35)));
    }

    private static string FixturePath([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", "JsonConstructorsPostgres16");
}
