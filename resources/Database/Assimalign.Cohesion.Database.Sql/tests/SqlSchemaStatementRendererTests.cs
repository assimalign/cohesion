using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public class SqlSchemaStatementRendererTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - SQL column alterations render identity and generated expressions")]
    [InlineData("ALTER TABLE dbo.items ALTER id ADD GENERATED ALWAYS AS IDENTITY",
        "ALTER TABLE dbo.items ALTER COLUMN id ADD GENERATED ALWAYS AS IDENTITY")]
    [InlineData("ALTER TABLE dbo.items ADD g INT GENERATED ALWAYS AS (n+1) STORED NOT NULL",
        "ALTER TABLE dbo.items ADD COLUMN g INT GENERATED ALWAYS AS (n + 1) STORED NOT NULL")]
    public void Render_SqlColumnAlteration_ShouldKeepGeneration(string sql, string expected)
    {
        // Arrange
        var alter = SqlQueryRequest.FromSql(sql).Statement.SqlExpression.ShouldBeOfType<SqlAlterTableExpression>();

        // Act
        string text = SqlExpressionRenderer.Render(alter);

        // Assert
        text.ShouldBe(expected);
    }
}
