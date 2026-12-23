using System;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Tcp.AotSample;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlServerTlsTerminalTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Client] - TLS missing databases retain their terminal code for at least 200 refusals")]
    public async Task ConnectAsync_RepeatedUnknownDatabaseOverTls_ShouldPreserveTerminalCode()
    {
        // Arrange: exercise the production Connections.Security decorator over real TCP.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var certificate = TcpTestCertificate.Create();
        var tcp = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var listener = tcp.UseTls(new()
        {
            AuthenticationOptions = new SslServerAuthenticationOptions { ServerCertificate = certificate },
        });
        await using var engine = SqlDatabaseEngine.Create("tls-terminal", new());
        await using var server = SqlDatabaseServer.Create(engine, new()
        {
            Listener = listener, ShutdownDrainTimeout = TimeSpan.FromSeconds(2),
        });
        await server.StartAsync(timeout.Token);
        await using var client = SqlClient.Create(new()
        {
            Settings = new DatabaseConnectionSettings { Database = "absent", EndPoint = listener.EndPoint, MaxPoolSize = 1 },
            ConnectionFactory = new TcpConnectionFactory().UseTls(TcpTestCertificate.ClientOptions(certificate)),
        });
        var elapsed = Stopwatch.StartNew();
        int refusals = 0;

        // Act: exercise teardown concurrently with the peer receiving its terminal error.
        do
        {
            var error = await Should.ThrowAsync<SqlClientException>(async () => await client.ConnectAsync(timeout.Token));
            error.Code.ShouldBe(ProtocolErrorCode.DatabaseNotFound, error.Message);
            refusals++;
        }
        while ((elapsed.Elapsed < TimeSpan.FromSeconds(1) || refusals < 200) && elapsed.Elapsed < TimeSpan.FromSeconds(45));

        // Assert
        refusals.ShouldBeGreaterThanOrEqualTo(200);
    }
}
