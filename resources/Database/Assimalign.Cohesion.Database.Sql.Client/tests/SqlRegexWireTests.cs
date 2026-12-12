using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

/// <summary>Exercises runtime matching and a located pattern refusal across both client transports.</summary>
public sealed class SqlRegexWireTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Regex: matches and pattern refusals keep InMemory and TCP connections usable")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_RegexMatchAndRefusal_ShouldKeepConnectionUsable(bool tcp)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        var command = new SqlCommand("SELECT 'É😀' ~* @p, 'a%b' SIMILAR TO 'a!%b' ESCAPE '!', 2 ^ -1");
        command.Parameters.Add("p", "^é.$");
        const string invalid = "SELECT 'a' ~ '(?=a)'";

        // Act
        var row = (await connection.QueryAsync(command, SqlClientTestHarness.Timeout())).ShouldHaveSingleItem();
        var error = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.QueryAsync(invalid, cancellationToken: SqlClientTestHarness.Timeout()));

        // Assert
        row[0].ShouldBe(true);
        row[1].ShouldBe(true);
        row[2].ShouldBe(0.5m);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02085");
        error.ConnectionUsable.ShouldBeTrue();
        (await connection.QueryAsync("SELECT 1", cancellationToken: SqlClientTestHarness.Timeout())).ShouldHaveSingleItem()[0].ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Scalar regex results, NULLs and flag refusals across the wire")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_RegexFunctions_ShouldReportValuesAndRefusal(bool tcp)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        var command = new SqlCommand("SELECT regexp_like(@s, 'é', 'i'), regexp_count(@s, '.'), " +
            "regexp_instr(@s, '(É)', 1, 1, 1, '', 1), regexp_substr(@s, 'z'), regexp_replace(@s, '(É)', '<\\1>', 'g')");
        command.Parameters.Add("s", "😀É");

        // Act
        var row = (await connection.QueryAsync(command, SqlClientTestHarness.Timeout())).ShouldHaveSingleItem();
        var error = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.QueryAsync("SELECT regexp_like('a', '.', 'z')", cancellationToken: SqlClientTestHarness.Timeout()));

        // Assert
        row[0].ShouldBe(true);
        row[1].ShouldBe(2);
        row[2].ShouldBe(3);
        row[3].ShouldBeNull();
        row[4].ShouldBe("😀<É>");
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02089");
        error.ConnectionUsable.ShouldBeTrue();
        (await connection.QueryAsync("SELECT 1", cancellationToken: SqlClientTestHarness.Timeout())).ShouldHaveSingleItem()[0].ShouldBe(1);
    }
}
