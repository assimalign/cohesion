#if !DEBUG
using System;
using System.Linq;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlParseAllocationTests
{
    private readonly ITestOutputHelper _output;

    public SqlParseAllocationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public static TheoryData<string, long> Statements => new()
    {
        { "SELECT 1;", 696 },
        { "SELECT " + string.Join(", ", Enumerable.Range(1, 100).Select(i => $"c{i}")) + " FROM t;", 26_184 },
        { "SELECT a FROM t WHERE a IN (1, 2, 3) AND b IN (" + string.Join(", ", Enumerable.Range(1, 100)) + ");", 16_152 },
        { "SELECT (SELECT max(b) FROM u WHERE u.id IN (SELECT id FROM v WHERE c > 0)) FROM t;", 3_248 },
        { "INSERT INTO t (id, a, b) VALUES " + string.Join(", ", Enumerable.Range(1, 100).Select(i => $"({i}, 2, 3)")) + ";", 45_200 },
        { "CREATE TABLE t (id INT PRIMARY KEY, pid INT, v INT CHECK (v > 0), CONSTRAINT fk FOREIGN KEY (pid) REFERENCES p (id), UNIQUE (pid, v));", 3_224 },
        { "MERGE INTO t USING s ON t.id=s.id WHEN MATCHED THEN UPDATE SET v=s.v WHEN NOT MATCHED THEN INSERT (id,v) VALUES (s.id,s.v) RETURNING id;", 2_952 },
        { "SELECT row_number() OVER w, sum(v) OVER (PARTITION BY a ORDER BY b) FROM t WINDOW w AS (PARTITION BY a ORDER BY b);", 3_280 },
        { "SELECT * FROM JSON_TABLE(d, '$[*]' PASSING 1 AS n COLUMNS (i FOR ORDINALITY, a INT PATH '$.a', NESTED PATH '$.b[*]' COLUMNS (b TEXT PATH '$'))) jt;", 4_304 },
    };

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Parse: syntax tree allocations match the Release budget")]
    [MemberData(nameof(Statements))]
    public void Parse_StatementCorpus_ShouldMatchAllocationBudget(string sql, long bytesPerParse)
    {
        // Arrange
        const int iterations = 64;
        var parser = new SqlQueryParser();
        parser.Parse(sql).Diagnostics.ShouldBeEmpty();
        Measure();

        // Act
        long minimum = Math.Min(Measure(), Math.Min(Measure(), Measure()));

        // Assert
        _output.WriteLine($"{minimum} bytes for {iterations} parses of {sql}");
        minimum.ShouldBe(bytesPerParse * iterations);

        long Measure()
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int index = 0; index < iterations; index++)
            {
                parser.Parse(sql);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }
}
#endif
