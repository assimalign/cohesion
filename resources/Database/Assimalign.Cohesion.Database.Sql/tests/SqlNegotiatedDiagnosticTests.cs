using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Internal;

using Assimalign.Cohesion.Database.Sql.Protocol;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlNegotiatedDiagnosticTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - session result double sends warnings to the real client and filters Information")]
    public async Task ExecuteAsync_SuccessWarning_ShouldReachTypedResultAndExcludeInformation()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new() { Database = ServerTestHarness.DatabaseName, EndPoint = harness.Listener.EndPoint },
            ConnectionFactory = harness.Listener.CreateFactory(),
        });
        await using var connection = await client.ConnectAsync(TestTimeout.Token());
        var serverSession = (SqlDatabaseServerSession)harness.Server.Sessions.Single();
        int calls = 0;
        serverSession.ExecuteResultOverride = () => { calls++; return new DiagnosticSessionResult(); };
        // Act
        var first = await connection.QueryAsync("SELECT 1", cancellationToken: TestTimeout.Token());
        var second = await connection.QueryAsync("SELECT 1", cancellationToken: TestTimeout.Token());
        // Assert
        calls.ShouldBe(2);
        first.Diagnostics.ShouldHaveSingleItem().ShouldBe(new ProtocolDiagnostic(ProtocolDiagnosticSeverity.Warning, "SQLTEST001", "Test warning", 0, 6, 1));
        second.Diagnostics.ShouldBe(first.Diagnostics);
        connection.IsOpen.ShouldBeTrue();
        harness.Server.Sessions.Count.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Startup rejects incompatible versions and missing capability counts before authentication")]
    [InlineData(2, 0, false, ProtocolErrorCode.UnsupportedVersion)]
    [InlineData(3, 0, true, ProtocolErrorCode.UnsupportedVersion)]
    [InlineData(4, 0, false, ProtocolErrorCode.ProtocolViolation)]
    public async Task Handshake_InvalidStartup_ShouldRefuse(byte major, byte minor, bool hasCount, ProtocolErrorCode code)
    {
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();
        byte[] prefix = [0, major, 0, minor, 0, 0, 0, 3, 97, 112, 112, 0, 0, 0, 1, 117];
        byte[] startup = hasCount ? [.. prefix, 0, 0] : prefix;

        await client.SendAsync(ProtocolMessageType.Startup, startup);

        var error = await client.ExpectAsync(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(error.Payload.Span).Code.ShouldBe(code);
        (await client.ReadAsync()).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Empty capability lists still deliver structured errors and status")]
    public async Task Execute_EmptyAgreement_ShouldReturnDiagnostics()
    {
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();
        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("SELECT absent FROM users").Encode());

        var frame = await client.ExpectAsync(ProtocolMessageType.Diagnostics);
        ProtocolDiagnosticsMessage.Decode(frame.Payload.Span).Entries.ShouldHaveSingleItem().Code.ShouldBe("CS01015");
        var error = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Message.ShouldNotContain("CS01015");
        await client.SendAsync(ProtocolMessageType.Ping);
        await client.ExpectAsync(ProtocolMessageType.Pong);
    }
}
