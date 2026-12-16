using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

public sealed class SqlFullTextWireTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Full-text queries return a real rank and rendered search values")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_SearchParameter_ShouldReturnRankAndVector(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        foreach (string sql in new[]
        {
            "CREATE TABLE books(body TEXT)",
            "INSERT INTO books VALUES ('fox fox'), ('dog')",
            "CREATE INDEX words ON books USING FULLTEXT(body)",
        })
        { await connection.ExecuteAsync(sql, cancellationToken: SqlClientTestHarness.Timeout()); }

        var command = new SqlCommand("SELECT ts_rank(to_tsvector(body),plainto_tsquery(@term)), to_tsvector(body), " +
            "plainto_tsquery(@term) FROM books WHERE to_tsvector(body) @@ plainto_tsquery(@term)");
        command.Parameters.Add("term", "foxes");
        var row = (await connection.QueryAsync(command, SqlClientTestHarness.Timeout())).ShouldHaveSingleItem();
        row[0].ShouldBeOfType<float>().ShouldBe(0.075990885f, 0.000001f);
        row[1].ShouldBe("'fox':1,2");
        row[2].ShouldBe("'fox'");
    }
}
