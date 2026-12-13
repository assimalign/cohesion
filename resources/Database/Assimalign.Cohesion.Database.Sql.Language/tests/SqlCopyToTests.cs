using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlCopyToTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - COPY: supported options round trip with their defaults")]
    [InlineData("COPY t TO STDOUT;")]
    [InlineData("COPY s.t (b,a) TO STDOUT (FORMAT csv, HEADER, FORCE_QUOTE (a));")]
    [InlineData("COPY t TO STDOUT WITH (FORMAT 'csv', DELIMITER '|', NULL 'nil', QUOTE '~', ESCAPE '!', FORCE_QUOTE *, ENCODING 'UTF-8', HEADER false);")]
    [InlineData("COPY t TO STDOUT WITH (HEADER, FORMAT text);")]
    [InlineData("COPY t TO STDOUT WITH (FORMAT \"csv\", DELIMITER 1, NULL missing, ENCODING UTF8, QUOTE q, ESCAPE e);")]
    [InlineData("COPY t TO STDOUT WITH (FORMAT CSV, HEADER +01, NULL -2);")]
    [InlineData("COPY t TO STDOUT WITH (FORMAT csv, HEADER ' +01 ', DELIMITER +1, NULL MiSsInG);")]
    [InlineData("COPY t TO STDOUT WITH (ENCODING 'UNICODE');")]
    [InlineData("COPY t TO STDOUT WITH (ENCODING 'uTf_8');")]
    [InlineData("COPY \"odd table\" (\"a quote\") TO STDOUT (FORMAT csv, QUOTE '''', ESCAPE '''', HEADER 'on');")]
    public void Parse_Options_ShouldRoundTrip(string sql)
    {
        // Arrange / Act
        var parsed = (SqlQueryStatement)new SqlQueryParser().Parse(sql);
        // Assert
        parsed.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        var copy = parsed.SqlExpression.ShouldBeOfType<SqlCopyToExpression>();
        string rendered = SqlExpressionRenderer.Render(copy);
        var reparsed = (SqlQueryStatement)new SqlQueryParser().Parse(rendered);
        reparsed.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        SqlExpressionRenderer.Render(reparsed.SqlExpression.ShouldBeOfType<SqlCopyToExpression>()).ShouldBe(rendered);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - COPY: defaults match PostgreSQL text and CSV")]
    public void Parse_Defaults_ShouldResolveTextAndCsv()
    {
        // Arrange / Act
        var text = ((SqlQueryStatement)new SqlQueryParser().Parse("COPY t TO STDOUT")).SqlExpression.ShouldBeOfType<SqlCopyToExpression>().Options;
        var csv = ((SqlQueryStatement)new SqlQueryParser().Parse("COPY t TO STDOUT (FORMAT csv)")).SqlExpression.ShouldBeOfType<SqlCopyToExpression>().Options;
        // Assert
        text.Delimiter.ShouldBe('\t'); text.NullString.ShouldBe("\\N"); text.Header.ShouldBeFalse();
        csv.Delimiter.ShouldBe(','); csv.NullString.ShouldBe(""); csv.Quote.ShouldBe('"'); csv.Escape.ShouldBe('"');
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - COPY: the source retains the ordinary query tree and round trips")]
    [InlineData("SELECT * FROM t")]
    [InlineData("SELECT @name AS label, $1 AS id")]
    [InlineData("(SELECT 2 AS n UNION ALL SELECT 1) ORDER BY n LIMIT (SELECT 1)")]
    [InlineData("WITH over AS (SELECT 1 AS n) SELECT n FROM over")]
    [InlineData("WITH RECURSIVE q(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM q WHERE n<3) SELECT n FROM q ORDER BY n")]
    [InlineData("SELECT 'INTO' AS \"into\", (SELECT 3) AS \"COPY\"")]
    public void Parse_QuerySource_ShouldRetainOrdinaryQuery(string sql)
    {
        // Arrange
        var parser = new SqlQueryParser();
        var select = (SqlQueryStatement)parser.Parse(sql);
        select.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        string canonical = SqlExpressionRenderer.Render((SqlQueryBodyExpression)select.SqlExpression);

        // Act
        var statement = (SqlQueryStatement)parser.Parse("COPY /* source */ (" + sql + ") TO STDOUT WITH (FORMAT csv, HEADER, FORCE_QUOTE *)");

        // Assert
        statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        var copy = statement.SqlExpression.ShouldBeOfType<SqlCopyToExpression>();
        copy.Table.ShouldBeNull();
        copy.Columns.ShouldBeEmpty();
        SqlExpressionRenderer.Render(copy.Query.ShouldNotBeNull()).ShouldBe(canonical);
        string rendered = SqlExpressionRenderer.Render(copy);
        var reparsed = (SqlQueryStatement)parser.Parse(rendered);
        reparsed.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        SqlExpressionRenderer.Render(reparsed.SqlExpression.ShouldBeOfType<SqlCopyToExpression>()).ShouldBe(rendered);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - COPY: refused query sources report their code before execution")]
    [InlineData("COPY (SELECT 1 INTO export_table) TO STDOUT", "CS01077", "COPY (SELECT INTO) is not supported")]
    [InlineData("COPY ((SELECT 1 INTO export_table)) TO STDOUT", "CS01077", "COPY (SELECT INTO) is not supported")]
    [InlineData("COPY (WITH q AS (SELECT 1 AS n) SELECT n INTO target FROM q) TO STDOUT", "CS01077", "COPY (SELECT INTO) is not supported")]
    [InlineData("COPY (NOTIFY channel) TO STDOUT", "CS01078", "COPY query must not be a utility command")]
    [InlineData("COPY (CREATE TABLE t (id INT)) TO STDOUT", "CS01078", "COPY query must not be a utility command")]
    [InlineData("COPY (INSERT INTO t VALUES (1) RETURNING id) TO STDOUT", "CK00001", null)]
    [InlineData("COPY (UPDATE t SET id=2 RETURNING id) TO STDOUT", "CK00001", null)]
    [InlineData("COPY (WITH q AS (SELECT 1) DELETE FROM t RETURNING id) TO STDOUT", "CK00001", null)]
    [InlineData("COPY (WITH d AS (DELETE FROM t RETURNING id) SELECT id FROM d) TO STDOUT", "CK00001", null)]
    [InlineData("COPY (VALUES (1), (2)) TO STDOUT", "CK00001", null)]
    [InlineData("COPY (SELECT id FROM t) (id) TO STDOUT", "CS00003", null)]
    [InlineData("COPY (SELECT id FROM t) FROM STDIN", "CK00001", null)]
    public void Parse_RefusedQuery_ShouldReportCode(string sql, string code, string? message)
    {
        // Arrange / Act
        var statement = new SqlQueryParser().Parse(sql);

        // Assert
        var error = statement.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldHaveSingleItem();
        error.Code.ShouldBe(code);
        if (message is not null) { error.Message.ShouldBe(message); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - COPY: malformed or incompatible options refuse with codes")]
    [InlineData("WITH ()", "CS00003")]
    [InlineData("WITH (FORMAT)", "CS00003")]
    [InlineData("WITH (FORMAT xml)", "CS01070")]
    [InlineData("WITH (FORMAT 'CSV')", "CS01070")]
    [InlineData("WITH (\"FORMAT\" csv)", "CS01070")]
    [InlineData("WITH (FORMAT csv, FORMAT text)", "CS01070")]
    [InlineData("WITH (DELIMITER '')", "CS01070")]
    [InlineData("WITH (DELIMITER 'xx')", "CS01070")]
    [InlineData("WITH (DELIMITER 'é')", "CS01070")]
    [InlineData("WITH (DELIMITER 'a')", "CS01070")]
    [InlineData("WITH (DELIMITER '\\')", "CS01070")]
    [InlineData("WITH (DELIMITER '1')", "CS01070")]
    [InlineData("WITH (NULL 'a\tb')", "CS01070")]
    [InlineData("WITH (NULL 'a\nb')", "CS01070")]
    [InlineData("WITH (QUOTE '~')", "CS01070")]
    [InlineData("WITH (ESCAPE '~')", "CS01070")]
    [InlineData("WITH (FORCE_QUOTE *)", "CS01070")]
    [InlineData("WITH (FORMAT csv, DELIMITER '~', QUOTE '~')", "CS01070")]
    [InlineData("WITH (FORMAT csv, NULL 'a\"b')", "CS01070")]
    [InlineData("WITH (FORMAT csv, QUOTE '')", "CS01070")]
    [InlineData("WITH (FORMAT csv, ESCAPE 'xx')", "CS01070")]
    [InlineData("WITH (ENCODING 'LATIN1')", "CS01070")]
    [InlineData("WITH (HEADER MATCH)", "CS01070")]
    [InlineData("WITH (HEADER 2)", "CS01070")]
    [InlineData("WITH (FORMAT csv, FORCE_QUOTE ())", "CS00003")]
    [InlineData("WITH (FORMAT csv,)", "CS00003")]
    [InlineData("CSV HEADER", "CS00003")]
    [InlineData("WITH (FREEZE)", "CS01070")]
    public void Parse_InvalidOptions_ShouldRefuse(string options, string code)
    {
        // Arrange / Act
        var parsed = new SqlQueryParser().Parse("COPY t TO STDOUT " + options);
        // Assert
        parsed.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldContain(d => d.Code == code);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - COPY: unsupported directions and destinations are explicit")]
    [InlineData("COPY t TO 'server.txt'")]
    [InlineData("COPY t TO PROGRAM 'cat'")]
    [InlineData("COPY t TO STDOUT (FORMAT binary)")]
    [InlineData("COPY (SELECT * FROM t) TO STDOUT (FORMAT binary)")]
    [InlineData("COPY t FROM STDIN")]
    public void Parse_UnsupportedSurface_ShouldRefuse(string sql)
    {
        // Arrange / Act
        var parsed = new SqlQueryParser().Parse(sql);
        // Assert
        parsed.Diagnostics.ShouldContain(d => d.Code == "CK00001" && d.Severity == DiagnosticSeverity.Error);
    }
}
