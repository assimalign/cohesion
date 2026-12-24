using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphSchemaConstraintRegressionTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Constraints: incompatible metadata reports CG03009 with or without owner data")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SavePropertyKeyAsync_IncompatibleNamedType_ShouldReportStructuredConflictAsync(bool relationship, bool populated)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("constraints", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string target = relationship ? "()-[n:T]-()" : "(n:N)";
        if (relationship) { await GraphStatements.RunAsync(session, "CREATE RELATIONSHIP TYPE T", CancellationToken.None); }
        else { await GraphStatements.RunAsync(session, "CREATE LABEL N", CancellationToken.None); }
        await session.ExecuteAsync($"CREATE CONSTRAINT typed FOR {target} REQUIRE n.p IS :: INT64");
        if (populated)
        {
            await session.ExecuteAsync(relationship ? "INSERT (a)-[:T {p:1}]->(a)" : "INSERT (:N {p:1})",
                cancellationToken: CancellationToken.None);
        }

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync($"CREATE CONSTRAINT check_p FOR {target} REQUIRE n.p IS :: STRING"));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03009");
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS")).Single(row => Equals(row[4], "typed"))[6].ShouldBe("Int64");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Constraints: property metadata round trips preserve independent named-rule lifetime")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GetPropertyKeysAsync_NamedRuleRoundTrip_ShouldLeaveOnlyDeclaredMetadataAfterDropAsync(bool relationship, bool existence)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("constraints", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string target = relationship ? "()-[n:T]-()" : "(n:N)";
        if (relationship) { await GraphStatements.RunAsync(session, "CREATE RELATIONSHIP TYPE T", CancellationToken.None); }
        else { await GraphStatements.RunAsync(session, "CREATE LABEL N", CancellationToken.None); }
        var owner = (await GraphStatements.RowsAsync(session, relationship ? "SHOW RELATIONSHIP TYPES" : "SHOW LABELS")).ShouldHaveSingleItem();
        string rule = existence ? "IS NOT NULL" : "IS :: INT64";
        await session.ExecuteAsync($"CREATE CONSTRAINT rule FOR {target} REQUIRE n.p {rule}");
        var shown = (await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS")).ShouldHaveSingleItem();
        shown[5].ShouldBe(existence ? null : "Int64");
        shown[6].ShouldBe(existence);

        // Act
        await GraphStatements.RunAsync(session, "DROP CONSTRAINT rule", CancellationToken.None);

        // Assert
        (await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS")).ShouldHaveSingleItem().ShouldBe(
            new object?[] { "graph", relationship ? "RELATIONSHIP TYPE" : "LABEL", owner[1], owner[2], "p", null, false });
        await session.ExecuteAsync(relationship ? "INSERT (a)-[:T]->(a), (b)-[:T {p:'free'}]->(b)"
            : "INSERT (:N), (:N {p:'free'})", cancellationToken: CancellationToken.None);
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS", CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Constraints: an empty relationship type visits no nodes in a populated graph")]
    public async Task CreateConstraintAsync_EmptyRelationshipType_ShouldVisitNoNodesAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("constraints", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "CREATE RELATIONSHIP TYPE Empty", CancellationToken.None);
        for (int i = 0; i < 32; i++) { await database.CreateNodeAsync(session, ["Other"], cancellationToken: CancellationToken.None); }
        long decoded = database.Store.NodeRecordsDecoded, postings = database.Store.RelationshipTypeEntriesVisited;

        // Act
        await GraphStatements.RunAsync(session, "CREATE CONSTRAINT rule FOR ()-[n:Empty]-() REQUIRE n.p IS NOT NULL", CancellationToken.None);

        // Assert
        (database.Store.NodeRecordsDecoded - decoded).ShouldBe(0);
        (database.Store.RelationshipTypeEntriesVisited - postings).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Constraints: oversized metadata uses the documented DatabaseException and CG02009")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateConstraintAsync_OversizedMetadata_ShouldReportDatabaseExceptionAsync(bool propertyKey)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("constraints", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "CREATE LABEL N", CancellationToken.None);
        string oversized = new('x', 8192);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, $"CREATE CONSTRAINT {(propertyKey ? "rule" : oversized)} FOR (n:N) REQUIRE n.{(propertyKey ? oversized : "p")} IS NOT NULL", CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG02009");
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS", CancellationToken.None)).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Constraints: owner postings bound validation and stop at the first violation")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CreateConstraintAsync_OwnerPostings_ShouldStreamOnlyMembersAsync(bool relationship, bool invalidFirst)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("constraints", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string target = relationship ? "()-[n:T]-()" : "(n:N)";
        if (relationship) { await GraphStatements.RunAsync(session, "CREATE RELATIONSHIP TYPE T", CancellationToken.None); }
        else { await GraphStatements.RunAsync(session, "CREATE LABEL N", CancellationToken.None); }
        for (int i = 0; i < 16; i++)
        {
            await session.ExecuteAsync("INSERT (a:Other)-[:Unrelated]->(a)", cancellationToken: CancellationToken.None);
        }
        for (int i = 0; i < 4; i++)
        {
            string properties = invalidFirst && i == 0 ? "" : " {p:1}";
            await session.ExecuteAsync(relationship ? "INSERT (a)-[:T" + properties + "]->(a)" : "INSERT (:N" + properties + ")",
                cancellationToken: CancellationToken.None);
        }
        long decoded = database.Store.NodeRecordsDecoded, labels = database.Store.LabelEntriesVisited;
        long types = database.Store.RelationshipTypeEntriesVisited;

        // Act
        if (invalidFirst)
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await GraphStatements.RunAsync(session, $"CREATE CONSTRAINT rule FOR {target} REQUIRE n.p IS NOT NULL", CancellationToken.None));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        }
        else { await GraphStatements.RunAsync(session, $"CREATE CONSTRAINT rule FOR {target} REQUIRE n.p IS NOT NULL", CancellationToken.None); }

        // Assert: early refusal reads one entity, proving validation does not first materialize its owner.
        long expected = invalidFirst ? 1 : 4;
        (database.Store.NodeRecordsDecoded - decoded).ShouldBe(relationship ? 0 : expected);
        // The label stream stages one next posting before yielding the current node.
        (database.Store.LabelEntriesVisited - labels).ShouldBe(relationship ? 0 : invalidFirst ? 2 : expected);
        (database.Store.RelationshipTypeEntriesVisited - types).ShouldBe(relationship ? expected : 0);
    }
}
