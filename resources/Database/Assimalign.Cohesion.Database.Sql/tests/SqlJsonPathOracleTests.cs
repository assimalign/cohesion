using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonPathOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON: PostgreSQL 16.15 path predicate and variable oracle")]
    public void Evaluate_PostgresFixture_ShouldMatchPathResults()
    {
        string fixture = FixturePath();
        var expected = File.ReadLines(fixture + ".tsv").Select(line => line.Split('\t', 2))
            .ToDictionary(fields => fields[0], fields => fields[1], StringComparer.Ordinal);
        var evaluator = new SqlExpressionEvaluator([], null);
        var differences = new List<string>();
        int count = 0;

        foreach (string line in File.ReadLines(fixture + ".sql").Where(line => line.StartsWith("    ('", StringComparison.Ordinal)))
        {
            string[] fields = Regex.Matches(line, "'(?:''|[^'])*'", RegexOptions.NonBacktracking)
                .Select(match => match.Value[1..^1].Replace("''", "'", StringComparison.Ordinal)).ToArray();
            fields.Length.ShouldBe(6);
            string input = Quote(fields[2]) + ", " + Quote(fields[3]) + (fields[5].Length == 0 ? "" : " PASSING " + fields[5]);
            string expression = fields[1] switch
            {
                "query" => $"JSON_QUERY({input} RETURNING TEXT WITH WRAPPER EMPTY ARRAY ON EMPTY ERROR ON ERROR)",
                "match" => $"JSON_QUERY({input} RETURNING TEXT ERROR ON EMPTY ERROR ON ERROR)",
                "first" => $"JSON_VALUE({input} ERROR ON ERROR)",
                _ => $"JSON_EXISTS({input} ERROR ON ERROR)",
            };
            string observed;
            try
            {
                var statement = new SqlQueryParser().Parse("SELECT " + expression + ";");
                if (statement.Diagnostics.Any())
                {
                    observed = "!" + string.Join(", ", statement.Diagnostics.Select(diagnostic => diagnostic.Message));
                }
                else
                {
                    var column = ((SqlSelectExpression)((SqlQueryStatement)statement).SqlExpression).Columns[0].Expression;
                    object? result = evaluator.Evaluate(column, []);
                    observed = result switch { bool flag => flag ? "true" : "false", string text => text, null => "NULL", _ => result.ToString()! };
                }
            }
            catch (DatabaseException failure) { observed = "!" + failure.Diagnostics[0].Code; }

            string reference = expected[fields[0]] switch
            {
                "!22038" => "!CS05093",
                "!22012" => "!CS02001",
                "!22039" or "!2203A" => "!CS02082",
                "!42704" => "!CS01052",
                "!42601" or "!0A000" => "!CS02089",
                "!2201B" => "!CS02085",
                string result => result,
            };
            if (observed != reference) { differences.Add($"{fields[0]} expected {reference}, received {observed}"); }
            count++;
        }

        count.ShouldBe(expected.Count);
        count.ShouldBe(574);
        differences.ShouldBeEmpty(string.Join('\n', differences.Take(30)));
    }

    private static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string FixturePath([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", "JsonPathPredicatePostgres16");
}
