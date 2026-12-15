using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlArrayPersistenceOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Persisted arrays and COPY bytes agree with PostgreSQL 16")]
    public async Task ExecuteAsync_PostgresFixture_ShouldMatch()
    {
        string path = FixturePath();
        var expected = File.ReadLines(path + ".tsv").Select(line => line.Split('\t', 2))
            .ToDictionary(fields => fields[0], fields => fields[1], StringComparer.Ordinal);
        expected.Count.ShouldBe(786);
        await using var engine = SqlDatabaseEngine.Create("array-oracle", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var differences = new List<string>();
        string? copy = null;
        foreach (string line in File.ReadLines(path + ".sql"))
        {
            if (line.StartsWith("-- copy ", StringComparison.Ordinal)) { copy = line[8..]; continue; }
            string name, sql;
            if (line.StartsWith("COPY ", StringComparison.Ordinal))
            {
                name = copy.ShouldNotBeNull();
                sql = line;
                copy = null;
            }
            else if (line.StartsWith("SELECT '", StringComparison.Ordinal))
            {
                name = line[8..line.IndexOf('\'', 8)];
                sql = line[(line.IndexOf("$q$", StringComparison.Ordinal) + 3)..^5]
                    .Replace("table_schema='array_persistence_oracle'", "table_schema='dbo'", StringComparison.Ordinal);
            }
            else { continue; }

            expected.Remove(name, out var reference).ShouldBeTrue(name);
            string observed;
            try
            {
                if (sql.StartsWith("COPY ", StringComparison.Ordinal))
                {
                    using var stream = new MemoryStream();
                    await session.CopyToAsync(sql, stream, cancellationToken: CancellationToken.None);
                    observed = Convert.ToHexStringLower(stream.ToArray());
                }
                else if (sql.StartsWith("SELECT ", StringComparison.Ordinal))
                {
                    object? value = (await RowsAsync(session, sql)).ShouldHaveSingleItem(name).ShouldHaveSingleItem();
                    observed = value is null ? "NULL" : Convert.ToHexStringLower(Encoding.UTF8.GetBytes((string)value));
                }
                else
                {
                    await ExecuteAsync(session, sql);
                    observed = "6f6b";
                }
            }
            catch (DatabaseException failure)
            {
                if (reference!.StartsWith('!'))
                {
                    string code = reference switch
                    {
                        "!23514" => "CS03038",
                        "!42804" => "CS02064",
                        "!42846" => "CS02011",
                        "!42883" => "CS01006",
                        "!42P13" => "CS03301",
                        "!22003" => "CS02002",
                        "!22P02" => "CS02022",
                        "!42803" when name == "reject-agg-default" => "CS05013",
                        "!42803" when name == "reject-agg-check" => "CS05057",
                        "!42803" => "CS03087",
                        "!42601" => "CK00001",
                        "!0A000" when name.StartsWith("reject-unnest-", StringComparison.Ordinal) => "CS01094",
                        "!0A000" when name == "reject-check-query" => "CS01075",
                        "!0A000" when name == "reject-default-query" => "CS01076",
                        "!0A000" or "!42P17" => "CS03087",
                        _ => throw new InvalidDataException(name + " " + reference),
                    };
                    failure.Diagnostics.Select(d => d.Code).ShouldContain(code, name + " " + failure.Message);
                    if (reference == "!42846" && name.StartsWith("reject-", StringComparison.Ordinal)) { failure.Message.ShouldContain("to_json"); }
                    continue;
                }
                observed = "!" + failure.Diagnostics[0].Code + " " + failure.Message;
            }
            if (observed != reference)
            {
                differences.Add($"{name} ({sql}) expected {Readable(reference!)}, received {Readable(observed)}");
            }
        }
        expected.ShouldBeEmpty();
        differences.Count.ShouldBe(0, string.Join('\n', differences.Take(32)));
    }

    private static string Readable(string value)
        => value == "NULL" || value.StartsWith('!') ? value : Encoding.UTF8.GetString(Convert.FromHexString(value));

    private static string FixturePath([CallerFilePath] string file = "")
        => Path.Combine(Path.GetDirectoryName(file)!, "TestObjects", "ArrayPersistencePostgres16");
}
