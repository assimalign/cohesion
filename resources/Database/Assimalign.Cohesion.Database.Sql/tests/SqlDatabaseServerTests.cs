using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Sql.Protocol;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// End-to-end tests for the SQL model's wire-protocol server (#852; the machinery
/// is Sql-internal — servers are per-model and each model package carries its own
/// copy, owner decision 2026-07-14): the session state machine, version
/// negotiation, the execute exchange against a live SQL engine, and the DoS
/// guardrails — all over the in-memory Connections driver, through
/// <see cref="SqlDatabaseServer"/> directly. This suite is this copy's machinery
/// coverage; the key-value suite covers its own copy equivalently. The accept loop
/// and the drain are shared source, covered for every model by the contract tests.
/// </summary>
public class SqlDatabaseServerTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server handshake: startup/authenticate/ready reaches an authenticated session")]
    public async Task Handshake_WithCurrentVersion_ShouldReachReady()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();

        // Act
        await client.HandshakeAsync(principal: "ada");

        // Assert
        var session = harness.Server.Sessions.ShouldHaveSingleItem();
        session.Principal.ShouldNotBeNull().Identity.ShouldNotBeNull().Name.ShouldBe("ada");
        session.ProtocolVersion.ShouldBe(ProtocolVersion.Current);
        session.DatabaseSession.ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server handshake: unknown protocol major is rejected with UnsupportedVersion")]
    public async Task Handshake_WithUnknownMajorVersion_ShouldRejectWithUnsupportedVersion()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();

        // Act
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, ServerTestHarness.DatabaseName, "tester").Encode();
        startup[1] = 99;
        await client.SendAsync(ProtocolMessageType.Startup, startup);

        // Assert
        var frame = await client.ExpectAsync(ProtocolMessageType.Error);
        var error = ProtocolErrorMessage.Decode(frame.Payload.Span);
        error.Code.ShouldBe(ProtocolErrorCode.UnsupportedVersion);

        (await client.ReadAsync()).ShouldBeNull(); // the server closed the connection
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server handshake: unknown database is rejected with DatabaseNotFound")]
    public async Task Handshake_WithUnknownDatabase_ShouldRejectWithDatabaseNotFound()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();

        // Act
        await client.SendAsync(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, "no-such-db", "tester").Encode());

        // Assert
        var frame = await client.ExpectAsync(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(frame.Payload.Span).Code.ShouldBe(ProtocolErrorCode.DatabaseNotFound);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server handshake: a rejecting authenticator yields AuthenticationFailed")]
    public async Task Handshake_WithRejectingAuthenticator_ShouldFailAuthentication()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync(options => options.Authenticator = new RejectingAuthenticator());
        await using var client = await harness.DialAsync();

        // Act
        await client.SendAsync(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, ServerTestHarness.DatabaseName, "mallory").Encode());
        await client.ExpectAsync(ProtocolMessageType.Authenticate);
        await client.SendAsync(ProtocolMessageType.AuthenticateResponse);

        // Assert
        var frame = await client.ExpectAsync(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(frame.Payload.Span).Code.ShouldBe(ProtocolErrorCode.AuthenticationFailed);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server execute: SELECT streams ResultHeader, rows, and ResultComplete")]
    public async Task Execute_SelectStatement_ShouldStreamHeaderRowsAndComplete()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        // Act
        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("SELECT id, name FROM users ORDER BY id").Encode());

        // Assert: header carries the shared type identities
        var headerFrame = await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultHeader);
        var header = ProtocolResultHeaderMessage.Decode(headerFrame.Payload.Span);
        header.Columns.Count.ShouldBe(2);
        header.Columns[0].ShouldBe(("id", (byte)DatabaseType.Int32, (int?)null, (byte?)null));
        header.Columns[1].ShouldBe(("name", (byte)DatabaseType.String, (int?)100, (byte?)null));

        // Rows are raw tuple-codec components, one per column
        var firstRow = await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultRow);
        DecodeRow(firstRow.Payload.ToArray()).ShouldBe([1, "ada"]);

        var secondRow = await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultRow);
        DecodeRow(secondRow.Payload.ToArray()).ShouldBe([2, "grace"]);

        var completeFrame = await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
        ProtocolResultCompleteMessage.Decode(completeFrame.Payload.Span).AffectedCount.ShouldBe(-1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server execute: statement results return the affected count")]
    public async Task Execute_InsertStatement_ShouldReturnAffectedCount()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        // Act
        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("INSERT INTO users (id, name) VALUES (3, 'lin')").Encode());

        // Assert
        var frame = await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
        ProtocolResultCompleteMessage.Decode(frame.Payload.Span).AffectedCount.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server execute: wire parameters decode and bind by bare name")]
    public async Task Execute_WithParameters_ShouldBindDecodedValues()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        var message = new ProtocolExecuteMessage(
            "SELECT name FROM users WHERE id = @id",
            new Dictionary<string, byte[]> { ["id"] = DatabaseValueCodec.EncodeComponent(2) });

        // Act
        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, message.Encode());

        // Assert
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultHeader);
        var row = await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultRow);
        DecodeRow(row.Payload.ToArray()).ShouldBe(["grace"]);
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server execute: parse failures report ParseFailure and keep the session alive")]
    public async Task Execute_InvalidSql_ShouldReportParseFailureAndKeepSessionAlive()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        // Act: a command outside the declared dialect (the parser is total — only
        // unknown commands and empty input carry error-severity diagnostics)
        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("MERGE INTO users;").Encode());

        // Assert: parse failure, then the session still executes
        var errorFrame = await client.ExpectAsync(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(errorFrame.Payload.Span).Code.ShouldBe(ProtocolErrorCode.ParseFailure);

        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("SELECT id FROM users WHERE id = 1").Encode());
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultHeader);
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultRow);
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Server execute: a blank statement is a coded ParseFailure and keeps the session alive")]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    public async Task Execute_BlankStatement_ShouldReportParseFailureAndKeepSessionAlive(string statement)
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        // Act
        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create(statement).Encode());

        // Assert
        var diagnostics = await client.ExpectAsync(ProtocolMessageType.Diagnostics);
        ProtocolDiagnosticsMessage.Decode(diagnostics.Payload.Span).Entries.ShouldHaveSingleItem().Code.ShouldBe("CS00003");
        var errorFrame = await client.ExpectAsync(ProtocolMessageType.Error);
        var error = ProtocolErrorMessage.Decode(errorFrame.Payload.Span);
        error.Code.ShouldBe(ProtocolErrorCode.ParseFailure);
        error.Message.ShouldContain("A SQL statement is required.");

        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("SELECT id FROM users WHERE id = 1").Encode());
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultHeader);
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultRow);
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server execute: execution failures report ExecutionFailure and keep the session alive")]
    public async Task Execute_UnknownTable_ShouldReportExecutionFailureAndKeepSessionAlive()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        // Act
        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("SELECT id FROM missing_table").Encode());

        // Assert
        var errorFrame = await client.ExpectAsync(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(errorFrame.Payload.Span).Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);

        harness.Server.Sessions.ShouldHaveSingleItem();

        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("SELECT id FROM users WHERE id = 1").Encode());
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultHeader);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server guardrails: connections beyond MaxSessions are rejected with Unavailable")]
    public async Task Accept_BeyondMaxSessions_ShouldRejectWithUnavailable()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync(options => options.MaxSessions = 1);
        await using var first = await harness.DialAsync();
        await first.HandshakeAsync();

        // Act
        await using var second = await harness.DialAsync();

        // Assert: the second connection is rejected before any handshake
        var frame = await second.ExpectAsync(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(frame.Payload.Span).Code.ShouldBe(ProtocolErrorCode.Unavailable);
        (await second.ReadAsync()).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server guardrails: unauthenticated connections are dropped after the authentication timeout")]
    public async Task Handshake_WhenAuthenticationTimesOut_ShouldDropConnection()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync(options => options.AuthenticationTimeout = TimeSpan.FromMilliseconds(200));
        await using var client = await harness.DialAsync();

        // Act: send nothing and wait for the server to give up
        var frame = await client.ReadAsync();

        // Assert
        frame.ShouldBeNull();
        await ServerTestHarness.WaitUntilAsync(() => harness.Server.Sessions.Count == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server guardrails: idle sessions are evicted after the idle timeout")]
    public async Task ReadyLoop_WhenIdleTimeoutLapses_ShouldEvictSession()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync(options => options.IdleTimeout = TimeSpan.FromMilliseconds(200));
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        // Act: go idle
        var frame = await client.ExpectAsync(ProtocolMessageType.Error);

        // Assert
        ProtocolErrorMessage.Decode(frame.Payload.Span).Code.ShouldBe(ProtocolErrorCode.Unavailable);
        (await client.ReadAsync()).ShouldBeNull();
        await ServerTestHarness.WaitUntilAsync(() => harness.Server.Sessions.Count == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server liveness: ping frames answer with pong")]
    public async Task ReadyLoop_OnPing_ShouldAnswerPong()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        // Act
        await client.SendAsync(ProtocolMessageType.Ping);

        // Assert
        await client.ExpectAsync(ProtocolMessageType.Pong);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server lifecycle: terminate closes the session cleanly")]
    public async Task ReadyLoop_OnTerminate_ShouldCloseSession()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        // Act
        await client.SendAsync(ProtocolMessageType.Terminate);

        // Assert
        (await client.ReadAsync()).ShouldBeNull();
        await ServerTestHarness.WaitUntilAsync(() => harness.Server.Sessions.Count == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server lifecycle: StopAsync drains idle sessions within the budget")]
    public async Task StopAsync_WithIdleSessions_ShouldDrainGracefully()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync(options => options.ShutdownDrainTimeout = TimeSpan.FromSeconds(10));
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        // Act
        Task stop = harness.Server.StopAsync(TestTimeout.Token(30));
        var frame = await client.ExpectAsync(ProtocolMessageType.Error);
        ProtocolErrorMessage.Decode(frame.Payload.Span).Code.ShouldBe(ProtocolErrorCode.Unavailable);
        (await client.ReadAsync()).ShouldBeNull();
        await stop;

        // Assert: server completion follows output completion while the peer stays open.
        harness.Server.Sessions.ShouldBeEmpty();
    }

    /// <summary>
    /// A database closed outside the engine (disposed directly, or through a session's
    /// <see cref="SqlDatabaseSession.Database"/>) closes that database alone. Its workers skip it, so
    /// the engine stays <see cref="EngineState.Running"/> and its server keeps serving the engine's
    /// other databases; once the close ends the engine forgets it, and the next open opens it again
    /// with its rows (owner decision 33, #1289; until then an open handed back the closed instance,
    /// whose use threw <see cref="ObjectDisposedException"/>). Before the workers skipped a closed
    /// database, the version-purge worker failed on its disposed transaction manager every pass and
    /// the checkpointer on its disposed journal once it was due, the engine reported
    /// <see cref="EngineState.Faulted"/> for good, and its health and its operators saw a fault no
    /// pass could clear (the same closed-database fault affected Blob).
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Server: databases closed outside the engine leave it running and its server serving")]
    public async Task DisposeAsync_DatabaseClosedOutsideTheEngine_ShouldLeaveTheEngineRunningAndItsServerServing()
    {
        // Arrange: workers that pass every 20 ms, a database closed through a session and one
        // disposed directly, each holding committed rows and dirty pages.
        var interval = TimeSpan.FromMilliseconds(20);
        await using var harness = await ServerTestHarness.StartAsync(configureEngine: options =>
        {
            options.CheckpointInterval = interval;
            options.PageWriteBackInterval = interval;
            options.MaintenanceInterval = interval;
        });
        var throughSession = await harness.Engine.CreateDatabaseAsync("closed-through-session", TestTimeout.Token());
        var direct = await harness.Engine.CreateDatabaseAsync("closed-directly", TestTimeout.Token());
        await using var session = await throughSession.CreateSessionAsync(TestTimeout.Token());
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL)", cancellationToken: TestTimeout.Token());
        await session.ExecuteAsync("INSERT INTO t (id) VALUES (1), (2)", cancellationToken: TestTimeout.Token());
        await using (var writer = await direct.CreateSessionAsync(TestTimeout.Token()))
        {
            await writer.ExecuteAsync("CREATE TABLE t (id INT NOT NULL)", cancellationToken: TestTimeout.Token());
            await writer.ExecuteAsync("INSERT INTO t (id) VALUES (1)", cancellationToken: TestTimeout.Token());
        }

        // Act: close both, let the workers pass over them many times, run one more pass of each,
        // then serve a statement of the engine's other database over the wire.
        await session.Database.DisposeAsync();
        await direct.DisposeAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestTimeout.Token());
        var passes = harness.Engine.Workers.Select(worker => worker.RunIteration(TestTimeout.Token())).ToArray();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();
        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("INSERT INTO users (id, name) VALUES (3, 'lin')").Encode());
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("SELECT id FROM users ORDER BY id").Encode());
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultHeader);
        var ids = new List<object?>();
        for (int row = 0; row < 3; row++)
        {
            ids.Add(DecodeRow((await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultRow)).Payload.ToArray()).ShouldHaveSingleItem());
        }

        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);

        // Assert
        passes.ShouldAllBe(passed => passed);
        harness.Engine.Workers.ShouldAllBe(worker => worker.FailureCount == 0 && worker.Fault == null);
        harness.Engine.State.ShouldBe(EngineState.Running);
        harness.Engine.OfflineDatabases.ShouldBeEmpty();
        ids.ShouldBe(new object?[] { 1, 2, 3 });
        harness.Server.Sessions.Single().DatabaseSession!.Database.Name.ToString().ShouldBe(ServerTestHarness.DatabaseName);
        await Should.ThrowAsync<ObjectDisposedException>(async () => await session.Database.CreateSessionAsync(TestTimeout.Token()));

        // Assert: once their closes ended the engine forgot both, and an open opens each again with its rows.
        harness.Engine.TryGetDatabase("closed-through-session", out _).ShouldBeFalse();
        var reopenedThroughSession = await harness.Engine.OpenDatabaseAsync("closed-through-session", TestTimeout.Token());
        var reopenedDirect = await harness.Engine.OpenDatabaseAsync("closed-directly", TestTimeout.Token());
        reopenedThroughSession.ShouldNotBeSameAs(throughSession);
        reopenedDirect.ShouldNotBeSameAs(direct);
        (await CountRowsAsync(reopenedThroughSession)).ShouldBe(2);
        (await CountRowsAsync(reopenedDirect)).ShouldBe(1);
    }

    private static async Task<long> CountRowsAsync(SqlDatabase database)
    {
        await using var reader = await database.CreateSessionAsync(TestTimeout.Token());
        var result = await reader.ExecuteAsync("SELECT COUNT(*) FROM t", cancellationToken: TestTimeout.Token());
        var set = result.ShouldBeAssignableTo<DatabaseResultSet>().ShouldNotBeNull();
        await using (set)
        {
            await foreach (var row in set.GetRowsAsync())
            {
                return Convert.ToInt64(row.GetValue(0));
            }
        }

        throw new InvalidOperationException("The count returned no row.");
    }

    private static object?[] DecodeRow(byte[] payload)
    {
        var values = new List<object?>();
        var reader = new DatabaseKeyReader(payload);

        while (!reader.IsAtEnd)
        {
            values.Add(DatabaseValueCodec.Read(ref reader));
        }

        return [.. values];
    }
}
