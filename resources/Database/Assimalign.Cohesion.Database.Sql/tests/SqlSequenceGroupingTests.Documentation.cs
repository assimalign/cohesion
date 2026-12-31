using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSequenceGroupingTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Correlated join documentation: the first pair supplies both calls")]
    public async Task Documentation_CorrelatedJoinFiltering_ShouldDescribeCandidateEvaluation()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("fifth-pass", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await Exec(session, "CREATE SEQUENCE s");
        await Exec(session, "CREATE TABLE t(k INT)");
        await Exec(session, "INSERT INTO t VALUES (1),(2)");

        // Act: the scalar correlation selects the correlated join materializer.
        var rows = await Rows(session, "SELECT nextval('s'), (SELECT x.k FROM t x WHERE x.k=a.k) FROM t a CROSS JOIN t b WHERE nextval('s')>0 LIMIT 1");
        string design = File.ReadAllText(Path.Combine(DatabaseDirectory(), "Assimalign.Cohesion.Database.Sql", "docs", "DESIGN.md"));

        // Assert: the first predicate and projection finish the page.
        rows.ShouldHaveSingleItem()[0].ShouldBe(2L);
        (await Rows(session, "SELECT nextval('s')"))[0][0].ShouldBe(3L);
        design.ShouldContain("Each pair that passes WHERE reaches the select list before the next pair", Case.Sensitive);
        _output.WriteLine("candidate pairs=1; WHERE calls=1; LIMIT=1; projection=2; next=3");
    }

    private static string DatabaseDirectory([CallerFilePath] string source = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));

}
