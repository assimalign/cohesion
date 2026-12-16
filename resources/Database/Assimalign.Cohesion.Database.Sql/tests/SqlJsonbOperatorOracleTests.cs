using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonbOperatorOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB containment and existence match PostgreSQL 16.15")]
    public void Evaluate_PostgresFixture_ShouldMatchOperatorResults()
    {
        string fixture = FixturePath();
        var expected = File.ReadLines(fixture + ".tsv").Select(line => line.Split('\t', 2))
            .ToDictionary(fields => fields[0], fields => fields[1], StringComparer.Ordinal);
        expected.Count.ShouldBe(804);
        var differences = new List<string>();

        foreach (string line in File.ReadLines(fixture + ".sql").Where(line => line.StartsWith("    ('", StringComparison.Ordinal)))
        {
            string[] fields = Regex.Matches(line, "'(?:''|[^'])*'", RegexOptions.NonBacktracking)
                .Select(match => match.Value[1..^1].Replace("''", "'", StringComparison.Ordinal)).ToArray();
            fields.Length.ShouldBe(4);
            var (name, op) = (fields[0], fields[1]);
            expected.Remove(name, out string? reference).ShouldBeTrue(name);
            string left = Jsonb(fields[2]);
            string right = op == "?" ? Key(fields[3]) : Jsonb(fields[3]);
            string observed;
            try
            {
                object? result = SqlJsonPathMethodsTests.Evaluate($"{left} {op} {right}");
                observed = result switch { null => "NULL", true => "true", false => "false", _ => result.ToString()! };
            }
            catch (DatabaseException failure) { observed = "!" + failure.Diagnostics[0].Code; }

            if (observed != reference) { differences.Add($"{name} expected {reference}, received {observed}"); }
        }

        expected.ShouldBeEmpty();
        differences.ShouldBeEmpty(string.Join('\n', differences.Take(30)));
    }

    private static string Jsonb(string text) => text.Length == 0 ? "NULL" : "JSONB " + SqlJsonPathMethodsTests.Quote(text);

    private static string Key(string text)
    {
        if (text.Length == 0) { return "NULL"; }
        using var json = JsonDocument.Parse(text);
        return SqlJsonPathMethodsTests.Quote(json.RootElement.GetString()!);
    }

    private static string FixturePath([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", "JsonbOperatorsPostgres16");
}
