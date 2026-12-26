using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Testing;

// Deviates from RootNamespace because each model supplies its own engine, storage and protocol family.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private static string ServerPath => Path.Combine(Path.GetTempPath(), "sales", DataSet + ".dat");

    [Theory(DisplayName = "Cohesion Test [Database] - A coded open failure reaches only an authenticated peer without server paths")]
    [InlineData("denied")]
    [InlineData("io")]
    [InlineData("aggregate")]
    [InlineData("coded")]
    [InlineData("offline")]
    public async Task Handshake_OpenFailure_ShouldKeepOnlyEngineText(string kind)
    {
        // Arrange
        var denied = new UnauthorizedAccessException($"Access to '{ServerPath}' is denied.");
        var io = new IOException($"Cannot read '{ServerPath}'.");
        string wrapper = $"Cannot inspect Sales. {denied.Message}";
        Exception cause = kind switch
        {
            "denied" => denied,
            "io" => io,
            "aggregate" => new AggregateException("Open failed.", io, denied),
            "coded" => new DatabaseException(wrapper, [new Diagnostic
            { Code = "CK06004", Severity = DiagnosticSeverity.Error, Message = wrapper }], denied),
            "offline" => await OfflineFailureAsync(written: false, io),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        string detail = kind switch
        {
            "aggregate" => $" ({io.Message}) ({denied.Message})",
            "offline" => $" ({io.Message})",
            "io" => $" {io.Message}",
            _ => $" {denied.Message}"
        };
        var builder = CreateBuilder();
        builder.Options.StorageStrategy = new FailingStrategy(cause, exists: true);
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var refusal = await OpenRefusalAsync(engine);
        await using var listener = new InMemoryConnectionListener();
        await using var server = CreateServer(engine, listener);

        // Act
        var response = await ReadRefusalAsync(server, listener, ProtocolErrorCode.Unavailable);

        // Assert
        refusal.Diagnostics[0].Code.ShouldBe(kind switch { "offline" => offlineCode, "coded" => "CK06004", _ => storageCode });
        refusal.Message.ShouldContain(detail, Case.Sensitive);
        AssertWireCopy(response, refusal, detail);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - The handshake preserves the refusal and diagnostics of the file set")]
    [InlineData("busy")]
    [InlineData("format")]
    [InlineData("corrupt")]
    [InlineData("interrupted")]
    public async Task Handshake_RefusedFiles_ShouldKeepDiagnostics(string state)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = await CreateFilesAsync(root);
            string path = Path.Combine(directory, DataSet);
            var ownerBuilder = CreateBuilder();
            ownerBuilder.Options.RootPath = root;
            await using var owner = await ownerBuilder.BuildAsync(CancellationToken.None);
            string code;
            switch (state)
            {
                case "busy":
                    await owner.OpenDatabaseAsync("Sales", CancellationToken.None);
                    code = "CK06008";
                    break;
                case "format":
                    StorageFormatFiles.WriteVersion(path + ".dat", version: 4);
                    code = "CK06001";
                    break;
                case "corrupt":
                    byte[] bytes = File.ReadAllBytes(path + ".dat");
                    bytes[Page.Size + Page.HeaderSize] ^= 1;
                    File.WriteAllBytes(path + ".dat", bytes);
                    code = "CK06003";
                    break;
                case "interrupted":
                    WriteStoppedCreation(directory, path, "zero-pages-sidecars");
                    code = CreationRefusalCode(absent: false, restartable: true);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(state));
            }
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            var refusal = await OpenRefusalAsync(engine);
            await using var listener = new InMemoryConnectionListener();
            await using var server = CreateServer(engine, listener);

            // Act
            var response = await ReadRefusalAsync(server, listener, ProtocolErrorCode.Unavailable);

            // Assert
            refusal.Diagnostics[0].Code.ShouldBe(code);
            AssertWireCopy(response, refusal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Session creation on an offline database also withholds the file detail")]
    public async Task Handshake_OfflineSession_ShouldWithholdFileDetail()
    {
        // Arrange
        await using var engine = await CreateBuilder().BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("Sales", CancellationToken.None);
        var io = new IOException($"Cannot flush '{ServerPath}'.");
        database.DataStorage.TakeOffline(StorageOfflineCause.CheckpointFailures, "Checkpoint failed.", io).ShouldBeTrue();
        var refusal = await Should.ThrowAsync<DatabaseOfflineException>(() => database.CreateSessionAsync(CancellationToken.None).AsTask());
        await using var listener = new InMemoryConnectionListener();
        await using var server = CreateServer(engine, listener);

        // Act
        var response = await ReadRefusalAsync(server, listener, ProtocolErrorCode.Unavailable);

        // Assert
        refusal.Message.ShouldContain(io.Message, Case.Sensitive);
        AssertWireCopy(response, refusal, $" ({io.Message})");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - An unexpected open failure ends startup without a challenge or details")]
    public async Task Handshake_UnexpectedFailure_ShouldSendOnlyInternal()
    {
        // Arrange
        var builder = CreateBuilder();
        builder.Options.StorageStrategy = new FailingStrategy(new InvalidOperationException($"Unexpected error in '{ServerPath}'."), exists: true);
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var listener = new InMemoryConnectionListener();
        await using var server = CreateServer(engine, listener);

        // Act
        var response = await ReadRefusalAsync(server, listener, ProtocolErrorCode.Internal);

        // Assert
        response.Message.ShouldBe("An unexpected server error terminated the session.");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Failed authentication hides the reason for an open failure")]
    public async Task Handshake_RejectedPrincipal_ShouldWithholdOpenFailure()
    {
        // Arrange
        await using var listener = new InMemoryConnectionListener();
        var builder = CreateBuilder().AddServer(options =>
        {
            options.Listener = listener;
            options.Authenticator = new RefusingAuthenticator();
        });
        builder.Options.StorageStrategy = new FailingStrategy(new IOException($"Cannot read '{ServerPath}'."), exists: true);
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Act
        var response = await ReadRefusalAsync(engine.Servers.Single(), listener, ProtocolErrorCode.AuthenticationFailed);

        // Assert
        response.Message.ShouldBe("Authentication failed for principal 'tester'.");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A connection that was accepted before its engine failed as a whole is refused at its login")]
    public async Task Handshake_EngineFailedAfterTheAccept_ShouldBeRefusedAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        FailingWorker? worker = null;
        var builder = CreateBuilder();
        builder.AddWorker(owner => worker = new FailingWorker(owner.Name + "/failing"));
        await using var engine = await builder.BuildAsync(timeout.Token);
        await engine.CreateDatabaseAsync("Sales", timeout.Token);
        await using var listener = new InMemoryConnectionListener();
        await using var server = CreateServer(engine, listener);
        await server.StartAsync(timeout.Token);
        await using var peer = new Peer(await listener.CreateFactory().ConnectAsync(listener.EndPoint, timeout.Token));
        while (server.Sessions.Count == 0) { await Task.Delay(10, timeout.Token); }

        // Act
        worker.ShouldNotBeNull().IsFailing = true;
        while (!engine.HasEngineWideFailure) { await Task.Delay(10, timeout.Token); }
        await TestWire.SendAsync(peer.Channel, ProtocolMessageType.Startup,
            new ProtocolStartupMessage(ProtocolVersion.Current, "Sales", "tester").Encode(), timeout.Token);
        var refusal = await TestWire.ReadAsync(peer.Channel, ProtocolMessageType.Error, timeout.Token);

        // Assert
        var error = ProtocolErrorMessage.Decode(refusal.Payload.Span);
        error.Code.ShouldBe(ProtocolErrorCode.Unavailable);
        error.Message.ShouldBe(string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.EngineUnavailable, EngineState.Faulted));
        (await peer.Channel.Reader.ReadFrameAsync(timeout.Token)).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A shared cause and overlapping file details leave the engine's words and positions intact")]
    public void PrepareRefusal_OverlappingDetails_ShouldRemoveLongestFirst()
    {
        // Arrange
        var shortError = new IOException($"Cannot read '{ServerPath}'");
        var longError = new UnauthorizedAccessException($"{shortError.Message} without permission.");
        var aggregate = new AggregateException("Open failed.", shortError, longError, shortError, new IOException(string.Empty));
        var refusal = new DatabaseException($"Refused. ({longError.Message}) ({shortError.Message})",
        [
            new Diagnostic("CK06004", $"Denied. {longError.Message}", 3, 6, DiagnosticSeverity.Warning) { Line = 2 },
            new Diagnostic(storageCode, $"{shortError.Message}: retry.", 7, 9, DiagnosticSeverity.Error) { Line = 3 }
        ], aggregate);

        // Act
        string message = DatabaseWire.PrepareRefusal(refusal, "Sales", out var payload);

        // Assert
        DatabaseFailure.Walk(refusal).Count(error => ReferenceEquals(error, shortError)).ShouldBe(1);
        message.ShouldBe("Refused.");
        ProtocolDiagnosticsMessage.Decode(payload.ShouldNotBeNull()).Entries.ShouldBe([
            new ProtocolDiagnostic(ProtocolDiagnosticSeverity.Warning, "CK06004", "Denied.", 3, 6, 2),
            new ProtocolDiagnostic(ProtocolDiagnosticSeverity.Error, storageCode, ": retry.", 7, 9, 3)
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A refusal consisting only of a file detail gets the open remedy")]
    public void PrepareRefusal_OnlyFileText_ShouldSupplyOpenRemedy()
    {
        // Arrange
        var cause = new IOException($"Failed to read '{ServerPath}'.");
        var refusal = new DatabaseException(cause.Message, [new Diagnostic
        { Code = storageCode, Severity = DiagnosticSeverity.Error, Message = cause.Message }], cause);

        // Act
        string message = DatabaseWire.PrepareRefusal(refusal, "Sales", out var payload);

        // Assert
        message.ShouldBe("Database 'Sales' could not be opened because a storage operation failed. Retry OpenDatabaseAsync after the condition is resolved.");
        ProtocolDiagnosticsMessage.Decode(payload.ShouldNotBeNull()).Entries.ShouldHaveSingleItem().Message.ShouldBe(message);
    }

    // Each model runs this in its event source collection so another test cannot throttle the event.
    internal static async Task AssertOpenRefusalEventAsync(EventSource source, int eventId)
    {
        // Arrange
        var builder = CreateBuilder();
        builder.Options.StorageStrategy = new FailingStrategy(new IOException($"Cannot read '{ServerPath}'."), exists: true);
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var refusal = await OpenRefusalAsync(engine);
        using var recorder = new EventSourceRecorder(source, EventLevel.Warning);
        await using var listener = new InMemoryConnectionListener();
        await using var server = CreateServer(engine, listener);

        // Act
        var response = await ReadRefusalAsync(server, listener, ProtocolErrorCode.Unavailable);

        // Assert
        response.Message.ShouldNotContain(ServerPath, Case.Sensitive);
        refusal.Message.ShouldContain(ServerPath, Case.Sensitive);
        var reported = recorder.Events.Where(item => item.EventId == eventId).ShouldHaveSingleItem();
        reported.Payload!.Skip(1).ShouldBe(["Sales", "tester", nameof(ProtocolErrorCode.Unavailable), refusal.Message, 0]);
    }

    private static async Task<DatabaseException> OpenRefusalAsync(DatabaseEngine engine)
    {
        var failure = await Record.ExceptionAsync(() => engine.OpenDatabaseAsync("Sales").AsTask());
        return failure.ShouldBeAssignableTo<DatabaseException>();
    }

    private static void AssertWireCopy((string Message, IReadOnlyList<ProtocolDiagnostic> Diagnostics) response,
        DatabaseException refusal, string? detail = null)
    {
        string Clean(string text) => detail is null ? text : text.Replace(detail, string.Empty, StringComparison.Ordinal);
        response.Message.ShouldBe(Clean(refusal.Message));
        response.Message.ShouldNotContain(ServerPath, Case.Sensitive);
        response.Diagnostics.ShouldBe(refusal.Diagnostics.Select(item => new ProtocolDiagnostic(
            item.Severity == DiagnosticSeverity.Warning ? ProtocolDiagnosticSeverity.Warning : ProtocolDiagnosticSeverity.Error,
            item.Code, Clean(item.Message.ShouldNotBeNull()), item.Start, item.End, item.Line)));
        foreach (var entry in response.Diagnostics) { entry.Message.ShouldNotBeNull().ShouldNotContain(ServerPath, Case.Sensitive); }
    }

    private static async Task<(string Message, IReadOnlyList<ProtocolDiagnostic> Diagnostics)> ReadRefusalAsync(
        DatabaseServer server, InMemoryConnectionListener listener, ProtocolErrorCode expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await server.StartAsync(timeout.Token);
        return await TestWire.ReadRefusalAsync(listener, "Sales", expected, timeout.Token);
    }

    // Its passes fail before they reach a database, so the engine fails as a whole.
    private sealed class FailingWorker : DatabaseEngineWorker
    {
        private volatile bool _isFailing;

        internal FailingWorker(string name)
            : base(name, DatabaseEngineWorkerKind.IndexMaintenance, TimeSpan.FromMilliseconds(10))
        {
        }

        internal bool IsFailing { set => _isFailing = value; }

        protected override void RunIterationCore(CancellationToken cancellationToken)
        {
            if (_isFailing) { throw new InvalidOperationException("The pass failed."); }
        }
    }

    private sealed class RefusingAuthenticator : DatabaseAuthenticator
    {
        protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal,
            ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken) => ValueTask.FromResult<ClaimsPrincipal?>(null);
    }
}
