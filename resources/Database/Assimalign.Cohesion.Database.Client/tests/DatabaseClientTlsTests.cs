using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Tcp.AotSample;

namespace Assimalign.Cohesion.Database.Client.Tests;

public sealed class DatabaseClientTlsTests
{
    private readonly ITestOutputHelper _output;

    public DatabaseClientTlsTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - A TLS mismatch fails one connection and the next client gets in")]
    [InlineData("untrusted")]
    [InlineData("wrong-host")]
    [InlineData("plain-client")]
    [InlineData("plain-server")]
    public async Task ConnectAsync_TlsMismatch_ShouldFailOnlyThatConnection(string mismatch)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var certificate = TcpTestCertificate.Create();
        await using var engine = SqlDatabaseEngine.Create("tls", new());
        await engine.CreateDatabaseAsync("app", timeout.Token);
        using var reservation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reservation.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)reservation.LocalEndPoint!;
        var uri = new Uri($"cohesion-db://{endpoint}");
        var options = new SqlDatabaseServerOptions();
        bool serverUsesTls = mismatch != "plain-server";
        if (serverUsesTls)
        {
            options.Listen(uri, new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } });
        }
        else
        {
            options.Listen(uri);
        }
        await using var server = SqlDatabaseServer.Create(engine, options);
        reservation.Dispose();
        await server.StartAsync(timeout.Token);

        var tcp = new TcpConnectionFactory();
        IDuplexConnectionFactory mismatched = mismatch switch
        {
            "untrusted" => tcp.UseTls(new TlsClientOptions { AuthenticationOptions = { TargetHost = "localhost" } }),
            "wrong-host" => tcp.UseTls(TcpTestCertificate.ClientOptions(certificate, "other.test")),
            "plain-client" => tcp,
            _ => tcp.UseTls(TcpTestCertificate.ClientOptions(certificate)),
        };
        await using var client = CreateClient(mismatched);

        // Act
        var failure = await Should.ThrowAsync<TestClientException>(async () =>
            await client.ConnectAsync(timeout.Token));
        _output.WriteLine($"{mismatch} [{failure.Code}] {failure.Message}");
        if (failure.InnerException is not null)
        {
            _output.WriteLine(failure.GetBaseException().Message);
        }
        await using var correct = CreateClient(serverUsesTls ? tcp.UseTls(TcpTestCertificate.ClientOptions(certificate)) : tcp);
        await using var connection = await correct.ConnectAsync(timeout.Token);

        // Assert
        connection.IsOpen.ShouldBeTrue();
        connection.Database.ShouldBe("app");
        if (mismatch == "plain-client")
        {
            // The TCP dial succeeds. The transport closes while the client awaits the Startup response.
            failure.Code.ShouldBe(ProtocolErrorCode.Internal);
            if (failure.InnerException is null)
            {
                failure.Message.ShouldContain("during the startup handshake", Case.Sensitive);
            }
        }
        else
        {
            failure.Code.ShouldBe(ProtocolErrorCode.ConnectionFailure);
            failure.Message.ShouldContain(endpoint.ToString(), Case.Sensitive);
        }

        TestClient CreateClient(IDuplexConnectionFactory factory) => TestClient.Create(new TestClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "app", EndPoint = endpoint },
            ConnectionFactory = factory,
            Family = SqlProtocol.Family,
        });
    }
}
