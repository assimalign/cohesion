using System.Linq;

using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlDerivedTableParserTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Derived tables: FROM comma and JOIN retain typed query nodes")]
    [InlineData("SELECT d.id FROM (SELECT id FROM t) AS d;")]
    [InlineData("SELECT * FROM t, (SELECT id FROM u) d;")]
    [InlineData("SELECT * FROM t JOIN (SELECT id FROM u) d ON t.id = d.id;")]
    [InlineData("SELECT * FROM (SELECT id FROM t) d (renamed);")]
    [InlineData("SELECT * FROM (SELECT * FROM (SELECT id FROM t) nested) d;")]
    public void Parse_DerivedRelation_ShouldRoundTrip(string sql)
    {
        // Arrange / Act
        var statement = (SqlQueryStatement)new SqlQueryParser().Parse(sql);
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        // Assert
        statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        var relations = select.From.SelectMany(item => new[] { item.Table }.Concat(item.Joins.Select(join => join.Table)));
        relations.OfType<SqlDerivedTableReference>().ShouldContain(relation => relation.Alias == "d");
        var rendered = SqlExpressionRenderer.Render(select);
        var reparsed = (SqlQueryStatement)new SqlQueryParser().Parse(rendered);
        reparsed.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        SqlExpressionRenderer.Render(reparsed.SqlExpression.ShouldBeOfType<SqlSelectExpression>()).ShouldBe(rendered);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - LATERAL retains the body, alias and source grouping in canonical SQL")]
    [InlineData("SELECT d.v FROM LATERAL (SELECT 1) d(v)")]
    [InlineData("SELECT d.v FROM a, lateral (SELECT a.v) d(v)")]
    [InlineData("SELECT d.v FROM a JOIN LATERAL (SELECT a.v) d(v) ON d.v = a.v")]
    [InlineData("SELECT d.v FROM a LEFT OUTER JOIN LATERAL ((SELECT a.v) UNION ALL SELECT 2) d(v) ON TRUE")]
    [InlineData("SELECT d.v FROM a CROSS JOIN LATERAL ((VALUES (a.v), (NULL))) d(v)")]
    [InlineData("SELECT g.v FROM p, (a CROSS JOIN LATERAL (SELECT p.id) d(v)) g", "(a CROSS JOIN LATERAL (SELECT p.id) AS d (v)) AS g")]
    public void Parse_LateralRelation_ShouldKeepCanonicalShape(string sql, string expected = "LATERAL (")
    {
        // Arrange / Act
        var statement = (SqlQueryStatement)new SqlQueryParser().Parse(sql);
        statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        var select = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();
        string canonical = SqlExpressionRenderer.Render(select);
        var reopened = (SqlQueryStatement)new SqlQueryParser().Parse(canonical);

        // Assert
        canonical.ShouldContain(expected, Case.Sensitive);
        reopened.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        SqlTreeDump.Dump(reopened.SqlExpression.ShouldBeOfType<SqlSelectExpression>()).ShouldBe(SqlTreeDump.Dump(select));
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - LATERAL rejects table names and unparenthesized queries")]
    [InlineData("SELECT * FROM LATERAL a")]
    [InlineData("SELECT * FROM LATERAL SELECT 1")]
    [InlineData("SELECT * FROM LATERAL 1")]
    [InlineData("SELECT * FROM LATERAL (a CROSS JOIN b) d")]
    public void Parse_LateralNonQuery_ShouldLocateKeyword(string sql)
    {
        // Arrange / Act
        var parsed = new SqlQueryParser().Parse(sql);
        var error = parsed.Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error).ShouldHaveSingleItem();

        // Assert
        error.Code.ShouldBe("CS00013");
        error.Message.ShouldBe("LATERAL requires a parenthesized query.");
        sql[error.Start!.Value..error.End!.Value].ShouldBe("LATERAL");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - LATERAL remains an identifier outside a relation prefix")]
    [InlineData("CREATE TABLE lateral (lateral INT);")]
    [InlineData("INSERT INTO lateral(lateral) VALUES (1);")]
    [InlineData("UPDATE lateral SET lateral=2 WHERE lateral=1;")]
    [InlineData("DELETE FROM lateral WHERE lateral=2;")]
    [InlineData("WITH lateral AS (SELECT 1 AS lateral) SELECT lateral FROM lateral;")]
    public void Parse_LateralIdentifier_ShouldAcceptNamedObject(string sql)
    {
        // Arrange / Act
        var statement = new SqlQueryParser().Parse(sql);

        // Assert
        statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - DML subqueries: WHERE accepts SELECT bodies")]
    [InlineData("UPDATE t SET id = 2 WHERE EXISTS (SELECT id FROM u);")]
    [InlineData("DELETE FROM t WHERE id IN (SELECT id FROM u);")]
    [InlineData("DELETE FROM t WHERE id > (SELECT AVG(id) FROM t);")]
    public void Parse_DmlPredicate_ShouldAcceptSubqueries(string sql)
    {
        // Arrange / Act
        var statement = new SqlQueryParser().Parse(sql);

        // Assert
        statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Derived tables: missing aliases and malformed column lists fail")]
    [InlineData("SELECT * FROM (SELECT id FROM t);")]
    [InlineData("SELECT * FROM (SELECT id FROM t) AS;")]
    [InlineData("SELECT * FROM (SELECT id FROM t) d ();")]
    [InlineData("SELECT * FROM (SELECT id FROM t) d (id,);")]
    public void Parse_InvalidDerivedRelation_ShouldReportSyntaxError(string sql)
    {
        // Arrange / Act
        var statement = new SqlQueryParser().Parse(sql);

        // Assert
        statement.Diagnostics.ShouldContain(d => d.Code == "CS00003");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Derived tables: mutation targets remain named relations")]
    public void Parse_DerivedInsertTarget_ShouldReportCapabilityError()
    {
        // Arrange / Act
        var statement = new SqlQueryParser().Parse("INSERT INTO (SELECT id FROM t) d VALUES (1);");

        // Assert
        statement.Diagnostics.ShouldContain(d => d.Code == "CK00001");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Derived tables: reference classification waits for catalog binding")]
    [InlineData("SELECT * FROM t, (SELECT t.id FROM u) d;", "t.id")]
    [InlineData("SELECT * FROM t, (SELECT dbo.t.id FROM u) d;", "dbo.t.id")]
    [InlineData("SELECT * FROM t, (SELECT \"t\" . \"id\" FROM u) d;", "\"t\" . \"id\"")]
    [InlineData("SELECT * FROM (SELECT bogus.id FROM t) d;", "bogus.id")]
    [InlineData("SELECT * FROM (SELECT t.id FROM t hidden) d;", "t.id")]
    public void Parse_DerivedReference_ShouldPreserveSpanForBinding(string sql, string reference)
    {
        // Arrange / Act
        var statement = new SqlQueryParser().Parse(sql);

        // Assert
        statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        var query = ((SqlQueryStatement)statement).SqlExpression.ShouldBeOfType<SqlSelectExpression>();
        var derived = query.From.Select(item => item.Table).OfType<SqlDerivedTableReference>().Single();
        var column = derived.Query.ShouldBeOfType<SqlSelectExpression>().Columns[0].Expression.ShouldBeOfType<SqlColumnReferenceExpression>();
        sql[column.Location!.Start..column.Location.End].ShouldBe(reference);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Derived tables: bodies count toward the 32-level query limit")]
    [InlineData(32, false)]
    [InlineData(33, true)]
    [InlineData(32, false, "LATERAL ")]
    [InlineData(33, true, "LATERAL ")]
    public void Parse_NestedDerivedTables_ShouldEnforceDepth(int depth, bool rejected, string prefix = "")
    {
        // Arrange
        string sql = "SELECT id FROM t";
        for (int i = 0; i < depth; i++) { sql = $"SELECT * FROM {prefix}({sql}) d"; }

        // Act
        var statement = new SqlQueryParser().Parse(sql);

        // Assert
        statement.Diagnostics.Any(d => d.Code == "CK00001" && d.Message!.Contains("limit of 32 levels")).ShouldBe(rejected);
    }
}
