using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlInsertSelectStreamingTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT failure at the first, middle or last row preserves the transaction (#1880)")]
    [InlineData("NULL", "CS03024")]
    [InlineData("-1", "CS03038")]
    [InlineData("0", "CS03037")]
    [InlineData("4", "CS03039")]
    [InlineData("'bad'", "CS02022")]
    [InlineData("cancel", null)]
    public async Task ExecuteAsync_FailingRow_ShouldLeaveTableUnchanged(string value, string? code)
    {
        foreach (bool transaction in new[] { false, true })
        {
            for (int position = 1; position <= 3; position++)
            {
                var baseline = await RunAsync(position, transaction, self: true);
                (await RunAsync(position, transaction, self: false)).ShouldBe(baseline);
            }
        }

        async Task<(string? Message, object? Offending)> RunAsync(int position, bool transaction, bool self)
        {
            // Arrange. A conflicting zero is prior work in the same transaction.
            await using var engine = SqlDatabaseEngine.Create("insert-failure", new());
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await SetupAsync(session, "CREATE TABLE src(i INT)", "INSERT INTO src VALUES(1),(2),(3)",
                "CREATE TABLE parent(id INT PRIMARY KEY)", "INSERT INTO parent VALUES(-1),(0),(1),(2),(3)",
                "CREATE TABLE dst(v INT NOT NULL UNIQUE REFERENCES parent(id), CHECK(v>=0))");
            if (transaction) { await SetupAsync(session, "BEGIN"); }
            await SetupAsync(session, "INSERT INTO dst VALUES(0)");
            string valid = value == "'bad'" ? "CAST(i AS TEXT)" : "i";
            string projection = code is null ? "i" : $"CASE WHEN i={position} THEN {value} ELSE {valid} END";
            string filter = self ? " WHERE NOT EXISTS (SELECT 1 FROM dst WHERE v<0)" : "";
            string sql = $"INSERT INTO dst SELECT {projection} FROM src{filter} RETURNING v";
            using var cancellation = new CancellationTokenSource();
            bool? streaming = null;
            SqlQueryExecutor.AfterPlan = (_, plan) => streaming = ((SqlInsertSelectPlan)SqlPlanExecutor.StatementInput(plan)).StreamSource;
            DatabaseException? failure = null;
            try
            {
                // Act. A decode hook can cancel a real scan without adding an
                // application function that would itself disqualify streaming.
                if (code is null)
                {
                    SqlPlanExecutor.RowDecoded = row => { if (Equals(row[0], position)) { cancellation.Cancel(); } };
                    await Should.ThrowAsync<OperationCanceledException>(async () =>
                        await session.ExecuteAsync(sql, cancellationToken: cancellation.Token));
                    cancellation.IsCancellationRequested.ShouldBeTrue();
                }
                else
                {
                    failure = await Should.ThrowAsync<DatabaseException>(async () =>
                        await session.ExecuteAsync(sql, cancellationToken: cancellation.Token));
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
                }
            }
            finally
            {
                SqlPlanExecutor.RowDecoded = null;
                SqlQueryExecutor.AfterPlan = null;
            }

            // Assert
            streaming.ShouldBe(!self);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
            (session.CurrentTransaction is not null).ShouldBe(transaction);
            (await SqlDmlSourceMemoryFixture.ReadAsync(session, "SELECT v FROM dst")).ShouldBe(new int[][] { [0] });
            await SetupAsync(session, "INSERT INTO dst VALUES(1),(2),(3)");
            if (transaction) { await SetupAsync(session, "COMMIT"); }
            await using var observer = await database.CreateSessionAsync();
            (await SqlDmlSourceMemoryFixture.ReadAsync(observer, "SELECT v FROM dst ORDER BY v"))
                .ShouldBe(new int[][] { [0], [1], [2], [3] });
            return (failure?.Message, (failure as SqlConstraintViolationException)?.OffendingValue);
        }
    }
}
