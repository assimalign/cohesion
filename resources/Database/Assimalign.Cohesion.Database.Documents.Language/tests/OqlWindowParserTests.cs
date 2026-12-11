using System;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Language.Tests;

public sealed class OqlWindowParserTests
{
    [Theory(DisplayName = "Cohesion Test [OQL] - Windows: contextual names preserve window-free implicit aliases")]
    [InlineData("CREATE INDEX ix ON FIRST_VALUE (a)")]
    [InlineData("INSERT INTO FIRST_VALUE (KEY,VALUE) VALUES ('k',{})")]
    [InlineData("INSERT INTO c AS FIRST_VALUE (KEY,VALUE) VALUES ('k',{})")]
    [InlineData("SELECT respect.a FROM c respect")]
    [InlineData("SELECT over FROM c GROUP BY LOWER(c.name) over")]
    [InlineData("SELECT window, g FROM c GROUP BY c.v window GROUP AS g")]
    [InlineData("SELECT window.v FROM c window")]
    [InlineData("SELECT window FROM c UNNEST c.values window")]
    [InlineData("SELECT window FROM c GROUP BY v window")]
    public void Parse_ContextualWindowAlias_ShouldPreserveExistingNames(string text)
    {
        // Arrange / Act / Assert
        Parse(text).Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Windows: ranking navigation and named copies retain their AST")]
    [InlineData("ROW_NUMBER() OVER ()")]
    [InlineData("RANK() OVER (PARTITION BY c.p ORDER BY c.o DESC NULLS FIRST)")]
    [InlineData("DENSE_RANK() OVER w")]
    [InlineData("PERCENT_RANK() OVER (w)")]
    [InlineData("CUME_DIST() OVER (base ORDER BY c.o)")]
    [InlineData("NTILE(7) OVER w")]
    [InlineData("LAG(c.v,0,NULL) OVER w")]
    [InlineData("LEAD(c.v,9223372036854775807,c.d) OVER w")]
    [InlineData("SUM(DISTINCT c.v) OVER (ORDER BY c.o ROWS BETWEEN +1 PRECEDING AND 9223372036854775807 FOLLOWING)")]
    [InlineData("COUNT(*) OVER (ORDER BY c.o ROWS BETWEEN 0 FOLLOWING AND 0 FOLLOWING)")]
    [InlineData("ARRAY_AGG(ALL c.v) OVER (ORDER BY c.o RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING)")]
    [InlineData("FIRST_VALUE(c.v) RESPECT NULLS OVER w")]
    [InlineData("LAST_VALUE(c.v) IGNORE NULLS OVER w")]
    [InlineData("NTH_VALUE(c.v,2) FROM LAST IGNORE NULLS OVER w")]
    [InlineData("NTH_VALUE(c.v,2) FROM FIRST RESPECT NULLS OVER w")]
    [InlineData("RATIO_TO_REPORT(c.v) OVER ()")]
    [InlineData("LAG(c.v) RESPECT NULLS OVER w")]
    [InlineData("LEAD(c.v) IGNORE NULLS OVER w")]
    [InlineData("\"first_value\"(c.v) OVER w")]
    [InlineData("\"last_value\"(c.v) OVER w")]
    [InlineData("\"nth_value\"(c.v,2) OVER w")]
    [InlineData("\"ratio_to_report\"(c.v) OVER w")]
    public void Parse_WindowCall_ShouldRetainSpecification(string call)
    {
        // Arrange / Act
        var statement = Parse("SELECT " + call + " AS n FROM c WINDOW base AS (PARTITION BY c.p), w AS (base ORDER BY c.o) ORDER BY n LIMIT 1");
        // Assert
        statement.Diagnostics.ShouldBeEmpty();
        var query = statement.OqlExpression.ShouldBeOfType<OqlSelectExpression>();
        query.Projections[0].Expression.ShouldBeOfType<OqlWindowExpression>();
        query.Windows.Count.ShouldBe(2);
        query.Windows[1].Specification.Reference.ShouldBe("base");
        query.Limit.ShouldNotBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Frame words preserve identifiers in paths, aliases, collections and bindings")]
    [InlineData("ROWS")] [InlineData("RANGE")] [InlineData("GROUPS")] [InlineData("EXCLUDE")]
    [InlineData("TIES")] [InlineData("NO")] [InlineData("OTHERS")]
    [InlineData("UNBOUNDED")] [InlineData("PRECEDING")] [InlineData("FOLLOWING")] [InlineData("CURRENT")] [InlineData("ROW")]
    [InlineData("RESPECT")] [InlineData("IGNORE")] [InlineData("FIRST_VALUE")] [InlineData("LAST_VALUE")]
    [InlineData("NTH_VALUE")] [InlineData("RATIO_TO_REPORT")]
    public void Parse_ContextualFrameWord_ShouldPreserveIdentifiers(string word)
    {
        // Arrange / Act / Assert
        Parse($"SELECT {word}.{word} AS {word} FROM {word} AS {word}").Diagnostics.ShouldBeEmpty();
        Parse($"SELECT ARRAY {word}.{word} FOR {word} IN c.a END FROM c").Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Reserved FIRST and LAST retain their existing property and projection alias positions")]
    [InlineData("FIRST")] [InlineData("LAST")]
    public void Parse_ReservedDirectionWord_ShouldPreservePropertyAndAlias(string word)
    {
        // Arrange / Act / Assert
        Parse($"SELECT c.{word} AS {word} FROM c").Diagnostics.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - GROUP remains valid in property and projection alias positions")]
    public void Parse_GroupKeyword_ShouldPreservePropertyAndAlias()
    {
        // Arrange / Act / Assert
        Parse("SELECT c.GROUP AS GROUP FROM c").Diagnostics.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - Window frame and modifier spans retain explicit syntax")]
    public void Parse_ModifiedFrame_ShouldLocateSyntaxNodes()
    {
        // Arrange
        const string text = "SELECT NTH_VALUE(x,1) FROM FIRST RESPECT NULLS OVER (ORDER BY k ROWS +2 PRECEDING) FROM c";
        // Act
        var parsed = Parse(text);
        parsed.Diagnostics.ShouldBeEmpty();
        var window = parsed.OqlExpression.ShouldBeOfType<OqlSelectExpression>().Projections[0].Expression.ShouldBeOfType<OqlWindowExpression>();
        var frame = window.Specification.ShouldNotBeNull().Frame.ShouldNotBeNull();
        // Assert
        frame.Between.ShouldBeFalse();
        frame.Start.Offset.ShouldBe(2);
        frame.Start.Kind.ShouldBe(OqlWindowBoundKind.Preceding);
        frame.End.Kind.ShouldBe(OqlWindowBoundKind.CurrentRow);
        frame.End.Location.ShouldBeNull();
        frame.ToString().ShouldBe("ROWS 2 PRECEDING");
        Slice(frame).ShouldBe("ROWS +2 PRECEDING");
        Slice(frame.Start).ShouldBe("+2 PRECEDING");
        Slice(window.Call).ShouldBe("NTH_VALUE(x,1)");
        Slice(window.From.ShouldNotBeNull()).ShouldBe("FROM FIRST");
        Slice(window.Nulls.ShouldNotBeNull()).ShouldBe("RESPECT NULLS");

        static string Slice(OqlExpression node) => text[node.Location!.Start..node.Location.End];
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - Frame constructors enforce boundary and unit domains")]
    public void Construct_InvalidFrame_ShouldRejectUnsupportedShapes()
    {
        // Arrange
        var current = new OqlWindowBound(OqlWindowBoundKind.CurrentRow);
        var preceding = new OqlWindowBound(OqlWindowBoundKind.Preceding, 1);
        var following = new OqlWindowBound(OqlWindowBoundKind.Following, long.MaxValue);
        // Act / Assert
        Should.Throw<ArgumentNullException>(() => new OqlWindowFrame(OqlWindowFrameUnit.Rows, null!, current));
        Should.Throw<ArgumentOutOfRangeException>(() => new OqlWindowBound((OqlWindowBoundKind)17));
        Should.Throw<ArgumentOutOfRangeException>(() => new OqlWindowFrame((OqlWindowFrameUnit)17, current, current));
        Should.Throw<ArgumentOutOfRangeException>(() => new OqlWindowBound(OqlWindowBoundKind.CurrentRow, 2));
        Should.Throw<ArgumentOutOfRangeException>(() => new OqlWindowBound(OqlWindowBoundKind.Preceding, -1));
        Should.Throw<ArgumentException>(() => new OqlWindowFrame(OqlWindowFrameUnit.Rows, following, preceding));
        Should.Throw<ArgumentException>(() => new OqlWindowFrame(OqlWindowFrameUnit.Rows, preceding, following, between: false));
        var fraction = new OqlWindowBound(OqlWindowBoundKind.Preceding, 1.5m);
        var large = new OqlWindowBound(OqlWindowBoundKind.Preceding, decimal.MaxValue);
        new OqlWindowFrame(OqlWindowFrameUnit.Range, fraction, current).Start.RangeOffset.ShouldBe(1.5m);
        Should.Throw<InvalidOperationException>(() => fraction.Offset);
        Should.Throw<InvalidOperationException>(() => large.Offset);
        Should.Throw<ArgumentException>(() => new OqlWindowFrame(OqlWindowFrameUnit.Rows, fraction, current));
        Should.Throw<ArgumentException>(() => new OqlWindowFrame(OqlWindowFrameUnit.Groups, large, current));
        Should.Throw<ArgumentOutOfRangeException>(() => new OqlWindowFrame(OqlWindowFrameUnit.Rows, preceding, current, false, null, (OqlWindowExclusion)17));
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Window frames retain numeric offsets and written exclusions")]
    [InlineData("RANGE +1.5000 PRECEDING", "RANGE 1.5 PRECEDING", OqlWindowFrameUnit.Range, null)]
    [InlineData("GROUPS CURRENT ROW", "GROUPS CURRENT ROW", OqlWindowFrameUnit.Groups, null)]
    [InlineData("RANGE BETWEEN CURRENT ROW AND 2 FOLLOWING", "RANGE BETWEEN CURRENT ROW AND 2 FOLLOWING", OqlWindowFrameUnit.Range, null)]
    [InlineData("ROWS CURRENT ROW EXCLUDE TIES", "ROWS CURRENT ROW EXCLUDE TIES", OqlWindowFrameUnit.Rows, OqlWindowExclusion.Ties)]
    [InlineData("GROUPS BETWEEN 0 PRECEDING AND 9223372036854775807 FOLLOWING EXCLUDE CURRENT ROW",
        "GROUPS BETWEEN 0 PRECEDING AND 9223372036854775807 FOLLOWING EXCLUDE CURRENT ROW", OqlWindowFrameUnit.Groups, OqlWindowExclusion.CurrentRow)]
    [InlineData("RANGE BETWEEN 0 PRECEDING AND +25e-1 FOLLOWING EXCLUDE NO OTHERS",
        "RANGE BETWEEN 0 PRECEDING AND 2.5 FOLLOWING EXCLUDE NO OTHERS", OqlWindowFrameUnit.Range, OqlWindowExclusion.NoOthers)]
    [InlineData("ROWS CURRENT ROW EXCLUDE GROUP", "ROWS CURRENT ROW EXCLUDE GROUP", OqlWindowFrameUnit.Rows, OqlWindowExclusion.Group)]
    [InlineData("RANGE 79228162514264337593543950335 PRECEDING", "RANGE 79228162514264337593543950335 PRECEDING", OqlWindowFrameUnit.Range, null)]
    [InlineData("RANGE 1e-28 PRECEDING", "RANGE 1E-28 PRECEDING", OqlWindowFrameUnit.Range, null)]
    public void Parse_ExplicitFrame_ShouldRetainUnitExtentAndExclusion(string syntax, string canonical, OqlWindowFrameUnit unit, OqlWindowExclusion? exclusion)
    {
        // Arrange
        string text = "SELECT SUM(x) OVER (ORDER BY x " + syntax + ") FROM c";
        // Act
        var parsed = Parse(text);
        // Assert
        parsed.Diagnostics.ShouldBeEmpty();
        var window = parsed.OqlExpression.ShouldBeOfType<OqlSelectExpression>().Projections[0].Expression.ShouldBeOfType<OqlWindowExpression>();
        var frame = window.Specification!.Frame.ShouldNotBeNull();
        frame.Unit.ShouldBe(unit);
        frame.Exclusion.ShouldBe(exclusion);
        frame.ToString().ShouldBe(canonical);
        text[frame.Location!.Start..frame.Location.End].ShouldBe(syntax);
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - A frame-word window name requires quotes in a parenthesized copy")]
    [InlineData("rows")] [InlineData("range")] [InlineData("groups")] [InlineData("exclude")] [InlineData("partition")]
    public void Parse_FrameWordWindowName_ShouldRequireQuotesInCopy(string name)
    {
        // Arrange
        string declaration = " FROM c WINDOW " + name + " AS (ORDER BY x)";
        // Act / Assert
        Parse("SELECT SUM(x) OVER " + name + declaration).Diagnostics.ShouldBeEmpty();
        Parse("SELECT SUM(x) OVER (\"" + name + "\" GROUPS CURRENT ROW EXCLUDE TIES)" + declaration).Diagnostics.ShouldBeEmpty();
        Parse("SELECT SUM(x) OVER (" + name + " GROUPS CURRENT ROW EXCLUDE TIES)" + declaration).Diagnostics.ShouldNotBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - Windows: function-name tokens remain valid named-window identifiers (#1805)")]
    public void Parse_FunctionNameWindow_ShouldPreserveIdentifierRules()
    {
        // Arrange / Act
        var statement = Parse("SELECT RANK() OVER rank FROM c WINDOW rank AS ()");
        // Assert
        statement.Diagnostics.ShouldBeEmpty();
        var query = statement.OqlExpression.ShouldBeOfType<OqlSelectExpression>();
        query.Windows.ShouldHaveSingleItem().Name.ShouldBe("rank");
        query.Projections[0].Expression.ShouldBeOfType<OqlWindowExpression>().Name.ShouldBe("rank");
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Windows: illegal positions and deferred forms have one located refusal")]
    [InlineData("SELECT x FROM c WHERE ROW_NUMBER() OVER () = 1", "ROW_NUMBER", "CD01044")]
    [InlineData("SELECT x FROM c GROUP BY RANK() OVER ()", "RANK", "CD01044")]
    [InlineData("SELECT COUNT(*) FROM c HAVING RANK() OVER () = 1", "RANK", "CD01044")]
    [InlineData("SELECT SUM(ROW_NUMBER() OVER ()) FROM c", "ROW_NUMBER", "CD01044")]
    [InlineData("SELECT LAG(RANK() OVER ()) OVER () FROM c", "RANK", "CD01045")]
    [InlineData("SELECT RANK() OVER (ORDER BY ROW_NUMBER() OVER ()) FROM c", "ROW_NUMBER", "CD01045")]
    [InlineData("SELECT ANY x IN [1] SATISFIES RANK() OVER () END FROM c", "RANK", "CD01044")]
    [InlineData("UPDATE c SET x = ROW_NUMBER() OVER ()", "ROW_NUMBER", "CD01044")]
    [InlineData("DELETE FROM c RETURNING RANK() OVER ()", "RANK", "CD01044")]
    [InlineData("MERGE INTO c USING s ON KEY s.k WHEN MATCHED THEN UPDATE SET x = RANK() OVER ()", "RANK", "CD01044")]
    [InlineData("SELECT nosuch(c.x) FROM c", "nosuch", "CD00008")]
    [InlineData("SELECT nosuch(c.x) OVER () FROM c", "nosuch", "CD00008")]
    [InlineData("SELECT SUMM(x) OVER (ORDER BY x) FROM c", "SUMM", "CD00008")]
    [InlineData("SELECT MEDIAN(x) OVER () FROM c", "MEDIAN", "CD00008")]
    [InlineData("SELECT COUNTN(x) OVER () FROM c", "COUNTN", "CD00008")]
    [InlineData("SELECT LOWER(c.x) OVER () FROM c", "LOWER", "CD01052")]
    [InlineData("SELECT META().id FROM c ORDER BY META() OVER ()", "META() OVER", "CD01052")]
    [InlineData("SELECT RANK() OVER (ORDER BY x ROWS UNBOUNDED PRECEDING) FROM c", "ROWS", "CD01049")]
    [InlineData("SELECT LAG(x) OVER (ORDER BY x RANGE CURRENT ROW) FROM c", "RANGE", "CD01049")]
    [InlineData("SELECT SUM(x) OVER (GROUPS CURRENT ROW EXCLUDE GROUP) FROM c", "GROUPS", "CD01048")]
    [InlineData("SELECT RANK() OVER (ORDER BY x GROUPS CURRENT ROW EXCLUDE TIES) FROM c", "GROUPS", "CD01049")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x RANGE 1 FOLLOWING) FROM c", "RANGE", "CD01047")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x,y RANGE 0 PRECEDING) FROM c", "RANGE 0 PRECEDING", "CD01054")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x RANGE -1 PRECEDING) FROM c", "-", "CD01055")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x RANGE 0e+ PRECEDING) FROM c", "0e+", "CD01055")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x RANGE 1e-29 PRECEDING) FROM c", "1e-29", "CD01055")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x RANGE 79228162514264337593543950336 PRECEDING) FROM c", "79228162514264337593543950336", "CD01055")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x RANGE 1.00000000000000000000000000001 PRECEDING) FROM c", "1.00000000000000000000000000001", "CD01055")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x RANGE $n PRECEDING) FROM c", "$n", "CD01055")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x GROUPS 1.5 PRECEDING) FROM c", "1.5", "CD01056")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x GROUPS 9223372036854775808 PRECEDING) FROM c", "9223372036854775808", "CD01056")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x EXCLUDE TIES) FROM c", "EXCLUDE", "CD01057")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x GROUPS CURRENT ROW EXCLUDE OTHER) FROM c", "OTHER", "CD00002")]
    [InlineData("SELECT SUM(x) OVER (ROWS CURRENT ROW) FROM c", "ROWS", "CD01048")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x ROWS BETWEEN UNBOUNDED FOLLOWING AND CURRENT ROW) FROM c", "ROWS", "CD01047")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED PRECEDING) FROM c", "ROWS", "CD01047")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x ROWS BETWEEN 0 FOLLOWING AND 0 PRECEDING) FROM c", "ROWS", "CD01047")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x ROWS 1 FOLLOWING) FROM c", "ROWS", "CD01047")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x ROWS $n PRECEDING) FROM c", "$n", "CK00001")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x ROWS 1+2 PRECEDING) FROM c", "1+2", "CK00001")]
    [InlineData("SELECT SUM(x) OVER (ORDER BY x ROWS 9223372036854775808 PRECEDING) FROM c", "9223372036854775808", "CK00001")]
    [InlineData("SELECT FIRST_VALUE(x) FROM LAST IGNORE NULLS OVER () FROM c", "FROM LAST", "CD01050")]
    [InlineData("SELECT RATIO_TO_REPORT(x) IGNORE NULLS OVER () FROM c", "IGNORE NULLS", "CD01051")]
    [InlineData("SELECT first_value(c.x) AS v FROM c", "first_value", "CD01044")]
    [InlineData("SELECT x FROM c WHERE FIRST_VALUE(x) RESPECT NULLS OVER () = 1", "FIRST_VALUE", "CD01044")]
    [InlineData("SELECT LAG(NTH_VALUE(x, 1) FROM LAST OVER ()) OVER () FROM c", "NTH_VALUE", "CD01045")]
    [InlineData("SELECT ROW_NUMBER() FROM c", "ROW_NUMBER", "CD01044")]
    [InlineData("SELECT RANK() OVER (PARTITION BY ROW_NUMBER() OVER ()) FROM c", "ROW_NUMBER", "CD01045")]
    [InlineData("SELECT RANK() OVER w FROM c WINDOW w AS (PARTITION BY ROW_NUMBER() OVER ())", "ROW_NUMBER", "CD01045")]
    [InlineData("SELECT RANK() OVER w FROM c WINDOW w AS (ORDER BY ROW_NUMBER() OVER ())", "ROW_NUMBER", "CD01045")]
    [InlineData("(SELECT RAW 1 FROM c) UNION (SELECT RAW 2 FROM c) ORDER BY RANK() OVER ()", "RANK", "CD01044")]
    public void Parse_UnsupportedWindow_ShouldLocateOneRefusal(string text, string marker, string code)
    {
        // Arrange / Act
        var diagnostic = Parse(text).Diagnostics.ShouldHaveSingleItem();
        // Assert
        diagnostic.Code.ShouldBe(code);
        diagnostic.Start.ShouldBe(text.IndexOf(marker, StringComparison.Ordinal));
        diagnostic.End!.Value.ShouldBeGreaterThan(diagnostic.Start!.Value);
        if (code is "CD00008" or "CD01050" or "CD01051" or "CD01054" or "CD01055" or "CD01056" or "CD01057") { diagnostic.End.ShouldBe(diagnostic.Start + marker.Length); }
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Incomplete window modifiers retain the source clause diagnostic")]
    [InlineData("SELECT COUNT(1) FROM last over", "last", "CK00001", "The LAST clause is not supported by the OQL surface of this database model.")]
    [InlineData("SELECT COUNT(1) FROM first ignore", "", "CD00002", "Expected FOR.")]
    [InlineData("SELECT COUNT(1) FROM first respect WHERE true", "WHERE", "CD00002", "Expected FOR.")]
    public void Parse_IncompleteFromModifier_ShouldKeepSourceDiagnostic(string text, string marker, string code, string message)
    {
        // Arrange
        int start = marker.Length == 0 ? text.Length : text.IndexOf(marker, StringComparison.Ordinal);
        // Act
        var diagnostic = Parse(text).Diagnostics.ShouldHaveSingleItem();
        // Assert
        diagnostic.Code.ShouldBe(code);
        diagnostic.Message.ShouldBe(message);
        diagnostic.Start.ShouldBe(start);
        diagnostic.End.ShouldBe(start + marker.Length);
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - Windows: subqueries own their placement and metadata lists are immutable")]
    public void Parse_SubqueryWindows_ShouldUseLocalScope()
    {
        // Arrange / Act
        var statement = Parse("SELECT x FROM c WHERE EXISTS (SELECT RAW RANK() OVER w FROM [1] AS x WINDOW w AS ())");
        var keys = new[] { new OqlLiteralExpression(1) };
        var specification = new OqlWindowSpecification(keys, []);
        keys[0] = null!;
        // Assert
        statement.Diagnostics.ShouldBeEmpty();
        specification.PartitionBy.ShouldHaveSingleItem().ShouldNotBeNull();
        OqlFunctions.All.Count(f => f.WindowKind != OqlWindowFunctionKind.None).ShouldBe(12);
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - Windows: SELECT copies retain immutable window and group declarations")]
    public void Construct_WindowDeclarations_ShouldSnapshotAndPreserveGrouping()
    {
        // Arrange
        var key = new OqlLiteralExpression(1);
        var windows = new[] { new OqlWindowDefinition("w", new OqlWindowSpecification([key], [])) };
        var query = new OqlSelectExpression("items", null, [new OqlProjection(key, "n")], null, [key], null, [], false, false,
            groupAliases: ["g"], groupAs: "members", windows: windows);
        // Act
        windows[0] = null!;
        var copy = new OqlSelectExpression(query.Collection, query.Alias, query.Projections, query.Predicate,
            query.GroupBy, query.Having, query.OrderBy, false, false);
        // Assert
        copy.Windows.ShouldHaveSingleItem().Name.ShouldBe("w");
        copy.GroupAliases.ShouldBe(new[] { "g" });
        copy.GroupAs.ShouldBe("members");
        copy.GroupBy.ShouldHaveSingleItem().ShouldBeSameAs(key);
        foreach (bool both in new[] { false, true })
        {
            var invalid = new OqlWindowExpression(new OqlCallExpression("RANK", []), both ? new OqlWindowSpecification([], []) : null, both ? "w" : null);
            var source = new OqlSelectExpression("", "x", [new OqlProjection(invalid, null)], null, [], null, [], false, true, source: new OqlArrayExpression([]));
            var merge = new OqlMergeExpression("target", null, new OqlMergeSource("", "s", new OqlSubqueryExpression(source)),
                new OqlLiteralExpression("key"), true, delete: new OqlMergeDeleteAction());
            Should.Throw<InvalidOperationException>(() => merge.ToString());
        }
    }


    [Theory(DisplayName = "Cohesion Test [OQL] - Windows: empty names cannot emit an invalid MERGE (#1805)")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void Render_EmptyWindowName_ShouldRefuse(int shape)
    {
        // Arrange
        var window = shape == 0 ? new OqlWindowExpression(new OqlCallExpression("RANK", []), name: "") :
            new OqlWindowExpression(new OqlCallExpression("RANK", []), new OqlWindowSpecification([], [], reference: shape == 2 ? "" : null));
        var query = new OqlSelectExpression("c", null, [new OqlProjection(window, "n")], null, [], null, [], false, false,
            windows: shape == 1 ? [new OqlWindowDefinition("", new OqlWindowSpecification([], []))] : []);
        var merge = new OqlMergeExpression("target", null, new OqlMergeSource("", "s", new OqlSubqueryExpression(query)),
            new OqlLiteralExpression("key"), true, delete: new OqlMergeDeleteAction());
        // Act / Assert
        Should.Throw<InvalidOperationException>(() => merge.ToString());
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - Windows: stack backstop reports a located diagnostic (#1805)")]
    public void Parse_DeepWindowValidation_ShouldReportDiagnostic()
    {
        // Arrange: a left-deep AST keeps expression parsing shallow and exercises the post-parse walk.
        string text = "SELECT RANK() OVER () + " + string.Join(" + ", Enumerable.Repeat("x", 2000)) + " FROM c";
        Exception? failure = null;
        OqlQueryStatement? statement = null;
        var thread = new System.Threading.Thread(() =>
        {
            try { statement = Parse(text); }
            catch (Exception error) { failure = error; }
        }, 256 * 1024);
        // Act
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        // Assert
        failure.ShouldBeNull();
        var diagnostic = statement.ShouldNotBeNull().Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD00005");
        diagnostic.Start.ShouldNotBeNull();
    }

    private static OqlQueryStatement Parse(string text) => (OqlQueryStatement)new OqlQueryParser().Parse(text);
}
