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

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - ALTER TYPE preserves quoted labels, positions and guards")]
    [InlineData("ALTER TYPE mood ADD VALUE 'new'", "mood", "new", null, false, null, false)]
    [InlineData("ALTER TYPE mood ADD VALUE IF NOT EXISTS '' BEFORE 'x'", "mood", "", null, true, "x", false)]
    [InlineData("ALTER TYPE \"odd type\" ADD VALUE '雨' AFTER 'a''b'", "odd type", "雨", null, false, "a'b", true)]
    [InlineData("ALTER TYPE mood RENAME VALUE '' TO 'it''s fine'", "mood", "it's fine", "", false, null, false)]
    public void Parse_AlterEnum_ShouldRoundTrip(string sql, string type, string label, string? old, bool guard, string? neighbor, bool after)
    {
        string text = sql;
        for (int i = 0; i < 2; i++)
        {
            var statement = new SqlQueryParser().Parse(text + ";").ShouldBeOfType<SqlQueryStatement>();
            statement.Diagnostics.ShouldBeEmpty();
            var alter = statement.SqlExpression.ShouldBeOfType<SqlAlterEnumExpression>();
            alter.CommandType.ShouldBe(SqlQueryCommandType.Alter);
            alter.Name.ShouldBe(type);
            alter.NewLabel.ShouldBe(label);
            alter.OldLabel.ShouldBe(old);
            alter.IfNotExists.ShouldBe(guard);
            alter.Neighbor.ShouldBe(neighbor);
            alter.IsAfter.ShouldBe(after);
            text = SqlExpressionRenderer.Render(alter);
            text.ShouldBe(sql);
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
    [InlineData("ALTER TYPE mood ADD VALUE new")]
    [InlineData("ALTER TYPE mood ADD VALUE IF EXISTS 'new'")]
    [InlineData("ALTER TYPE mood ADD VALUE 'new' BEFORE")]
    [InlineData("ALTER TYPE mood ADD VALUE 'new' AFTER 1")]
    [InlineData("ALTER TYPE mood ADD VALUE 'new' BEFORE 'x' AFTER 'y'")]
    [InlineData("ALTER TYPE mood RENAME VALUE 'new' TO x")]
    [InlineData("ALTER TYPE mood RENAME VALUE old TO 'new'")]
    [InlineData("ALTER TYPE mood RENAME VALUE 'old' 'new'")]
    [InlineData("ALTER TYPE mood RENAME VALUE 'old' TO 'new' BEFORE 'x'")]
    [InlineData("ALTER TYPE mood RENAME TO other")]
    [InlineData("ALTER TYPE mood OWNER TO owner")]
    [InlineData("ALTER TYPE mood SET SCHEMA dbo")]
    [InlineData("ALTER TYPE mood DROP VALUE 'old'")]
    [InlineData("ALTER TYPE dbo.mood ADD VALUE 'new'")]
    public void Parse_InvalidTypeStatement_ShouldRefuse(string sql)
        => new SqlQueryParser().Parse(sql + ";").Diagnostics.ShouldContain(d => !string.IsNullOrEmpty(d.Code));
}
