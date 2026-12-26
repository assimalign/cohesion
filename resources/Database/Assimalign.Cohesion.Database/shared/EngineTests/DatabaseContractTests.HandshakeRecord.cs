using System;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Testing;

// Deviates from RootNamespace because each model supplies its own engine, storage and protocol family.
namespace Assimalign.Cohesion.Database.Tests;

// The record of a handshake: every byte that the server sends and every event that it writes, for
// each way a handshake can end. The five models share the record.
public sealed partial class DatabaseContractTests
{
    private static readonly TimeSpan _patient = TimeSpan.FromSeconds(30);

    [Fact(DisplayName = "Cohesion Test [Database] - The server agrees on the capabilities that both sides know")]
    public async Task Handshake_ClientCapabilities_ShouldAgreeOnTheKnownOnes()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        string[] known = [.. Family.Capabilities.Select(capability => capability.Name)];
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder().AddDatabase("Sales").BuildAsync(token);
        await using var server = CreateServer(engine, listener);
        await server.StartAsync(token);
        await using var peer = new Peer(await listener.CreateFactory().ConnectAsync(listener.EndPoint, token));
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, "Sales", "tester") { Capabilities = ["unknown", .. known] };

        // Act
        await TestWire.SendAsync(peer.Channel, ProtocolMessageType.Startup, startup.Encode(), token);
        await TestWire.ReadAsync(peer.Channel, ProtocolMessageType.Authenticate, token);
        await TestWire.SendAsync(peer.Channel, ProtocolMessageType.AuthenticateResponse, ReadOnlyMemory<byte>.Empty, token);
        var ready = ProtocolReadyMessage.Decode((await TestWire.ReadAsync(peer.Channel, ProtocolMessageType.Ready, token)).Payload.Span);

        // Assert
        ready.Version.ShouldBe(ProtocolVersion.Current);
        ready.Capabilities.ShouldBe(known);
        server.Sessions.ShouldHaveSingleItem().ProtocolVersion.ShouldBe(ProtocolVersion.Current);
    }

    // Each model runs this in its event source collection. Its engine has a name of its own in one
    // answer, and Blob writes one event more for it.
    internal static async Task AssertHandshakeRecordAsync(EventSource source, Action resetThrottles, string engineName, string engineEvent = "")
    {
        // Arrange
        byte[] startup = new ProtocolStartupMessage(ProtocolVersion.Current, "Sales", "tester").Encode();
        byte[] newer = [.. startup];
        newer[1] = 99;
        var login = new[] { (ProtocolMessageType.Startup, startup), (ProtocolMessageType.AuthenticateResponse, Array.Empty<byte>()) };
        var record = new StringBuilder();
        Task RecordAsync(string name, HandshakeRun run) => RecordHandshakeAsync(record, source, resetThrottles, name, run);

        // Act
        await RecordAsync("ready", new() { Frames = [.. login, (ProtocolMessageType.Terminate, [])] });
        await RecordAsync("leaves at once", new() { Leaves = true });
        await RecordAsync("says nothing", new() { Timeout = TimeSpan.FromMilliseconds(250) });
        await RecordAsync("starts with a ping", new() { Frames = [(ProtocolMessageType.Ping, [])] });
        await RecordAsync("speaks a newer version", new() { Frames = [(ProtocolMessageType.Startup, newer)] });
        await RecordAsync("finds no engine", new() { Frames = login, EngineEnds = true });
        await RecordAsync("sends a bad name", new() { Frames = [(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, "CON", "tester").Encode())] });
        await RecordAsync("sends an unknown name", new() { Frames = [(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, "Nowhere", "tester").Encode())] });
        await RecordAsync("leaves at the challenge", new() { Frames = [login[0]], Leaves = true });
        await RecordAsync("says nothing at the challenge", new() { Frames = [login[0]], Timeout = TimeSpan.FromSeconds(3) });
        await RecordAsync("answers with a ping", new() { Frames = [login[0], (ProtocolMessageType.Ping, [])] });
        await RecordAsync("fails to authenticate", new() { Frames = login, Authenticator = new RefusingAuthenticator() });
        await RecordAsync("asks for a database that does not open", new() { Frames = login, OpenFailure = new IOException("The disk is gone.") });
        await RecordAsync("has no principal", new() { Frames = login, Authenticator = new AcceptingAuthenticator(CreateCaller("stranger", "guests")) });
        await RecordAsync("asks for an offline database", new() { Frames = login, Offline = true });
        await RecordAsync("must choose a method", new() { Frames = login, AcceptPasswords = true });
        await RecordAsync("may choose between two methods", new() { Frames = login, AcceptPasswords = true, Authenticator = new RefusingAuthenticator() });
        await RecordAsync("chooses a method that is not offered", new() { Frames = [login[0], Choose("application", "")], AcceptPasswords = true });
        await RecordAsync("chooses a method that nobody knows", new() { Frames = [login[0], Choose("scram-sha-1", "n,,n=,r=abc")], AcceptPasswords = true });
        await RecordAsync("sends a malformed choice", new() { Frames = [login[0], (ProtocolMessageType.AuthenticateResponse, [0, 0, 0, 2, (byte)'a'])], AcceptPasswords = true });
        await RecordAsync("sends a malformed login message", new() { Frames = [login[0], Choose("scram-sha-256", "n,,n=,r=")], AcceptPasswords = true });
        await RecordAsync("has a password for a database that does not open", new() { Frames = [login[0], Choose("scram-sha-256", "n,,n=,r=abc")], AcceptPasswords = true, OpenFailure = new IOException("The disk is gone.") });
        await RecordAsync("waits when the server stops", new() { End = (server, _) => server.StopAsync() });
        await RecordAsync("waits when its session ends", new() { End = (_, session) => session.DisposeAsync().AsTask() });
        await RecordAsync("waits at the challenge when the server stops", new() { Frames = [login[0]], End = (server, _) => server.StopAsync() });
        await RecordAsync("waits at the challenge when its session ends", new() { Frames = [login[0]], End = (_, session) => session.DisposeAsync().AsTask() });

        // Assert
        const string badName = "A database name must be 1 to 128 ASCII letters, digits, underscores, hyphens and dots, must not start or end with a dot or hold two dots in a row, and must not be a Windows device name (CON, PRN, AUX, NUL, COM0 to COM9, LPT0 to LPT9) on its own or before a dot. 'CON' is a Windows device name.";
        const string closed = "Database 'Sales' could not be opened because a storage operation failed. Retry OpenDatabaseAsync after the condition is resolved.";
        const string offline = "Database 'Sales' is offline: its checkpoints kept failing and its engine gave up on it";
        const string remedy = ", so nothing more is written to it. Every operation is refused until the database is reopened (OpenDatabaseAsync); the reopen's recovery reads the journal and decides the outcome of every commit that was not confirmed.";
        string ended = $"The {engineName} engine is Disposed.";
        string expected = $$"""
            ready
              < \00\00\00\00\02
              < \00\00\00\06\04\00\04\00\00\00\00
              ! SessionClosed Terminated
            leaves at once
              ! SessionClosed PeerClosed
            says nothing
              ! HandshakeTimedOut 250 | 0
              ! SessionClosed HandshakeTimedOut
            starts with a ping
              < \00\00\001\0a\00\08\00\00\00+Expected a startup frame but received Ping.
              ! HandshakeRefused  |  | ProtocolViolation | Expected a startup frame but received Ping. | 0
              ! SessionClosed HandshakeRefused
            speaks a newer version
              < \00\00\00H\0a\00\01\00\00\00BProtocol major version 99 is not supported; the server speaks 4.0.
              ! HandshakeRefused Sales | tester | UnsupportedVersion | Protocol major version 99 is not supported; the server speaks 4.0. | 0
              ! SessionClosed HandshakeRefused
            finds no engine
              < \00\00\00{{(char)(ended.Length + 6)}}\0a\00\09\00\00\00{{Print([(byte)ended.Length])}}{{ended}}
            {{engineEvent}}  ! HandshakeRefused Sales | tester | Unavailable | {{ended}} | 0
              ! SessionClosed HandshakeRefused
            sends a bad name
              < \00\00\01+\0a\00\04\00\00\01%{{badName}}
              ! HandshakeRefused CON | tester | DatabaseNotFound | {{badName}} | 0
              ! SessionClosed HandshakeRefused
            sends an unknown name
              < \00\00\00:\0a\00\04\00\00\004The server's engine has no database named 'Nowhere'.
              ! HandshakeRefused Nowhere | tester | DatabaseNotFound | The server's engine has no database named 'Nowhere'. | 0
              ! SessionClosed HandshakeRefused
            leaves at the challenge
              < \00\00\00\00\02
              ! SessionClosed PeerClosed
            says nothing at the challenge
              < \00\00\00\00\02
              ! HandshakeTimedOut 3000 | 0
              ! SessionClosed HandshakeTimedOut
            answers with a ping
              < \00\00\00\00\02
              < \00\00\00:\0a\00\08\00\00\004Expected an authenticate response but received Ping.
              ! HandshakeRefused Sales | tester | ProtocolViolation | Expected an authenticate response but received Ping. | 0
              ! SessionClosed HandshakeRefused
            fails to authenticate
              < \00\00\00\00\02
              < \00\00\003\0a\00\02\00\00\00-Authentication failed for principal 'tester'.
              ! HandshakeRefused Sales | tester | AuthenticationFailed | Authentication failed for principal 'tester'. | 0
              ! SessionClosed HandshakeRefused
            asks for a database that does not open
              < \00\00\00\00\02
              < \00\00\00\a1\0e\00\00\00\01\02\00\00\00\07{{storageCode}}\00\00\00\81{{closed}}\ff\ff\ff\ff\ff\ff\ff\ff\00\00\00\01
              < \00\00\00\87\0a\00\09\00\00\00\81{{closed}}
              ! HandshakeRefused Sales | tester | Unavailable | {{closed}} The disk is gone. | 0
              ! SessionClosed HandshakeRefused
            has no principal
              < \00\00\00\00\02
              < \00\00\00V\0e\00\00\00\01\02\00\00\00\07CK07107\00\00\006Database 'Sales' has no principal for caller 'tester'.\ff\ff\ff\ff\ff\ff\ff\ff\00\00\00\01
              < \00\00\00<\0a\00\03\00\00\006Database 'Sales' has no principal for caller 'tester'.
              ! HandshakeRefused Sales | tester | NotAuthorized | No principal of the database stands for subject 'stranger' of issuer 'https://id.example' or for one of the caller's 1 groups. | 0
              ! SessionClosed HandshakeRefused
            asks for an offline database
              < \00\00\00\00\02
              < \00\00\01P\0e\00\00\00\01\02\00\00\00\07{{offlineCode}}\00\00\010{{offline}}{{remedy}}\ff\ff\ff\ff\ff\ff\ff\ff\00\00\00\01
              < \00\00\016\0a\00\09\00\00\010{{offline}}{{remedy}}
              ! HandshakeRefused Sales | tester | Unavailable | {{offline}} (The disk is full.){{remedy}} | 0
              ! SessionClosed HandshakeRefused
            must choose a method
              < \00\00\00\13\02\00\01\00\00\00\0dscram-sha-256
              < \00\00\00I\0a\00\02\00\00\00CThe client chose no login method. The server accepts scram-sha-256.
              ! HandshakeRefused Sales | tester | AuthenticationFailed | The client chose no login method. The server accepts scram-sha-256. | 0
              ! SessionClosed HandshakeRefused
            may choose between two methods
              < \00\00\00"\02\00\02\00\00\00\0bapplication\00\00\00\0dscram-sha-256
              < \00\00\00V\0a\00\02\00\00\00PThe client chose no login method. The server accepts application, scram-sha-256.
              ! HandshakeRefused Sales | tester | AuthenticationFailed | The client chose no login method. The server accepts application, scram-sha-256. | 0
              ! SessionClosed HandshakeRefused
            chooses a method that is not offered
              < \00\00\00\13\02\00\01\00\00\00\0dscram-sha-256
              < \00\00\00Z\0a\00\02\00\00\00TThe server does not accept the login method 'application'. It accepts scram-sha-256.
              ! HandshakeRefused Sales | tester | AuthenticationFailed | The server does not accept the login method 'application'. It accepts scram-sha-256. | 0
              ! SessionClosed HandshakeRefused
            chooses a method that nobody knows
              < \00\00\00\13\02\00\01\00\00\00\0dscram-sha-256
              < \00\00\00Z\0a\00\02\00\00\00TThe server does not accept the login method 'scram-sha-1'. It accepts scram-sha-256.
              ! HandshakeRefused Sales | tester | AuthenticationFailed | The server does not accept the login method 'scram-sha-1'. It accepts scram-sha-256. | 0
              ! SessionClosed HandshakeRefused
            sends a malformed choice
              < \00\00\00\13\02\00\01\00\00\00\0dscram-sha-256
              < \00\00\00%\0a\00\08\00\00\00\1fThe login message is malformed.
              ! HandshakeRefused Sales | tester | ProtocolViolation | The login message is malformed. | 0
              ! SessionClosed HandshakeRefused
            sends a malformed login message
              < \00\00\00\13\02\00\01\00\00\00\0dscram-sha-256
              < \00\00\00%\0a\00\08\00\00\00\1fThe login message is malformed.
              ! HandshakeRefused Sales | tester | ProtocolViolation | The login message is malformed. | 0
              ! SessionClosed HandshakeRefused
            has a password for a database that does not open
              < \00\00\00\13\02\00\01\00\00\00\0dscram-sha-256
              < \00\00\00[\0a\00\09\00\00\00UDatabase 'Sales' is not open, so the server cannot check a password. Try again later.
              ! HandshakeRefused Sales | tester | Unavailable | {{closed}} The disk is gone. | 0
              ! SessionClosed HandshakeRefused
            waits when the server stops
              ! SessionClosed Cancelled
            waits when its session ends
              ! SessionClosed Cancelled
            waits at the challenge when the server stops
              < \00\00\00\00\02
              ! SessionClosed Cancelled
            waits at the challenge when its session ends
              < \00\00\00\00\02
              ! SessionClosed Cancelled

            """;
        record.ToString().ShouldBe(expected.ReplaceLineEndings("\n"));

        static (ProtocolMessageType, byte[]) Choose(string method, string data)
            => (ProtocolMessageType.AuthenticateResponse, [0, 0, 0, (byte)method.Length, .. Encoding.ASCII.GetBytes(method + data)]);
    }

    private static async Task RecordHandshakeAsync(StringBuilder record, EventSource source, Action resetThrottles, string name, HandshakeRun run)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = guard.Token;
        resetThrottles();
        await using var listener = new InMemoryConnectionListener();
        var builder = CreateBuilder();
        if (run.OpenFailure is { } failure) { builder.Options.StorageStrategy = new FailingStrategy(failure, exists: true); }
        else { builder.AddDatabase("Sales", database => AddPrincipals(database, [new("app", DatabaseRole.Reader, Subject: "svc-app")])); }
        if (!run.EngineEnds)
        {
            builder.AddServer(options =>
            {
                options.Listener = listener;
                options.Authenticator = run.Authenticator;
                options.AcceptPasswords = run.AcceptPasswords;
                options.AuthenticationTimeout = run.Timeout ?? _patient;
            });
        }
        await using var engine = await builder.BuildAsync(token);
        if (run.Offline)
        {
            var database = await engine.OpenDatabaseAsync("Sales", token);
            database.DataStorage.TakeOffline(StorageOfflineCause.CheckpointFailures, "Checkpoint failed.", new IOException("The disk is full.")).ShouldBeTrue();
        }
        // An engine ends its own servers first, so this server is not one of them.
        await using var detached = run.EngineEnds ? CreateServer(engine, listener) : null;
        var server = detached ?? engine.Servers.Single();
        await server.StartAsync(token);
        using var recorder = new EventSourceRecorder(source, EventLevel.Verbose);
        await using var connection = await listener.CreateFactory().ConnectAsync(listener.EndPoint, token);
        var accepted = await WaitForEventAsync(recorder, "SessionAccepted", null, token);
        string session = accepted.Payload![1]!.ToString()!;
        if (run.EngineEnds) { await engine.DisposeAsync(); }

        // The frames go out together, because the server may close the connection before the last one.
        var stream = connection.AsStream();
        using var request = new MemoryStream();
        await using (var writer = ProtocolFrameWriter.Create(request, leaveOpen: true))
        {
            foreach (var (type, payload) in run.Frames) { await writer.WriteFrameAsync(new(type, payload), token); }
            await writer.FlushAsync(token);
        }
        await stream.WriteAsync(request.ToArray(), token);
        await stream.FlushAsync(token);
        if (run.Leaves) { await connection.Output.CompleteAsync(); }
        using var response = new MemoryStream();
        if (run.End is { } end)
        {
            byte[] challenge = new byte[run.Frames.Length * ProtocolFrameHeader.Size];
            await stream.ReadExactlyAsync(challenge, token);
            response.Write(challenge);
            await end(server, server.Sessions.Single());
        }
        else { await stream.CopyToAsync(response, token); }
        await connection.DisposeAsync();
        await WaitForEventAsync(recorder, "SessionClosed", session, token);

        record.Append(name).Append('\n');
        ReadOnlySpan<byte> bytes = response.ToArray();
        while (!bytes.IsEmpty)
        {
            ProtocolFrameHeader.TryParse(bytes, out var header).ShouldBeTrue();
            int length = ProtocolFrameHeader.Size + (int)header.PayloadLength;
            record.Append("  < ").Append(Print(bytes[..length])).Append('\n');
            bytes = bytes[length..];
        }
        foreach (var written in recorder.Events)
        {
            string[] values = [.. written.Payload!.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null")];
            if (values.Contains(session) && written.EventName != "SessionAccepted" || written.EventName == "EngineRefused")
            {
                // The last value of SessionClosed is the duration.
                if (written.EventName == "SessionClosed") { values = values[..^1]; }
                record.Append("  ! ").Append(written.EventName).Append(' ').AppendJoin(" | ", values.Where(value => value != session)).Append('\n');
            }
        }
    }

    private static async Task<EventWrittenEventArgs> WaitForEventAsync(EventSourceRecorder recorder, string name, string? session, CancellationToken token)
    {
        while (true)
        {
            if (recorder.Events.FirstOrDefault(written => written.EventName == name
                && (session is null || written.Payload![0]!.ToString() == session)) is { } found) { return found; }
            await Task.Delay(TimeSpan.FromMilliseconds(10), token);
        }
    }

    // Text stays readable, and every other byte is written as a number.
    private static string Print(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder();
        foreach (byte value in bytes)
        {
            if (value is >= 0x20 and < 0x7F and not (byte)'\\') { text.Append((char)value); }
            else { text.Append('\\').Append(value.ToString("x2", CultureInfo.InvariantCulture)); }
        }
        return text.ToString();
    }

    private sealed record HandshakeRun
    {
        internal (ProtocolMessageType Type, byte[] Payload)[] Frames { get; init; } = [];
        internal DatabaseAuthenticator? Authenticator { get; init; }
        internal bool AcceptPasswords { get; init; }
        internal TimeSpan? Timeout { get; init; }
        internal Exception? OpenFailure { get; init; }

        /// <summary>
        /// Gets whether the client closes its half of the connection after its frames.
        /// </summary>
        internal bool Leaves { get; init; }

        /// <summary>
        /// Gets whether the engine ends between the accept and the first frame.
        /// </summary>
        internal bool EngineEnds { get; init; }

        /// <summary>
        /// Gets what ends the server or the session while the server waits for the client's next frame.
        /// </summary>
        internal Func<DatabaseServer, DatabaseServerSession, Task>? End { get; init; }

        /// <summary>
        /// Gets whether the database goes offline before the login.
        /// </summary>
        internal bool Offline { get; init; }
    }
}
