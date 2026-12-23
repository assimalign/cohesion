using System;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphDatabaseScopeTests
{
    [Theory]
    [InlineData("USE other")]
    [InlineData("CREATE DATABASE injected")]
    [InlineData("DROP DATABASE other")]
    [InlineData("SHOW DATABASES")]
    [InlineData("MATCH (a:other.Person) RETURN a")]
    [InlineData("MATCH (a:Person) AT other RETURN a")]
    public async Task Every_operation_checks_database_binding_and_Gql_cannot_reach_server_scope(string command)
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var own = await engine.CreateDatabaseAsync("own");
        var other = await engine.CreateDatabaseAsync("other");
        await using var session = await own.CreateSessionAsync();
        await using var otherSession = await other.CreateSessionAsync();
        var a = await other.CreateNodeAsync(otherSession, ["Person"]);
        var b = await other.CreateNodeAsync(otherSession, ["Person"]);
        var edge = await other.CreateRelationshipAsync(otherSession, a.Id, b.Id, "KNOWS");
        session.Database.ShouldBeSameAs(own);
        await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(command));
        await Should.ThrowAsync<DatabaseException>(async () => await other.CreateNodeAsync(session, ["Person"]));
        await Should.ThrowAsync<DatabaseException>(async () => await other.GetNodeAsync(session, a.Id));
        await Should.ThrowAsync<DatabaseException>(async () => await other.DeleteNodeAsync(session, a.Id));
        await Should.ThrowAsync<DatabaseException>(async () => await other.CreateRelationshipAsync(session, a.Id, b.Id, "KNOWS"));
        await Should.ThrowAsync<DatabaseException>(async () => await other.DeleteRelationshipAsync(session, edge.Id));
        var wrongSession = await Should.ThrowAsync<DatabaseException>(async () => { await foreach (var node in other.TraverseAsync(session, new(a.Id))) { } });
        wrongSession.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG07005");
        (await other.GetNodeAsync(otherSession, a.Id)).ShouldNotBeNull();
        engine.TryGetDatabase("other", out _).ShouldBeTrue();
        engine.TryGetDatabase("injected", out _).ShouldBeFalse();
        await session.DisposeAsync();
        await Should.ThrowAsync<DatabaseException>(async () => await own.CreateNodeAsync(session, ["Person"]));
    }

    /// <summary>
    /// Typed operations reject a missing session and identify a foreign session with CG07005.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Scope: a null session or database is an argument error, another database's session is CG07005")]
    public async Task CreateNodeAsync_NullOrForeignSession_ShouldRefuseByArgumentOrCode()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var own = await engine.CreateDatabaseAsync("own");
        var other = await engine.CreateDatabaseAsync("other");
        await using var foreign = await other.CreateSessionAsync();

        // Act
        var nullSession = await Should.ThrowAsync<ArgumentNullException>(async () => await own.CreateNodeAsync(null!, ["Person"]));
        var nullRead = await Should.ThrowAsync<ArgumentNullException>(async () => await own.GetNodeAsync(null!, new GraphNodeId(1)));
        var foreignSession = await Should.ThrowAsync<DatabaseException>(async () => await own.CreateNodeAsync(foreign, ["Person"]));

        // Assert
        nullSession.ParamName.ShouldBe("session");
        nullRead.ParamName.ShouldBe("session");
        foreignSession.Message.ShouldStartWith("CG07005", Case.Sensitive);
    }
}
