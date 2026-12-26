using System;
using System.Globalization;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Language.Tests;

public sealed class OqlNavigationParserTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - OQL navigation: Should read a step on every kind of value (#1817)")]
    [InlineData("(SELECT RAW COUNT(*) FROM c.items AS i)[0]", "(query)[1:0]")]
    [InlineData("((SELECT RAW 1 FROM c))[0].x", "(query)[1:0].x")]
    [InlineData("[1, 2, 3][0]", "(array)[1:0]")]
    [InlineData("[1, 2, 3][0:2]", "(array)[1:0 : 1:2]")]
    [InlineData("{'a': 1}.a", "(object).a")]
    [InlineData("{'a': 1}['a b']", "(object).a b")]
    [InlineData("LOWER(c.a).y", "LOWER().y")]
    [InlineData("LOWER(c.a).y['z'][2].select", "LOWER().y.z[1:2].select")]
    [InlineData("$p[0].a", "$p[1:0].a")]
    [InlineData("META(c).id[0]", "META.id[1:0]")]
    [InlineData("'abc'[0]", "1:abc[1:0]")]
    [InlineData("1 .a", "1:1.a")]
    [InlineData("CASE WHEN TRUE THEN c END.x", "(case).x")]
    [InlineData("ARRAY x FOR x IN c.a END[0]", "(each)[1:0]")]
    [InlineData("ANY x IN c.a SATISFIES x END[0]", "(test)[1:0]")]
    [InlineData("(c.a + 1)[0]", "(c/a + 1:1)[1:0]")]
    [InlineData("SUM(c.a) OVER ()[0]", "(window)[1:0]")]
    [InlineData("c.a[$i]", "c/a[$i]")]
    [InlineData("c.a[c.b[0]]", "c/a[c/b/0]")]
    [InlineData("c.a[-1]", "c/a[(- 1:1)]")]
    [InlineData("c.a[1.5]", "c/a[1:1.5]")]
    [InlineData("c.a[2147483648]", "c/a[1:2147483648]")]
    [InlineData("c.a[1:]", "c/a[1:1 : ]")]
    [InlineData("c.a[:1]", "c/a[ : 1:1]")]
    [InlineData("c.a[:]", "c/a[ : ]")]
    [InlineData("c.a[$x:$y]", "c/a[$x : $y]")]
    [InlineData("c.a[c.x : c.y + 1]", "c/a[c/x : (c/y + 1:1)]")]
    [InlineData("c.a[0:CASE WHEN TRUE THEN 1 END]", "c/a[1:0 : (case)]")]
    [InlineData("c.a[0:FIRST x FOR x IN c.b END]", "c/a[1:0 : (each)]")]
    [InlineData("c.a[$i].b[2].c", "c/a[$i].b[1:2].c")]
    public void Parse_Step_ShouldReadTheValueBeforeIt(string expression, string expected)
    {
        // Arrange
        string text = "SELECT RAW " + expression + " FROM c";

        // Act
        var statement = Parse(text);

        // Assert
        statement.Diagnostics.Select(Describe).ShouldBeEmpty();
        var step = Projection(statement).ShouldBeOfType<OqlNavigationExpression>();
        Describe(step).ShouldBe(expected);
        text[step.Location!.Start..step.Location.End].ShouldBe(expression);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - OQL navigation: Should keep fixed steps after a name in its path (#1817)")]
    [InlineData("c.a[0].b['x y']", "c/a/0/b/x y")]
    [InlineData("(c.a)[0]", "c/a/0")]
    [InlineData("((c).a)['b'].c[1]", "c/a/b/c/1")]
    public void Parse_FixedSteps_ShouldExtendThePath(string expression, string expected)
    {
        // Arrange
        string text = "SELECT RAW " + expression + " FROM c";

        // Act
        var statement = Parse(text);

        // Assert
        statement.Diagnostics.ShouldBeEmpty();
        Describe(Projection(statement).ShouldBeOfType<OqlPathExpression>()).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - OQL navigation: Should bind a step tighter than every operator (#1817)")]
    [InlineData("-[1][0]", "(- (array)[1:0])")]
    [InlineData("NOT [TRUE][0]", "(NOT (array)[1:0])")]
    [InlineData("c.x + [1][0] * 2", "(c/x + ((array)[1:0] * 1:2))")]
    [InlineData("[1][0] IS NULL", "((array)[1:0] IS NULL)")]
    [InlineData("'a' || ['b'][0]", "CONCAT()")]
    [InlineData("(-[1])[0]", "(- (array))[1:0]")]
    [InlineData("(SELECT RAW COUNT(*) FROM c.items AS i)[0] > 2", "((query)[1:0] > 1:2)")]
    [InlineData("(SELECT RAW COUNT(*) FROM c.items AS i) = [2]", "((query) = (array))")]
    public void Parse_StepBesideOperator_ShouldBindFirst(string expression, string expected)
    {
        // Arrange / Act
        var statement = Parse("SELECT RAW " + expression + " FROM c");

        // Assert
        statement.Diagnostics.Select(Describe).ShouldBeEmpty();
        Describe(Projection(statement)).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - OQL navigation: Should accept a step wherever an expression stands (#1817)")]
    [InlineData("SELECT c.id FROM c WHERE (((SELECT RAW COUNT(*) FROM c.items AS i)[0] > 2))")]
    [InlineData("SELECT c.id FROM c ORDER BY (SELECT RAW COUNT(*) FROM c.items AS i)[0] DESC NULLS LAST")]
    [InlineData("SELECT c.a[c.b] FROM c GROUP BY c.a[c.b] HAVING [1][0] = 1")]
    [InlineData("UPDATE c SET n = (SELECT RAW COUNT(*) FROM c.items AS i)[0] WHERE [1][0] = 1 RETURNING c.a[-1]")]
    [InlineData("INSERT INTO c (KEY, VALUE) VALUES (['k'][0], {'v': [1][0]}) RETURNING [1][0]")]
    [InlineData("DELETE FROM c WHERE c.a[-1] = 1 RETURNING RAW c.a[1:]")]
    [InlineData("MERGE INTO c USING d ON KEY d.k[-1] WHEN MATCHED THEN UPDATE SET c.a = d.b[$i] WHERE c.x[1:] = [2]")]
    [InlineData("SELECT x FROM c UNNEST c.a[1:] AS x")]
    [InlineData("SELECT x.a FROM (SELECT RAW d FROM d)[0].items AS x")]
    [InlineData("SELECT c.a[FIRST x FOR x IN c.b END:2] FROM c")]
    [InlineData("SELECT c.a[(0):EVERY x IN c.b SATISFIES TRUE END] FROM c")]
    [InlineData("SELECT ARRAY (x.a)[CASE WHEN TRUE THEN 0 END:2] FOR x IN c.b END FROM c")]
    [InlineData("SELECT ARRAY v[-1] FOR v IN c.a[1:] WHEN v[-1] > 1 END FROM c")]
    [InlineData("SELECT c.a FROM c WHERE c.a IN (SELECT RAW d.items FROM d)[0]")]
    [InlineData("SELECT c.a FROM c WHERE c.a IN (c.b).x AND TRUE")]
    [InlineData("SELECT c.a FROM c WHERE c.a IN ((c.b) || [1])[0]")]
    [InlineData("SELECT a FROM c UNION SELECT b AS a FROM c ORDER BY [a][0]")]
    [InlineData("SELECT SUM(c.a[-1]) OVER (PARTITION BY c.b[-1] ORDER BY c.d[-1]) FROM c")]
    public void Parse_StepInClause_ShouldBeAccepted(string text)
    {
        // Arrange / Act
        var statement = Parse(text);

        // Assert
        statement.Diagnostics.Select(Describe).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database] - OQL navigation: Should refuse and locate what is no step (#1817)")]
    [InlineData("SELECT c.a^[] FROM c", "Expected an array position, a slice or a quoted property name.", 1)]
    [InlineData("SELECT c.a^[*] FROM c", "Expected an array position, a slice or a quoted property name.", 1)]
    [InlineData("SELECT c.a[1:2^:3] FROM c", "Expected ']'.", 0)]
    [InlineData("SELECT c.a[1 ^FROM c", "Expected ']'.", 0)]
    [InlineData("SELECT [1]^.* FROM c", "Expected FROM.", 0)]
    [InlineData("SELECT (c)^.* FROM c", "Expected FROM.", 0)]
    [InlineData("SELECT *^[0] FROM c", "Expected FROM.", 0)]
    [InlineData("SELECT c.*^[0] FROM c", "Expected FROM.", 0)]
    [InlineData("SELECT c.a FROM c WHERE c.a IN (1^, 2)[0]", "Expected ')'.", 0)]
    [InlineData("SELECT [^:unknown] FROM c", "Unsupported parameter form; use $name, @name, or $1. Names must be an identifier (a letter or _, then letters, digits or _) or digits only.", 0)]
    [InlineData("SELECT c.a[0], ^:unknown FROM c", "Unsupported parameter form; use $name, @name, or $1. Names must be an identifier (a letter or _, then letters, digits or _) or digits only.", 0)]
    [InlineData("SELECT c.a[[^:unknown]] FROM c", "Unsupported parameter form; use $name, @name, or $1. Names must be an identifier (a letter or _, then letters, digits or _) or digits only.", 0)]
    [InlineData("SELECT c.a FROM c LIMIT $n^[0]", "Unexpected token '['.", 0)]
    [InlineData("(SELECT RAW 1 FROM c)^[0]", "Unexpected token '['.", 0)]
    [InlineData("SELECT x FROM c UNNEST [c.a][^0]", "UNNEST requires an alias for an expression without a final path name.", 0)]
    [InlineData("MERGE INTO c USING ^$p.docs[0] ON KEY docs.k WHEN MATCHED THEN DELETE", "A MERGE expression source requires AS followed by an alias, or a final member name.", 0)]
    [InlineData("UPDATE c SET a[^$i] = 1", "Expected a nonnegative array index or quoted property name.", 0)]
    [InlineData("UPDATE c SET a[^-1] = 1", "Expected a nonnegative array index or quoted property name.", 0)]
    [InlineData("UPDATE c SET ^(a)[0] = 1", "Expected an identifier.", 0)]
    [InlineData("UPDATE c UNSET a[0^:1]", "Expected ']'.", 0)]
    [InlineData("CREATE INDEX i ON c (a[^$i])", "Expected a nonnegative array index or quoted property name.", 0)]
    [InlineData("CREATE INDEX i ON c (['a'][^-1])", "Expected a nonnegative array index or quoted property name.", 0)]
    public void Parse_NoStep_ShouldRefuseWithLocation(string marked, string message, int offset)
    {
        // Arrange
        int position = marked.IndexOf('^', StringComparison.Ordinal);
        string text = marked.Remove(position, 1);

        // Act
        var diagnostic = Parse(text).Diagnostics.ShouldHaveSingleItem();

        // Assert
        diagnostic.Code.ShouldBe("CD00002");
        diagnostic.Message.ShouldBe(message);
        diagnostic.Start.ShouldBe(position + offset);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - OQL navigation: Should name a source after a last member (#1817)")]
    [InlineData("SELECT x FROM c UNNEST [c][0].tags", "tags")]
    [InlineData("SELECT x FROM c UNNEST c.a[-1]['x y']", "x y")]
    [InlineData("SELECT x FROM c UNNEST (c.a).b", "b")]
    public void Parse_UnnestWithoutAlias_ShouldUseTheLastMember(string text, string alias)
    {
        // Arrange / Act
        var statement = Parse(text);

        // Assert
        statement.Diagnostics.Select(Describe).ShouldBeEmpty();
        statement.OqlExpression.ShouldBeOfType<OqlSelectExpression>().Unnest.ShouldHaveSingleItem().Variable.ShouldBe(alias);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - OQL navigation: Should name a FROM source after a last member (#1817)")]
    [InlineData("SELECT docs.a FROM $p.docs", "docs")]
    [InlineData("SELECT docs.a FROM (SELECT RAW d FROM d)[0]['x y']", "x y")]
    [InlineData("SELECT 1 FROM [[1]][0]", null)]
    [InlineData("SELECT docs.a FROM $p.docs[-1] AS docs", "docs")]
    public void Parse_SourceWithoutAlias_ShouldUseTheLastMember(string text, string? alias)
    {
        // Arrange / Act
        var statement = Parse(text);

        // Assert
        statement.Diagnostics.Select(Describe).ShouldBeEmpty();
        statement.OqlExpression.ShouldBeOfType<OqlSelectExpression>().Alias.ShouldBe(alias);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - OQL navigation: Should locate a repeated name inside parentheses (#1817)")]
    public void Parse_RepeatedUnnestName_ShouldLocateTheName()
    {
        // Arrange
        const string text = "SELECT x FROM c UNNEST ((c.a).c)";

        // Act
        var diagnostic = Parse(text).Diagnostics.ShouldHaveSingleItem();

        // Assert
        diagnostic.Code.ShouldBe("CD00010");
        diagnostic.Start.ShouldBe(text.LastIndexOf('c'));
        diagnostic.End.ShouldBe(diagnostic.Start + 1);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - OQL navigation: Should name a MERGE source after a last member (#1817)")]
    [InlineData("$p.docs", "docs")]
    [InlineData("(SELECT RAW d FROM d)[0]['x y']", "\"x y\"")]
    [InlineData("({'docs': $p}).docs", "docs")]
    public void Parse_MergeSourceWithoutAlias_ShouldUseTheLastMember(string source, string name)
    {
        // Arrange
        string text = "MERGE INTO {0} USING " + source.Replace("{", "{{").Replace("}", "}}") + " ON KEY {1}.k WHEN MATCHED THEN DELETE";

        // Act
        var statement = Parse(string.Format(CultureInfo.InvariantCulture, text, "c", name));
        var duplicate = Parse(string.Format(CultureInfo.InvariantCulture, text, name, name));

        // Assert
        statement.Diagnostics.Select(Describe).ShouldBeEmpty();
        statement.OqlExpression.ShouldBeOfType<OqlMergeExpression>().Source.Alias.ShouldBeNull();
        Parse(statement.OqlExpression.ToString()).OqlExpression.ToString().ShouldBe(statement.OqlExpression.ToString());
        var refusal = duplicate.Diagnostics.ShouldHaveSingleItem();
        refusal.Code.ShouldBe("CD00010");
        refusal.End.ShouldBe(duplicate.OqlExpression.Text!.IndexOf(" ON KEY", StringComparison.Ordinal) - (source.EndsWith(']') ? 1 : 0));
    }

    [Theory(DisplayName = "Cohesion Test [Database] - OQL navigation: Should stop at 128 steps on one value (#1817)")]
    [InlineData("[1]", "[0]", 128, null)]
    [InlineData("[1]", "[0]", 129, "CD00005")]
    [InlineData("c.a", "[-1]", 129, "CD00005")]
    [InlineData("c.a", "[0]", 1000, null)]
    public void Parse_StepChain_ShouldBeBounded(string operand, string step, int count, string? code)
    {
        // Arrange
        string text = "SELECT RAW " + operand + string.Concat(Enumerable.Repeat(step, count)) + " FROM c";

        // Act
        var statement = Parse(text);

        // Assert
        statement.Diagnostics.Select(diagnostic => diagnostic.Code).ShouldBe(code is null ? [] : [code]);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - OQL navigation: Should render MERGE steps that parse to the same tree (#1817)")]
    [InlineData("[1, 2][0]")]
    [InlineData("d.a[$i].b['x y'].\"select\"")]
    [InlineData("d.a[1:]")]
    [InlineData("d.a[:d.b]")]
    [InlineData("d.a[:]")]
    [InlineData("d.a[('x')]")]
    [InlineData("d.a[$x : $y]")]
    [InlineData("d.a[0 : ARRAY_LENGTH(d.b)]")]
    [InlineData("{'': 1}['']")]
    [InlineData("1 .a")]
    [InlineData("(1).e5")]
    [InlineData("META(d).id[0]")]
    [InlineData("(META(d)).id")]
    [InlineData("(SELECT RAW COUNT(*) FROM d.items AS i)[0] + 1")]
    [InlineData("CASE WHEN TRUE THEN d END.x")]
    [InlineData("(d.a + 1)[0]")]
    [InlineData("(-d.a)[$i]")]
    [InlineData("1 IN (d.a)[$i]")]
    [InlineData("1 IN [[1]][0]")]
    [InlineData("1 IN (SELECT RAW d.items FROM d)[0]")]
    [InlineData("FIRST x FOR x IN d.a END[0:1][0]")]
    public void Render_MergeStep_ShouldRoundTrip(string expression)
    {
        // Arrange
        var merge = Parse("MERGE INTO c USING d ON KEY d.k WHEN MATCHED THEN UPDATE SET c.a = " + expression);
        merge.Diagnostics.Select(Describe).ShouldBeEmpty();
        string rendered = merge.OqlExpression.ToString();

        // Act
        var again = Parse(rendered);

        // Assert
        again.Diagnostics.Select(Describe).ShouldBeEmpty();
        again.OqlExpression.ToString().ShouldBe(rendered);
        Describe(Assigned(again)).ShouldBe(Describe(Assigned(merge)));

        static OqlExpression Assigned(OqlQueryStatement statement)
            => statement.OqlExpression.ShouldBeOfType<OqlMergeExpression>().Update!.Assignments.ShouldHaveSingleItem().Value;
    }

    [Fact(DisplayName = "Cohesion Test [Database] - OQL navigation: Should list the operand and the written positions as children (#1817)")]
    public void Children_Steps_ShouldFollowTheText()
    {
        // Arrange
        string[] steps = ["[1].a", "[1][2]", "[1][2:3]", "[1][2:]", "[1][:3]", "[1][:]"];

        // Act
        var children = steps.Select(step => OqlMergeRenderer.Children(Projection(Parse($"SELECT RAW {step} FROM c"))).Select(Describe));

        // Assert
        children.Select(list => string.Join(", ", list)).ShouldBe(
            ["(array)", "(array), 1:2", "(array), 1:2, 1:3", "(array), 1:2", "(array), 1:3", "(array)"]);
    }

    private static OqlQueryStatement Parse(string text)
        => (OqlQueryStatement)new OqlQueryParser(true).Parse(text);

    private static OqlExpression Projection(OqlQueryStatement statement)
        => statement.OqlExpression.ShouldBeOfType<OqlSelectExpression>().Projections.ShouldHaveSingleItem().Expression;

    private static string Describe(Diagnostic diagnostic)
        => diagnostic.Code + "@" + diagnostic.Start + ": " + diagnostic.Message;

    // Shows which step reads which value. A path joins its fixed steps with a slash.
    private static string Describe(OqlExpression? expression) => expression switch
    {
        null => "",
        OqlPathExpression path => string.Join('/', path.Segments.Select(segment => segment.Name ?? segment.Index!.Value.ToString(CultureInfo.InvariantCulture))),
        OqlNavigationExpression { Member: { } member } step => Describe(step.Operand) + "." + member,
        OqlNavigationExpression { IsSlice: true } step => $"{Describe(step.Operand)}[{Describe(step.Start)} : {Describe(step.End)}]",
        OqlNavigationExpression step => $"{Describe(step.Operand)}[{Describe(step.Index)}]",
        OqlLiteralExpression literal => string.Create(CultureInfo.InvariantCulture, $"1:{literal.Value}"),
        OqlParameterExpression parameter => "$" + parameter.Name.TrimStart('$'),
        OqlMetaExpression meta => "META." + meta.Member,
        OqlCallExpression call => call.Name + "()",
        OqlUnaryExpression { Operator: "+" or "-" or "NOT" } unary => $"({unary.Operator} {Describe(unary.Operand)})",
        OqlUnaryExpression unary => $"({Describe(unary.Operand)} {unary.Operator})",
        OqlBinaryExpression binary => $"({Describe(binary.Left)} {binary.Operator} {Describe(binary.Right)})",
        OqlInExpression membership => $"({Describe(membership.Operand)} IN {Describe(membership.Array)})",
        OqlSubqueryExpression => "(query)",
        OqlArrayExpression => "(array)",
        OqlObjectExpression => "(object)",
        OqlCaseExpression => "(case)",
        OqlComprehensionExpression => "(each)",
        OqlQuantifiedExpression => "(test)",
        OqlWindowExpression => "(window)",
        _ => expression.GetType().Name,
    };
}
