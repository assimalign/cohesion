using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlStoredGenerationTests
{
    private static string TestDirectory([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

    [Fact(DisplayName = "Cohesion Test [Sql] - PostgreSQL stored generation cases preserve columns, types, rows and mapped refusals")]
    public async Task Execute_PostgresCases_ShouldMatchExpectedResults()
    {
        // Arrange
        string path = Path.Combine(TestDirectory(), "TestObjects", "StoredGenerationPostgres16");
        var statements = File.ReadLines(path + ".sql").Where(line => !string.IsNullOrWhiteSpace(line) &&
            !line.StartsWith("--", StringComparison.Ordinal)).ToArray();
        var expected = File.ReadLines(path + ".tsv").Skip(2).Select(line => line.Split('\t')).ToArray();
        statements.Length.ShouldBe(expected.Length);
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();

        // Act and assert in statement order, including the explicit savepoint block.
        for (int i = 0; i < statements.Length; i++)
        {
            string sql = statements[i];
            var fields = expected[i];
            fields[0].ShouldBe((i + 1).ToString(CultureInfo.InvariantCulture));
            if (fields[5] != "-")
            {
                await RefuseAsync(session, sql, fields[5]);
                continue;
            }

            var result = await ExecuteAsync(session, sql);
            if (fields[1] != "00")
            {
                // Keep the PostgreSQL 16 syntax-error class in the fixture.
                // Both generation spellings now follow PostgreSQL 18.
                database.Catalog.Tables.Single(table => table.Name == "invalid_g").Columns.Single().IsVirtual.ShouldBeTrue();
                await ExecuteAsync(session, "DROP TABLE invalid_g");
            }
            if (fields[2] == "-") { continue; }
            await using var set = result.ShouldBeAssignableTo<DatabaseResultSet>();
            set.Columns.Select(column => column.Name).ShouldBe(fields[2].Split(','), sql);
            set.Columns.Select(column => column.Type == DatabaseType.Int32 ? "int4" : column.Type.ToString())
                .ShouldBe(fields[3].Split(','), sql);
            var rows = fields[4].Split('|');
            int position = 0;
            await foreach (var row in set.GetRowsAsync(CancellationToken.None))
            {
                string tuple = string.Join(",", Enumerable.Range(0, row.FieldCount)
                    .Select(index => Convert.ToString(row.GetValue(index), CultureInfo.InvariantCulture)));
                tuple.ShouldBe(rows[position++], sql);
            }
            position.ShouldBe(rows.Length, sql);
        }
    }
}
