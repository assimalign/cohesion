using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests;

public sealed class GraphSchemaScriptTests
{
    private sealed record Person(string? Name);
    private sealed record Place(string Name);
    private sealed record Legacy(string Age);
    private sealed record Resident(long Age);

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - A named repair fills missing names before validation")]
    public async Task BuildAsync_FillNames_ShouldSatisfyRequiredProperty()
    {
        // Arrange / Act / Assert
        await CheckFillAsync(closed: false);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - A closed graph can open for a repair and close after validation")]
    public async Task BuildAsync_ClosedFill_ShouldRestoreClosedMode()
    {
        // Arrange / Act / Assert
        await CheckFillAsync(closed: true);
    }

    private static async Task CheckFillAsync(bool closed)
    {
        // Arrange
        using var existing = new GraphFiles();
        using var fresh = new GraphFiles();
        await using (var engine = await existing.StartAsync(database =>
        {
            database.Schema(schema => schema.Node<Person>("Person", node => node.Property(person => person.Name)));
            if (closed) { database.Script("initial-close", "ALTER CURRENT GRAPH TYPE CLOSED"); }
        }))
        {
            await using var session = await GraphFiles.SessionAsync(engine);
            await session.ExecuteAsync("INSERT (:Person), (:Person {Name:'Ada'})");
        }

        void Configure(GraphDatabaseBuilder database)
        {
            if (closed) { database.Script("open-names", "ALTER CURRENT GRAPH TYPE OPEN"); }
            database.Script("fill-names", "MATCH (n:Person) WHERE n.Name IS NULL SET n.Name = 'unknown'");
            database.Schema(schema => schema.Node<Person>("Person", node => node.Required(person => person.Name)));
            if (closed) { database.Script("close-names", "ALTER CURRENT GRAPH TYPE CLOSED"); }
        }

        // Act
        await CheckStartsAsync(existing, fresh, Configure, async (session, seeded) =>
        {
            var names = await GraphFiles.RowsAsync(session, "MATCH (n:Person) RETURN n.Name ORDER BY n.Name");

            // Assert
            names.Select(row => row[0]).ShouldBe(seeded ? new object?[] { "Ada", "unknown" } : []);
            var state = await GraphFiles.ReadAsync(session);
            state.Owned.ShouldContain(("NODE TYPE", "Person"));
            (state.Type.IsClosed == true).ShouldBe(closed);
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("INSERT (:Person)"));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        });
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - A change of label keeps the typed edge and its endpoints")]
    public async Task BuildAsync_Rename_ShouldMoveLabelAndEdgeRuleTogether()
    {
        // Arrange / Act / Assert
        await CheckRenameAsync(closed: false);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - A closed graph can change a label used by an edge")]
    public async Task BuildAsync_ClosedRename_ShouldRevalidateAndCloseTheGraph()
    {
        // Arrange / Act / Assert
        await CheckRenameAsync(closed: true);
    }

    private static async Task CheckRenameAsync(bool closed)
    {
        // Arrange
        using var existing = new GraphFiles();
        using var fresh = new GraphFiles();
        await using (var engine = await existing.StartAsync(database =>
        {
            database.Schema(schema =>
            {
                schema.Node<Person>("Person", node => node.Required(person => person.Name));
                schema.Node<Place>("Place", node => node.Required(place => place.Name));
                schema.Edge("VISITS", "Person", "Place");
            });
            if (closed) { database.Script("initial-close", "ALTER CURRENT GRAPH TYPE CLOSED"); }
        }))
        {
            await using var session = await GraphFiles.SessionAsync(engine);
            await session.ExecuteAsync("INSERT (:Person {Name:'Ada'})-[:VISITS]->(:Place {Name:'Paris'})");
        }

        void Configure(GraphDatabaseBuilder database)
        {
            if (closed) { database.Script("open-places", "ALTER CURRENT GRAPH TYPE OPEN"); }
            database.Script("release-place", "ALTER CURRENT GRAPH TYPE SET {}");
            database.Script("rename-place", "MATCH (n:Place) SET n:Town REMOVE n:Place");
            database.Schema(schema =>
            {
                schema.Node<Person>("Person", node => node.Required(person => person.Name));
                schema.Node<Place>("Town", node => node.Required(place => place.Name));
                schema.Edge("VISITS", "Person", "Town");
            });
            if (closed) { database.Script("close-places", "ALTER CURRENT GRAPH TYPE CLOSED"); }
        }

        // Act
        await CheckStartsAsync(existing, fresh, Configure, async (session, seeded) =>
        {
            var state = await GraphFiles.ReadAsync(session);

            // Assert
            (state.Type.IsClosed == true).ShouldBe(closed);
            state.Owned.ShouldContain(("NODE TYPE", "Town"));
            state.Owned.ShouldNotContain(("NODE TYPE", "Place"));
            state.Owned.ShouldContain(("EDGE TYPE", "VISITS"));
            state.Type.Edges.Single().Target.ShouldBe("Town");
            (await GraphFiles.RowsAsync(session, "MATCH (n:Place) RETURN n")).ShouldBeEmpty();
            var rows = await GraphFiles.RowsAsync(session, "MATCH (p:Person)-[:VISITS]->(t:Town) RETURN p.Name, t.Name");
            if (seeded) { rows.ShouldHaveSingleItem().ShouldBe(new object?[] { "Ada", "Paris" }); }
            else { rows.ShouldBeEmpty(); }
        });
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - A script casts stored strings before declaring INT64")]
    public async Task BuildAsync_ChangeType_ShouldConvertStringValues()
    {
        // Arrange
        using var existing = new GraphFiles();
        using var fresh = new GraphFiles();
        await using (var engine = await existing.StartAsync(database =>
            database.Schema(schema => schema.Node<Legacy>("Person", node => node.Property(person => person.Age)))))
        {
            await using var session = await GraphFiles.SessionAsync(engine);
            await session.ExecuteAsync("INSERT (:Person {Age:'42'})");
        }
        static void Configure(GraphDatabaseBuilder database)
        {
            database.Script("release-age", "ALTER CURRENT GRAPH TYPE SET {}");
            database.Script("convert-age", "MATCH (n:Person) SET n.Age = CAST(n.Age AS INT64)");
            database.Schema(schema => schema.Node<Resident>("Person", node => node.Property(person => person.Age)));
        }

        // Act
        await CheckStartsAsync(existing, fresh, Configure, async (session, seeded) =>
        {
            var rows = await GraphFiles.RowsAsync(session, "MATCH (n:Person) RETURN n.Age");

            // Assert
            if (seeded) { rows.ShouldHaveSingleItem()[0].ShouldBe(42L); }
            else { rows.ShouldBeEmpty(); }
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("INSERT (:Person {Age:'5'})"));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        });
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema.Migrations] - A script index survives beside the declaration on every start")]
    public async Task BuildAsync_ScriptIndex_ShouldRemainAdHoc()
    {
        // Arrange
        using var existing = new GraphFiles();
        using var fresh = new GraphFiles();
        await using (var engine = await existing.StartAsync())
        {
            await using var session = await GraphFiles.SessionAsync(engine);
            await session.ExecuteAsync("INSERT (:Person {Name:'Ada'})");
        }
        static void Configure(GraphDatabaseBuilder database) => database
            .Script("search", "CREATE INDEX by_name FOR (n:Person) ON (n.Name)")
            .Schema(schema => schema.Node<Person>("Person", node => node.Property(person => person.Name)));

        // Act
        await CheckStartsAsync(existing, fresh, Configure, async (session, seeded) =>
        {
            var owners = await GraphFiles.RowsAsync(session, "SHOW OBJECT OWNERSHIP");

            // Assert
            owners.Single(row => Equals(row[5], "by_name"))[6].ShouldBe("Adhoc");
            owners.Single(row => Equals(row[5], "Person"))[6].ShouldBe("Schema");
            var rows = await GraphFiles.RowsAsync(session, "MATCH (n:Person {Name:'Ada'}) RETURN n.Name");
            rows.Count.ShouldBe(seeded ? 1 : 0);
        });
    }

    private static async Task CheckStartsAsync(GraphFiles existing, GraphFiles fresh, Action<GraphDatabaseBuilder> configure,
        Func<GraphDatabaseSession, bool, Task> check)
    {
        foreach (var files in new[] { existing, fresh })
        {
            foreach (var mode in new[] { GraphProvisioningMode.Apply, GraphProvisioningMode.Verify })
            {
                await using var engine = await files.StartAsync(database =>
                {
                    database.Provisioning = mode;
                    configure(database);
                });
                await using var session = await GraphFiles.SessionAsync(engine);
                await check(session, files == existing);
            }
        }
    }
}
