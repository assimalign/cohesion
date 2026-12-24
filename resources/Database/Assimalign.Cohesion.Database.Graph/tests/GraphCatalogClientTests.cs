using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphCatalogClientTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Catalog client: all definitions cross the TCP protocol")]
    public async Task Execute_ShowCatalog_ShouldReturnTypedMetadataOverTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("own", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        var label = new GraphLabelMetadata(Guid.NewGuid(), "Person");
        var relationship = new GraphRelationshipTypeMetadata(Guid.NewGuid(), "KNOWS");
        await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveLabelAsync(label, context, timeout.Token), timeout.Token);
        await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveRelationshipTypeAsync(relationship, context, timeout.Token), timeout.Token);
        await session.ExecuteAsync("CREATE CONSTRAINT property_type FOR (n:Person) REQUIRE n.name IS :: STRING");
        await session.ExecuteAsync("CREATE CONSTRAINT property_required FOR (n:Person) REQUIRE n.name IS NOT NULL");
        await GraphStatements.RunAsync(session, "CREATE INDEX by_name FOR (n:Person) ON (n.name)", timeout.Token);

        var listener = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var server = GraphDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(timeout.Token);
        await using var client = CreateClient(listener, "own");
        await using var connection = await client.RentAsync(timeout.Token);

        var labels = await connection.ExecuteAsync("SHOW LABELS", cancellationToken: timeout.Token);
        labels.Columns.Select(column => column.Name).ShouldBe(["DATABASE_NAME", "LABEL_ID", "LABEL_NAME"]);
        labels.Columns[1].Type.ShouldBe(DatabaseType.Guid);
        labels.Rows.ShouldHaveSingleItem().ShouldBe(["own", label.Id, "Person"]);
        (await connection.ExecuteAsync("SHOW RELATIONSHIP TYPES", cancellationToken: timeout.Token))
            .Rows.ShouldHaveSingleItem().ShouldBe(["own", relationship.Id, "KNOWS"]);
        (await connection.ExecuteAsync("SHOW PROPERTY KEYS", cancellationToken: timeout.Token))
            .Rows.ShouldHaveSingleItem().ShouldBe(["own", "LABEL", label.Id, "Person", "name", "String", true]);
        (await connection.ExecuteAsync("SHOW INDEXES", cancellationToken: timeout.Token))
            .Rows.ShouldHaveSingleItem().ShouldBe(["own", label.Id, "Person", "by_name", "name", false, "EXACT", "NODE", null, null, null]);
        var ownership = await connection.ExecuteAsync("SHOW OBJECT OWNERSHIP", cancellationToken: timeout.Token);
        ownership.Rows.Count.ShouldBe(6);
        ownership.Rows.ShouldAllBe(row => (string)row[6]! == "Adhoc" && row[7] == null);

        await GraphStatements.RunAsync(session, "CREATE LABEL Later", timeout.Token);
        (await connection.ExecuteAsync("SHOW LABELS", cancellationToken: timeout.Token)).Rows.Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Client] - Schema-owned metadata constrains writes and remains owned")]
    public async Task ExecuteAsync_SchemaOwnedProperty_ShouldPreserveValidationAndOwnership()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("own", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE CONSTRAINT property_type FOR (n:Managed) REQUIRE n.name IS :: STRING");
        await session.ExecuteAsync("CREATE CONSTRAINT property_required FOR (n:Managed) REQUIRE n.name IS NOT NULL");
        Guid id = (Guid)(await GraphStatements.RowsAsync(session, "SHOW LABELS")).Single()[1]!;
        await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveLabelAsync(new(id, "Managed", DatabaseObjectOwner.Schema, "Application"), context, timeout.Token), timeout.Token);
        var listener = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var server = GraphDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(timeout.Token);
        await using var client = CreateClient(listener, "own");
        await using var connection = await client.RentAsync(timeout.Token);

        // Act
        var error = await Should.ThrowAsync<DatabaseClientException>(async () =>
            await connection.ExecuteAsync("INSERT (:Managed {name: 7})", cancellationToken: timeout.Token));

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Diagnostics.ShouldContain(item => item.Code == "CG03003");
        error.Message.ShouldNotContain("CG03003:", Case.Sensitive);
        (await connection.ExecuteAsync("MATCH (n:Managed) RETURN n.name", cancellationToken: timeout.Token)).Rows.ShouldBeEmpty();
        await connection.ExecuteAsync("INSERT (:Managed {name: 'Allowed', extra: TRUE})", cancellationToken: timeout.Token);
        var keys = await connection.ExecuteAsync("SHOW PROPERTY KEYS", cancellationToken: timeout.Token);
        keys.Rows.ShouldHaveSingleItem()[4].ShouldBe("name");
        var ownership = await connection.ExecuteAsync("SHOW OBJECT OWNERSHIP", cancellationToken: timeout.Token);
        ownership.Rows.Count.ShouldBe(4);
        ownership.Rows.ShouldAllBe(row => Equals(row[6], "Schema") && Equals(row[7], "Application"));
        await connection.ExecuteAsync("MATCH (n:Managed) DETACH DELETE n", cancellationToken: timeout.Token);
        (await connection.ExecuteAsync("SHOW OBJECT OWNERSHIP", cancellationToken: timeout.Token)).Rows.Count.ShouldBe(4);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Catalog client: startup selects one database")]
    public async Task Execute_WithTwoDatabases_ShouldKeepMetadataScoped()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        foreach (var name in new[] { "own", "other" })
        {
            var database = await engine.CreateDatabaseAsync(name, timeout.Token);
            await using var session = await database.CreateSessionAsync(timeout.Token);
            await GraphStatements.RunAsync(session, $"CREATE LABEL {name + "_label"}", timeout.Token);
        }
        var listener = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var server = GraphDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(timeout.Token);
        await using var ownClient = CreateClient(listener, "own");
        await using var otherClient = CreateClient(listener, "other");
        await using var own = await ownClient.RentAsync(timeout.Token);
        await using var other = await otherClient.RentAsync(timeout.Token);
        (await own.ExecuteAsync("SHOW LABELS", cancellationToken: timeout.Token)).Rows.ShouldHaveSingleItem()[2].ShouldBe("own_label");
        (await other.ExecuteAsync("SHOW LABELS", cancellationToken: timeout.Token)).Rows.ShouldHaveSingleItem()[2].ShouldBe("other_label");

        var error = await Should.ThrowAsync<DatabaseClientException>(async () =>
            await own.ExecuteAsync("SHOW LABELS FROM other", cancellationToken: timeout.Token));
        error.Code.ShouldBe(ProtocolErrorCode.ParseFailure);
        (await own.ExecuteAsync("SHOW LABELS", cancellationToken: timeout.Token)).Rows.ShouldHaveSingleItem()[0].ShouldBe("own");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Catalog client: writes fail without breaking the connection")]
    [InlineData("SHOW LABELS DELETE n")]
    [InlineData("SHOW RELATIONSHIP TYPES SET name = 'x'")]
    [InlineData("SHOW PROPERTY KEYS REMOVE name")]
    [InlineData("SHOW INDEXES DROP INDEX by_name")]
    [InlineData("SHOW OBJECT OWNERSHIP INSERT (n)")]
    public async Task Execute_CatalogMutation_ShouldReturnReadOnlyDiagnostic(string statement)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        await engine.CreateDatabaseAsync("own", timeout.Token);
        var listener = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var server = GraphDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(timeout.Token);
        await using var client = CreateClient(listener, "own");
        await using var connection = await client.RentAsync(timeout.Token);

        var error = await Should.ThrowAsync<DatabaseClientException>(async () =>
            await connection.ExecuteAsync(statement, cancellationToken: timeout.Token));
        error.Code.ShouldBe(ProtocolErrorCode.ParseFailure);
        error.Message.ShouldBe("Graph catalog introspection is read-only.");
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG00007");
        (await connection.ExecuteAsync("SHOW LABELS", cancellationToken: timeout.Token)).Rows.ShouldBeEmpty();

        (await connection.ExecuteAsync("INSERT (n:Injected)", cancellationToken: timeout.Token)).AffectedCount.ShouldBe(1);
        (await connection.ExecuteAsync("SHOW LABELS", cancellationToken: timeout.Token)).Rows.ShouldHaveSingleItem()[2].ShouldBe("Injected");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Catalog server: stop is terminal and engine ownership is retained")]
    public async Task Stop_WhenStarted_ShouldReleaseListenerAndKeepEngine()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        await engine.CreateDatabaseAsync("own", timeout.Token);
        var listener = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var server = GraphDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(timeout.Token);
        await using var client = CreateClient(listener, "own");
        await using var connection = await client.RentAsync(timeout.Token);
        (await connection.ExecuteAsync("SHOW LABELS", cancellationToken: timeout.Token)).Rows.ShouldBeEmpty();
        server.Sessions.ShouldHaveSingleItem();
        await server.StopAsync(timeout.Token);
        server.Sessions.ShouldBeEmpty();
        await server.StopAsync(timeout.Token);
        await Should.ThrowAsync<ObjectDisposedException>(async () => await server.StartAsync(timeout.Token));
        engine.TryGetDatabase("own", out _).ShouldBeTrue();
    }

    private static DatabaseClient CreateClient(TcpConnectionListener listener, string database)
        => DatabaseClient.Create(new DatabaseClientOptions
        {
            Family = GraphProtocol.Family,
            Settings = new DatabaseConnectionSettings { Database = database, EndPoint = listener.EndPoint },
            ConnectionFactory = new TcpConnectionFactory(),
        });
}
