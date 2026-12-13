using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlConstraintTimingParserTests
{
    public static IEnumerable<object[]> Declarations()
    {
        (string Clause, bool Deferrable, bool Deferred)[] options =
        [
            ("", false, false), ("NOT DEFERRABLE", false, false), ("INITIALLY IMMEDIATE", false, false),
            ("NOT DEFERRABLE INITIALLY IMMEDIATE", false, false), ("DEFERRABLE", true, false),
            ("DEFERRABLE INITIALLY IMMEDIATE", true, false), ("DEFERRABLE INITIALLY DEFERRED", true, true),
        ];
        foreach (var option in options)
        {
            string reference = $"REFERENCES p (id) ON DELETE CASCADE ON UPDATE SET NULL {option.Clause}";
            yield return [$"CREATE TABLE c (pid INT CONSTRAINT fk {reference});", option.Deferrable, option.Deferred];
            yield return [$"CREATE TABLE c (pid INT, CONSTRAINT fk FOREIGN KEY (pid) {reference});", option.Deferrable, option.Deferred];
            yield return [$"ALTER TABLE c ADD CONSTRAINT fk FOREIGN KEY (pid) {reference};", option.Deferrable, option.Deferred];
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Foreign key timing survives canonical rendering in column, table and ALTER declarations")]
    [MemberData(nameof(Declarations))]
    public void Render_ForeignKeyTiming_ShouldRoundTrip(string sql, bool deferrable, bool deferred)
    {
        var first = ReadConstraint(sql);

        string canonical = SqlExpressionRenderer.Render(first);
        var second = ReadConstraint("ALTER TABLE c ADD " + canonical + ";");

        first.IsDeferrable.ShouldBe(deferrable);
        first.InitiallyDeferred.ShouldBe(deferred);
        second.IsDeferrable.ShouldBe(deferrable);
        second.InitiallyDeferred.ShouldBe(deferred);
        SqlExpressionRenderer.Render(second).ShouldBe(canonical);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - NOT NULL remains a separate column constraint after foreign key timing")]
    [InlineData("", false, false)]
    [InlineData("NOT /* timing */ DEFERRABLE", false, false)]
    [InlineData("DEFERRABLE INITIALLY DEFERRED", true, true)]
    public void Parse_ForeignKeyFollowedByNotNull_ShouldKeepBothConstraints(string timing, bool deferrable, bool deferred)
    {
        var statement = Parse($"CREATE TABLE c(pid INT REFERENCES p(id) {timing} NOT /* column */ NULL);");

        statement.Diagnostics.ShouldBeEmpty();
        var table = statement.SqlExpression.ShouldBeOfType<SqlCreateTableExpression>();
        table.Columns.Single().IsNullable.ShouldBeFalse();
        table.Constraints.Single().IsDeferrable.ShouldBe(deferrable);
        table.Constraints.Single().InitiallyDeferred.ShouldBe(deferred);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Invalid constraint timing fails at its source clause")]
    [InlineData("CREATE TABLE c (i INT REFERENCES p(id) INITIALLY DEFERRED);", "CS00003")]
    [InlineData("CREATE TABLE c (i INT, FOREIGN KEY(i) REFERENCES p(id) NOT DEFERRABLE INITIALLY DEFERRED);", "CS00003")]
    [InlineData("ALTER TABLE c ADD FOREIGN KEY(i) REFERENCES p(id) DEFERRABLE INITIALLY;", "CS00003")]
    [InlineData("CREATE TABLE c (i INT REFERENCES p(id) DEFERRABLE DEFERRABLE);", "CS00003")]
    [InlineData("CREATE TABLE c (i INT REFERENCES p(id) INITIALLY IMMEDIATE INITIALLY DEFERRED);", "CS00003")]
    [InlineData("CREATE TABLE c (i INT CHECK(i > 0) DEFERRABLE);", "CS00003")]
    [InlineData("CREATE TABLE c (i INT NOT NULL DEFERRABLE);", "CS00003")]
    [InlineData("CREATE TABLE c (i INT, CHECK(i > 0) DEFERRABLE);", "CK00001")]
    [InlineData("CREATE TABLE c (i INT UNIQUE DEFERRABLE);", "CK00001")]
    [InlineData("CREATE TABLE c (i INT, PRIMARY KEY(i) DEFERRABLE);", "CK00001")]
    public void Parse_InvalidConstraintTiming_ShouldReportDiagnostic(string sql, string code)
    {
        var diagnostic = Parse(sql).Diagnostics.First();

        diagnostic.Code.ShouldBe(code);
        diagnostic.Start.ShouldNotBeNull();
        diagnostic.End.ShouldNotBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - SET CONSTRAINTS preserves ALL and schema-qualified or quoted names")]
    [InlineData("SET CONSTRAINTS ALL IMMEDIATE;", false, 0)]
    [InlineData("SET CONSTRAINTS deferred DEFERRED;", true, 1)]
    [InlineData("SET CONSTRAINTS \"ALL\", \"my.schema\".\"foreign.key\", app.immediate DEFERRED;", true, 3)]
    public void Render_SetConstraints_ShouldRoundTrip(string sql, bool deferred, int names)
    {
        var statement = Parse(sql);
        statement.Diagnostics.ShouldBeEmpty();
        var first = statement.SqlExpression.ShouldBeOfType<SqlTransactionExpression>();

        var rendered = SqlExpressionRenderer.Render(first);
        var parsed = Parse(rendered + ";");
        var second = parsed.SqlExpression.ShouldBeOfType<SqlTransactionExpression>();

        parsed.Diagnostics.ShouldBeEmpty();
        first.ConstraintNames.Count.ShouldBe(names);
        first.DeferConstraints.ShouldBe(deferred);
        second.CommandType.ShouldBe(SqlQueryCommandType.SetConstraints);
        second.DeferConstraints.ShouldBe(deferred);
        second.ConstraintNames.ShouldBe(first.ConstraintNames);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - SET CONSTRAINTS requires a complete name list and timing")]
    [InlineData("ALL")]
    [InlineData("ALL, fk DEFERRED")]
    [InlineData("fk, ALL DEFERRED")]
    [InlineData("fk, IMMEDIATE")]
    [InlineData("fk., other DEFERRED")]
    [InlineData("\"\".fk DEFERRED")]
    [InlineData("app.\"\" DEFERRED")]
    [InlineData("fk BAD")]
    [InlineData("fk DEFERRED trailing")]
    public void Parse_MalformedSetConstraints_ShouldReportSyntax(string selection)
    {
        Parse($"SET CONSTRAINTS {selection};").Diagnostics.ShouldContain(error => error.Code == "CS00003");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Constraint timing words retain identifier roles")]
    [InlineData("deferrable")]
    [InlineData("deferred")]
    [InlineData("initially")]
    [InlineData("immediate")]
    [InlineData("constraints")]
    public void Parse_ContextualWord_ShouldRemainAnIdentifier(string word)
    {
        Parse($"CREATE TABLE {word} ({word} INT);").Diagnostics.ShouldBeEmpty();
        Parse($"SELECT {word} FROM {word};").Diagnostics.ShouldBeEmpty();
        Parse($"CREATE TABLE c (pid INT CONSTRAINT {word} REFERENCES p(id) NOT NULL);").Diagnostics.ShouldBeEmpty();
    }

    private static SqlQueryStatement Parse(string sql) => (SqlQueryStatement)new SqlQueryParser().Parse(sql);

    private static SqlConstraintDefinition ReadConstraint(string sql)
    {
        var statement = Parse(sql);
        statement.Diagnostics.ShouldBeEmpty();
        return statement.SqlExpression is SqlCreateTableExpression create ? create.Constraints.Single() :
            statement.SqlExpression.ShouldBeOfType<SqlAlterTableExpression>().Action.ShouldBeOfType<SqlAlterAddConstraintAction>().Constraint;
    }
}
