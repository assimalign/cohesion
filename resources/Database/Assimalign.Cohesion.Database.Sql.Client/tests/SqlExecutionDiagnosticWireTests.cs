using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

/// <summary>Execution diagnostics retain their carriers through both transports (#1653).</summary>
public sealed class SqlExecutionDiagnosticWireTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Client] - An oversized CHECK reports the catalog limit and keeps the connection ready")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_OversizedTableCheck_ShouldReportProgramLimitAndKeepConnectionReady(bool tcp)
    {
        // Arrange
        string predicate = string.Join(" AND ", Enumerable.Range(1, 539).Select(n => $"qty <> {n.ToString(CultureInfo.InvariantCulture)}"));
        string ddl = $"CREATE TABLE t (qty INT, CONSTRAINT ck CHECK ({predicate}))";
        const string lookup = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 't'";
        var token = SqlClientTestHarness.Timeout(30);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using (var harness = await SqlClientTestHarness.StartAsync(
                configureEngine: options => options.RootPath = directory.FullName, tcp: tcp))
            {
                await using var connection = await harness.Client.ConnectAsync(token);
                var session = harness.Server.Sessions.ShouldHaveSingleItem();

                // Act
                var failure = await Should.ThrowAsync<SqlClientException>(async () =>
                    await connection.ExecuteAsync(ddl, cancellationToken: token));

                // Assert
                failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
                failure.Kind.ShouldBe(SqlClientErrorKind.ExecutionFailure);
                var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
                diagnostic.Code.ShouldBe("CS05042");
                // SQLSTATE is the dialect's mapping of the wire diagnostic code.
                DialectEntry(diagnostic.Code!).ShouldContain("SQLSTATE 54000", Case.Sensitive);
                failure.Message.ShouldBe(diagnostic.Message);
                failure.Message.ShouldContain("table 'dbo.t'", Case.Sensitive);
                failure.Message.ShouldContain("8076 bytes", Case.Sensitive);
                failure.ConnectionUsable.ShouldBeTrue();
                connection.IsOpen.ShouldBeTrue();
                (await connection.QueryAsync(lookup, cancellationToken: token)).ShouldBeEmpty();
                harness.Server.Sessions.ShouldHaveSingleItem().ShouldBeSameAs(session);
            }

            await using var reopened = await SqlClientTestHarness.StartAsync(
                configureEngine: options => options.RootPath = directory.FullName, reopen: true, tcp: tcp);
            await using var reader = await reopened.Client.ConnectAsync(token);
            (await reader.QueryAsync(lookup, cancellationToken: token)).ShouldBeEmpty();
            await reader.ExecuteAsync("CREATE TABLE t (qty INT)", cancellationToken: token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Execution failures: both transports retain exact codes, spans and unprefixed detail (#1653)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_ExecutionFailures_ShouldKeepDiagnosticsAndSession(bool tcp)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await connection.ExecuteAsync("CREATE DOMAIN d AS INT", cancellationToken: SqlClientTestHarness.Timeout());
        await connection.ExecuteAsync("CREATE TABLE target (id INT, v d)", cancellationToken: SqlClientTestHarness.Timeout());
        (string Sql, string Code)[] cases =
        [
            ("SELECT (SELECT id FROM users)", "CS02046"),
            ("INSERT INTO users VALUES (3, 'x', 'bad')", "CS02022"),
            ("CREATE TABLE users (id INT)", "CS03049"),
            ("ALTER TABLE users DROP CONSTRAINT absent", "CS01052"),
            ("ALTER TABLE users ADD COLUMN id INT", "CS03061"),
            ("DROP DOMAIN d", "CS03302"),
        ];

        foreach (var item in cases)
        {
            // Act
            var failure = await Should.ThrowAsync<SqlClientException>(async () =>
                await connection.QueryAsync("\n  " + item.Sql, cancellationToken: SqlClientTestHarness.Timeout()));

            // Assert
            failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            failure.ConnectionUsable.ShouldBeTrue();
            var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
            diagnostic.Code.ShouldBe(item.Code);
            diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
            diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
            diagnostic.Start.ShouldBe(3);
            diagnostic.End.ShouldBe(3 + item.Sql.Length);
            failure.Message.ShouldBe(diagnostic.Message);
            diagnostic.Message!.ShouldNotContain(item.Code + ":", Case.Sensitive);
            (await connection.QueryAsync("SELECT id FROM users", cancellationToken: SqlClientTestHarness.Timeout())).Count.ShouldBe(2);
        }
    }

    private static string DialectEntry(string code, [CallerFilePath] string source = "")
    {
        string path = Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "Assimalign.Cohesion.Database.Sql.Language", "docs", "DIALECT.md");
        return File.ReadLines(path).Single(line => line.StartsWith($"| `{code}` | Error |", StringComparison.Ordinal));
    }
}
