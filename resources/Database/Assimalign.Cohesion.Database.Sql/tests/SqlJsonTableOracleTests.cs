using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonTableOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE matches the PostgreSQL 16 lateral path equivalents")]
    public async Task ExecuteAsync_PostgresFixture_ShouldMatchEveryRowAndError()
    {
        string fixture = FixturePath();
        var expected = File.ReadLines(fixture + ".tsv").Select(line => line.Split('\t', 2))
            .ToDictionary(fields => fields[0], fields => fields[1], StringComparer.Ordinal);
        var queries = new HashSet<string>(StringComparer.Ordinal);
        var differences = new List<string>();
        await using var engine = SqlDatabaseEngine.Create("jt-oracle", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        foreach (string line in File.ReadLines(fixture + ".sql"))
        {
            if (line.StartsWith("CREATE TABLE docs", StringComparison.Ordinal) || line.StartsWith("INSERT INTO docs", StringComparison.Ordinal))
            {
                (await session.ExecuteAsync(line, cancellationToken: CancellationToken.None)).Status.ShouldBe(DatabaseResultStatus.Success);
                continue;
            }
            if (!line.StartsWith("    ('", StringComparison.Ordinal)) { continue; }
            string[] fields = Regex.Matches(line, "'(?:''|[^'])*'", RegexOptions.NonBacktracking)
                .Select(match => match.Value[1..^1].Replace("''", "'", StringComparison.Ordinal)).ToArray();
            fields.Length.ShouldBe(3);
            string name = fields[0], sql = fields[1];
            queries.Add(sql).ShouldBeTrue(name);
            expected.Remove(name, out var reference).ShouldBeTrue(name);
            string? code = reference switch
            {
                "!22034" or "!2203B" => "CS05093",
                "!22039" or "!2203A" or "!2203C" => "CS02082",
                "!2203F" => "CS02083",
                "!22P02" => "CS02011",
                _ => null,
            };
            try
            {
                var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
                if (result is not DatabaseResultSet rows)
                {
                    var diagnostic = result.Diagnostics.FirstOrDefault();
                    if (code is null || diagnostic?.Code != code) { differences.Add($"{name} {diagnostic?.Code} {diagnostic?.Message}"); }
                    continue;
                }
                var observed = new JsonArray();
                await using (rows)
                {
                    await foreach (var row in rows.GetRowsAsync(CancellationToken.None))
                    {
                        var cells = new JsonArray();
                        for (int i = 0; i < row.FieldCount; i++)
                        {
                            string? text = row.GetValue(i) switch
                            {
                                null => null,
                                byte[] bytes => Encoding.UTF8.GetString(bytes),
                                bool value => value ? "true" : "false",
                                decimal value when sql.Contains("NUMERIC(", StringComparison.Ordinal) => value.ToString("F2", CultureInfo.InvariantCulture),
                                object value => Convert.ToString(value, CultureInfo.InvariantCulture),
                            };
                            cells.Add((JsonNode?)JsonValue.Create(text));
                        }
                        observed.Add((JsonNode)cells);
                    }
                }
                if (code is not null || !JsonNode.DeepEquals(observed, JsonNode.Parse(reference!)))
                { differences.Add($"{name} expected {reference}, received {observed.ToJsonString()}"); }
            }
            catch (DatabaseException failure)
            {
                if (code is null || failure.Diagnostics[0].Code != code)
                { differences.Add($"{name} expected {reference}, received {failure.Diagnostics[0].Code} {failure.Message}"); }
            }
        }

        expected.ShouldBeEmpty();
        queries.Count.ShouldBe(662);
        differences.ShouldBeEmpty(string.Join('\n', differences.Take(25)));
    }

    private static string FixturePath([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", "JsonTablePostgres16");
}
