using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// End-to-end tests for the shared client core (#852): connect + handshake,
/// execute with typed results, error mapping, and session-reusing pooling —
/// against the real server and a live SQL engine over the in-memory driver.
/// </summary>
public class DatabaseClientTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Client] - Mutable settings are checked before sending startup")]
    public async Task ConnectAsync_DatabaseNameContract_ShouldCheckCurrentSettings()
    {
        // Arrange
        var factory = ScriptedConnectionFactory.Stalled();
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = DatabaseConnectionSettings.For(new Uri("tcp://localhost:5740"), "app"),
            ConnectionFactory = factory,
        });
        client.Settings.Database = "CON";

        // Act
        var failure = await Should.ThrowAsync<SqlClientException>(() =>
            client.ConnectAsync(ClientTestHarness.Timeout()).AsTask());

        // Assert
        factory.Dials.ShouldBe(0);
        failure.Code.ShouldBe(ProtocolErrorCode.DatabaseNotFound);
        failure.Message.ShouldBe($"{DatabaseNameCases.Rule} 'CON' is a Windows device name.");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - An idle connection cannot hide an invalid settings change")]
    public async Task ConnectAsync_ChangedName_ShouldCheckBeforeReuse()
    {
        // Arrange
        await using var harness = await ClientTestHarness.StartAsync();
        await using (var first = await harness.Client.ConnectAsync(ClientTestHarness.Timeout())) { }
        harness.Client.Settings.Database = " app";

        // Act
        var failure = await Should.ThrowAsync<SqlClientException>(() =>
            harness.Client.ConnectAsync(ClientTestHarness.Timeout()).AsTask());

        // Assert
        failure.Code.ShouldBe(ProtocolErrorCode.DatabaseNotFound);
        failure.Message.ShouldBe($"{DatabaseNameCases.Rule} The name holds U+0020 at position 0.");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Client creation validates the database before dialing")]
    [MemberData(nameof(DatabaseNameCases.Names), MemberType = typeof(DatabaseNameCases))]
    public async Task Create_DatabaseNameContract_ShouldMatchEngine(string name, string? reason)
    {
        // Arrange
        await using var listener = new Assimalign.Cohesion.Connections.InMemory.InMemoryConnectionListener();
        var options = new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = name, EndPoint = listener.EndPoint },
            ConnectionFactory = listener.CreateFactory(),
        };

        // Act
        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var client = SqlClient.Create(options);
        });

        // Assert
        if (reason is null) { failure.ShouldBeNull(); }
        else { failure.ShouldBeOfType<ArgumentException>().Message.ShouldStartWith($"{DatabaseNameCases.Rule} {reason}", Case.Sensitive); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Execute: SELECT materializes typed columns and rows over the wire")]
    public async Task ExecuteAsync_Select_ShouldMaterializeTypedRows()
    {
        // Arrange
        await using var harness = await ClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(ClientTestHarness.Timeout());

        // Act
        var result = await connection.QueryAsync("SELECT id, name FROM users ORDER BY id",
            cancellationToken: ClientTestHarness.Timeout());

        // Assert
        result.AffectedCount.ShouldBe(-1);
        result.Columns.Count.ShouldBe(2);
        result.Columns[0].ShouldBe(new SqlColumn("id", 0, DatabaseType.Int32));
        result.Columns[1].ShouldBe(new SqlColumn("name", 1, DatabaseType.String, 100));

        result.Count.ShouldBe(2);
        result[0].FieldCount.ShouldBe(2);
        result[0][0].ShouldBe(1);
        result[0][1].ShouldBe("ada");
        result[1].FieldCount.ShouldBe(2);
        result[1][0].ShouldBe(2);
        result[1][1].ShouldBe("grace");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Execute: parameters round-trip through the shared value codec")]
    public async Task ExecuteAsync_WithParameters_ShouldBindValues()
    {
        // Arrange
        await using var harness = await ClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(ClientTestHarness.Timeout());

        // Act
        var result = await connection.QueryAsync(
            "SELECT name FROM users WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = 2 },
            ClientTestHarness.Timeout());

        // Assert
        var row = result.ShouldHaveSingleItem();
        row.FieldCount.ShouldBe(1);
        row[0].ShouldBe("grace");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Execute: statement results carry the affected count")]
    public async Task ExecuteAsync_Insert_ShouldReturnAffectedCount()
    {
        // Arrange
        await using var harness = await ClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(ClientTestHarness.Timeout());

        // Act
        var result = await connection.QueryAsync("INSERT INTO users (id, name) VALUES (3, 'lin')",
            cancellationToken: ClientTestHarness.Timeout());

        // Assert
        result.AffectedCount.ShouldBe(1);
        result.Columns.ShouldBeEmpty();
        result.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Errors: server error frames surface as client exceptions with the wire code")]
    public async Task ExecuteAsync_InvalidStatement_ShouldThrowWithWireCode_AndConnectionSurvives()
    {
        // Arrange
        await using var harness = await ClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(ClientTestHarness.Timeout());

        // Act: an unknown command → ParseFailure; a missing table → ExecutionFailure
        var parseFailure = await Should.ThrowAsync<SqlClientException>(
            async () => await connection.QueryAsync("MERGE INTO users;",
                cancellationToken: ClientTestHarness.Timeout()));

        var executionFailure = await Should.ThrowAsync<SqlClientException>(
            async () => await connection.QueryAsync("SELECT id FROM missing_table",
                cancellationToken: ClientTestHarness.Timeout()));

        // Assert: codes map, and the connection is still usable afterwards
        parseFailure.Code.ShouldBe(ProtocolErrorCode.ParseFailure);
        executionFailure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        connection.IsOpen.ShouldBeTrue();

        var result = await connection.QueryAsync("SELECT id FROM users WHERE id = 1",
            cancellationToken: ClientTestHarness.Timeout());
        result.ShouldHaveSingleItem();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Pooling: returning and re-renting reuses the authenticated session")]
    public async Task ConnectAsync_AfterReturn_ShouldReuseAuthenticatedSession()
    {
        // Arrange
        await using var harness = await ClientTestHarness.StartAsync();

        // Act: rent, execute, return; then rent again
        var first = await harness.Client.ConnectAsync(ClientTestHarness.Timeout());
        Guid sessionId = harness.Server.Sessions.ShouldHaveSingleItem().Id;
        await first.QueryAsync("SELECT id FROM users WHERE id = 1",
            cancellationToken: ClientTestHarness.Timeout());
        await first.DisposeAsync();

        var second = await harness.Client.ConnectAsync(ClientTestHarness.Timeout());
        await second.QueryAsync("SELECT id FROM users WHERE id = 2",
            cancellationToken: ClientTestHarness.Timeout());

        // Assert: a new lease reuses the same authenticated server session.
        second.ShouldNotBeSameAs(first);
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(sessionId);
        harness.Server.Sessions.ShouldHaveSingleItem();

        await second.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Pooling: an exhausted pool waits for a return")]
    public async Task ConnectAsync_AtPoolLimit_ShouldWaitForReturn()
    {
        // Arrange
        await using var harness = await ClientTestHarness.StartAsync(configureSettings: settings => settings.MaxPoolSize = 1);
        var first = await harness.Client.ConnectAsync(ClientTestHarness.Timeout());
        Guid sessionId = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        // Act: the second rent blocks until the first connection returns
        Task<SqlConnection> pending = harness.Client.ConnectAsync(ClientTestHarness.Timeout()).AsTask();
        await Task.Delay(100);
        pending.IsCompleted.ShouldBeFalse();

        await first.DisposeAsync();
        var second = await pending;

        // Assert
        second.ShouldNotBeSameAs(first);
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(sessionId);
        await second.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Errors: a server at capacity surfaces Unavailable on open")]
    public async Task ConnectAsync_ServerAtCapacity_ShouldSurfaceUnavailable()
    {
        // Arrange: MaxSessions=1, and a first client connection holding the slot
        await using var harness = await ClientTestHarness.StartAsync(configureServer: options => options.MaxSessions = 1);
        await using var holder = await harness.Client.ConnectAsync(ClientTestHarness.Timeout());

        // A second client with its own pool (the first pool would just queue)
        var second = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings
            {
                Database = ClientTestHarness.DatabaseName,
                EndPoint = harness.Listener.EndPoint,
            },
            ConnectionFactory = harness.Listener.CreateFactory(),
        });

        await using (second)
        {
            // Act / Assert
            var exception = await Should.ThrowAsync<SqlClientException>(
                async () => await second.ConnectAsync(ClientTestHarness.Timeout()));

            exception.Code.ShouldBe(ProtocolErrorCode.Unavailable);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Options: creation names each missing part")]
    public void Create_WithIncompleteOptions_ShouldNameTheMissingPart()
    {
        // Arrange
        var settings = DatabaseConnectionSettings.For(new Uri("tcp://localhost:5740"), "app");
        var factory = ScriptedConnectionFactory.Stalled();

        // Act
        var noOptions = Should.Throw<ArgumentNullException>(() => SqlClient.Create(null!));
        var noSettings = Should.Throw<ArgumentException>(() => SqlClient.Create(new SqlClientOptions { ConnectionFactory = factory }));
        var noFactory = Should.Throw<ArgumentException>(() => SqlClient.Create(new SqlClientOptions { Settings = settings }));
        var noEndPoint = Should.Throw<ArgumentException>(() => SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "app" },
            ConnectionFactory = factory,
        }));
        var noFamily = Should.Throw<ArgumentNullException>(() => TestClient.Create(new TestClientOptions
        {
            Settings = settings,
            ConnectionFactory = factory,
            Family = null!,
        }));

        // Assert
        noOptions.ParamName.ShouldBe("options");
        noSettings.ParamName.ShouldBe("options");
        noSettings.Message.ShouldStartWith("Connection settings are required.", Case.Sensitive);
        noFactory.ParamName.ShouldBe("options");
        noFactory.Message.ShouldStartWith("A connection factory is required.", Case.Sensitive);
        noEndPoint.ParamName.ShouldBe("options");
        noEndPoint.Message.ShouldStartWith("The settings must carry an endpoint", Case.Sensitive);
        noFamily.ParamName.ShouldBe("family");
    }
}
