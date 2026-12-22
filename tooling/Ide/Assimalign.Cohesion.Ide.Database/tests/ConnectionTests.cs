using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Sql;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>
/// Verifies saved connection configuration, failure isolation and removal in one IDE session.
/// </summary>
public sealed class ConnectionTests
{
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Add connection rejects a reserved database name as an invalid field")]
    public async Task AddConnection_InvalidName_ShouldRejectBeforePublishing()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var ide = new DatabaseIde(timeout.Token);
        var root = await ide.InitializeAsync(cancellationToken: timeout.Token);
        var command = new ToolCommand(ide.Tool.Descriptor.Id, "database.connection.add", JsonElement.Parse("""
            {"name":"invalid","endpoint":"localhost","model":"Sql","database":"CON"}
            """), root.Id);

        // Act
        var error = await Should.ThrowAsync<ToolException>(() => ide.Tool.InvokeAsync(command, cancellationToken: timeout.Token).AsTask());

        // Assert
        error.Code.ShouldBe(ToolErrorCode.InvalidParams);
        error.Message.ShouldStartWith("A database name must be 1 to 128 ASCII", Case.Sensitive);
        error.Message.ShouldEndWith("'CON' is a Windows device name.", Case.Sensitive);
        (await ide.ChildrenAsync(root, timeout.Token)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - A saved invalid database gets an unavailable catalog and a handled query failure")]
    public async Task Initialize_InvalidSavedName_ShouldShowUnavailable()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var ide = new DatabaseIde(token);
        var root = await ide.InitializeAsync(JsonElement.Parse("""
            {"connections":[{"name":"old","endpoint":"localhost","model":"Sql","database":"CON"}]}
            """), token);
        var connection = (await ide.ChildrenAsync(root, token)).ShouldHaveSingleItem();
        var target = (await ide.ChildrenAsync(connection, token)).ShouldHaveSingleItem();

        // Act
        var catalog = (await ide.ChildrenAsync(target, token))[0];
        var result = await ide.ExecuteAsync(new("sql", "SELECT 1;", target.Id), token);

        // Assert
        catalog.Label.ShouldBe("Catalog unavailable");
        catalog.Description.ShouldNotBeNull().ShouldContain("'CON' is a Windows device name.", Case.Sensitive);
        result.Views.OfType<MessagesView>().Single().Items.ShouldContain(
            item => item.Severity == ToolMessageSeverity.Error && item.Text.Contains("'CON' is a Windows device name.", StringComparison.Ordinal));
    }

    /// <summary>
    /// The server can report either DatabaseNotFound or a closed connection for the same
    /// missing database. Either outcome belongs on the panel and leaves the IDE responsive.
    /// </summary>
    /// <returns>The end-to-end saved connection check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Initialize: Failed saved connections should leave other targets usable")]
    public async Task Initialize_SavedConnections_ShouldIsolateFailuresAndRemoveClientAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("ide-saved");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        string endpoint = await program.StartAsync(engine, token);
        // Keep a port bound without listening so no unrelated service can accept this connection.
        using var offline = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        offline.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endpointUri = new Uri($"cohesion-db://{offline.LocalEndPoint}");
        await using var lateServer = SqlDatabaseServer.Create(engine, new SqlDatabaseServerOptions().Listen(endpointUri));
        var settings = JsonElement.Parse($$"""
            {"connections":[
                {"name":"saved","endpoint":"{{endpoint}}","model":"Sql","database":"smoke","principal":"studio"},
                {"name":"absent","endpoint":"{{endpoint}}","model":"Sql","database":"missing"},
                {"name":"offline","endpoint":"{{endpointUri}}","model":"Sql","database":"smoke"},
                {"name":"default-port","endpoint":"localhost","model":"Graph","database":"smoke"}
            ]}
            """);
        await using var ide = new DatabaseIde(token);
        var root = await ide.InitializeAsync(settings, token);
        var connections = await ide.ChildrenAsync(root, token);
        connections.Count.ShouldBe(4);
        var saved = connections.Single(node => node.Label == "saved");
        var target = (await ide.ChildrenAsync(saved, token)).Single();

        // Act
        var absent = (await ide.ChildrenAsync(connections.Single(node => node.Label == "absent"), token)).Single();
        var late = (await ide.ChildrenAsync(connections.Single(node => node.Label == "offline"), token)).Single();
        var missing = await ide.ExecuteAsync(new("sql", "SELECT 1;", absent.Id), token);
        var refused = await ide.ExecuteAsync(new("sql", "SELECT 1;", late.Id), token);
        var databaseChildren = await ide.ChildrenAsync(late, token);
        var catalog = databaseChildren[0];

        // Retry the very same target now that the program is listening at its configured URI.
        offline.Dispose();
        await lateServer.StartAsync(token);
        var recovered = await ide.ExecuteAsync(new("sql", "SELECT 1;", late.Id), token);
        var mismatch = await ide.ExecuteAsync(new("gql", "RETURN 1;", target.Id), token);
        var working = await ide.ExecuteAsync(new("sql", "SELECT 42;", target.Id), token);
        var remove = saved.Actions.Single(action => action.Id.Value == "database.connection.remove");
        var removed = await ide.InvokeAsync(saved, remove.Id, cancellationToken: token);
        var remaining = await ide.ChildrenAsync(root, token);

        // Assert
        missing.Views.OfType<MessagesView>().Single().Items.ShouldContain(
            item => item.Severity == ToolMessageSeverity.Error && !string.IsNullOrWhiteSpace(item.Text));
        var failure = refused.Views.OfType<MessagesView>().Single().Items.First();
        failure.Severity.ShouldBe(ToolMessageSeverity.Error);
        failure.Text.ShouldContain("ConnectionFailure:", Case.Sensitive);
        failure.Text.ShouldNotContain("ConnectionFailure/ConnectionFailure", Case.Sensitive);
        catalog.Label.ShouldBe("Catalog unavailable");
        catalog.HasChildren.ShouldBeFalse();
        databaseChildren.Select(node => node.Label).ShouldBe(["Catalog unavailable", "System"]);
        recovered.Views.OfType<TableView>().Single().Rows.Single().Single().ShouldBe("1");
        mismatch.Views.OfType<MessagesView>().Single().Items.ShouldContain(item => item.Severity == ToolMessageSeverity.Error);
        working.Views.OfType<TableView>().Single().Rows.Single().Single().ShouldBe("42");
        remove.InvokesCommand.ShouldBeTrue();
        removed.ChangedNodes.ShouldNotBeNull().ShouldContain(root.Id);
        ide.Changes.ShouldBeEmpty();
        remaining.Count.ShouldBe(3);
        remaining.ShouldNotContain(node => node.Id == saved.Id);
    }
}
