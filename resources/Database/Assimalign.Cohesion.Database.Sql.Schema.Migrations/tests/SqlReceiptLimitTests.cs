using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed class SqlReceiptLimitTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Format 50 refuses an oversized script before any statement")]
    [InlineData(55, true)]
    [InlineData(56, false)]
    public async Task BuildAsync_SingleRecordLimit_ShouldPreflightTheCompleteReceipt(int checks, bool fits)
    {
        // Arrange
        string table = new('x', 98);
        var schema = SqlSchema.Create("app", s => s.Table<Row>(table, t =>
        {
            t.Column(row => row.Id);
            for (int i = 0; i < checks; i++) { t.Check("c" + i.ToString(CultureInfo.InvariantCulture), "Id > 0"); }
        }));
        string root = Directory.CreateTempSubdirectory("cohesion-receipt-").FullName;
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("receipt");
            builder.Options.RootPath = root;
            builder.AddDatabase("app", db =>
            {
                db.Script("first", "CREATE TABLE earlier (Id INT)");
                SqlSchemaExtensions.Schema(db, schema);
            });

            // Act
            if (fits)
            {
                var compiled = schema.Compile();
                var size = new SqlReceiptSize();
                size.Bootstrap();
                SqlSchemaMigrationPlanner.PlanForScript(null, compiled, (op, _) => size.Add(op));
                size.Check(new SqlSchemaTransition(0, null, compiled.Hash).Name).ShouldBe(8092);
                await using var applied = await builder.BuildAsync();
            }
            else
            {
                var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());
                failure.Diagnostics[0].Code.ShouldBe("CS05042");
                failure.Message.ShouldContain("format 50");
                failure.Message.ShouldContain("8092");
            }

            // Assert
            var reopen = SqlDatabaseEngine.CreateBuilder("receipt");
            reopen.Options.RootPath = root;
            await using var engine = await reopen.BuildAsync();
            var database = await engine.OpenDatabaseAsync("app");
            await using var session = await database.CreateSessionAsync();
            await using var rows = (DatabaseResultSet)await session.ExecuteAsync("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA='dbo'");
            var names = new List<string>();
            await foreach (var row in rows.GetRowsAsync()) { names.Add((string)row.GetValue(0)!); }
            if (fits) { names.ShouldBe(["__cohesion_schema", table, "earlier"], ignoreOrder: true); }
            else { names.ShouldBeEmpty(); }
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed record Row(int Id);
}
