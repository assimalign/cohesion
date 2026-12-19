using System;
using System.Linq;
using System.Threading.Tasks;
using Assimalign.Cohesion.Database.Types;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Graph.Language.Tests;

/// <summary>Executable-subset corpus mapped to ISO/IEC 39075:2024 in docs/DESIGN.md.</summary>
public class GqlQueryParserTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Graph insertion requires INSERT at every stage")]
    [InlineData("CREATE (n:N)")]
    [InlineData("EXPLAIN create(:N)")]
    [InlineData("MATCH (n) CREATE (n)-[:R]->(:N)")]
    [InlineData("MATCH (n) WHERE n.k = 1 CREATE (:N)")]
    [InlineData("WITH 1 AS x\nCrEaTe /* pattern */ (:N {k:x})")]
    [InlineData("RETURN 1 AS x NEXT CREATE (:N {k:x})")]
    [InlineData("INSERT (:N) NEXT CREATE (:N)")]
    [InlineData("LET x = 1 FILTER x > 0 CREATE (:N {k:x})")]
    [InlineData("FOR x IN [1] CREATE (:N {k:x})")]
    [InlineData("UNWIND [1] AS x CREATE (:N {k:x})")]
    [InlineData("INSERT (:N) CREATE (:N)")]
    [InlineData("MERGE (n:N) ON CREATE SET n.k = 1 CREATE (:N)")]
    [InlineData("RETURN 1 UNION (CREATE (:N) RETURN 2)")]
    [InlineData("CALL { CREATE (:N) }")]
    [InlineData("CALL () { MATCH (n) CREATE (n)-[:R]->(:N) }")]
    [InlineData("CALL { CALL () { WITH 1 AS x CREATE (:N {k:x}) } }")]
    [InlineData("RETURN EXISTS { CREATE (:N) }")]
    [InlineData("RETURN EXISTS { MATCH (n) CREATE (:N) }")]
    [InlineData("SHOW LABELS CREATE (:N)")]
    public void Parse_CreatePattern_ShouldReportSyntaxAtCreate(string source)
    {
        // Arrange
        int start = source.LastIndexOf("CREATE", StringComparison.OrdinalIgnoreCase);

        // Act
        var statement = Parse(source);

        // Assert
        var error = statement.Diagnostics.ShouldHaveSingleItem();
        error.Code.ShouldBe("CG00002");
        error.Message.ShouldBe("Use INSERT to add nodes and relationships.");
        error.Start.ShouldBe(start);
        error.End.ShouldBe(start + "CREATE".Length);
        error.Line.ShouldBe(source.Contains('\n') ? 2 : 1);
        statement.GqlExpression.Stages.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Schema commands preserve the object kind and index method")]
    [InlineData("CREATE INDEX ix FOR (n:N) ON (n.k)", GqlSchemaObjectKind.Index, GqlIndexMethod.Exact)]
    [InlineData("CREATE TEXT INDEX ix FOR (n:N) ON (n.k)", GqlSchemaObjectKind.Index, GqlIndexMethod.Text)]
    [InlineData("DROP INDEX ix", GqlSchemaObjectKind.Index, null, true)]
    [InlineData("CREATE CONSTRAINT c FOR (n:N) REQUIRE n.k IS NOT NULL", GqlSchemaObjectKind.Constraint, null)]
    [InlineData("CREATE CONSTRAINT c FOR (n:N) REQUIRE n.k IS :: POINT", GqlSchemaObjectKind.Constraint, null)]
    [InlineData("CREATE CONSTRAINT c FOR ()-[r:R]-() REQUIRE r.k IS NOT NULL", GqlSchemaObjectKind.Constraint, null)]
    [InlineData("CREATE CONSTRAINT c FOR ()-[r:R]-() REQUIRE r.k IS :: VECTOR", GqlSchemaObjectKind.Constraint, null)]
    [InlineData("DROP CONSTRAINT c", GqlSchemaObjectKind.Constraint, null, true)]
    [InlineData("CREATE LABEL N", GqlSchemaObjectKind.Label, null)]
    [InlineData("DROP LABEL N", GqlSchemaObjectKind.Label, null, true)]
    [InlineData("CREATE RELATIONSHIP TYPE R", GqlSchemaObjectKind.RelationshipType, null)]
    [InlineData("DROP RELATIONSHIP TYPE R", GqlSchemaObjectKind.RelationshipType, null, true)]
    [InlineData("ALTER CURRENT GRAPH TYPE SET {}", GqlSchemaObjectKind.GraphType, null)]
    [InlineData("ALTER CURRENT GRAPH TYPE CLOSED", GqlSchemaObjectKind.GraphType, null)]
    public void Parse_SchemaCommand_ShouldPreserveOperation(string source, GqlSchemaObjectKind kind, GqlIndexMethod? method, bool drop = false)
    {
        // Act
        var statement = Parse(source);

        // Assert
        statement.Diagnostics.ShouldBeEmpty();
        statement.GqlExpression.Stages.ShouldBeEmpty();
        var command = statement.GqlExpression.SchemaCommand.ShouldNotBeNull();
        command.Drop.ShouldBe(drop);
        command.Kind.ShouldBe(kind);
        command.Method.ShouldBe(method);
        Parse("SHOW LABELS " + source).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG00007");
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Index methods and options round trip in canonical schema text")]
    [InlineData("""CREATE INDEX "ix" FOR ("n":"N") ON ("n"."p")""", GqlIndexMethod.Exact)]
    [InlineData("""CREATE TEXT INDEX "ix" FOR ("n":"N") ON ("n"."p")""", GqlIndexMethod.Text)]
    [InlineData("""CREATE FULLTEXT INDEX FOR ("n":"A"|"B") ON EACH ["n"."p", "n"."q"] OPTIONS {analyzer: 'english'}""", GqlIndexMethod.FullText)]
    [InlineData("""CREATE FULLTEXT INDEX FOR ()-["r":"R"]-() ON EACH ["r"."p"]""", GqlIndexMethod.FullText)]
    [InlineData("""CREATE VECTOR INDEX FOR ("n":"N") ON ("n"."v") OPTIONS {dimension: 3, similarity: 'euclidean'}""", GqlIndexMethod.Vector)]
    [InlineData("""CREATE VECTOR INDEX FOR ()-["r":"R"]-() ON ("r"."v") OPTIONS {dimension: 2}""", GqlIndexMethod.Vector)]
    [InlineData("""CREATE POINT INDEX FOR ("n":"N") ON ("n"."p")""", GqlIndexMethod.Point)]
    [InlineData("""CREATE POINT INDEX FOR ()-["r":"R"]-() ON ("r"."p") OPTIONS {cartesianMin: [-1, 0], cartesianMax: [2, 3]}""", GqlIndexMethod.Point)]
    public void ToString_CreateIndex_ShouldRoundTripCommandAndText(string source, GqlIndexMethod method)
    {
        // Arrange
        var parsed = Parse(source);
        parsed.Diagnostics.ShouldBeEmpty();
        var command = parsed.GqlExpression.SchemaCommand.ShouldNotBeNull();

        // Act
        string rendered = command.ToString();
        var reparsed = Parse(rendered);

        // Assert
        command.Method.ShouldBe(method);
        rendered.ShouldBe(source);
        reparsed.Diagnostics.ShouldBeEmpty();
        var second = reparsed.GqlExpression.SchemaCommand.ShouldNotBeNull();
        second.ToString().ShouldBe(rendered);
        if (method == GqlIndexMethod.FullText)
        {
            // Full-text lists have reference equality, so compare their contents in declaration order.
            var target = command.FullText.ShouldNotBeNull();
            var other = second.FullText.ShouldNotBeNull();
            other.LabelsOrTypes.ShouldBe(target.LabelsOrTypes);
            other.Properties.ShouldBe(target.Properties);
            other.Analyzer.ShouldBe(target.Analyzer);
            (second with { FullText = null }).ShouldBe(command with { FullText = null });
        }
        else { second.ShouldBe(command); }
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - MERGE keeps its ON CREATE action")]
    public void Parse_MergeOnCreate_ShouldKeepTheSetItem()
    {
        // Act
        var statement = Parse("MERGE (n:N) ON CREATE SET n.k = 1");

        // Assert
        statement.Diagnostics.ShouldBeEmpty();
        var merge = statement.GqlExpression.Stages.ShouldHaveSingleItem().ShouldBeOfType<GqlMergeStage>();
        merge.OnCreate.ShouldHaveSingleItem().ShouldBeOfType<GqlSetPropertyItem>().Property.ShouldBe("k");
        merge.OnMatch.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Insertions render with the INSERT keyword")]
    [InlineData("insert ()", "INSERT ()")]
    [InlineData("CALL { insert () }", "CALL { INSERT () }")]
    [InlineData("EXPLAIN insert ()", "EXPLAIN INSERT ()")]
    public void ToString_InsertStage_ShouldRenderCanonicalKeyword(string source, string expected)
    {
        // Arrange
        var statement = Parse(source);
        statement.Diagnostics.ShouldBeEmpty();

        // Act
        string rendered = statement.GqlExpression.ToString();

        // Assert
        rendered.ShouldBe(expected);
        Parse(rendered).Diagnostics.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("MATCH (a) SET a.age = 5")]
    [InlineData("CREATE CONSTRAINT c FOR ()-[r:T]->() REQUIRE r.p IS NOT NULL")]
    [InlineData("CREATE CONSTRAINT c FOR ()<-[r:T]-() REQUIRE r.p IS NOT NULL")]
    [InlineData("CREATE CONSTRAINT c FOR ()-[r:T]-() REQUIRE r.p IS NOT NULL")]
    [InlineData("MATCH (a) REMOVE a.age")]
    [InlineData("MATCH (a:Person) RETURN a")]
    [InlineData("UNWIND [1, 2] AS a RETURN a")]
    [InlineData("MATCH (a) WITH a RETURN a")]
    [InlineData("OPTIONAL MATCH (a) RETURN a")]
    [InlineData("MATCH (a) MATCH (b) RETURN a, b")]
    [InlineData("MATCH (a) RETURN DISTINCT a.name")]
    [InlineData("MATCH (a) RETURN ALL a.name")]
    [InlineData("MATCH (a) RETURN *")]
    [InlineData("MATCH (a)-[r*1..3]->(b) RETURN a")]
    [InlineData("MATCH (a)-[r]->{1,3}(b) RETURN a")]
    [InlineData("MATCH trail = (a)-[r]->{1,2}(b) RETURN trail")]
    [InlineData("MATCH (a) RETURN a.age + 1 AS next, a.name || '!'")]
    [InlineData("RETURN [x IN [1,2,3] WHERE x > 1 | x * 2]")]
    [InlineData("RETURN [x IN [1,2]], [x IN [] WHERE NULL], [x IN NULL | x]")]
    [InlineData("RETURN [1,2,3][1..2], [1,2][..1], [1,2][1..], [1,2][..]")]
    [InlineData("RETURN [x IN [1,2] | [x IN [x] | x]]")]
    [InlineData("RETURN 1 + 1 AS two")]
    [InlineData("RETURN DISTINCT 1")]
    [InlineData("RETURN ALL 1")]
    [InlineData("MATCH p = (a)-[r]->(b) RETURN p, a.name")]
    [InlineData("MATCH ()-[r:KNOWS]->() RETURN r")]
    [InlineData("MATCH (a)<-[r:KNOWS]-(b) RETURN a, r, b")]
    [InlineData("MATCH (a)-[r]-(b) RETURN a, r, b")]
    [InlineData("MATCH (a)<-[r]->(b) RETURN a")]
    [InlineData("MATCH (a)->(b)<-(c)-(d)<->(e) RETURN a, e")]
    [InlineData("MATCH (n:A|B)-[r:T|U]->(m IS !C) WHERE n IS LABELED A AND r:T RETURN n")]
    [InlineData("MATCH (a)-[r]->(b)-[s]->(c) RETURN a, r, b, s, c")]
    [InlineData("MATCH (a:Person {name: 'Alice'}), (b:Person {name: 'Bob'}) INSERT (a)-[r:KNOWS]->(b) RETURN r")]
    [InlineData("MATCH (a) WHERE a.age >= 18 AND a.name <> 'Bob' RETURN a.name AS name")]
    [InlineData("MATCH (a) WHERE (a.active = TRUE AND (a.score < 10.5)) RETURN a")]
    [InlineData("MATCH (a) WHERE a.age = $age RETURN a")]
    [InlineData("MATCH (a) WHERE @age = a.age RETURN a")]
    [InlineData("MATCH (a) WHERE a.left = a.right RETURN a")]
    [InlineData("MATCH (a) WHERE NULL = a.absent RETURN a")]
    [InlineData("MATCH (n:Person {never_seen:1}) RETURN n.never_seen ORDER BY n.never_seen")]
    [InlineData("MATCH (n:Person) WHERE n.never_seen IS NULL RETURN n[$key], properties(n).never_seen")]
    [InlineData("INSERT (a:Person {name: 'Alice', age: -42, active: TRUE, optional: NULL})")]
    [InlineData("INSERT (a:Person), (b:Person), (a)-[r:KNOWS {weight: .5}]->(b) RETURN a, r, b")]
    [InlineData("INSERT (a:Person {name: 'Alice'}) RETURN a")]
    [InlineData("MATCH (a:Person) DELETE a")]
    [InlineData("MATCH (a:Person) DETACH DELETE a")]
    [InlineData("MATCH (a)-[r]->(b) DELETE r, a")]
    [InlineData("match (a:Person {\"with space\": 'it''s fine'}) return a.\"with space\";")]
    [InlineData("MATCH (\"a\"\"b\":\"L\"\"X\" {\"p\"\"q\": 1}) RETURN \"a\"\"b\".\"p\"\"q\" AS \"c\"\"d\"")]
    [InlineData("/* outer /* inner */ */ MATCH (a) -- comment\n RETURN a")]
    // ISO comments after a pattern keep their meaning when whitespace separates them, and a ')'
    // that closes a predicate is not a pattern element (#1139).
    [InlineData("MATCH (a)-[r]->(b) -- note\nRETURN a")]
    [InlineData("MATCH (a) WHERE (a.age > 1)-- note\nRETURN a")]
    [InlineData("INSERT (a:Person {limit: 2, count: 3, value: 'OPTIONAL MATCH'}) RETURN a.limit")]
    public void SupportedCorpus_ParsesWithoutDiagnostics(string source)
    {
        var statement = Parse(source);
        statement.Diagnostics.ShouldBeEmpty();
        statement.GqlExpression.Text.ShouldBe(source);
    }

    [Theory]
    [InlineData("", "CG00001")]
    [InlineData("MATCH (a RETURN a", "CG00002")]
    [InlineData("MATCH (a:\"a\"\"", "CG00003")]
    [InlineData("MATCH a RETURN a", "CG00002")]
    [InlineData("MATCH (a)-[r->(b) RETURN a", "CG00002")]
    [InlineData("MATCH (a)<--(b) RETURN a", "CG00002")]
    [InlineData("MATCH (a)<-->(b) RETURN a", "CG00002")]
    [InlineData("MATCH (a)-[r]-->(b) RETURN a", "CG00008")]
    [InlineData("MATCH (a)-[r]-> RETURN a", "CG00002")]
    [InlineData("MATCH (a)", "CG00002")]
    [InlineData("MATCH (a) RETURN", "CG00002")]
    [InlineData("MATCH () RETURN *", "CG00002")]
    [InlineData("RETURN *", "CG00002")]
    [InlineData("RETURN DISTINCT", "CG00002")]
    [InlineData("RETURN ALL", "CG00002")]
    [InlineData("MATCH (a) RETURN *, a", "CG00002")]
    [InlineData("RETURN 1 AS", "CG00002")]
    [InlineData("MATCH (is) RETURN is", "CG00002")]
    [InlineData("MATCH (a) WHERE a.age = RETURN a", "CG00002")]
    [InlineData("MATCH (a) WHERE a.age = 2 = 3 RETURN a", "CG00002")]
    [InlineData("MATCH (a) RETURN a; MATCH (b) RETURN b", "CG00002")]
    [InlineData("INSERT (:Person {age: 1, age: 2})", "CG00006")]
    [InlineData("INSERT (:Person {age: 9223372036854775808})", "CG00004")]
    [InlineData("INSERT (:Person {age: 1e999})", "CG00004")]
    [InlineData("INSERT (:Person {age: 1e})", "CG00004")]
    [InlineData("INSERT (:Person {name: 'unterminated})", "CG00003")]
    [InlineData("MATCH (\"unterminated) RETURN a", "CG00003")]
    [InlineData("/* unterminated", "CG00003")]
    [InlineData("MATCH (\"\") RETURN a", "CG00002")]
    [InlineData("MATCH (other.Person) RETURN a", "CG00002")]
    public void MalformedCorpus_ReturnsStableDiagnostic(string source, string code)
    {
        var statement = Parse(source);
        statement.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == code);
        statement.Diagnostics.ShouldAllBe(diagnostic => diagnostic.Start >= 0 && diagnostic.End <= source.Length);
    }

    [Theory]
    [InlineData("MANDATORY MATCH (a) RETURN a")]


    [InlineData("MATCH (a) RETURN a {.name}")]
    [InlineData("INSERT (:Person {tags: [1, 2]})")]
    [InlineData("MATCH (a) DELETE a RETURN a")]
    [InlineData("CALL foo()")]
    [InlineData("USE other")]
    [InlineData("CREATE DATABASE other")]
    [InlineData("CREATE GRAPH other")]
    [InlineData("DROP GRAPH other")]
    [InlineData("ALTER SCHEMA other")]
    [InlineData("SHOW DATABASES")]
    [InlineData("SESSION SET GRAPH other")]
    public void OutsideProfileCorpus_ReportsUnsupportedClause(string source)
    {
        Parse(source).Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CK00001");
    }

    [Fact]
    public void MatchAst_PreservesDirectionsLabelsBindingsAndLiteralProperties()
    {
        var query = Parse("MATCH (a:Person {name: 'Alice'})<-[r:KNOWS {weight: 2}]-(b)-[s]-(c) RETURN a, r, b.name AS friend").GqlExpression;
        query.Matches.Count.ShouldBe(1);
        var path = query.Matches[0];
        path.Nodes.Select(node => node.Variable).ShouldBe(["a", "b", "c"]);
        path.Nodes[0].Labels.ShouldBe(["Person"]);
        path.Nodes[0].Properties["name"].ShouldBeOfType<GqlLiteralExpression>().Value.ShouldBe("Alice");
        path.Relationships[0].Variable.ShouldBe("r");
        path.Relationships[0].Type.ShouldBe("KNOWS");
        path.Relationships[0].Direction.ShouldBe(GqlPatternDirection.Incoming);
        path.Relationships[0].Properties["weight"].ShouldBeOfType<GqlLiteralExpression>().Value.ShouldBe(2L);
        path.Relationships[1].Direction.ShouldBe(GqlPatternDirection.Undirected);
        path.Nodes[0].LabelExpression.ShouldBe(new GqlLabelName("Person"));
        path.Relationships[0].LabelExpression.ShouldBe(new GqlLabelName("KNOWS"));
        path.Nodes[1].LabelExpression.ShouldBeNull();
        path.Relationships[1].LabelExpression.ShouldBeNull();
        query.Projections.Count.ShouldBe(3);
        query.Projections[0].Expression.ShouldBeOfType<GqlVariableExpression>().Variable.ShouldBe("a");
        query.Projections[1].Expression.ShouldBeOfType<GqlVariableExpression>().Variable.ShouldBe("r");
        var projected = query.Projections[2];
        projected.Expression.ShouldBeOfType<GqlPropertyExpression>().Variable.ShouldBe("b");
        projected.Expression.ShouldBeOfType<GqlPropertyExpression>().Property.ShouldBe("name");
        projected.Alias.ShouldBe("friend");
    }

    [Fact]
    public void PredicateAst_PreservesConjunctionAndNormalizedComparison()
    {
        var query = Parse("MATCH (a) WHERE a.age >= 18 AND a.name <> 'Bob' RETURN a").GqlExpression;
        var conjunction = query.Predicate.ShouldBeOfType<GqlLogicalExpression>();
        conjunction.Operator.ShouldBe(GqlLogicalOperator.And);
        conjunction.Operands.Count.ShouldBe(2);
        var age = conjunction.Operands[0].ShouldBeOfType<GqlBinaryExpression>();
        age.Operator.ShouldBe(">=");
        age.Left.ShouldBeOfType<GqlPropertyExpression>().Property.ShouldBe("age");
        age.Right.ShouldBeOfType<GqlLiteralExpression>().Value.ShouldBe(18L);
        conjunction.Operands[1].ShouldBeOfType<GqlBinaryExpression>().Operator.ShouldBe("!=");
    }

    /// <summary>
    /// An AND chain is one n-ary node, as Neo4j's Ands: a group that opens the chain merges into it,
    /// a group in a later position stays nested, and a single comparison is not wrapped.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph.Language] - Predicates: an AND chain is one n-ary node")]
    public void Parse_AndChain_ShouldBuildOneLogicalNode()
    {
        // Act
        var chain = Parse("MATCH (a) WHERE a.x = 1 AND a.x = 2 AND a.x = 3 AND a.x = 4 RETURN a").GqlExpression.Predicate;
        var opening = Parse("MATCH (a) WHERE (a.x = 1 AND a.x = 2) AND a.x = 3 RETURN a").GqlExpression.Predicate;
        var later = Parse("MATCH (a) WHERE a.x = 1 AND (a.x = 2 AND a.x = 3) RETURN a").GqlExpression.Predicate;
        var single = Parse("MATCH (a) WHERE ((a.x = 1)) RETURN a").GqlExpression.Predicate;

        // Assert
        chain.ShouldBeOfType<GqlLogicalExpression>().Operands.Count.ShouldBe(4);
        var merged = opening.ShouldBeOfType<GqlLogicalExpression>();
        merged.Operands.Count.ShouldBe(3);
        merged.Operands.ShouldAllBe(operand => operand is GqlBinaryExpression);
        var nested = later.ShouldBeOfType<GqlLogicalExpression>();
        nested.Operands.Count.ShouldBe(2);
        nested.Operands[1].ShouldBeOfType<GqlLogicalExpression>().Operands.Count.ShouldBe(2);
        single.ShouldBeOfType<GqlBinaryExpression>().Operator.ShouldBe("=");
    }

    [Fact]
    public void MutationAst_PreservesMatchingCreationAndDetachDeletion()
    {
        var create = Parse("MATCH (a:Person), (b:Person) WHERE a.name = 'Alice' INSERT (a)-[r:KNOWS]->(b) RETURN r").GqlExpression;
        create.Matches.Count.ShouldBe(2);
        create.Creates.Single().Relationships.Single().Type.ShouldBe("KNOWS");
        create.DeleteVariables.ShouldBeEmpty();
        create.DetachDelete.ShouldBeFalse();
        var delete = Parse("MATCH (a:Person) DETACH DELETE a").GqlExpression;
        delete.DeleteVariables.ShouldBe(["a"]);
        delete.DetachDelete.ShouldBeTrue();
    }

    [Fact]
    public void SignedIntegerBoundariesAndEscapedString_PreserveValues()
    {
        var properties = Parse("INSERT (:P {min: -9223372036854775808, max: 9223372036854775807, text: 'a''b', n: -2.5e2})")
            .GqlExpression.Creates.Single().Nodes.Single().Properties;
        properties["min"].ShouldBeOfType<GqlLiteralExpression>().Value.ShouldBe(long.MinValue);
        properties["max"].ShouldBeOfType<GqlLiteralExpression>().Value.ShouldBe(long.MaxValue);
        properties["text"].ShouldBeOfType<GqlLiteralExpression>().Value.ShouldBe("a'b");
        properties["n"].ShouldBeOfType<GqlLiteralExpression>().Value.ShouldBe(-250d);
    }

    [Fact]
    public void DiagnosticSpan_UsesAbsoluteUtf16OffsetAndOneBasedLine()
    {
        const string source = "MATCH (a)\nRETURN a CALL p";
        var diagnostic = Parse(source).Diagnostics.Single();
        diagnostic.Code.ShouldBe("CK00001");
        diagnostic.Start.ShouldBe(source.IndexOf("CALL", StringComparison.Ordinal));
        diagnostic.End.ShouldBe(diagnostic.Start + 4);
        diagnostic.Line.ShouldBe(2);
        diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
    }

    /// <summary>
    /// A path pattern keeps its 64-relationship bound (CG00005). Predicates have no count or depth
    /// limit (#1139 follow-up): a 10,000-comparison AND chain is one node, and parentheses nest
    /// as deep as the stack allows (GqlLabelChainParserTests covers the stack).
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph.Language] - Bounds: only the 64-relationship path is bounded")]
    public void Parse_LongPredicateAndLongPath_ShouldBoundOnlyThePath()
    {
        Parse("MATCH (a)" + string.Concat(Enumerable.Repeat("-[]->()", 65)) + " RETURN a")
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG00005");
        Parse("MATCH (a)" + string.Concat(Enumerable.Repeat("-[]->()", 64)) + " RETURN a").Diagnostics.ShouldBeEmpty();
        var chain = Parse("MATCH (a) WHERE " + string.Join(" AND ", Enumerable.Repeat("a.x = 1", 10_000)) + " RETURN a");
        chain.Diagnostics.ShouldBeEmpty();
        chain.GqlExpression.Predicate.ShouldBeOfType<GqlLogicalExpression>().Operands.Count.ShouldBe(10_000);
        var deep = Parse("MATCH (a) WHERE " + new string('(', 300) + "a.x = 1" + new string(')', 300) + " RETURN a");
        deep.Diagnostics.ShouldBeEmpty();
        deep.GqlExpression.Predicate.ShouldBeOfType<GqlBinaryExpression>();
    }

    [Fact]
    public async Task ParserInstance_ResetsDiagnosticsAndSerializesConcurrentCalls()
    {
        var parser = new GqlQueryParser();
        parser.Parse("MATCH (").Diagnostics.ShouldNotBeEmpty();
        parser.Parse("MATCH (a) RETURN a").Diagnostics.ShouldBeEmpty();
        await Task.WhenAll(Enumerable.Range(0, 12).Select(index => Task.Run(() =>
        {
            string source = $"INSERT (a:P {{number: {index}}}) RETURN a";
            var parsed = (GqlQueryStatement)parser.Parse(source);
            parsed.Diagnostics.ShouldBeEmpty();
            parsed.GqlExpression.Text.ShouldBe(source);
            parsed.GqlExpression.Creates[0].Nodes[0].Properties["number"].ShouldBeOfType<GqlLiteralExpression>().Value.ShouldBe((long)index);
        })));
    }

    private static GqlQueryStatement Parse(string source) => (GqlQueryStatement)new GqlQueryParser().Parse(source);
}
