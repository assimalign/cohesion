using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlEnumParserTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Enum declarations and drops round trip")]
    [InlineData("CREATE TYPE mood AS ENUM ()")]
    [InlineData("CREATE TYPE \"quote\"\"name\" AS ENUM ('Sad', 'sad', '', 'it''s fine', ' ', '雨')")]
    [InlineData("DROP TYPE IF EXISTS mood, \"other type\" RESTRICT")]
    [InlineData("DROP TYPE mood")]
    public void Parse_EnumStatement_ShouldRoundTrip(string sql)
    {
        var first = Parse(sql);
        string text = first is SqlCreateEnumExpression create
            ? SqlExpressionRenderer.Render(create) : SqlExpressionRenderer.Render((SqlDropTypeExpression)first);

        var second = Parse(text);
        if (first is SqlCreateEnumExpression declaration)
        {
            var copy = second.ShouldBeOfType<SqlCreateEnumExpression>();
            copy.Name.ShouldBe(declaration.Name);
            copy.Labels.ShouldBe(declaration.Labels);
        }
        else
        {
            var copy = second.ShouldBeOfType<SqlDropTypeExpression>();
            copy.Names.ShouldBe(((SqlDropTypeExpression)first).Names);
            copy.IfExists.ShouldBe(((SqlDropTypeExpression)first).IfExists);
        }

        static SqlQueryExpression Parse(string text)
        {
            var statement = new SqlQueryParser().Parse(text + ";").ShouldBeOfType<SqlQueryStatement>();
            statement.Diagnostics.ShouldBeEmpty();
            return statement.SqlExpression;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Malformed or unsupported type statements carry diagnostics")]
    [InlineData("CREATE TYPE mood AS ENUM ('a',)")]
    [InlineData("CREATE TYPE mood AS ENUM (sad)")]
    [InlineData("CREATE TYPE mood AS ENUM (1)")]
    [InlineData("CREATE TYPE mood AS ENUM ('a' 'b')")]
    [InlineData("CREATE TYPE mood AS ENUM")]
    [InlineData("CREATE TYPE dbo.mood AS ENUM ()")]
    [InlineData("CREATE TYPE mood AS (v INT)")]
    [InlineData("DROP TYPE IF EXISTS")]
    [InlineData("DROP TYPE mood,")]
    [InlineData("DROP TYPE mood CASCADE")]
    [InlineData("DROP TYPE dbo.mood")]
    [InlineData("ALTER TYPE mood ADD VALUE 'new'")]
    public void Parse_InvalidTypeStatement_ShouldRefuse(string sql)
        => new SqlQueryParser().Parse(sql + ";").Diagnostics.ShouldContain(d => !string.IsNullOrEmpty(d.Code));
}
