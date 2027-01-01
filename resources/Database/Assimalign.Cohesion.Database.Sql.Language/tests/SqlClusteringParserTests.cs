using System;
using System.Linq;

using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlClusteringParserTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Clustering words survive every key declaration and remain names")]
    [InlineData(" CLUSTERED", true)]
    [InlineData(" NONCLUSTERED", false)]
    [InlineData("", null)]
    public void Render_KeyDeclaration_ShouldPreserveWord(string word, bool? clustered)
    {
        var parser = new SqlQueryParser();
        foreach (string kind in new[] { "PRIMARY KEY", "UNIQUE" })
        {
            string key = kind + word;
            foreach (string sql in new[]
            {
                $"CREATE TABLE clustered (nonclustered INT {key})",
                $"CREATE TABLE clustered (nonclustered INT, {key} (nonclustered))",
                $"ALTER TABLE clustered ADD {key} (nonclustered)",
                $"ALTER TABLE clustered ADD COLUMN nonclustered INT {key}",
            })
            {
                var parsed = parser.Parse(sql + ";").ShouldBeOfType<SqlQueryStatement>();
                parsed.Diagnostics.ShouldBeEmpty();
                var constraint = parsed.SqlExpression switch
                {
                    SqlCreateTableExpression create => create.Constraints.Single(),
                    SqlAlterTableExpression { Action: SqlAlterAddColumnAction add } => add.Column.Constraints.Single(),
                    SqlAlterTableExpression { Action: SqlAlterAddConstraintAction add } => add.Constraint,
                    _ => throw new InvalidOperationException(sql),
                };
                constraint.IsClustered.ShouldBe(clustered);
                if (parsed.SqlExpression is SqlAlterTableExpression alter)
                {
                    string rendered = SqlExpressionRenderer.Render(alter);
                    rendered.ShouldContain(key);
                    if (clustered is null) { rendered.ToUpperInvariant().ShouldNotContain(key + " CLUSTERED"); }
                }
                SqlExpressionRenderer.Render(constraint).ShouldBe(key + " (nonclustered)");
            }
        }
        foreach (string unique in new[] { "", " UNIQUE" })
        {
            string sql = $"CREATE{unique}{word} INDEX clustered ON nonclustered (clustered DESC NULLS FIRST)";
            var parsed = parser.Parse(sql + ";").ShouldBeOfType<SqlQueryStatement>();
            parsed.Diagnostics.ShouldBeEmpty();
            var index = parsed.SqlExpression.ShouldBeOfType<SqlCreateIndexExpression>();
            index.IsClustered.ShouldBe(clustered);
            index.DropExisting.ShouldBeNull();
            SqlExpressionRenderer.Render(index).ShouldBe(sql);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Render the explicit trailing DROP_EXISTING option")]
    [InlineData("ON", true)]
    [InlineData("OFF", false)]
    public void Render_IndexReplacement_ShouldPreserveOption(string option, bool enabled)
    {
        string sql = "CREATE UNIQUE NONCLUSTERED INDEX ix ON t (k DESC) INCLUDE (a) WHERE k > 0" +
            $" WITH (DROP_EXISTING = {option})";
        var parsed = new SqlQueryParser().Parse(sql + ";").ShouldBeOfType<SqlQueryStatement>();
        parsed.Diagnostics.ShouldBeEmpty();
        var index = parsed.SqlExpression.ShouldBeOfType<SqlCreateIndexExpression>();
        index.DropExisting.ShouldBe(enabled);
        SqlExpressionRenderer.Render(index).ShouldBe(sql);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Parse points at the offending index option")]
    [InlineData("ix ON t(k) WITH (other = ON)", "other")]
    [InlineData("ix ON t(k) WITH (DROP_EXISTING = )", ")")]
    [InlineData("ix ON t(k) WITH (DROP_EXISTING ON)", "ON)")]
    [InlineData("ix ON t(k) WITH (DROP_EXISTING = TRUE)", "TRUE")]
    [InlineData("IF NOT EXISTS ix ON t(k) WITH (DROP_EXISTING = OFF)", "WITH")]
    [InlineData("ix ON t USING FULLTEXT(k) WITH (DROP_EXISTING = ON)", "DROP_EXISTING")]
    [InlineData("ix ON t USING SPATIAL(k) WITH (DROP_EXISTING = OFF)", "DROP_EXISTING")]
    public void Parse_InvalidReplacement_ShouldReportPosition(string tail, string token)
    {
        string sql = "CREATE INDEX " + tail + ";";
        var parsed = new SqlQueryParser().Parse(sql).ShouldBeOfType<SqlQueryStatement>();
        var error = parsed.Diagnostics.First(item => item.Severity == DiagnosticSeverity.Error);
        error.Code.ShouldBe("CS00003");
        error.Start.ShouldBe(sql.LastIndexOf(token, StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Clustered indexes reject incompatible clauses at their first word")]
    [InlineData("(k) INCLUDE(v)", "INCLUDE")]
    [InlineData("(k) WHERE k>0", "WHERE")]
    [InlineData("USING FULLTEXT(k)", "USING")]
    [InlineData("USING SPATIAL(k)", "USING")]
    public void Parse_IncompatibleOption_ShouldPointAtClause(string end, string word)
    {
        string sql = "CREATE CLUSTERED INDEX ix ON t " + end + ";";
        var parsed = new SqlQueryParser().Parse(sql).ShouldBeOfType<SqlQueryStatement>();
        var error = parsed.Diagnostics.First(item => item.Severity == DiagnosticSeverity.Error);
        error.Code.ShouldBe("CS00003");
        error.Start.ShouldBe(sql.IndexOf(word, StringComparison.Ordinal));
    }
}
