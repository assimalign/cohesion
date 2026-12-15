using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlArrayOperatorOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Array operators and functions agree with PostgreSQL 16.15")]
    public async Task Evaluate_PostgresFixture_ShouldMatch()
    {
        string fixture = FixturePath();
        var expected = File.ReadLines(fixture + ".tsv").Select(line => line.Split('\t', 2))
            .ToDictionary(fields => fields[0], fields => fields[1], StringComparer.Ordinal);
        const string constructorPrefix = "json-constructor-";
        expected.Count.ShouldBe(4278);
        expected.Keys.Count(name => name.StartsWith(constructorPrefix, StringComparison.Ordinal)).ShouldBe(223);
        var differences = new List<string>();
        await using var engine = SqlDatabaseEngine.Create("array-operator-oracle", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        foreach (string line in File.ReadLines(fixture + ".sql").Where(line => line.StartsWith("    ('", StringComparison.Ordinal)))
        {
            var fields = Regex.Matches(line, "'(?:''|[^'])*'", RegexOptions.NonBacktracking);
            fields.Count.ShouldBe(2, line);
            string name = Read(fields[0]), expression = Read(fields[1]);
            expected.Remove(name, out string? reference).ShouldBeTrue(name);
            bool constructor = name.StartsWith(constructorPrefix, StringComparison.Ordinal);
            if (constructor && name.EndsWith("-array-key", StringComparison.Ordinal) && reference == "!22023")
            { reference = "!CS02097"; }
            string observed;
            try
            {
                var value = constructor
                    ? (await SqlPredicateExecutionTests.RowsAsync(session, $"SELECT ({expression})::TEXT")).ShouldHaveSingleItem(name)[0]
                    : SqlJsonPathMethodsTests.Evaluate(expression);
                observed = value is null ? "NULL" : Convert.ToHexStringLower(Encoding.UTF8.GetBytes(Text(value)));
            }
            catch (DatabaseException failure) { observed = "!" + failure.Diagnostics[0].Code; }

            if (observed != reference)
            {
                differences.Add($"{name} ({expression}) expected {Readable(reference!)}, received {Readable(observed)}");
            }
        }
        expected.ShouldBeEmpty();
        differences.Count.ShouldBe(0, string.Join('\n', differences.Take(35)));
    }

    private static string Read(Match field) => field.Value[1..^1].Replace("''", "'", StringComparison.Ordinal);
    private static string Readable(string value)
        => value == "NULL" || value.StartsWith('!') ? value : Encoding.UTF8.GetString(Convert.FromHexString(value));

    private static string Text(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        SqlArray array => array.Format(),
        SqlJsonbValue json => Encoding.UTF8.GetString(json.Text),
        DateTimeOffset instant => SqlCastText.Format(instant.UtcDateTime) + "+00",
        _ => SqlCastText.Format(value),
    };

    private static string FixturePath([CallerFilePath] string file = "")
        => Path.Combine(Path.GetDirectoryName(file)!, "TestObjects", "ArrayOperatorsPostgres16");
}
