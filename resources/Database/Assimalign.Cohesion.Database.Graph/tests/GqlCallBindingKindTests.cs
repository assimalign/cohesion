using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GqlCallBindingKindTests
{
    private const string InitialNodes = "1|NULL;2|NULL;3|NULL";

    [Theory(DisplayName = "Cohesion Test [Graph] - CALL preserves binding kinds inside its body and in neighboring clauses (#1807)")]
    [InlineData("mp", "LET m = mp.a DELETE m", "CG03003", InitialNodes)]
    [InlineData("ns", "LET m = ns[0] SET m.x = 1", "CG03003", InitialNodes)]
    [InlineData("ns", "LET m = ns[0] MATCH (m) RETURN count(*) AS total", "CG03003", InitialNodes)]
    [InlineData("ns", "WITH ns[0] AS m DELETE m", "CG03003", InitialNodes)]
    [InlineData("ns", "FOR m IN [ns[0]] DETACH DELETE m", null, "")]
    [InlineData("ns", "FOR m IN ns SET m.x = 1", null, "1|1;2|1;3|1")]
    public async Task Execute_SameClauseAroundCall_ShouldPreserveBindingKindAsync(
        string import, string clause, string? expectedCode, string expectedNodes)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-binding-kinds", new());
        string input = import == "mp" ? "MATCH (n:V) WITH n, {a:n} AS mp " : "MATCH (n:V) WITH [n] AS ns ";
        const string returnRow = " FILTER TRUE RETURN 1 AS seen";
        bool counts = clause.EndsWith("AS total", StringComparison.Ordinal);
        string direct = clause + (counts ? "" : returnRow);
        var statements = new[]
        {
            (Name: "plain", Query: input + direct),
            (Name: "unrelated", Query: input + "CALL () { INSERT (:Z) } " + direct),
            (Name: "inner", Query: input + $"CALL ({import}) {{ {clause} }}" + (counts ? " RETURN sum(total) AS total" : returnRow)),
        };

        // Act
        var results = new List<(string? Code, string[] Rows, long? Affected, string Nodes, string[] ZCount)>();
        foreach (var statement in statements)
        {
            var database = await engine.CreateDatabaseAsync(statement.Name, token);
            await using var session = await database.CreateSessionAsync(token);
            await GraphCallOracle.SeedDeleteTargetsAsync(session, "V", token);
            string? code = null;
            string[] rows = [];
            long? affected = null;
            try
            {
                (rows, affected) = await GraphCallOracle.ExecuteAsync(session, statement.Query, token);
            }
            catch (DatabaseException error)
            {
                code = error.Diagnostics.Single(item => item.Severity == DiagnosticSeverity.Error).Code;
            }
            var nodes = await GraphCallOracle.ExecuteAsync(session, "MATCH (v:V) RETURN v.k,v.x ORDER BY v.k", token);
            var z = await GraphCallOracle.ExecuteAsync(session, "MATCH (z:Z) RETURN count(*)", token);
            results.Add((code, rows, affected, string.Join(";", nodes.Rows), z.Rows));
        }

        // Assert
        results.Select(result => result.Code).ToArray().ShouldBe(new[] { expectedCode, expectedCode, expectedCode });
        for (int i = 0; i < statements.Length; i++)
        {
            var statement = statements[i];
            var result = results[i];
            int zCount = expectedCode is null && statement.Name == "unrelated" ? 3 : 0;
            result.Nodes.ShouldBe(expectedNodes, statement.Query);
            result.ZCount.ShouldBe(new[] { zCount.ToString(CultureInfo.InvariantCulture) }, statement.Query);
            if (expectedCode is null)
            {
                result.Rows.ShouldBe(new[] { "1", "1", "1" }, statement.Query);
                result.Affected.ShouldBe(3L + zCount, statement.Query);
            }
            else
            {
                result.Rows.ShouldBeEmpty(statement.Query);
                result.Affected.ShouldBeNull(statement.Query);
            }
        }
    }
}
