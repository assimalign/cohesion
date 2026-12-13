using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public class SqlSelectParserTests
{
    private readonly SqlQueryParser _parser = new();

    [Fact]
    public void Parse_SelectStar_ReturnsSelectExpressionWithStarColumn()
    {
        var statement = (SqlQueryStatement)_parser.Parse("SELECT * FROM Users;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.CommandType.ShouldBe(SqlQueryCommandType.Select);
        select.Columns.Count.ShouldBe(1);
        select.Columns[0].Expression.ShouldBeOfType<SqlStarExpression>();
        select.Columns[0].Alias.ShouldBeNull();
        select.From.ShouldNotBeNull();
        select.From[0].Table.ShouldBeOfType<SqlTableReference>().TableName.ShouldBe("Users");
    }

    [Fact]
    public void Parse_SelectColumns_ParsesMultipleColumns()
    {
        var statement = (SqlQueryStatement)_parser.Parse("SELECT Id, Name FROM Users;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.Columns.Count.ShouldBe(2);
        var col0 = select.Columns[0].Expression.ShouldBeOfType<SqlColumnReferenceExpression>();
        col0.ColumnName.ShouldBe("Id");
        var col1 = select.Columns[1].Expression.ShouldBeOfType<SqlColumnReferenceExpression>();
        col1.ColumnName.ShouldBe("Name");
    }

    [Fact]
    public void Parse_SelectWithAlias_ParsesColumnAlias()
    {
        var statement = (SqlQueryStatement)_parser.Parse("SELECT Name AS UserName FROM Users;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.Columns.Count.ShouldBe(1);
        select.Columns[0].Alias.ShouldBe("UserName");
    }

    [Fact]
    public void Parse_SelectFromSchemaQualifiedTable_ParsesSchemaAndTable()
    {
        var statement = (SqlQueryStatement)_parser.Parse("SELECT * FROM dbo.Users;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.From.ShouldNotBeNull();
        select.From[0].Table.ShouldBeOfType<SqlTableReference>().SchemaName.ShouldBe("dbo");
        select.From[0].Table.ShouldBeOfType<SqlTableReference>().TableName.ShouldBe("Users");
    }

    [Fact]
    public void Parse_SelectWithTableAlias_ParsesAlias()
    {
        var statement = (SqlQueryStatement)_parser.Parse("SELECT u.Id FROM Users u;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.From.ShouldNotBeNull();
        select.From[0].Table.ShouldBeOfType<SqlTableReference>().TableName.ShouldBe("Users");
        select.From[0].Table.Alias.ShouldBe("u");
    }

    [Fact]
    public void Parse_SelectWithWhere_ParsesWhereClause()
    {
        var statement = (SqlQueryStatement)_parser.Parse("SELECT * FROM Users WHERE Id = 1;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.Where.ShouldNotBeNull();
        var binary = select.Where.ShouldBeOfType<SqlBinaryExpression>();
        binary.Operator.ShouldBe(SqlBinaryOperator.Equal);

        var left = binary.Left.ShouldBeOfType<SqlColumnReferenceExpression>();
        left.ColumnName.ShouldBe("Id");

        var right = binary.Right.ShouldBeOfType<SqlLiteralExpression>();
        right.Value.ShouldBe("1");
        right.LiteralType.ShouldBe(SqlLiteralType.Integer);
    }

    [Fact]
    public void Parse_SelectDistinct_SetsIsDistinct()
    {
        var statement = (SqlQueryStatement)_parser.Parse("SELECT DISTINCT Name FROM Users;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.IsDistinct.ShouldBeTrue();
        select.Columns.Count.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - SELECT: Distinct keys and explicit ALL round trip through canonical SQL")]
    [InlineData("SELECT DISTINCT ON /* keys */ (x, 2) a AS x, b FROM t", "SELECT DISTINCT ON (x, 2) a AS x, b FROM t", true, 2)]
    [InlineData("SELECT DISTINCT ON (a) * FROM t", "SELECT DISTINCT ON (a) * FROM t", true, 1)]
    [InlineData("SELECT DISTINCT ON (a) filter FROM t", "SELECT DISTINCT ON (a) \"filter\" FROM t", true, 1)]
    [InlineData("SELECT ALL a FROM t", "SELECT a FROM t", false, 0)]
    [InlineData("SELECT DISTINCT a FROM t", "SELECT DISTINCT a FROM t", true, 0)]
    [InlineData("SELECT a FROM t", "SELECT a FROM t", false, 0)]
    public void Parse_SelectQuantifier_ShouldRetainOnlyDistinctKeys(string sql, string canonical, bool distinct, int keyCount)
    {
        // Act
        var statement = (SqlQueryStatement)_parser.Parse(sql);
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        // Assert
        statement.Diagnostics.ShouldNotContain(item => item.Severity == DiagnosticSeverity.Error);
        select.IsDistinct.ShouldBe(distinct);
        select.DistinctOn.Count.ShouldBe(keyCount);
        SqlExpressionRenderer.Render(select).ShouldBe(canonical);
        var reparsed = (SqlQueryStatement)_parser.Parse(canonical);
        reparsed.Diagnostics.ShouldNotContain(item => item.Severity == DiagnosticSeverity.Error);
        SqlExpressionRenderer.Render(reparsed.SqlExpression.ShouldBeOfType<SqlSelectExpression>()).ShouldBe(canonical);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - SELECT: Keyword names remain columns and function calls")]
    [InlineData("SELECT DISTINCT on FROM t", "SELECT DISTINCT \"on\" FROM t")]
    [InlineData("SELECT DISTINCT \"on\"(a) FROM t", "SELECT DISTINCT \"on\"(a) FROM t")]
    [InlineData("SELECT DISTINCT on(a) FROM t", "SELECT DISTINCT \"on\"(a) FROM t")]
    [InlineData("SELECT DISTINCT on(a) AS x FROM t", "SELECT DISTINCT \"on\"(a) AS x FROM t")]
    [InlineData("SELECT DISTINCT on() FROM t", "SELECT DISTINCT \"on\"() FROM t")]
    [InlineData("SELECT DISTINCT on(2) * 3", "SELECT DISTINCT \"on\"(2) * 3")]
    [InlineData("SELECT DISTINCT on(2) NOT IN (1, 2)", "SELECT DISTINCT \"on\"(2) NOT IN (1, 2)")]
    [InlineData("SELECT DISTINCT ALL", "SELECT DISTINCT \"ALL\"")]
    [InlineData("SELECT DISTINCT all(a) FROM t", "SELECT DISTINCT \"all\"(a) FROM t")]
    [InlineData("SELECT ALL \"all\", \"on\"(a) FROM t", "SELECT \"all\", \"on\"(a) FROM t")]
    public void Parse_KeywordProjection_ShouldPreserveName(string sql, string canonical)
    {
        // Act
        var statement = (SqlQueryStatement)_parser.Parse(sql);

        // Assert
        statement.Diagnostics.ShouldNotContain(item => item.Severity == DiagnosticSeverity.Error);
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();
        select.DistinctOn.ShouldBeEmpty();
        SqlExpressionRenderer.Render(select).ShouldBe(canonical);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - DISTINCT ON: A collated ordering key retains its exact input span")]
    public void Parse_CollatedDistinctOnOrdering_ShouldLocateTheWholeExpression()
    {
        // Arrange
        const string key = "(a COLLATE /* explicit */ \"binary\")";
        string sql = "SELECT DISTINCT ON (a) a FROM t ORDER BY " + key + " /* end */ NULLS FIRST";

        // Act
        var statement = (SqlQueryStatement)_parser.Parse(sql);

        // Assert
        statement.Diagnostics.ShouldNotContain(item => item.Severity == DiagnosticSeverity.Error);
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();
        var location = select.OrderBy.ShouldHaveSingleItem().Expression.Location.ShouldNotBeNull();
        sql[location.Start..location.End].ShouldBe(key);
    }

    [Fact]
    public void Parse_SelectWithInnerJoin_ParsesJoinClause()
    {
        var statement = (SqlQueryStatement)_parser.Parse(
            "SELECT u.Id FROM Users u INNER JOIN Orders o ON u.Id = o.UserId;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.From[0].Joins.Count.ShouldBe(1);
        select.From[0].Joins[0].JoinType.ShouldBe(SqlJoinType.Inner);
        select.From[0].Joins[0].Table.ShouldBeOfType<SqlTableReference>().TableName.ShouldBe("Orders");
        select.From[0].Joins[0].Table.Alias.ShouldBe("o");
        select.From[0].Joins[0].Condition.ShouldNotBeNull();
        statement.Diagnostics.ShouldNotContain(item => item.Severity == DiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql.Language] - JOIN: Preserves schema-qualified owner query references")]
    public void Parse_SchemaQualifiedInnerJoin_PreservesBothTableBindings()
    {
        var statement = (SqlQueryStatement)_parser.Parse(
            "SELECT usr.Users.FirstName, usr.Users.LastName, usr.UsersProfile.Email " +
            "FROM usr.Users INNER JOIN usr.UsersProfile ON usr.Users.Id = usr.UsersProfile.UserId");

        statement.Diagnostics.ShouldNotContain(item => item.Severity == DiagnosticSeverity.Error);
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();
        select.From[0].Table.ShouldBeOfType<SqlTableReference>().SchemaName.ShouldBe("usr");
        select.From[0].Table.ShouldBeOfType<SqlTableReference>().TableName.ShouldBe("Users");
        select.From[0].Joins.Count.ShouldBe(1);
        select.From[0].Joins[0].Table.ShouldBeOfType<SqlTableReference>().SchemaName.ShouldBe("usr");
        select.From[0].Joins[0].Table.ShouldBeOfType<SqlTableReference>().TableName.ShouldBe("UsersProfile");
        var firstName = select.Columns[0].Expression.ShouldBeOfType<SqlColumnReferenceExpression>();
        firstName.SchemaName.ShouldBe("usr");
        firstName.TableAlias.ShouldBe("Users");
        firstName.ColumnName.ShouldBe("FirstName");
        var email = select.Columns[2].Expression.ShouldBeOfType<SqlColumnReferenceExpression>();
        email.SchemaName.ShouldBe("usr");
        email.TableAlias.ShouldBe("UsersProfile");
        email.ColumnName.ShouldBe("Email");
        var predicate = select.From[0].Joins[0].Condition.ShouldBeOfType<SqlBinaryExpression>();
        predicate.Operator.ShouldBe(SqlBinaryOperator.Equal);
        var left = predicate.Left.ShouldBeOfType<SqlColumnReferenceExpression>();
        left.SchemaName.ShouldBe("usr");
        left.TableAlias.ShouldBe("Users");
        left.ColumnName.ShouldBe("Id");
        var right = predicate.Right.ShouldBeOfType<SqlColumnReferenceExpression>();
        right.SchemaName.ShouldBe("usr");
        right.TableAlias.ShouldBe("UsersProfile");
        right.ColumnName.ShouldBe("UserId");
    }

    [Fact]
    public void Parse_SelectWithLeftJoin_ParsesLeftOuterJoin()
    {
        var statement = (SqlQueryStatement)_parser.Parse(
            "SELECT * FROM Users u LEFT JOIN Orders o ON u.Id = o.UserId;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.From[0].Joins.Count.ShouldBe(1);
        select.From[0].Joins[0].JoinType.ShouldBe(SqlJoinType.LeftOuter);
        statement.Diagnostics.ShouldNotContain(item => item.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Parse_SelectWithGroupBy_ParsesGroupByClause()
    {
        var statement = (SqlQueryStatement)_parser.Parse(
            "SELECT Status FROM Users GROUP BY Status;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.GroupBy.Count.ShouldBe(1);
        var col = select.GroupBy[0].ShouldBeOfType<SqlColumnReferenceExpression>();
        col.ColumnName.ShouldBe("Status");
    }

    [Fact]
    public void Parse_SelectWithHaving_ParsesHavingClause()
    {
        var statement = (SqlQueryStatement)_parser.Parse(
            "SELECT Status FROM Users GROUP BY Status HAVING COUNT(*) > 5;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.Having.ShouldNotBeNull();
        var binary = select.Having.ShouldBeOfType<SqlBinaryExpression>();
        binary.Operator.ShouldBe(SqlBinaryOperator.GreaterThan);
    }

    [Fact]
    public void Parse_SelectWithOrderBy_ParsesOrderByClause()
    {
        var statement = (SqlQueryStatement)_parser.Parse(
            "SELECT * FROM Users ORDER BY Name DESC;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.OrderBy.Count.ShouldBe(1);
        select.OrderBy[0].IsDescending.ShouldBeTrue();
        var col = select.OrderBy[0].Expression.ShouldBeOfType<SqlColumnReferenceExpression>();
        col.ColumnName.ShouldBe("Name");
    }

    [Fact]
    public void Parse_SelectWithLimitOffset_ParsesLimitAndOffset()
    {
        var statement = (SqlQueryStatement)_parser.Parse(
            "SELECT * FROM Users LIMIT 10 OFFSET 20;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.Limit.ShouldNotBeNull();
        var limit = select.Limit.ShouldBeOfType<SqlLiteralExpression>();
        limit.Value.ShouldBe("10");

        select.Offset.ShouldNotBeNull();
        var offset = select.Offset.ShouldBeOfType<SqlLiteralExpression>();
        offset.Value.ShouldBe("20");
    }

    [Fact]
    public void Parse_SelectWithSubqueryInWhere_ParsesSubquery()
    {
        var statement = (SqlQueryStatement)_parser.Parse(
            "SELECT * FROM Users WHERE Id IN (SELECT UserId FROM Orders);");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.Where.ShouldBeOfType<SqlInExpression>();
        var inExpr = (SqlInExpression)select.Where!;
        inExpr.Subquery.ShouldNotBeNull();
        inExpr.Values.ShouldBeNull();
    }

    [Fact]
    public void Parse_SelectCountStar_ParsesFunctionCall()
    {
        var statement = (SqlQueryStatement)_parser.Parse("SELECT COUNT(*) FROM Users;");
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        select.Columns.Count.ShouldBe(1);
        var func = select.Columns[0].Expression.ShouldBeOfType<SqlFunctionCallExpression>();
        func.FunctionName.ShouldBe("COUNT");
        func.Arguments.Count.ShouldBe(1);
        func.Arguments[0].ShouldBeOfType<SqlStarExpression>();
    }
}
