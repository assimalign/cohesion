using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphServerProtocolTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Graph server exposes the TCP address assigned at bind")]
    public async Task StartAsync_EphemeralPort_ShouldExposeBoundEndPoint()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("server-endpoint", new());
        var listener = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var server = GraphDatabaseServer.Create(engine, new() { Listener = listener });

        // Act
        await server.StartAsync(TestTimeout.Token());

        // Assert
        server.EndPoint.ShouldBe(listener.EndPoint);
        server.EndPoint.ShouldBeOfType<IPEndPoint>().Port.ShouldBeGreaterThan(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Peer termination rolls back a text-started wire transaction (#1540, #1725)")]
    [InlineData("START TRANSACTION")]
    [InlineData("BEGIN")]
    [InlineData("BEGIN TRANSACTION")]
    public async Task Terminate_TextTransaction_ShouldRollbackBeforeSessionCompletes(string begin)
    {
        await WithServerAsync(async (server, channel, token) =>
        {
            var session = (Internal.GraphDatabaseServerSession)server.Sessions.ShouldHaveSingleItem();
            var databaseSession = session.DatabaseSession.ShouldNotBeNull();
            foreach (var statement in new[] { begin, "INSERT (:Pending)" })
            {
                await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.Execute,
                    GraphProtocolExecuteMessage.Create(statement).Encode(), token);
                (await ReadAsync(channel, token)).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultComplete);
            }
            var transaction = databaseSession.CurrentTransaction.ShouldNotBeNull();
            await WriteAsync(channel, ProtocolMessageType.Terminate, [], token);
            await session.Completion.WaitAsync(token);
            transaction.State.ShouldBe(TransactionState.RolledBack);
            await using var reader = await databaseSession.Database.CreateSessionAsync(token);
            await using var result = (Execution.DatabaseResultSet)await reader.ExecuteAsync("MATCH (n:Pending) RETURN count(*)", cancellationToken: token);
            await foreach (var row in result.GetRowsAsync(token)) { row.GetInt64(0).ShouldBe(0L); }
        });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Server: an unbound parameter is a reusable execution failure on either exchange")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_UnboundParameter_ShouldFailAndKeepSessionReady(bool paths)
    {
        // Arrange
        await WithServerAsync(async (channel, token) =>
        {
            // Act
            await WriteAsync(channel, (ProtocolMessageType)(paths ? GraphProtocolMessageType.ExecutePaths : GraphProtocolMessageType.Execute),
                GraphProtocolExecuteMessage.Create(paths ? "MATCH (n {k: $missing}) RETURN n" : "MATCH (n {k: $missing}) RETURN n.k").Encode(), token);
            var error = await ReadErrorAsync(channel, token);

            // Assert
            error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            error.Diagnostics.ShouldContain(item => item.Code == "CG05001");
            await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.ExecutePaths,
                GraphProtocolExecuteMessage.Create("MATCH (n) RETURN n").Encode(), token);
            var complete = await ReadAsync(channel, token);
            complete.Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.PathsComplete);
            GraphProtocolPathsCompleteMessage.Decode(complete.Payload.Span).PathCount.ShouldBe(0);
        });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Server: unknown frame terminates the session")]
    public async Task Message_UnknownIdentifier_ShouldRejectAndClose()
    {
        await WithServerAsync(async (_, channel, connection, token) =>
        {
            var stream = connection.AsStream();
            await stream.WriteAsync(new byte[] { 0, 0, 0, 0, 9 }, token);
            await stream.FlushAsync(token);
            var error = await ReadErrorAsync(channel, token);
            error.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
            (await channel.Reader.ReadFrameAsync(token)).ShouldBeNull();
        });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Server: invalid path requests fail without returning scalar frames")]
    [InlineData("MATCH (n) RETURN n.name")]
    [InlineData("MATCH (n) RETURN n,n")]
    [InlineData("INSERT (n:Injected) RETURN n")]
    [InlineData("MATCH (n) DETACH DELETE n")]
    [InlineData("SHOW LABELS")]
    [InlineData("EXPLAIN MATCH (n) RETURN n")]
    public async Task ExecutePaths_InvalidShape_ShouldReturnOnlyErrorAndKeepSessionReady(string statement)
    {
        await WithServerAsync(async (channel, token) =>
        {
            await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.ExecutePaths,
                GraphProtocolExecuteMessage.Create(statement).Encode(), token);
            (await ReadErrorAsync(channel, token)).Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);

            // Pong immediately follows Error: no scalar header or completion was substituted.
            await WriteAsync(channel, ProtocolMessageType.Ping, [], token);
            (await ReadAsync(channel, token)).Type.ShouldBe(ProtocolMessageType.Pong);
            await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.ExecutePaths,
                GraphProtocolExecuteMessage.Create("MATCH (n) RETURN n").Encode(), token);
            var complete = await ReadAsync(channel, token);
            complete.Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.PathsComplete);
            GraphProtocolPathsCompleteMessage.Decode(complete.Payload.Span).PathCount.ShouldBe(0);
        });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Server: rejected text and missing transactions keep the session reusable")]
    [InlineData("BEGIN TRANSACTION READ ONLY", ProtocolErrorCode.ParseFailure)]
    [InlineData("COMMIT", ProtocolErrorCode.ExecutionFailure)]
    [InlineData("ROLLBACK", ProtocolErrorCode.ExecutionFailure)]
    [InlineData("MATCH (a)->{3,1}(b) RETURN a.name", ProtocolErrorCode.ParseFailure)]
    [InlineData("", ProtocolErrorCode.ParseFailure)]
    public async Task Execute_RejectedText_ShouldKeepSessionReady(string statement, ProtocolErrorCode expectedCode)
    {
        await WithServerAsync(async (channel, token) =>
        {
            await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.Execute,
                GraphProtocolExecuteMessage.Create(statement).Encode(), token);
            var error = await ReadErrorAsync(channel, token);
            error.Code.ShouldBe(expectedCode);
            if (statement is "COMMIT" or "ROLLBACK") { error.Diagnostics.ShouldContain(item => item.Code == "CG04023"); }
            await WriteAsync(channel, ProtocolMessageType.Ping, [], token);
            (await ReadAsync(channel, token)).Type.ShouldBe(ProtocolMessageType.Pong);
        });
    }

    /// <summary>
    /// A Cypher arrow is a parse failure that names CG00008 on either exchange (#1139), and the
    /// session stays ready: the next Ping gets Pong.
    /// </summary>
    /// <param name="paths">Whether the statement goes through ExecutePaths rather than Execute.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Server: a Cypher arrow is a CG00008 parse failure and keeps the session ready")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_CypherArrow_ShouldReturnGql0008AndKeepSessionReady(bool paths)
    {
        await WithServerAsync(async (channel, token) =>
        {
            await WriteAsync(channel, (ProtocolMessageType)(paths ? GraphProtocolMessageType.ExecutePaths : GraphProtocolMessageType.Execute),
                GraphProtocolExecuteMessage.Create("MATCH (a)-->(b) RETURN a").Encode(), token);
            var error = await ReadErrorAsync(channel, token);
            error.Code.ShouldBe(ProtocolErrorCode.ParseFailure);
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG00008");
            error.Message.ShouldNotContain("CG00008:");
            await WriteAsync(channel, ProtocolMessageType.Ping, [], token);
            (await ReadAsync(channel, token)).Type.ShouldBe(ProtocolMessageType.Pong);
        });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Graph] - Server: malformed parameter components terminate either exchange")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_MalformedParameter_ShouldReturnProtocolViolationAndClose(bool paths)
    {
        await WithServerAsync(async (channel, token) =>
        {
            var request = new GraphProtocolExecuteMessage("MATCH (n) RETURN n",
                new Dictionary<string, byte[]> { ["broken"] = [] });
            await WriteAsync(channel, (ProtocolMessageType)(paths ? GraphProtocolMessageType.ExecutePaths : GraphProtocolMessageType.Execute),
                request.Encode(), token);
            (await ReadErrorAsync(channel, token)).Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
            (await channel.Reader.ReadFrameAsync(token)).ShouldBeNull();
        });
    }

    /// <summary>
    /// After a failed statement aborts the explicit transaction, both exchanges are refused with a
    /// CG04007 ExecutionFailure and the session stays ready (#1188). An empty statement is no
    /// statement, so it is a ParseFailure that leaves an active transaction untouched. The wire has
    /// no transaction control, so the test opens the transaction on the server's engine session.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Server: an aborted transaction refuses both exchanges and keeps the session ready")]
    public async Task Execute_AbortedTransaction_ShouldRefuseBothExchangesAndKeepSessionReady()
    {
        await WithServerAsync(async (server, channel, token) =>
        {
            var transaction = await server.Sessions.ShouldHaveSingleItem().DatabaseSession.ShouldNotBeNull()
                .BeginTransactionAsync(token);
            await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.Execute,
                GraphProtocolExecuteMessage.Create("INSERT (:Pending)").Encode(), token);
            (await ReadAsync(channel, token)).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultComplete);
            await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.Execute,
                GraphProtocolExecuteMessage.Create(" ").Encode(), token);
            (await ReadErrorAsync(channel, token)).Code.ShouldBe(ProtocolErrorCode.ParseFailure);
            transaction.State.ShouldBe(TransactionState.Active);

            await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.Execute,
                GraphProtocolExecuteMessage.Create("MATCH (n) RETURN m.name").Encode(), token);
            (await ReadErrorAsync(channel, token)).Diagnostics.ShouldContain(item => item.Code == "CG05001");
            foreach (var type in new[] { GraphProtocolMessageType.Execute, GraphProtocolMessageType.ExecutePaths })
            {
                await WriteAsync(channel, (ProtocolMessageType)type, GraphProtocolExecuteMessage.Create("MATCH (n) RETURN n").Encode(), token);
                var refused = await ReadErrorAsync(channel, token);
                refused.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
                refused.Diagnostics[0].Code.ShouldBe("CG04007");
                refused.Diagnostics.ShouldContain(item => item.Code == "CG05001");
                refused.Message.ShouldNotContain("CG05001:");
            }
            await WriteAsync(channel, ProtocolMessageType.Ping, [], token);
            (await ReadAsync(channel, token)).Type.ShouldBe(ProtocolMessageType.Pong);

            transaction.State.ShouldBe(TransactionState.Faulted);
            await transaction.RollbackAsync(token);
            await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.ExecutePaths,
                GraphProtocolExecuteMessage.Create("MATCH (n) RETURN n").Encode(), token);
            var complete = await ReadAsync(channel, token);
            complete.Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.PathsComplete);
            GraphProtocolPathsCompleteMessage.Decode(complete.Payload.Span).PathCount.ShouldBe(0);
        });
    }

    /// <summary>
    /// A read of an unknown label or relationship type succeeds on the wire (#1228). Protocol 1.0
    /// has no frame for a successful statement's warning, so the exchange is byte-for-byte an empty
    /// result: Execute answers ResultHeader then ResultComplete, ExecutePaths answers PathsComplete
    /// with a zero count, and the next Ping gets Pong, so no other frame was sent. The explicit
    /// transaction stays active and commits the earlier write.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Server: a read of an unknown label is an empty result and keeps the transaction")]
    public async Task Execute_UnknownTokenRead_ShouldReturnEmptyResultAndKeepTransaction()
    {
        await WithServerAsync(async (server, channel, token) =>
        {
            var databaseSession = server.Sessions.ShouldHaveSingleItem().DatabaseSession.ShouldNotBeNull();
            var transaction = await databaseSession.BeginTransactionAsync(token);
            await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.Execute,
                GraphProtocolExecuteMessage.Create("INSERT (:Pending {name: 'p'})").Encode(), token);
            (await ReadAsync(channel, token)).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultComplete);

            foreach (string statement in new[] { "MATCH (n:Missing) RETURN n.name", "MATCH (a)-[r:Missing]->(b) RETURN r.name" })
            {
                await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.Execute,
                    GraphProtocolExecuteMessage.Create(statement).Encode(), token);
                var header = await ReadAsync(channel, token);
                header.Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultHeader);
                GraphProtocolResultHeaderMessage.Decode(header.Payload.Span).Columns.ShouldHaveSingleItem();
                var complete = await ReadAsync(channel, token);
                complete.Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultComplete);
                GraphProtocolResultCompleteMessage.Decode(complete.Payload.Span).AffectedCount.ShouldBe(-1);
            }
            foreach (string statement in new[] { "MATCH (n:Missing) RETURN n", "MATCH p = (a)-[r:Missing]->(b) RETURN p" })
            {
                await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.ExecutePaths,
                    GraphProtocolExecuteMessage.Create(statement).Encode(), token);
                var complete = await ReadAsync(channel, token);
                complete.Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.PathsComplete);
                GraphProtocolPathsCompleteMessage.Decode(complete.Payload.Span).PathCount.ShouldBe(0);
            }
            await WriteAsync(channel, ProtocolMessageType.Ping, [], token);
            (await ReadAsync(channel, token)).Type.ShouldBe(ProtocolMessageType.Pong);

            transaction.State.ShouldBe(TransactionState.Active);
            await transaction.CommitAsync(token);
            await WriteAsync(channel, (ProtocolMessageType)GraphProtocolMessageType.Execute,
                GraphProtocolExecuteMessage.Create("MATCH (n:Pending) RETURN n.name").Encode(), token);
            (await ReadAsync(channel, token)).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultHeader);
            (await ReadAsync(channel, token)).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultRow);
            (await ReadAsync(channel, token)).Type.ShouldBe((ProtocolMessageType)GraphProtocolMessageType.ResultComplete);
        });
    }

    private static Task WithServerAsync(Func<ProtocolChannel, CancellationToken, Task> action)
        => WithServerAsync((_, channel, token) => action(channel, token));

    private static Task WithServerAsync(Func<GraphDatabaseServer, ProtocolChannel, CancellationToken, Task> action)
        => WithServerAsync((server, channel, _, token) => action(server, channel, token));

    private static async Task WithServerAsync(Func<GraphDatabaseServer, ProtocolChannel, IDuplexConnection, CancellationToken, Task> action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        await engine.CreateDatabaseAsync("graph", token);
        var listener = new InMemoryConnectionListener();
        await using var server = GraphDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(token);
        await using var connection = await listener.CreateFactory().ConnectAsync(listener.EndPoint, token);
        await using var channel = new ProtocolChannel(connection.AsStream(), GraphProtocol.Family, leaveOpen: true);
        await WriteAsync(channel, ProtocolMessageType.Startup,
            new ProtocolStartupMessage(ProtocolVersion.Current, "graph", "test").Encode(), token);
        (await ReadAsync(channel, token)).Type.ShouldBe(ProtocolMessageType.Authenticate);
        await WriteAsync(channel, ProtocolMessageType.AuthenticateResponse, [], token);
        (await ReadAsync(channel, token)).Type.ShouldBe(ProtocolMessageType.Ready);
        await action(server, channel, connection, token);
    }

    private static async Task WriteAsync(ProtocolChannel channel, ProtocolMessageType type, byte[] payload, CancellationToken token)
    {
        await channel.Writer.WriteFrameAsync(new(type, payload), token);
        await channel.Writer.FlushAsync(token);
    }

    private static async Task<ProtocolFrame> ReadAsync(ProtocolChannel channel, CancellationToken token)
    {
        var frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
        if (frame.Type == ProtocolMessageType.Diagnostics)
        {
            ProtocolDiagnosticsMessage.Decode(frame.Payload.Span).Entries.ShouldAllBe(item => item.Severity == ProtocolDiagnosticSeverity.Warning);
            frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
            frame.Type.ShouldBeOneOf((ProtocolMessageType)GraphProtocolMessageType.ResultComplete, (ProtocolMessageType)GraphProtocolMessageType.PathsComplete);
        }
        if (frame.Type is (ProtocolMessageType)GraphProtocolMessageType.ResultComplete or (ProtocolMessageType)GraphProtocolMessageType.PathsComplete)
        {
            await ExpectStatusAsync(channel, token);
        }
        return frame;
    }

    private static async Task ExpectStatusAsync(ProtocolChannel channel, CancellationToken token)
    {
        var ready = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
        ready.Type.ShouldBe(ProtocolMessageType.Ready);
        ProtocolTransactionStatusMessage.Decode(ready.Payload.Span);
    }

    private static async Task<(ProtocolErrorCode Code, string Message, IReadOnlyList<ProtocolDiagnostic> Diagnostics)> ReadErrorAsync(
        ProtocolChannel channel, CancellationToken token)
    {
        var frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
        IReadOnlyList<ProtocolDiagnostic> diagnostics = [];
        if (frame.Type == ProtocolMessageType.Diagnostics)
        {
            diagnostics = ProtocolDiagnosticsMessage.Decode(frame.Payload.Span).Entries;
            frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
        }
        frame.Type.ShouldBe(ProtocolMessageType.Error);
        var error = ProtocolErrorMessage.Decode(frame.Payload.Span);
        if (error.Code is ProtocolErrorCode.ParseFailure or ProtocolErrorCode.ExecutionFailure)
        {
            await ExpectStatusAsync(channel, token);
        }
        return (error.Code, error.Message, diagnostics);
    }
}
