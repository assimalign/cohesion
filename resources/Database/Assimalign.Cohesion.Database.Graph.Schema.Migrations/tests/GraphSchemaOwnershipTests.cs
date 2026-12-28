using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Internal;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests;

public sealed class GraphSchemaOwnershipTests
{
    private readonly ITestOutputHelper _output;

    public GraphSchemaOwnershipTests(ITestOutputHelper output) => _output = output;

    private static GraphSchema People() => GraphSchema.Create("people", graph =>
    {
        graph.Node("Person", node =>
        {
            node.Property("Email").StringType();
            node.Index("Person_Email").Exact("Email");
        });
        graph.Edge("KNOWS", "Person", "Person");
    });

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - AddDatabase: Should protect owned definitions while allowing local and remote writes")]
    public async Task AddDatabase_LiveSessions_ShouldEnforceOwnershipOnBothPaths()
    {
        // Arrange
        using var files = new GraphFiles();
        await using var engine = await files.Builder().AddDatabase(People()).BuildAsync();
        await using var session = await GraphFiles.SessionAsync(engine);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var server = GraphDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(token);
        await using var client = GraphClient.Create(new()
        {
            Settings = new DatabaseConnectionSettings
            {
                Database = "people", Principal = "reader", EndPoint = listener.EndPoint, MaxPoolSize = 1
            },
            ConnectionFactory = listener.CreateFactory()
        });
        await using var connection = await client.ConnectAsync(token);

        // Act
        foreach (string text in new[]
        {
            "DROP INDEX Person_Email",
            "ALTER CURRENT GRAPH TYPE ALTER {(:Person =>)}",
            "ALTER CURRENT GRAPH TYPE DROP {()-[:KNOWS =>]->()}"
        })
        {
            var local = await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await session.ExecuteAsync(text));
            local.OwningSchema.ShouldBe("people");
            var remote = await Should.ThrowAsync<GraphClientException>(async () => await connection.ExecuteAsync(text, cancellationToken: token));
            remote.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK03003");
            remote.Message.ShouldContain(local.ObjectName);
        }
        await session.ExecuteAsync("INSERT (:Person {Email:'local'})");

