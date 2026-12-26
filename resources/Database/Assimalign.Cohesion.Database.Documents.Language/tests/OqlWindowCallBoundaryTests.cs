using System;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Language.Tests;

public sealed class OqlWindowCallBoundaryTests
{
    [Theory(DisplayName = "Cohesion Test [OQL] - Call arguments named over preserve paths and reserved-name fields (#1805)")]
    [InlineData("SELECT MAX(over.rank) AS best FROM c UNNEST COALESCE(c.items, []) over")]
    [InlineData("SELECT COALESCE(over, c.rank) AS v FROM c UNNEST COALESCE(c.a, []) over")]
    [InlineData("SELECT ABS(over.rank) AS v, ROW_NUMBER() OVER (ORDER BY c.k) AS n FROM c UNNEST c.items AS over")]
    [InlineData("SELECT COALESCE(over, first_value) AS v FROM c UNNEST COALESCE(c.a, []) over")]
    public void Parse_CallArgumentName_ShouldPreserveExpression(string text)
    {
        // Arrange
        var parser = new OqlQueryParser();
        // Act
        var statement = parser.Parse(text);
        // Assert
        statement.Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Null modifier words inside calls retain the base syntax diagnostic (#1805)")]
    [InlineData("respect", "")]
    [InlineData("ignore", "")]
    [InlineData("respect", " UNNEST COALESCE(c.a, []) over")]
    [InlineData("ignore", " UNNEST COALESCE(c.a, []) over")]
    public void Parse_NullModifierArgument_ShouldKeepSyntaxDiagnostic(string word, string tail)
    {
        // Arrange
        string text = $"SELECT f({word} nulls) FROM c{tail}";
        var parser = new OqlQueryParser(true);
        // Act
        var diagnostic = parser.Parse(text).Diagnostics.ShouldHaveSingleItem();
        // Assert
        diagnostic.Code.ShouldBe("CD00002");
        diagnostic.Start.ShouldBe(text.IndexOf("nulls", StringComparison.Ordinal));
        diagnostic.Message.ShouldBe("Expected ')'.");
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Window words after the list of a clause name the word that stands there (#1857)")]
    [InlineData("INSERT INTO t (KEY, VALUE) VALUES ('1', {'a': 1}) ^RESPECT NULLS")]
    [InlineData("INSERT INTO t (KEY, VALUE) VALUES ('1', {'a': 1}) ^IGNORE NULLS")]
    [InlineData("INSERT INTO t (KEY, VALUE) VALUES ('1', {'a': 1}) ^OVER ()")]
    [InlineData("INSERT INTO t (KEY, VALUE) VALUES ('1', {'a': 1}) ^FROM FIRST OVER ()")]
    [InlineData("INSERT INTO t (KEY, VALUE) VALUES ('1', {'a': 1}) ^FROM LAST IGNORE NULLS")]
    [InlineData("UPSERT INTO t (KEY, VALUE) VALUES ('1', {'a': 1}) ^FROM LAST OVER w")]
    [InlineData("INSERT INTO t (KEY, VALUE) ^RESPECT NULLS")]
    [InlineData("INSERT INTO t (KEY, VALUE) ^OVER ()")]
    [InlineData("INSERT INTO t (KEY, VALUE) ^FROM LAST OVER ()")]
    [InlineData("INSERT INTO rank (KEY, VALUE) ^OVER 5")]
    [InlineData("SELECT * FROM t UNNEST (t.a) RESPECT ^NULLS")]
    [InlineData("SELECT * FROM t UNNEST (t.a) IGNORE ^NULLS")]
    [InlineData("SELECT * FROM t UNNEST (t.a) OVER ^()")]
    [InlineData("SELECT * FROM t UNNEST (t.a) ^FROM FIRST OVER ()")]
    [InlineData("SELECT * FROM t UNNEST (t.a) ^FROM LAST RESPECT NULLS")]
    [InlineData("MERGE INTO t USING (SELECT RAW t FROM t) RESPECT ^NULLS ON KEY 1 WHEN MATCHED THEN DELETE")]
    [InlineData("MERGE INTO t USING (SELECT RAW t FROM t) OVER ^() ON KEY 1 WHEN MATCHED THEN DELETE")]
    [InlineData("SELECT SUM(t.a) OVER () ^RESPECT NULLS FROM t")]
    [InlineData("SELECT SUM(t.a) OVER () ^OVER () FROM t")]
    [InlineData("SELECT ROW_NUMBER() OVER () ^OVER () FROM t")]
    [InlineData("SELECT a FROM t WHERE a IN (1, 2) ^FROM LAST OVER ()")]
    [InlineData("SELECT a FROM t GROUP BY (a) ^FROM LAST OVER ()")]
    [InlineData("CREATE INDEX i ON t (a) ^FROM LAST OVER ()")]
    [InlineData("CREATE INDEX i ON t (rank) ^OVER 5")]
    [InlineData("CREATE INDEX i ON rank (a) ^OVER ()")]
    [InlineData("CREATE INDEX i ON rank (a) ^FROM LAST OVER ()")]
    [InlineData("CREATE INDEX i ON rank (a) ^IGNORE NULLS OVER ()")]
    public void Parse_WindowWordAfterClauseList_ShouldLocateTheWord(string marked)
    {
        // Arrange
        int position = marked.IndexOf('^', StringComparison.Ordinal);
        string text = marked.Remove(position, 1);

        // Act
        var diagnostics = new OqlQueryParser().Parse(text).Diagnostics.ToArray();

        // Assert
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Code == "CD00002");
        diagnostics[0].Start.ShouldBe(position);
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - A built-in scalar function as a window has one code for each window word (#2257)")]
    [InlineData("SELECT ^LOWER(t.x) OVER () FROM t", "CD01052")]
    [InlineData("SELECT ^LOWER(t.x) OVER w FROM t WINDOW w AS ()", "CD01052")]
    [InlineData("SELECT LOWER(t.x) ^IGNORE NULLS OVER () FROM t", "CD01051")]
    [InlineData("SELECT LOWER(t.x) ^RESPECT NULLS OVER () FROM t", "CD01051")]
    [InlineData("SELECT LOWER(t.x) ^IGNORE NULLS FROM t", "CD01051")]
    [InlineData("SELECT LOWER(t.x) ^FROM FIRST OVER () FROM t", "CD01050")]
    [InlineData("SELECT LOWER(t.x) ^FROM LAST OVER () FROM t", "CD01050")]
    [InlineData("SELECT LOWER(t.x) ^FROM LAST IGNORE NULLS OVER () FROM t", "CD01050")]
    public void Parse_ScalarFunctionAsWindow_ShouldReportItsCode(string marked, string code)
    {
        // Arrange
        int position = marked.IndexOf('^', StringComparison.Ordinal);
        string text = marked.Remove(position, 1);

        // Act
        var diagnostic = new OqlQueryParser().Parse(text).Diagnostics.ShouldHaveSingleItem();

        // Assert
        diagnostic.Code.ShouldBe(code);
        diagnostic.Start.ShouldBe(position);
    }
}
