using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonPathMethodsOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON: PostgreSQL 16.15 item method and descent oracle")]
    public void Evaluate_PostgresFixture_ShouldMatchMethodsAndDescent()
    {
        string fixture = FixturePath();
        var expected = File.ReadLines(fixture + ".tsv").Select(line => line.Split('\t', 2))
            .ToDictionary(fields => fields[0], fields => fields[1], StringComparer.Ordinal);
        var differences = new List<string>();
        int count = 0;
        foreach (string line in File.ReadLines(fixture + ".sql").Where(line => line.StartsWith("    ('", StringComparison.Ordinal)))
        {
            string[] fields = Regex.Matches(line, "'(?:''|[^'])*'", RegexOptions.NonBacktracking)
                .Select(match => match.Value[1..^1].Replace("''", "'", StringComparison.Ordinal)).ToArray();
            fields.Length.ShouldBe(6);
            string input = SqlJsonPathMethodsTests.Quote(fields[2]) + ", " + SqlJsonPathMethodsTests.Quote(fields[3]) +
                (fields[5].Length == 0 ? "" : " PASSING " + fields[5]);
            string expression = fields[1] switch
            {
                "query" or "keyvalue" => $"JSON_QUERY({input} RETURNING TEXT WITH WRAPPER EMPTY ARRAY ON EMPTY ERROR ON ERROR)",
                "match" => $"JSON_QUERY({input} RETURNING TEXT ERROR ON ERROR)",
                "datetime-value" => $"JSON_VALUE({input} ERROR ON ERROR)",
                _ => $"JSON_EXISTS({input} ERROR ON ERROR)",
            };

            string reference = expected[fields[0]];
            if (fields[0].EndsWith("-datetime-time-with-z", StringComparison.Ordinal))
            {
                // REL_17_11 uses TZ instead of TZH/TZM for ISO parsing.
                reference.ShouldBe("!22031");
                reference = "[\"01:02:03+00:00\"]";
            }
            string observed;
            try
            {
                var result = SqlJsonPathMethodsTests.Evaluate(expression);
                observed = result switch { bool flag => flag ? "true" : "false", string value => value, _ => "NULL" };
                if (fields[1] == "keyvalue")
                {
                    var entries = JsonNode.Parse(observed)!.AsArray();
                    foreach (var entry in entries) { entry!.AsObject().Remove("id"); }
                    using var work = new SqlJsonPathExecution();
                    observed = SqlJsonSerialization.Render([JsonElement.Parse(entries.ToJsonString())], false, work);
                }
            }
            catch (DatabaseException failure)
            {
                string? code = failure.Diagnostics[0].Code;
                // PostgreSQL reports one SQLSTATE for a numeric method's kind,
                // syntax and range failures. The engine's coded tests check its
                // more specific diagnostics.
                observed = (reference, code) switch
                {
                    ("!22036", "CS05093" or "CS02084") => "!22036",
                    ("!2203C" or "!22039", "CS02082") => reference,
                    ("!22031", "CS02094") => "!22031",
                    ("!0A000", "CS02095") => "!0A000",
                    _ => "!" + code,
                };
            }
            if (observed != reference) { differences.Add($"{fields[0]} expected {reference}, received {observed}"); }
            count++;
        }
        count.ShouldBe(expected.Count);
        count.ShouldBe(662);
        differences.ShouldBeEmpty(string.Join('\n', differences.Take(30)));
    }

    private static string FixturePath([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", "JsonPathMethodsPostgres16");
}
