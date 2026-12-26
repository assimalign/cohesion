using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// Edge type endpoints: any node, a label, and a node type named by a variable or a marker.
/// </summary>
public sealed class GraphEdgeEndpointTests
{
    private const string nodeTypes = "ALTER CURRENT GRAPH TYPE SET {(p:P =>), (q:Q =>), ";

    /// <summary>
    /// Gets the edge writes for each endpoint form, with the code a refused write reports.
    /// </summary>
    public static TheoryData<string, string, string?> Writes => new()
    {
        { "()-[:R =>]->()", "INSERT ()-[:R]->()", null },
        { "()-[:R =>]->()", "INSERT (:P)-[:R]->(:Q)", null },
        { "(:P)-[:R =>]->()", "INSERT (:P)-[:R]->()", null },
        { "(:P)-[:R =>]->()", "INSERT (:Q)-[:R]->(:P)", "CG03013" },
        { "()-[:R =>]->(:Tag)", "INSERT ()-[:R]->(:Tag)", null },
        { "()-[:R =>]->(:Tag)", "INSERT (:P)-[:R]->(:Q)", "CG03013" },
        { "(:P =>)-[:R =>]->(:Q IMPLIES)", "INSERT (:P)-[:R]->(:Q)", null },
        { "(:P =>)-[:R =>]->(:Q IMPLIES)", "INSERT (:Q)-[:R]->(:Q)", "CG03013" },
        { "(:P =>)-[:R =>]->(:Q IMPLIES)", "INSERT (:P)-[:R]->(:P)", "CG03013" },
        { "(p)-[:R =>]->(q)", "INSERT (:P:Extra)-[:R]->(:Q)", null },
        { "(p)-[:R =>]->(q)", "INSERT ()-[:R]->(:Q)", "CG03013" },
        { "(p)-[:R =>]->()", "INSERT (:P)-[:R]->(:Other)", null },
        { "()-[:R =>]->(:Tag)", "MATCH (a:P), (b:Q) INSERT (a)-[:R]->(b)", "CG03013" },
    };

    /// <summary>
    /// An edge write matches each endpoint form: any node always, a label or a node type by the
    /// label the node carries.
    /// </summary>
    /// <param name="edge">The edge type declaration.</param>
    /// <param name="write">The write to run.</param>
    /// <param name="code">The code of the refusal, or null when the write runs.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Graph] - Edge endpoints: a write matches any node, a label and a node type (#1878)")]
    [MemberData(nameof(Writes))]
    public async Task ExecuteAsync_EndpointWrite_ShouldMatchForm(string edge, string write, string? code)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("endpoint-writes", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, nodeTypes + edge + "}");
        await GraphStatements.RunAsync(session, "INSERT (:P), (:Q)");

        // Act
        Func<Task> run = async () => await GraphStatements.RunAsync(session, write);

