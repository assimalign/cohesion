using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GqlCallDeletedEntityTests
{
    private readonly ITestOutputHelper _output;

    public GqlCallDeletedEntityTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public static IEnumerable<object[]> DuplicateTargets()
    {
        const string cartesian = "MATCH (n:V), (m:V) ";
        yield return ["V", cartesian + "CALL (n) { DETACH DELETE n }", cartesian + "DETACH DELETE n", "", 3L];
        yield return ["V", cartesian + "CALL (m) { DETACH DELETE m } RETURN 1", cartesian + "DETACH DELETE m FILTER TRUE RETURN 1", "1;1;1;1;1;1;1;1;1", 3L];
        const string collected = "MATCH (n:V) WITH collect(n) AS ns ";
        yield return ["V", collected + "FOR i IN [0,1,2] CALL (ns,i) { FOR m IN [ns[i]] DETACH DELETE m }",
            collected + "FOR m IN ns DETACH DELETE m", "", 3L];
        yield return ["V", collected + "FOR i IN [0,0,1] CALL (ns,i) { FOR m IN [ns[i]] DETACH DELETE m }",
            "MATCH (m:V) WHERE m.k=1 OR m.k=2 DETACH DELETE m", "", 2L];
        yield return ["V", "MATCH (n:V) CALL (n) { DETACH DELETE n } CALL (n) { DETACH DELETE n }",
            "MATCH (n:V) DETACH DELETE n", "", 3L];
        yield return ["V", "MATCH (n:V) CALL (n) { DETACH DELETE n } DETACH DELETE n",
            "MATCH (n:V) DETACH DELETE n", "", 3L];
        yield return ["V", "MATCH (n:V) WITH {a:n} AS mp FOR x IN [1,2] CALL (mp) { FOR m IN [mp.a] DETACH DELETE m }",
            "MATCH (n:V) DETACH DELETE n", "", 3L];
        yield return ["V", "MATCH (n:V) WITH n,{a:n} AS mp CALL (n) { DELETE n } FOR m IN [mp.a] DELETE m",
            "MATCH (n:V) DELETE n", "", 3L];
        yield return ["V", "MATCH (n:V) WITH [n] AS ns FOR m IN ns FOR x IN [1,2] CALL (m) { DELETE m }",
            "MATCH (n:V) DELETE n", "", 3L];
        const string repeated = "MATCH (n:P) FOR x IN [1,2] ";
        yield return ["P", repeated + "CALL (n) { DELETE n } RETURN x", repeated + "DELETE n FILTER TRUE RETURN x", "1;2", 1L];
        yield return ["P", "MATCH (n:P) WITH n,{v:[[n]]} AS nested FOR x IN [1,2] CALL (*) { DELETE n } RETURN x",
            repeated + "DELETE n FILTER TRUE RETURN x", "1;2", 1L];
        foreach (string direction in new[] { "->", "-" })
        {
            string anonymous = $"MATCH (a:A)-[:R]{direction}(b:B) ";
            string edge = $"MATCH (a:A)-[r:R]{direction}(b:B)";
            yield return ["AB", anonymous + "CALL (a) { DETACH DELETE a }", anonymous + "DETACH DELETE a", "", 1L];
            yield return ["AB", anonymous + "CALL (a,b) { DETACH DELETE a RETURN b.k AS y } RETURN y",
                anonymous + "DETACH DELETE a FILTER TRUE RETURN b.k", "1;2", 1L];
            yield return ["AB", edge + ", (x:B) CALL (r) { DELETE r }", edge + ", (x:B) DELETE r", "", 2L];
            string path = $"MATCH p=(a:A)-[r:R]{direction}(b:B) ";
            yield return ["AB", path + "CALL (p,a) { DETACH DELETE a }", path + "DETACH DELETE a", "", 1L];
            yield return ["AB", edge + " CALL (a,r) { DETACH DELETE a DELETE r }", edge + " DETACH DELETE a DELETE r", "", 1L];
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - repeated CALL delete targets agree with a plain mutation for rows, count and graph (#1807)")]
    [MemberData(nameof(DuplicateTargets))]
    public async Task Execute_RepeatedDeleteTarget_ShouldMatchPlainStatementAsync(string setup, string statement, string plain,
        string expectedRows, long expectedAffected)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("repeated-delete", new());
        var actualDb = await engine.CreateDatabaseAsync("actual", token);
        var plainDb = await engine.CreateDatabaseAsync("plain", token);
        await using var actual = await actualDb.CreateSessionAsync(token);
        await using var reference = await plainDb.CreateSessionAsync(token);
        await GraphCallOracle.SeedDeleteTargetsAsync(actual, setup, token);
        await GraphCallOracle.SeedDeleteTargetsAsync(reference, setup, token);

        // Act
        var result = await GraphCallOracle.ExecuteAsync(actual, statement, token);
        var oracle = await GraphCallOracle.ExecuteAsync(reference, plain, token);

        // Assert
        result.Rows.ShouldBe(oracle.Rows);
        string.Join(";", result.Rows).ShouldBe(expectedRows);
        result.Affected.ShouldBe(oracle.Affected);
        result.Affected.ShouldBe(expectedAffected);
        (await GraphCallOracle.CaptureAsync(actualDb, actual, token)).ShouldBe(await GraphCallOracle.CaptureAsync(plainDb, reference, token));
        if (setup == "V" && expectedAffected == 2)
        {
            (await GraphCallOracle.ExecuteAsync(actual, "MATCH (n:V) RETURN count(*)", token)).Rows.ShouldBe(new[] { "1" });
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - returning the deleted variable inside CALL reports its scope error at DELETE (#1807)")]
    public async Task Execute_DeletedVariableReturnedInSameBody_ShouldLocateUnboundVariableAsync()
    {
        // Arrange
        const string statement = "MATCH (n:V) CALL (n) { DETACH DELETE n RETURN n AS m } RETURN count(*)";
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("deleted-scope", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(statement, cancellationToken: token));

        // Assert
        var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CG03003");
        diagnostic.Message.ShouldBe("Variable 'n' is not bound.");
        diagnostic.Start.ShouldBe(23);
    }

    public static IEnumerable<object[]> DeletedUses()
    {
        const string nodes = "MATCH (n:V) CALL (n) { DETACH DELETE n } ";
        foreach (string use in new[]
        {
            "RETURN n.k", "RETURN n IS LABELED V", "RETURN labels(n)", "RETURN element_id(n)",
            "SET n.k=9", "REMOVE n.k", "MATCH (n) RETURN 1", "INSERT (n)-[:R]->(:V)",
            "MERGE (n)-[:R]->(:V)", "RETURN n", "RETURN [n]", "RETURN {v:[[n]]}", "RETURN collect(n)",
        })
        {
            yield return ["V", nodes + use, nodes.Length];
        }
        yield return ["V", nodes + "RETURN EXISTS { MATCH (n) }", nodes.Length + "RETURN ".Length];
        const string repeated = "MATCH (n:V) FOR x IN [1,2] CALL (n,x) { ";
        yield return ["V", repeated + "SET n.x=x DETACH DELETE n }", repeated.Length];
        const string indexed = "MATCH (n:V) WITH [n] AS ns FOR x IN [1,2] CALL (ns) { FOR m IN [ns[0]] ";
        yield return ["V", indexed + "SET m.k=9 DETACH DELETE m }", indexed.Length];
        const string member = "MATCH (n:V) WITH {a:n} AS mp FOR x IN [1,2] CALL (mp) { FOR m IN [mp.a] ";
        yield return ["V", member + "REMOVE m.k DETACH DELETE m }", member.Length];
        foreach (string direction in new[] { "->", "-" })
        {
            string edges = $"MATCH p=(a:A)-[r:R]{direction}(b:B) CALL (r) {{ DELETE r }} ";
            foreach (string use in new[] { "RETURN r.k", "RETURN type(r)", "SET r.k=9", "REMOVE r.k",
                         "MATCH ()-[r]->() RETURN 1", "RETURN r", "RETURN p", "RETURN [{path:p}]", "RETURN path_length(p)" })
            {
                yield return ["AB", edges + use, edges.Length];
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - inspecting a deleted CALL entity reports the use site and rolls back every visible write (#1807)")]
    [MemberData(nameof(DeletedUses))]
    public async Task Execute_DeletedEntityUse_ShouldLocateFailureAndRestoreGraphAsync(string setup, string statement, int firstUseOffset)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("deleted-use", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await GraphCallOracle.SeedDeleteTargetsAsync(session, setup, token);
        var before = await GraphCallOracle.CaptureAsync(database, session, token);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(statement, cancellationToken: token));

        // Assert
        var diagnostic = error.Diagnostics.Single(item => item.Severity == DiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe("CG03003", statement);
        diagnostic.Message.ShouldBe("The entity was deleted earlier in this statement.", statement);
        diagnostic.Start.ShouldNotBeNull();
        diagnostic.End.ShouldNotBeNull();
        int useEnd = statement.Length;
        int nextDelete = statement.IndexOf(" DETACH DELETE", firstUseOffset, StringComparison.Ordinal);
        if (nextDelete >= 0) { useEnd = nextDelete; }
        else if (statement.AsSpan(firstUseOffset).StartsWith("MATCH", StringComparison.Ordinal))
        { useEnd = statement.LastIndexOf("RETURN", StringComparison.Ordinal); }
        diagnostic.Start!.Value.ShouldBeInRange(firstUseOffset, useEnd - 1);
        diagnostic.End!.Value.ShouldBeInRange(diagnostic.Start.Value + 1, useEnd);
        (await GraphCallOracle.CaptureAsync(database, session, token)).ShouldBe(before);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - nullness, identity, counting and container size can consume a deleted CALL binding (#1807)")]
    [InlineData("RETURN n IS NULL", "False;False;False")]
    [InlineData("RETURN n=n", "True;True;True")]
    [InlineData("RETURN count(n)", "3")]
    [InlineData("RETURN size([n])", "1;1;1")]
    [InlineData("WITH collect(n) AS ns RETURN size(ns)", "3")]
    public async Task Execute_DeletedEntityWithoutInspectingPayload_ShouldPreserveScalarResultsAsync(string tail, string expected)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("carry-deleted", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await GraphCallOracle.SeedDeleteTargetsAsync(session, "V", token);

        // Act
        var result = await GraphCallOracle.ExecuteAsync(session, "MATCH (n:V) CALL (n) { DELETE n } " + tail, token);

        // Assert
        string.Join(";", result.Rows).ShouldBe(expected);
        result.Affected.ShouldBe(3);
        (await GraphCallOracle.ExecuteAsync(session, "MATCH (n:V) RETURN count(*)", token)).Rows.ShouldBe(new[] { "0" });
    }

    public static IEnumerable<object[]> RepeatedBodies()
    {
        foreach (string body in new[]
        {
            "INSERT (n)-[:Added {k:x}]->(:Made {k:x})",
            "CREATE (:Made {k:n.k})",
            "MERGE (n)-[:Seen]->(z:Made {k:x}) ON CREATE SET z.v=1 ON MATCH SET z.v=z.v+1",
            "SET n.v=n.v+1",
            "REMOVE n.v",
            "DETACH DELETE n",
            "SET n:Seen INSERT (n)-[:Added {k:x}]->(a:Made {k:x}) REMOVE n.v MATCH (a)-[r:Added]-(b) SET r.v=x+1",
        })
        {
            yield return [body, false];
            yield return [body, true];
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - a repeated outer entity agrees with explicit sequential calls for every write kind (#1807)")]
    [MemberData(nameof(RepeatedBodies))]
    public async Task Execute_GeneratedRepeatedEntityInputs_ShouldMatchRecordedSequentialOracleAsync(string body, bool returns)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-identity-oracle", new());
        var random = new Random(1807);
        for (int sample = 0; sample < 2; sample++)
        {
            var actualDb = await engine.CreateDatabaseAsync("actual" + sample, token);
            var referenceDb = await engine.CreateDatabaseAsync("reference" + sample, token);
            await using var actual = await actualDb.CreateSessionAsync(token);
            await using var reference = await referenceDb.CreateSessionAsync(token);
            string seed = "INSERT " + string.Join(",", Enumerable.Range(0, 3).Select(k => $"(:V {{k:{k},v:{random.Next(4)}}})"));
            foreach (var session in new[] { actual, reference })
            {
                await session.ExecuteAsync(seed, cancellationToken: token);
                await session.ExecuteAsync("MATCH (a:V {k:0}),(b:V {k:1}) INSERT (a)-[:Seed]->(b)", cancellationToken: token);
                await GraphSchema.Open(session.Database, session).CreateIndexAsync("V", "by_key", "k", token);
            }
            int repeat = random.Next(3);
            int[] inputs = [repeat, (repeat + 1) % 3, repeat, random.Next(3), repeat];
            string export = returns ? " RETURN x AS y" : "";
            string source = $"FOR key IN [{string.Join(",", inputs)}] MATCH (n:V {{k:key}}) LET x=key " +
                $"CALL (n,x) {{ {body}{export} }} RETURN x" + (returns ? ",y" : "");

            // Act: record the root input before deleting anything, then reselect its entity by
            // stable key in each separate reference statement. An already deleted key supplies
            // a null DELETE target, keeping the scalar input row and adding zero affected nodes.
            var result = await GraphCallOracle.ExecuteAsync(actual, source, token);
            long expectedAffected = 0;
            var expectedRows = new List<string>();
            await using (var transaction = await reference.BeginTransactionAsync(token))
            {
                foreach (int key in inputs)
                {
                    bool deletion = body == "DETACH DELETE n";
                    string match = deletion ? "OPTIONAL MATCH" : "MATCH";
                    string boundary = deletion && returns ? " FILTER TRUE" : "";
                    string statement = $"LET x={key} {match} (n:V {{k:x}}) {body}{boundary}{export}";
                    var invocation = await GraphCallOracle.ExecuteAsync(reference, statement, token);
                    expectedAffected += invocation.Affected;
                    if (returns) { expectedRows.AddRange(invocation.Rows.Select(row => $"{key}|{row}")); }
                    else { expectedRows.Add(key.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
                }
                await transaction.CommitAsync(token);
            }

            // Assert
            _output.WriteLine($"seed=1807 sample={sample} statement={source} oracle_affected={expectedAffected} oracle_rows=[{string.Join(";", expectedRows)}]");
            result.Rows.ShouldBe(expectedRows.ToArray(), source);
            result.Affected.ShouldBe(expectedAffected, source);
            (await GraphCallOracle.CaptureAsync(actualDb, actual, token)).ShouldBe(await GraphCallOracle.CaptureAsync(referenceDb, reference, token), source);
        }
    }
}
