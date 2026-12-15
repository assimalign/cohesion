using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

public sealed class SqlJsonTableWireTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Client] - JSON_TABLE receives context and PASSING parameters and returns typed rows")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_JsonTable_ShouldBindEachExecution(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        const string sql = "SELECT * FROM JSON_TABLE(@doc, '$[*] ? (@.k == $key)' PASSING @k AS key, @n AS inc " +
            "COLUMNS (i FOR ORDINALITY, k INT, v INT PATH '$.k + $inc', a BOOLEAN EXISTS, " +
            "payload JSONB PATH '$.a', NESTED '$.a[*]' COLUMNS (s TEXT PATH '$'))) jt";

        foreach (int key in new[] { 2, 1 })
        {
            var command = new SqlCommand(sql);
            command.Parameters.Add("doc", """[{"k":1},{"k":2,"a":["café"]}]""");
            command.Parameters.Add("k", key);
            command.Parameters.Add("n", key * 10);
            var result = await connection.QueryAsync(command, SqlClientTestHarness.Timeout());

            result.Columns.Select(c => c.Type).ShouldBe([DatabaseType.Int32, DatabaseType.Int32, DatabaseType.Int32,
                DatabaseType.Boolean, DatabaseType.JsonBinary, DatabaseType.String]);
            var row = result.ShouldHaveSingleItem();
            row[0].ShouldBe(1);
            row[1].ShouldBe(key);
            row[2].ShouldBe(11 * key);
            row[3].ShouldBe(key == 2);
            if (key == 2)
            {
                row[4].ShouldBeOfType<byte[]>().ShouldBe(Encoding.UTF8.GetBytes("[\"café\"]"));
                row[5].ShouldBe("café");
            }
            else { row[4].ShouldBeNull(); row[5].ShouldBeNull(); }
        }

        var failure = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.QueryAsync("SELECT * FROM JSON_TABLE('{}','strict $.x' COLUMNS(i FOR ORDINALITY) ERROR ON ERROR)",
                cancellationToken: SqlClientTestHarness.Timeout()));
        failure.Diagnostics[0].Code.ShouldBe("CS02082");
        failure.ConnectionUsable.ShouldBeTrue();
    }
}
