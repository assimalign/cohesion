using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphCatalogIntrospectionTests
{
    [Fact]
    public async Task ShowExposesCatalogDefinitionsWithoutRequiringGraphData()
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("catalog");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE LABEL Person");
        await session.ExecuteAsync("CREATE RELATIONSHIP TYPE Person");
        Guid label = (Guid)(await Rows(session, "SHOW LABELS")).Single()[1]!;
        Guid type = (Guid)(await Rows(session, "SHOW RELATIONSHIP TYPES")).Single()[1]!;
        await session.ExecuteAsync("CREATE CONSTRAINT property_type FOR (n:Person) REQUIRE n.name IS :: STRING");
        await session.ExecuteAsync("CREATE CONSTRAINT property_required FOR (n:Person) REQUIRE n.name IS NOT NULL");
        await session.ExecuteAsync("CREATE CONSTRAINT since_rule FOR ()-[r:Person]-() REQUIRE r.since IS NOT NULL");
        await session.ExecuteAsync("DROP CONSTRAINT since_rule");
        await GraphStatements.RunAsync(session, "CREATE INDEX by_name FOR (n:Person) ON (n.name)");

        var labels = await Rows(session, "show labels;");
        labels.Single().ShouldBe(new object?[] { "catalog", label, "Person" });
        (await Rows(session, "SHOW RELATIONSHIP TYPES")).Single().ShouldBe(new object?[] { "catalog", type, "Person" });
        var properties = await Rows(session, "SHOW PROPERTY KEYS");
        properties.Count.ShouldBe(2);
        properties[0].ShouldBe(new object?[] { "catalog", "LABEL", label, "Person", "name", "String", true });
        properties[1].ShouldBe(new object?[] { "catalog", "RELATIONSHIP TYPE", type, "Person", "since", null, false });
        (await Rows(session, "SHOW INDEXES")).Single().ShouldBe(new object?[] { "catalog", label, "Person", "by_name", "name", false, "EXACT", "NODE", null, null, null });
        (await Rows(session, "MATCH (n) RETURN n")).ShouldBeEmpty();

        await using var result = (DatabaseResultSet)await session.ExecuteAsync("SHOW PROPERTY KEYS");
        result.Columns.Select(column => column.Name).ShouldBe([
            "DATABASE_NAME", "DEFINITION_TYPE", "DEFINITION_ID", "DEFINITION_NAME", "PROPERTY_KEY", "DATA_TYPE", "IS_REQUIRED"]);
        result.Columns.Select(column => column.Type).ShouldBe([
            DatabaseType.String, DatabaseType.String, DatabaseType.Guid, DatabaseType.String, DatabaseType.String, DatabaseType.String, DatabaseType.Boolean]);
        result.Columns.Select(column => column.IsNullable).ShouldBe([false, false, false, false, false, true, false]);
    }

    [Fact]
    public async Task OwnershipReportsActualDefinitionAuthorityAndChildEnforcement()
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("ownership");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE LABEL Managed");
        Guid managed = (Guid)(await Rows(session, "SHOW LABELS")).Single()[1]!;
        await GraphStatements.RunAsync(session, "CREATE CONSTRAINT check_name FOR (n:Managed) REQUIRE n.name IS :: STRING");
        await GraphStatements.RunAsync(session, "CREATE INDEX by_name FOR (n:Managed) ON (n.name)");
        await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveLabelAsync(new(managed, "Managed", DatabaseObjectOwner.Schema, "Application"), context));
        await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveRelationshipTypeAsync(new(Guid.NewGuid(), "MANAGED_TYPE", DatabaseObjectOwner.Schema, "Application"), context));
        await GraphStatements.RunAsync(session, "CREATE LABEL Adhoc");

        var rows = await Rows(session, "SHOW OBJECT OWNERSHIP");
        rows.Count.ShouldBe(6);
        var adhoc = rows.Single(row => Equals(row[5], "Adhoc"));
        adhoc[6].ShouldBe("Adhoc");
        adhoc[7].ShouldBeNull();
        await using var ownership = (DatabaseResultSet)await session.ExecuteAsync("SHOW OBJECT OWNERSHIP");
        ownership.Columns[7].IsNullable.ShouldBeTrue();
        var managedRows = rows.Where(row => Equals(row[3], "Managed")).ToArray();
        managedRows.Select(row => row[4]).ShouldBe(["LABEL", "PROPERTY KEY", "CONSTRAINT", "INDEX"]);
        foreach (var row in rows.Where(row => !ReferenceEquals(row, adhoc)))
        {
            row[6].ShouldBe("Schema");
            row[7].ShouldBe("Application");
        }
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await GraphStatements.RunAsync(session, "DROP LABEL Managed"));
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () =>
            await session.ExecuteAsync("CREATE CONSTRAINT another FOR (n:Managed) REQUIRE n.other IS NOT NULL"));
    }

    [Theory]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task CatalogReadsUseSessionVisibilityAndFreshStatementsObserveCommittedChanges(IsolationLevel isolation)
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("visibility");
        await using var reader = await database.CreateSessionAsync();
        await using var writer = await database.CreateSessionAsync();
        await using var transaction = await reader.BeginTransactionAsync(isolation);
        (await Rows(reader, "SHOW LABELS")).ShouldBeEmpty();
        await GraphStatements.RunAsync(writer, "CREATE LABEL Fresh");
        await GraphStatements.RunAsync(writer, "CREATE CONSTRAINT check_value FOR (n:Fresh) REQUIRE n.value IS :: INT64");
        await GraphStatements.RunAsync(writer, "CREATE INDEX by_value FOR (n:Fresh) ON (n.value)");
        (await Rows(reader, "SHOW LABELS")).Count.ShouldBe(isolation == IsolationLevel.Snapshot ? 0 : 1);
        (await Rows(reader, "SHOW PROPERTY KEYS")).Count.ShouldBe(isolation == IsolationLevel.Snapshot ? 0 : 1);
        (await Rows(reader, "SHOW INDEXES")).Count.ShouldBe(isolation == IsolationLevel.Snapshot ? 0 : 1);
        await transaction.CommitAsync();
        (await Rows(reader, "SHOW LABELS")).Count.ShouldBe(1);
        await GraphStatements.RunAsync(writer, "DROP LABEL Fresh");
        foreach (string subject in Subjects)
        {
            (await Rows(reader, "SHOW " + subject)).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task UncommittedDefinitionsStayPrivateAndRollbackLeavesNoMaterializedCatalogRows()
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("rollback");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await writer.ExecuteAsync("INSERT (:Transient {value: 1})");
        (await Rows(writer, "SHOW LABELS")).Count.ShouldBe(1);
        (await Rows(writer, "SHOW PROPERTY KEYS")).Count.ShouldBe(1);
        (await Rows(reader, "SHOW LABELS")).ShouldBeEmpty();
        await transaction.RollbackAsync();
        foreach (string subject in Subjects) { (await Rows(writer, "SHOW " + subject)).ShouldBeEmpty(); }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Catalog mutations: carry stable diagnostics without effects")]
    [InlineData("LABELS", "DELETE n")]
    [InlineData("RELATIONSHIP TYPES", "DETACH DELETE r")]
    [InlineData("PROPERTY KEYS", "SET key.name = 'changed'")]
    [InlineData("INDEXES", "DROP INDEX by_name")]
    [InlineData("OBJECT OWNERSHIP", "INSERT (:Injected)")]
    public async Task Execute_CatalogMutation_ShouldCarryDiagnosticAndHaveNoEffectsAsync(string subject, string mutation)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("readonly");
        await using var session = await database.CreateSessionAsync();

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync($"SHOW {subject} {mutation}"));

        // Assert
        error.Message.ShouldContain("CG00007: Graph catalog introspection is read-only.");
        var parsedDiagnostic = error.Diagnostics.ShouldHaveSingleItem();
        parsedDiagnostic.Code.ShouldBe("CG00007");
        parsedDiagnostic.Start.ShouldNotBeNull();
        parsedDiagnostic.End.ShouldNotBeNull();
        (await Rows(session, "SHOW LABELS")).ShouldBeEmpty();

        // Arrange
        var expression = new GqlQueryExpression([], null,
            [new GqlPathPattern([new GqlNodePattern("n", ["Injected"], new Dictionary<string, GqlExpression>())], [])], [], false, [])
            { CatalogSurface = GqlCatalogSurface.Labels };

        // Act
        var direct = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(new GraphQueryRequest(new GqlQueryStatement(expression))));

        // Assert
        direct.Message.ShouldBe("Graph catalog introspection is read-only.");
        var diagnostic = direct.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CG00007");
        diagnostic.Start.ShouldBeNull();
        diagnostic.End.ShouldBeNull();
        (await Rows(session, "SHOW LABELS")).ShouldBeEmpty();
    }

    internal static readonly string[] Subjects = ["LABELS", "RELATIONSHIP TYPES", "PROPERTY KEYS", "INDEXES", "OBJECT OWNERSHIP"];

    internal static Task<List<object?[]>> Rows(GraphDatabaseSession session, string command)
        => GraphStatements.RowsAsync(session, command);
}