        // Assert
        if (code is null) { await run(); }
        else
        {
            var error = await Should.ThrowAsync<DatabaseException>(run);
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        }
    }

    /// <summary>
    /// A refusal names only the endpoints that carry a label.
    /// </summary>
    /// <param name="edge">The edge type declaration.</param>
    /// <param name="write">The refused write.</param>
    /// <param name="message">The expected message.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Graph] - Edge endpoints: a refusal names only labelled endpoints (#1878)")]
    [InlineData("(:P)-[:R =>]->()", "INSERT ()-[:R]->()", "Edge type 'R' requires a source node with label 'P'.")]
    [InlineData("()-[:R =>]->(:Q)", "INSERT ()-[:R]->()", "Edge type 'R' requires a target node with label 'Q'.")]
    [InlineData("(:P)-[:R =>]->(:Q)", "INSERT ()-[:R]->()", "Edge type 'R' requires a source node with label 'P' and a target node with label 'Q'.")]
    public async Task ExecuteAsync_RefusedEndpoint_ShouldNameLabelledEndpoints(string edge, string write, string message)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("endpoint-messages", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, nodeTypes + edge + "}");
        await GraphStatements.RunAsync(session, "INSERT ()-[:R2]->()");

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, write));
        var existing = await Should.ThrowAsync<DatabaseException>(async () =>
            await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ADD {" + edge.Replace(":R ", ":R2 ", StringComparison.Ordinal) + "}"));

        // Assert
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03013");
        refusal.Diagnostics.ShouldHaveSingleItem().Message.ShouldBe(message);
        existing.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        existing.Diagnostics.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldEndWith(" violates the proposed graph type. " + message.Replace("'R'", "'R2'", StringComparison.Ordinal));
    }

    /// <summary>
    /// Removing a label checks only the label endpoints that name it, in both directions.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Graph] - Edge endpoints: a removed label is checked only against label endpoints (#1878)")]
    public async Task ExecuteAsync_RemoveLabel_ShouldCheckLabelEndpointsOnly()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("endpoint-removal", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:Tag)-[:OUT =>]->(), ()-[:IN =>]->(:Tag), ()-[:ANY =>]->()}");
        await GraphStatements.RunAsync(session, "INSERT (:Tag:One)-[:OUT]->(), ()-[:IN]->(:Tag:Two), (:Tag:Three)-[:ANY]->(:Tag:Four)");

        // Act
        await GraphStatements.RunAsync(session, "MATCH (n:Three) REMOVE n:Tag");
        await GraphStatements.RunAsync(session, "MATCH (n:Four) REMOVE n:Tag");
        var source = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "MATCH (n:One) REMOVE n:Tag"));
        var target = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "MATCH (n:Two) REMOVE n:Tag"));

        // Assert
        source.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03013");
        target.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03013");
        (await GraphStatements.RowsAsync(session, "MATCH (n:Tag) RETURN count(n)")).ShouldHaveSingleItem()[0].ShouldBe(2L);
    }

    /// <summary>
    /// A change from any node to a label checks the stored edges, and a change from a label to
    /// any node checks nothing.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Graph] - Edge endpoints: narrowing checks stored edges and widening checks nothing (#1878)")]
    public async Task ExecuteAsync_EndpointChange_ShouldCheckOnlyNarrowing()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("endpoint-changes", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, nodeTypes + "()-[:R =>]->(), (:P)-[:S =>]->()}");
        await GraphStatements.RunAsync(session, "INSERT (:Q)-[:R]->(), (:P)-[:S]->()");
        var validated = new List<string>();
        database.Catalog.BeforeGraphTypeValidation = validated.Add;
        try
        {
            // Act
            var narrowing = await Should.ThrowAsync<DatabaseException>(async () =>
                await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ALTER {(:P)-[:R =>]->()}"));
            var narrowed = new List<string>(validated);
            validated.Clear();
            await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ALTER {(:Q)-[:R =>]->(), ()-[:S =>]->()}");

            // Assert
            narrowing.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
            narrowed.ShouldBe(["R"]);
            validated.ShouldBe(["R"]);
        }
        finally { database.Catalog.BeforeGraphTypeValidation = null; }
        await GraphStatements.RunAsync(session, "INSERT (:Q)-[:S]->()");
        var current = (await GraphStatements.CurrentAsync(session))!;
        current.Edges.ShouldContain(edge => edge.Type == "S" && edge.Source.Length == 0);
    }

    /// <summary>
    /// A node type cannot be dropped while a remaining edge type names its label, whatever form
    /// declared the endpoint.
    /// </summary>
    /// <param name="edge">The edge type declaration.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Graph] - Edge endpoints: a node type named at an endpoint cannot be dropped (#1878)")]
    [InlineData("(:P)-[:R =>]->(:Q)")]
    [InlineData("(:P =>)-[:R =>]->(:Q =>)")]
    [InlineData("(p)-[:R =>]->(q)")]
    [InlineData("()-[:R =>]->(:Q)")]
    public async Task ExecuteAsync_DropReferencedNodeType_ShouldRefuse(string edge)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("endpoint-drop", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, nodeTypes + edge + ", ()-[:FREE =>]->()}");
        string before = (string)(await GraphStatements.RowsAsync(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem()[2]!;

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP {(:Q =>)}"));
        string after = (string)(await GraphStatements.RowsAsync(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem()[2]!;
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP {(:Q =>), ()-[:R =>]->()}");

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03011");
        error.Diagnostics.ShouldHaveSingleItem().Message.ShouldBe("Node type 'Q' cannot be dropped while edge type 'R' names its label at an endpoint.");
        after.ShouldBe(before);
        var current = (await GraphStatements.CurrentAsync(session))!;
        current.Nodes.ShouldHaveSingleItem().Label.ShouldBe("P");
        current.Edges.ShouldHaveSingleItem().Type.ShouldBe("FREE");
    }

    /// <summary>
    /// A marker endpoint needs a node type in the resulting graph type; a label endpoint does not.
    /// </summary>
    /// <param name="statement">The statement to run after the node types.</param>
    /// <param name="refused">True when the statement reports CG03011.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Graph] - Edge endpoints: a marker needs a node type of the resulting type (#1878)")]
    [InlineData("ALTER CURRENT GRAPH TYPE SET {(:Absent =>)-[:T =>]->()}", true)]
    [InlineData("ALTER CURRENT GRAPH TYPE SET {(:P =>), ()-[:T =>]->(:Absent IMPLIES)}", true)]
    [InlineData("ALTER CURRENT GRAPH TYPE SET {(:Absent)-[:T =>]->()}", false)]
    [InlineData("ALTER CURRENT GRAPH TYPE ADD {(:P =>)-[:T =>]->(:Q =>)}", false)]
    [InlineData("ALTER CURRENT GRAPH TYPE ALTER {(:Q =>)-[:E =>]->()}", false)]
    [InlineData("ALTER CURRENT GRAPH TYPE ADD {(:New =>)-[:T =>]->()}", true)]
    [InlineData("ALTER CURRENT GRAPH TYPE ADD {(n:New =>), (n)-[:T =>]->()}", false)]
    public async Task ExecuteAsync_MarkerEndpoint_ShouldNeedNodeType(string statement, bool refused)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("endpoint-marker", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, nodeTypes + "()-[:E =>]->()}");
        string before = (string)(await GraphStatements.RowsAsync(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem()[2]!;

        // Act
        Func<Task> run = async () => await GraphStatements.RunAsync(session, statement);

        // Assert
        if (!refused) { await run(); return; }
        var error = await Should.ThrowAsync<DatabaseException>(run);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03011");
        error.Diagnostics.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldStartWith("Edge type 'T' names node type '");
        ((string)(await GraphStatements.RowsAsync(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem()[2]!).ShouldBe(before);
    }

    /// <summary>
    /// An edge type with no properties and two any-node endpoints allows its relationship type
    /// in a closed graph type; an undeclared type stays refused there and allowed when open.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Graph] - Edge endpoints: an any-node edge type allows its type in CLOSED (#1878)")]
    public async Task ExecuteAsync_AnyNodeEdgeType_ShouldAllowTypeWhenClosed()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("endpoint-closed", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:P =>), (:Q =>), ()-[:LINK =>]->()} CLOSED");

        // Act
        await GraphStatements.RunAsync(session, "INSERT (:P)-[:LINK]->(:Q), (:Q)-[:LINK]->(:Q)");
        var closed = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "INSERT (:P)-[:OTHER]->(:Q)"));
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE OPEN");
        await GraphStatements.RunAsync(session, "INSERT (:P)-[:OTHER]->(:Q)");
        await GraphStatements.RunAsync(session, "MATCH ()-[r:OTHER]->() DELETE r");
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE CLOSED");

        // Assert
        closed.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03014");
        (await GraphStatements.RowsAsync(session, "MATCH ()-[r:LINK]->() RETURN count(r)")).ShouldHaveSingleItem()[0].ShouldBe(2L);
        (await GraphStatements.CurrentAsync(session))!.Edges.ShouldHaveSingleItem().Properties.ShouldBeEmpty();
    }

    /// <summary>
    /// A self loop through one node type and MERGE both follow the endpoint rules.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Graph] - Edge endpoints: a self loop and MERGE follow the endpoint rules (#1878)")]
    public async Task ExecuteAsync_SelfLoopAndMerge_ShouldFollowEndpoints()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("endpoint-loop", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(p:P =>), (p)-[:KNOWS =>]->(p), (:P)-[:SEES =>]->()}");

        // Act
        await GraphStatements.RunAsync(session, "INSERT (a:P {k: 1})-[:KNOWS]->(a)");
        var loop = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "INSERT (:P)-[:KNOWS]->(:Q)"));
        await GraphStatements.RunAsync(session, "MERGE (:P)-[:SEES]->(:Q)");
        var merge = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "MERGE (:Q)-[:SEES]->(:P)"));

        // Assert
        loop.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03013");
        merge.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03013");
        (await GraphStatements.RowsAsync(session, "MATCH (a:P)-[:KNOWS]->(a) RETURN a.k")).ShouldHaveSingleItem()[0].ShouldBe(1L);
        (await GraphStatements.RowsAsync(session, "MATCH ()-[r:SEES]->() RETURN count(r)")).ShouldHaveSingleItem()[0].ShouldBe(1L);
    }

    /// <summary>
    /// A label that only an endpoint names is not declared by the graph type, so its unused token can
    /// be dropped. The endpoint still requires the label.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Graph] - Edge endpoints: a label that only an endpoint names can be dropped and stays required (#1878)")]
    public async Task ExecuteAsync_DropEndpointLabel_ShouldKeepTheRule()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("endpoint-label", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {()-[:R =>]->(:Tag)}");
        await GraphStatements.RunAsync(session, "INSERT (:Tag)");
        await GraphStatements.RunAsync(session, "MATCH (n:Tag) DELETE n");

        // Act
        await GraphStatements.RunAsync(session, "DROP LABEL Tag");
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "INSERT ()-[:R]->()"));
        await GraphStatements.RunAsync(session, "INSERT ()-[:R]->(:Tag)");

        // Assert
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03013");
        (await GraphStatements.RowsAsync(session, "MATCH ()-[r:R]->(:Tag) RETURN count(r)")).ShouldHaveSingleItem()[0].ShouldBe(1L);
    }

    /// <summary>
    /// SHOW CURRENT GRAPH TYPE renders every endpoint form as the stored label, and running the
    /// text again leaves the same type.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Graph] - Edge endpoints: SHOW CURRENT GRAPH TYPE round-trips each form (#1878)")]
    public async Task ShowCurrentGraphType_EndpointForms_ShouldRoundTrip()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("endpoint-show", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, declaration);

        // Act
        string first = (string)(await GraphStatements.RowsAsync(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem()[2]!;
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}");
        await GraphStatements.RunAsync(session, first);
        string second = (string)(await GraphStatements.RowsAsync(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem()[2]!;

        // Assert
        first.ShouldBe(shown);
        second.ShouldBe(first);
    }

    /// <summary>
    /// The endpoint forms survive a clean close and a crash image, and still govern writes.
    /// </summary>
    /// <param name="crash">True to open a copy taken without closing; false to close cleanly.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Graph] - Edge endpoints: a clean close and a crash keep each form (#1878)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_EndpointForms_ShouldRecover(bool crash)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("endpoint-reopen", new() { StorageStrategy = strategy,
            CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1), MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("source", token);
        var session = await database.CreateSessionAsync(token);
        await GraphStatements.RunAsync(session, declaration, token);
        await GraphStatements.RunAsync(session, "INSERT (:P)-[:B]->(), ()-[:A]->(:Tag)", token);

        // Act
        string name = "source";
        if (crash)
        {
            strategy.CopyDatabase("source", "image");
            name = "image";
        }
        await session.DisposeAsync();
        await database.DisposeAsync();

        // Assert
        for (int reopen = 0; reopen < 2; reopen++)
        {
            var reopened = await engine.OpenDatabaseAsync(name, token);
            await using (var reader = await reopened.CreateSessionAsync(token))
            {
                ((string)(await GraphStatements.RowsAsync(reader, "SHOW CURRENT GRAPH TYPE", token)).ShouldHaveSingleItem()[2]!).ShouldBe(shown);
                (await GraphStatements.RowsAsync(reader, "MATCH ()-[r]->() RETURN count(r)", token)).ShouldHaveSingleItem()[0].ShouldBe(2L);
                await GraphStatements.RunAsync(reader, "INSERT ()-[:LINK]->()", token);
                var refusal = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(reader, "INSERT ()-[:B]->()", token));
                refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03013");
                var drop = await Should.ThrowAsync<DatabaseException>(async () =>
                    await GraphStatements.RunAsync(reader, "ALTER CURRENT GRAPH TYPE DROP {(:P =>)}", token));
                drop.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03011");
                await GraphStatements.RunAsync(reader, "MATCH ()-[r:LINK]->() DELETE r", token);
            }
            await reopened.DisposeAsync();
        }
    }

    private const string declaration = "ALTER CURRENT GRAPH TYPE SET {(p:P =>), ()-[:A =>]->(:Tag), (p)-[:B =>]->(), (:P)-[:C =>]->(:P IMPLIES), ()-[:LINK =>]->()}";

    private const string shown = "ALTER CURRENT GRAPH TYPE SET {(:\"P\" =>), ()-[:\"A\" =>]->(:\"Tag\"), (:\"P\")-[:\"B\" =>]->(), " +
        "(:\"P\")-[:\"C\" =>]->(:\"P\"), ()-[:\"LINK\" =>]->()}";
}
