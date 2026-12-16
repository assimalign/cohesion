using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

public sealed class SqlDeferredForeignKeyWireTests
{
    private const string createParentKey = "CREATE UNIQUE INDEX uq_users_id ON users(id)";
    private const string createChild = "CREATE TABLE child (pid INT, CONSTRAINT fk_child FOREIGN KEY(pid) REFERENCES users(id) DEFERRABLE INITIALLY IMMEDIATE)";

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - A deferred foreign-key error at COMMIT is followed by Ready idle")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_DeferredCommitFails_ShouldReturnErrorAndReadyIdle(bool tcp)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        IDuplexConnectionFactory factory = tcp ? new TcpConnectionFactory() : ((InMemoryConnectionListener)harness.Listener).CreateFactory();
        await using var transport = await factory.ConnectAsync(harness.Listener.EndPoint, token);
        await using var channel = new ProtocolChannel(transport.AsStream(), SqlProtocol.Family, true);
        var wire = new SavepointWireControl(channel, (ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolMessageType.Error,
            sql => ProtocolExecuteMessage.Create(sql).Encode(), frame => (ProtocolErrorMessage.Decode(frame.Payload.Span).Message, null), token);
        await wire.StartAsync(SqlClientTestHarness.DatabaseName);
        (await wire.ExecuteAsync(createParentKey, ProtocolTransactionStatus.Idle)).ShouldBeTrue();
        (await wire.ExecuteAsync(createChild, ProtocolTransactionStatus.Idle)).ShouldBeTrue();
        (await wire.ExecuteAsync("BEGIN", ProtocolTransactionStatus.Active)).ShouldBeTrue();
        (await wire.ExecuteAsync("SET CONSTRAINTS fk_child DEFERRED", ProtocolTransactionStatus.Active)).ShouldBeTrue();
        (await wire.ExecuteAsync("INSERT INTO users(id) VALUES(7)", ProtocolTransactionStatus.Active)).ShouldBeTrue();
        (await wire.ExecuteAsync("INSERT INTO child VALUES(8)", ProtocolTransactionStatus.Active)).ShouldBeTrue();

        // Act
        (await wire.ExecuteAsync("COMMIT", ProtocolTransactionStatus.Idle)).ShouldBeFalse();

        // Assert
        var message = wire.LastFailure.ShouldNotBeNull();
        wire.LastCode.ShouldBe("CS03039");
        message.ShouldNotContain("CS03039:", Case.Sensitive);
        message.ShouldContain("fk_child", Case.Sensitive);
        (await wire.ExecuteAsync("BEGIN", ProtocolTransactionStatus.Active)).ShouldBeTrue();
        (await wire.ExecuteAsync("INSERT INTO users(id) VALUES(7)", ProtocolTransactionStatus.Active)).ShouldBeTrue();
        (await wire.ExecuteAsync("COMMIT", ProtocolTransactionStatus.Idle)).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - A pooled session releases deferred checks and rollback removes all writes")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConnectAsync_PendingOrFailedCommit_ShouldReuseCleanPhysicalSession(bool tcp, bool commit)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp, configureSettings: settings => settings.MaxPoolSize = 1);
        Guid session;
        await using (var lease = await harness.Client.ConnectAsync(token))
        {
            session = harness.Server.Sessions.Single().Id;
            await lease.ExecuteAsync(createParentKey, cancellationToken: token);
            await lease.ExecuteAsync(createChild, cancellationToken: token);
            await lease.ExecuteAsync("BEGIN", cancellationToken: token);
            await lease.ExecuteAsync("SET CONSTRAINTS ALL DEFERRED", cancellationToken: token);
            await lease.ExecuteAsync("INSERT INTO users(id) VALUES(7)", cancellationToken: token);
            await lease.ExecuteAsync("INSERT INTO child VALUES(8)", cancellationToken: token);

            // Act
            if (commit)
            {
                var failure = await Should.ThrowAsync<SqlClientException>(async () => await lease.ExecuteAsync("COMMIT", cancellationToken: token));
                failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
                failure.ConnectionUsable.ShouldBeTrue();
                var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
                diagnostic.Code.ShouldBe("CS03039");
                diagnostic.Message.ShouldNotBeNull().ShouldContain("fk_child", Case.Sensitive);
                (await lease.QueryAsync("SELECT pid FROM child", cancellationToken: token)).Count.ShouldBe(0);
            }
        }

        // Assert
        await using var reused = await harness.Client.ConnectAsync(token);
        harness.Server.Sessions.Single().Id.ShouldBe(session);
        (await reused.QueryAsync("SELECT id FROM users WHERE id=7", cancellationToken: token)).Count.ShouldBe(0);
        (await reused.QueryAsync("SELECT pid FROM child", cancellationToken: token)).Count.ShouldBe(0);
        await reused.ExecuteAsync("BEGIN", cancellationToken: token);
        var immediate = await Should.ThrowAsync<SqlClientException>(async () => await reused.ExecuteAsync("INSERT INTO child VALUES(8)", cancellationToken: token));
        immediate.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03039");
        await reused.ExecuteAsync("INSERT INTO child VALUES(1)", cancellationToken: token);
        await reused.ExecuteAsync("COMMIT", cancellationToken: token);
        (await reused.QueryAsync("SELECT pid FROM child", cancellationToken: token)).Count.ShouldBe(1);
    }
}