        // Assert
        (await connection.QueryAsync("MATCH (p:Person) RETURN p.Email", cancellationToken: token)).ShouldHaveSingleItem()[0].ShouldBe("local");
        await connection.ExecuteAsync("INSERT (:Person {Email:'remote'})", cancellationToken: token);
        (await GraphFiles.RowsAsync(session, "MATCH (p:Person {Email:'remote'}) RETURN p.Email")).ShouldHaveSingleItem()[0].ShouldBe("remote");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Schema: Should take over matching types and replace conflicting local indexes")]
    public async Task Schema_LocalDefinitions_ShouldPreserveModeConstraintsAndUnrelatedObjects()
    {
        // Arrange
        using var files = new GraphFiles();
        var schema = People();
        await using (var first = await files.StartAsync(db => db.Script((_, _) =>
            GraphFiles.Statements("CREATE CONSTRAINT owned FOR (n:Person) REQUIRE n.Email IS NOT NULL"))))
        {
            await using var session = await GraphFiles.SessionAsync(first);
            await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:Person => {Email :: STRING}), (:Other => {x :: INT64})} CLOSED");
            await session.ExecuteAsync("CREATE INDEX localEmail FOR (p:Person) ON (p.Email)");
            await session.ExecuteAsync("CREATE TEXT INDEX otherEmail FOR (p:Person) ON (p.Email)");
            await session.ExecuteAsync("CREATE CONSTRAINT localRule FOR (o:Other) REQUIRE o.x IS NOT NULL");
        }

        // Act
        await using (var engine = await files.Builder().AddDatabase(schema).BuildAsync())
        {
            await using var session = await GraphFiles.SessionAsync(engine);
            var live = await GraphFiles.ReadAsync(session);
            live.Type.IsClosed.ShouldBe(true);
            live.Owned.SetEquals([("NODE TYPE", "Person"), ("EDGE TYPE", "KNOWS"), ("INDEX", "Person_Email")]).ShouldBeTrue();
            live.Indexes.Select(index => index.Name).Order(StringComparer.Ordinal).ShouldBe(["Person_Email", "otherEmail"]);
            GraphSchemaComparison.Compare(schema, live).ShouldBeEmpty();
        }
        await using (var unchanged = await files.StartAsync())
        {
            await using var reader = await GraphFiles.SessionAsync(unchanged);
            (await GraphFiles.ReadAsync(reader)).Owned.Count.ShouldBe(3);
        }
        await using var released = await files.StartAsync(db => db.Schema(_ => { }));
        await using var remaining = await GraphFiles.SessionAsync(released);
        var state = await GraphFiles.ReadAsync(remaining);

        // Assert
        state.Type.IsClosed.ShouldBe(true);
        state.Type.Nodes.ShouldHaveSingleItem().Label.ShouldBe("Other");
        state.Type.Edges.ShouldBeEmpty();
        state.Indexes.ShouldHaveSingleItem().Name.ShouldBe("otherEmail");
        state.Owned.ShouldBeEmpty();
        (await GraphFiles.RowsAsync(remaining, "SHOW OBJECT OWNERSHIP")).Where(row => Equals(row[4], "CONSTRAINT"))
            .Select(row => (row[5], row[6])).OrderBy(pair => pair.Item1)
            .ShouldBe(new (object?, object?)[] { ("localRule", "Adhoc"), ("owned", "Schema") });
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Schema: Should identify the local rule that prevents startup")]
    [InlineData("ALTER CURRENT GRAPH TYPE ADD {(:Person)-[:LOCAL =>]->(:Person)}", "CG03011", "Node type 'Person' cannot be dropped while edge type 'LOCAL' names its label at an endpoint.")]
    [InlineData("ALTER CURRENT GRAPH TYPE ADD {(:Other => :Person)}", "CG03011", "Label 'Person' is both an identifying and an implied label.")]
    [InlineData("CREATE CONSTRAINT numeric FOR (n:Person) REQUIRE n.Email IS :: INT32", "CG03009", "incompatible type")]
    public async Task Schema_LocalRuleBlocksChange_ShouldReportTheCauseAndKeepTheGraph(string rule, string code, string reason)
    {
        // Arrange
        using var files = new GraphFiles();
        bool remove = rule.Contains("LOCAL", StringComparison.Ordinal);
        var schema = People();
        var empty = GraphSchema.Create("people", _ => { });
        GraphSchemaState before;
        await using (var first = await files.Builder().AddDatabase(remove ? schema : empty).BuildAsync())
        {
            await using var writer = await GraphFiles.SessionAsync(first);
            await writer.ExecuteAsync(rule);
            before = await GraphFiles.ReadAsync(writer);
        }

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await files.Builder().AddDatabase(remove ? empty : schema).BuildAsync());

        // Assert
        _output.WriteLine(error.Message);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        error.Message.ShouldContain(reason);
        error.Message.ShouldContain("ALTER CURRENT GRAPH TYPE");
        await using var retry = await files.StartAsync();
        await using var session = await GraphFiles.SessionAsync(retry);
        var after = await GraphFiles.ReadAsync(session);
        after.Type.ToString().ShouldBe(before.Type.ToString());
        after.Indexes.Select(index => index.ToString()).ShouldBe(before.Indexes.Select(index => index.ToString()));
        after.Owned.SetEquals(before.Owned).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Schema: Should preserve local ownership when a rule blocks startup")]
    public async Task Schema_RefusedRule_ShouldLeaveTheMatchingTypeLocal()
    {
        // Arrange
        using var files = new GraphFiles();
        await using (var first = await files.StartAsync())
        {
            await using var writer = await GraphFiles.SessionAsync(first);
            await writer.ExecuteAsync("ALTER CURRENT GRAPH TYPE ADD {(:Visitor => {Email :: STRING})}");
            await writer.ExecuteAsync("INSERT (:Person)");
        }
        var schema = GraphSchema.Create("people", graph =>
        {
            graph.Node("Person", node => node.Property("Email").StringType().NotNull());
            graph.Node("Visitor", node => node.Property("Email").StringType());
        });

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await files.Builder().AddDatabase(schema).BuildAsync());

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        // A program that does not declare the type drops it only when the declaration owns it.
        await using var older = await files.StartAsync(database => database.Schema(_ => { }));
        await using var session = await GraphFiles.SessionAsync(older);
        (await GraphFiles.ReadAsync(session)).Type.Nodes.ShouldHaveSingleItem().Label.ShouldBe("Visitor");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Schema: Should accept a POINT index with an explicit extent")]
    public async Task Schema_ScriptSuppliesPointExtent_ShouldKeepTheIndexOnBothStarts()
    {
        // Arrange
        using var files = new GraphFiles();
        var schema = GraphSchema.Create("people", graph =>
            graph.Node("Place", node =>
            {
                node.Property("Location").PointType();
                node.Index("Place_Location_Point").Point("Location");
            }));
        const string point = "CREATE POINT INDEX Place_Location_Point FOR (p:Place) ON (p.Location) OPTIONS {cartesianMin:[0,0],cartesianMax:[1,1]}";

        // Act
        await using (var first = await files.StartAsync(db => db
            .Script((_, _) => GraphFiles.Statements(point))
            .Script(async (reader, token) =>
            {
                // A name check alone cannot distinguish a dropped and recreated POINT index.
                var state = await GraphSchemaState.ReadAsync(reader, token);
                GraphSchemaComparison.Compare(schema, state).ShouldHaveSingleItem().ShouldBe(schema.Statements[0].ToString());
                return [];
            })
            .Schema(schema)))
        {
            await using var session = await GraphFiles.SessionAsync(first);
            (await GraphFiles.RowsAsync(session, "SHOW INDEXES")).ShouldHaveSingleItem()[3].ShouldBe("Place_Location_Point");
        }
        await using var second = await files.StartAsync(db =>
        {
            db.Provisioning = GraphProvisioningMode.Verify;
            db.Schema(schema);
        });

        // Assert
        await using var reader = await GraphFiles.SessionAsync(second);
        var state = await GraphFiles.ReadAsync(reader);
        state.Indexes.ShouldHaveSingleItem().Name.ShouldBe("Place_Location_Point");
        state.Owned.ShouldContain(("INDEX", "Place_Location_Point"));
        GraphSchemaComparison.Compare(schema, state).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Schema: Should move data on a label rename only when requested")]
    public async Task Schema_LabelRename_ShouldKeepNodeIdentityThroughTheDataRepair()
    {
        // Arrange
        using var files = new GraphFiles();
        object? identity;
        await using (var first = await files.StartAsync(db => db.Schema(schema => schema.Node("Place", _ => { }))))
        {
            await using var writer = await GraphFiles.SessionAsync(first);
            identity = (await GraphFiles.RowsAsync(writer, "INSERT (n:Place) RETURN elementId(n)")).ShouldHaveSingleItem()[0];
        }

        // Act
        await using var second = await files.StartAsync(db => db
            .Schema(schema => schema.Node("Town", _ => { }))
            .Script((_, _) => GraphFiles.Statements("MATCH (n:Place) SET n:Town REMOVE n:Place")));
        await using var reader = await GraphFiles.SessionAsync(second);

        // Assert
        (await GraphFiles.RowsAsync(reader, "MATCH (n:Town) RETURN elementId(n)")).ShouldHaveSingleItem()[0].ShouldBe(identity);
        (await GraphFiles.RowsAsync(reader, "MATCH (n:Place) RETURN n")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - Schema: Should verify differences and run repairs in registration order")]
    public async Task Schema_RepairCallback_ShouldRunInRegistrationOrder()
    {
        // Arrange
        using var files = new GraphFiles();
        await using (var original = await files.StartAsync())
        {
            await using var writer = await GraphFiles.SessionAsync(original);
            await writer.ExecuteAsync("INSERT (:Person)");
        }
        var next = GraphSchema.Create("people", graph => graph.Node("Person", node => node.Property("Email").StringType().NotNull()));
        const string repair = "MATCH (p:Person) WHERE p.Email IS NULL SET p.Email = 'unknown'";
        void Verify(GraphDatabaseBuilder database)
        {
            database.Schema(next);
            database.Provisioning = GraphProvisioningMode.Verify;
        }

        // Act
        var pending = await Should.ThrowAsync<DatabaseException>(async () => await files.StartAsync(Verify));
        var late = await Should.ThrowAsync<DatabaseException>(async () =>
            await files.StartAsync(db => db.Schema(next).Script((_, _) => GraphFiles.Statements(repair))));
        _output.WriteLine(pending.Message);
        _output.WriteLine(late.Message);
        await using (var applied = await files.StartAsync(db => db.Script((_, _) => GraphFiles.Statements(repair)).Schema(next)))
        {
            await using var reader = await GraphFiles.SessionAsync(applied);
            (await GraphFiles.RowsAsync(reader, "MATCH (p:Person) RETURN p.Email")).ShouldHaveSingleItem()[0].ShouldBe("unknown");
        }
        await using var verified = await files.StartAsync(Verify);

        // Assert
        pending.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03017");
        pending.Message.ShouldContain(next.Statements[0].ToString());
        late.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        late.Message.ShouldContain("Email");
        await using var session = await GraphFiles.SessionAsync(verified);
        GraphSchemaComparison.Compare(next, await GraphFiles.ReadAsync(session)).ShouldBeEmpty();
    }
}
