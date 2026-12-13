using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlConstraintTimingOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Foreign key declarations, cycles and mode changes match the PostgreSQL 16.15 recording")]
    public async Task Execute_ConstraintTimingCorpus_ShouldMatchRecordedOutcomes()
    {
        // The recording used temporary tables. dbo in the replay denotes the recording's pg_temp schema.
        string directory = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(directory, "resources", "Database")))
        {
            directory = Directory.GetParent(directory)!.FullName;
        }
        string fixture = Path.Combine(directory, "resources/Database/Assimalign.Cohesion.Database.Sql/tests/TestObjects/ConstraintTimingPostgres16.tsv");
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        int comparisons = 0;

        foreach (string row in File.ReadLines(fixture).Skip(1))
        {
            string[] cells = row.Split('\t');
            string sql = cells[0];
            string? expected = cells[2] != "-" ? cells[2] : cells[1] switch
            {
                "00000" => null,
                "23503" => "CS03039",
                "42601" => "CS00003",
                "0A000" => "CK00001",
                "42704" => "CS01052",
                "42809" => "CS03406",
                _ => throw new InvalidDataException(cells[1]),
            };
            string? actual;
            try
            {
                var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
                actual = result.Diagnostics.FirstOrDefault(error => error.Severity == DiagnosticSeverity.Error)?.Code;
            }
            catch (DatabaseException error)
            {
                actual = error.Diagnostics.First(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Code;
            }

            actual.ShouldBe(expected, sql);
            comparisons++;
        }
        comparisons.ShouldBe(50);
    }
}
