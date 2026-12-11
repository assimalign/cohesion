using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GqlWritingCallTests
{
    private readonly ITestOutputHelper _output;

    public GqlWritingCallTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public static IEnumerable<object[]> Bodies()
    {
        foreach (var item in new (string Body, string Projection)[] {
            ("INSERT (n:P {k:x,t:'aaa'})", "n.k"),
            ("CREATE (a:P {k:x})-[:R {v:1}]->(:P {k:1})", "a.k"),
            ("MERGE (n:P {k:x}) ON CREATE SET n.v=1 ON MATCH SET n.v=COALESCE(n.v,0)+1", "n.v"),
            ("MATCH (n:P {k:x}) SET n.v=COALESCE(n.v,0)+1,n.t='bbb'", "n.v"),
            ("MATCH (n:P {k:x}) REMOVE n.v,n.t", "n.k"),
            ("MATCH (n:P {k:x}) DETACH DELETE n", "x"),
            ("MATCH (n:P {k:x}) SET n:Seen INSERT (n)-[r:R {v:x}]->(a:P {k:x}) REMOVE n.v MATCH (a)-[r2:R]-(b) SET r2.v=x+1", "b.k"),
        })
        {
            foreach (bool correlated in new[] { false, true })
            {
                yield return [item.Body, item.Projection, correlated, false];
                yield return [item.Body, item.Projection, correlated, true];
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - writing CALL agrees with one recorded statement per input in a transaction (#1807)")]
    [MemberData(nameof(Bodies))]
    public async Task Execute_GeneratedWritingCalls_ShouldMatchSequentialStatementsAsync(string body, string projection,
        bool correlated, bool returns)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-oracle", new());
        var random = new Random(1807);
        for (int sample = 0; sample < 2; sample++)
        {
            var actualDb = await engine.CreateDatabaseAsync("actual" + sample, token);
            var oracleDb = await engine.CreateDatabaseAsync("oracle" + sample, token);
            await using var actual = await actualDb.CreateSessionAsync(token);
            await using var oracle = await oracleDb.CreateSessionAsync(token);
            string initial = string.Join(",", Enumerable.Range(0, 4).Select(_ => random.Next(3)));
            foreach (var session in new[] { actual, oracle })
            {
                await session.ExecuteAsync($"FOR k IN [{initial}] INSERT (:P {{k:k,v:k,t:'ccc'}})", cancellationToken: token);
                await GraphSchema.Open(session.Database, session).CreateIndexAsync("P", "by_key", "k", token);
                await session.ExecuteAsync("CREATE TEXT INDEX by_text FOR (n:P) ON (n.t)", cancellationToken: token);
            }
            int[] keys = [3, random.Next(3), 3, random.Next(3)];
            string export = returns ? $" RETURN {projection} AS y" : "";
            string local = correlated ? "" : "LET x=2 ";
            string statement = $"FOR x IN [{string.Join(",", keys)}] CALL {(correlated ? "(x)" : "()")} {{ {local}{body}{export} }} RETURN x" +
                (returns ? ",y" : "");

            // Act
            var observed = await GraphCallOracle.ExecuteAsync(actual, statement, token);
            var expected = new List<string>();
            long affected = 0;
            await using (var transaction = await oracle.BeginTransactionAsync(token))
            {
                foreach (int key in keys)
                {
                    // An ordinary DELETE needs an intervening stage before WITH or RETURN.
                    string boundary = returns && body.EndsWith("DELETE n", StringComparison.Ordinal) ? " FILTER TRUE" : "";
                    var invocation = await GraphCallOracle.ExecuteAsync(oracle, $"LET x={(correlated ? key : 2)} {body}{boundary}{export}", token);
                    affected += invocation.Affected;
                    if (returns) { expected.AddRange(invocation.Rows.Select(row => $"{key}|{row}")); }
                    else { expected.Add(key.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
                }
                await transaction.CommitAsync(token);
            }

            // Assert
            _output.WriteLine($"seed=1807 sample={sample} initial={initial} input={string.Join(",", keys)} statement={statement} " +
                $"oracle_affected={affected} oracle_rows=[{string.Join(";", expected)}]");
            observed.Rows.ShouldBe(expected.ToArray(), statement);
            observed.Affected.ShouldBe(affected, statement);
            (await GraphCallOracle.CaptureAsync(actualDb, actual, token))
                .ShouldBe(await GraphCallOracle.CaptureAsync(oracleDb, oracle, token), statement);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - writing CALL reads prior invocations and both MATCH tables are Halloween safe (#1807)")]
    public async Task Execute_ScansBeforeWrites_ShouldFreezeInputsAndObserveEarlierWritesAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-visibility", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);

        // Act / Assert
        (await GraphCallOracle.ExecuteAsync(session, "FOR x IN [1,2,3] CALL (x) { MATCH (n:Fresh) WITH count(*) AS seen INSERT (:Fresh {k:x}) RETURN seen AS prior } RETURN prior", token))
            .Rows.ShouldBe(new[] { "0", "1", "2" });
        (await GraphCallOracle.ExecuteAsync(session, "MATCH (n:Fresh) CALL () { INSERT (:Fresh) } RETURN count(*)", token))
            .Rows.ShouldBe(new[] { "3" });
        (await GraphCallOracle.ExecuteAsync(session, "CALL () { MATCH (n:Fresh) INSERT (:Fresh) }", token)).Affected.ShouldBe(6);
        (await GraphCallOracle.ExecuteAsync(session, "MATCH (n:Fresh) RETURN count(*)", token)).Rows.ShouldBe(new[] { "12" });
        (await GraphCallOracle.ExecuteAsync(session, "FOR k IN [2,2,1,2] CALL (k) { MERGE (n:Key {k:k}) RETURN n.k AS y } RETURN y", token))
            .Rows.ShouldBe(new[] { "2", "2", "1", "2" });
        (await GraphCallOracle.ExecuteAsync(session, "MATCH (n:Key) RETURN n.k ORDER BY n.k", token)).Rows.ShouldBe(new[] { "1", "2" });
        (await GraphCallOracle.ExecuteAsync(session, "FOR x IN [1,2,3] CALL (x) { MATCH (n:Temp) DELETE n NEXT INSERT (:Temp {k:x}) } RETURN x", token))
            .Rows.ShouldBe(new[] { "1", "2", "3" });
        (await GraphCallOracle.ExecuteAsync(session, "MATCH (n:Temp) RETURN n.k", token)).Rows.ShouldBe(new[] { "3" });
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - unit CALL keeps each input for zero, one and many inner rows (#1807)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_UnitCall_ShouldPreserveCardinalityAndConcludeWithoutRowsAsync(bool optional)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("unit", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("FOR k IN [1,2,2] INSERT (:P {k:k})", cancellationToken: token);
        string call = "FOR x IN [0,1,2] " + (optional ? "OPTIONAL " : "") + "CALL (x) { MATCH (n:P {k:x}) SET n.v=x }";

        // Act / Assert
        var rows = await GraphCallOracle.ExecuteAsync(session, call + " RETURN x", token);
        rows.Rows.ShouldBe(new[] { "0", "1", "2" });
        rows.Affected.ShouldBe(3);
        var last = await session.ExecuteAsync(call, cancellationToken: token);
        (last is DatabaseResultSet).ShouldBeFalse();
        if (optional) { last.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CG01025"); }
        (await GraphCallOracle.ExecuteAsync(session, "FOR x IN [] CALL () { INSERT (:Skipped) } RETURN x", token)).Rows.ShouldBeEmpty();
        (await GraphCallOracle.ExecuteAsync(session, "MATCH (n:Skipped) RETURN count(*)", token)).Rows.ShouldBe(new[] { "0" });
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - writing CALL composes through nested calls, projection boundaries and NEXT (#1807)")]
    [InlineData("RETURN 2 AS x NEXT CALL (x) { INSERT (n:P {k:x}) RETURN n.k AS y } RETURN y", "2")]
    [InlineData("LET x=2 CALL (x) { CALL (x) { INSERT (n:P {k:x}) RETURN n.k AS z } RETURN z+1 AS y } RETURN y", "3")]
    [InlineData("CALL () { INSERT (:P {k:2}) } NEXT MATCH (n:P) RETURN n.k", "2")]
    [InlineData("FOR x IN [0,1] OPTIONAL CALL (x) { FILTER x=1 INSERT (n:P {k:x}) RETURN n.k AS y } RETURN x,COALESCE(y,9)", "0|9;1|1")]
    [InlineData("CALL () { INSERT (:P {k:2}) RETURN 3 AS n } RETURN n NEXT MATCH (p:P) RETURN n+p.k", "5")]
    public async Task Execute_WritingScopeBoundaries_ShouldSeeMaterializedWritesAsync(string statement, string expected)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-scope", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        // Act
        var result = await GraphCallOracle.ExecuteAsync(session, statement, token);
        // Assert
        string.Join(";", result.Rows).ShouldBe(expected);
        result.Affected.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - reading properties of a deleted CALL binding undoes the deletion (#1807)")]
    [InlineData("MATCH (n:P) CALL (n) { DELETE n } RETURN n.k")]
    [InlineData("MATCH (n:P) WITH [n] AS ns CALL (ns) { FOR m IN ns DELETE m } RETURN ns[0].k")]
    public async Task Execute_DeletedOuterEntity_ShouldRejectUseAndUndoDeletionAsync(string statement)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-delete", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("INSERT (:P {k:1})", cancellationToken: token);
        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(statement, cancellationToken: token));
        // Assert
        var diagnostic = error.Diagnostics.Single(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe("CG03003");
        diagnostic.Message.ShouldBe("The entity was deleted earlier in this statement.");
        diagnostic.Start!.Value.ShouldBeGreaterThanOrEqualTo(statement.LastIndexOf("RETURN", StringComparison.Ordinal));
        diagnostic.End!.Value.ShouldBeGreaterThan(diagnostic.Start.Value);
        (await GraphCallOracle.ExecuteAsync(session, "MATCH (n:P) RETURN n.k", token)).Rows.ShouldBe(new[] { "1" });
        var unused = await GraphCallOracle.ExecuteAsync(session, "MATCH (n:P) CALL (n) { DELETE n } RETURN 1", token);
        unused.Rows.ShouldBe(new[] { "1" });
        unused.Affected.ShouldBe(1);
        (await GraphCallOracle.ExecuteAsync(session, "MATCH (n:P) RETURN count(*)", token)).Rows.ShouldBe(new[] { "0" });
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - writing CALL in a composite refuses at the offending clause and keeps the session (#1807)")]
    [InlineData("RETURN 0 AS y UNION ALL CALL () { INSERT (:P) RETURN 1 AS z } RETURN z AS y", "CALL")]
    [InlineData("CALL () { RETURN 0 AS y OTHERWISE INSERT (:P) RETURN 1 AS y } RETURN y", "INSERT")]
    public async Task Plan_CompositeWritingCall_ShouldRejectBeforeExecutionAsync(string source, string marker)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-refusal", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        // Act / Assert
        foreach (var prefix in new[] { "", "EXPLAIN " })
        {
            string statement = prefix + source;
            var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(statement, cancellationToken: token));
            var diagnostic = error.Diagnostics.Single(item => item.Severity == DiagnosticSeverity.Error);
            diagnostic.Code.ShouldBe("CG05033");
            diagnostic.Start.ShouldBe(statement.IndexOf(marker, StringComparison.Ordinal));
            (await GraphCallOracle.ExecuteAsync(session, "MATCH (n) RETURN count(*)", token)).Rows.ShouldBe(new[] { "0" });
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - EXPLAIN describes writing and unit Apply without executing (#1807)")]
    [InlineData("CALL () { INSERT (:P) RETURN 1 AS y } RETURN y",
        "0:root:Pipeline;1:0:WriteApply;2:1:Insert;3:2:InsertPath;4:3:InsertNode;5:2:Project;6:0:Return;7:6:Project")]
    [InlineData("CALL () { INSERT (:P) }", "0:root:Pipeline;1:0:UnitApply;2:1:Insert;3:2:InsertPath;4:3:InsertNode")]
    public async Task Explain_WritingCall_ShouldDescribeNestedOperatorsAsync(string source, string expected)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-explain", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        // Act
        await using var plan = (DatabasePlanDescription)await session.ExecuteAsync("EXPLAIN " + source, cancellationToken: token);
        var operators = new List<string>();
        await foreach (var row in plan.GetRowsAsync(token))
        {
            if (operators.Count == 0) { ((string)row.GetValue(5)!).ShouldContain("writes=True", Case.Sensitive); }
            operators.Add($"{row.GetValue(0)}:{row.GetValue(1) ?? "root"}:{row.GetValue(2)}");
        }
        // Assert
        string.Join(";", operators).ShouldBe(expected);
        (await GraphCallOracle.ExecuteAsync(session, "MATCH (n) RETURN count(*)", token)).Rows.ShouldBe(new[] { "0" });
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - paths and catalog mutation admission see through nested writing calls (#1807)")]
    public async Task Execute_NestedWritingCall_ShouldRejectReadOnlyRequestsAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-classify", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        const string source = "CALL () { CALL () { INSERT (n:P) RETURN n AS entity } RETURN entity } RETURN entity";
        var query = GraphQueryRequest.FromGql(source).Statement.GqlExpression;
        var catalog = new GqlQueryExpression(query.Stages) { CatalogSurface = GqlCatalogSurface.Labels };
        // Act / Assert
        var paths = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(GraphPathsQueryRequest.FromGql(source), token));
        paths.Diagnostics.Single(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Code.ShouldBe("CG05001");
        var write = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(new GraphQueryRequest(new GqlQueryStatement(catalog)), token));
        write.Diagnostics.Single(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Code.ShouldBe("CG00007");
        (await GraphCallOracle.ExecuteAsync(session, "MATCH (n) RETURN count(*)", token)).Rows.ShouldBe(new[] { "0" });
    }


    [Fact(DisplayName = "Cohesion Test [Graph] - read-only unit CALL is refused before visiting any matched row (#1807)")]
    public async Task Execute_ReadOnlyUnit_ShouldRejectBeforeVisitingInnerRowsAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        var visited = new List<long>();
        var builder = GraphDatabaseEngine.CreateBuilder("read-unit");
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("record_key", value => { visited.Add(value); return value; }));
        await using var engine = await builder.BuildAsync(token);
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("FOR k IN [1,2,2] INSERT (:P {k:k})", cancellationToken: token);
        const string call = "FOR x IN [0,1,2] CALL (x) { MATCH (n:P {k:x}) FILTER record_key(n.k)>0 }";
        // Act / Assert
        foreach (string suffix in new[] { "", " RETURN x" })
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(call + suffix, cancellationToken: token));
            var error = failure.Diagnostics.ShouldHaveSingleItem();
            error.Code.ShouldBe("CG00002");
            error.Start.ShouldBe(call.IndexOf("FILTER", StringComparison.Ordinal));
            error.Length.ShouldBe("FILTER record_key(n.k)>0".Length);
        }
        visited.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - later invocations refresh entity imports and downstream aliases (#1807)")]
    public async Task Execute_UpdatedAliases_ShouldKeepReturnedScalarsAndReadFinalPropertiesAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-aliases", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("INSERT (:P {k:0})", cancellationToken: token);
        // Act
        var result = await GraphCallOracle.ExecuteAsync(session,
            "MATCH (n:P) WITH n,[n] AS nodes,{v:n} AS holder FOR x IN [1,2] " +
            "CALL (n) { SET n.k=n.k+1 RETURN n.k AS seen } LET held=holder.v RETURN x,seen,n.k,nodes[0].k,held.k", token);
        // Assert
        result.Rows.ShouldBe(new[] { "1|1|2|2|2", "2|2|2|2|2" });
        result.Affected.ShouldBe(2);
    }
}
