using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Testing;

using Assimalign.Cohesion.Database.KeyValuePair.Protocol;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// The key-value model's event source against the repository's EventSource convention, and the server
/// events it writes for real sessions over the in-memory driver: each event once, with its
/// declared payload, and the server-session gauge back where it started (database event-sources
/// plan, section 4.9). The SQL, Graph and Blob suites check the same ids, names and payloads
/// against their own sources. The model's own event follows: the wire command that fails to parse
/// before the session's typed member sees it (event 10, the graph server's event 12).
/// </summary>
[Collection(nameof(KeyValueDatabaseEventSourceCollection))]
public sealed class KeyValueDatabaseEventSourceTests
{
    public KeyValueDatabaseEventSourceTests()
    {
        // A previous test may have reported any of these process-wide events.
        KeyValueDatabaseEventSource.Log.ResetThrottlesForTest();
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A refused open logs the full reason once")]
    public Task HandshakeRefused_OpenFailure_ShouldKeepFileDetail()
    {
        // Arrange / Act / Assert
        return DatabaseContractTests.AssertOpenRefusalEventAsync(KeyValueDatabaseEventSource.Log, 3);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A refused caller is logged with the issuer and the subject that no principal stands for")]
    public Task HandshakeRefused_CallerWithoutPrincipal_ShouldNameIssuerAndSubject()
    {
        // Arrange / Act / Assert
        return DatabaseContractTests.AssertCallerRefusalEventAsync(KeyValueDatabaseEventSource.Log, 3);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - The log says why a password was refused, which the client does not hear")]
    public Task HandshakeRefused_Password_ShouldNameTheReason()
    {
        // Arrange / Act / Assert
        return DatabaseContractTests.AssertPasswordRefusalEventAsync(KeyValueDatabaseEventSource.Log, KeyValueDatabaseEventSource.Log.ResetThrottlesForTest, 3);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - No event and no file has a password or what logs in instead of it")]
    public Task Password_EventsAndFiles_ShouldNotHaveIt()
    {
        // Arrange / Act / Assert
        return DatabaseContractTests.AssertPasswordStaysSecretAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Each way a handshake ends sends its bytes and writes its events")]
    public Task Handshake_EachEnd_ShouldHaveItsRecord()
    {
        // Arrange / Act / Assert
        return DatabaseContractTests.AssertHandshakeRecordAsync(KeyValueDatabaseEventSource.Log, KeyValueDatabaseEventSource.Log.ResetThrottlesForTest, "KeyValuePair");
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Each repeatable event has its own interval and exact total")]
    public async Task RepeatableEvents_SameTimestamp_ShouldThrottleIndependentlyAndCountEveryOccurrence()
    {
        var source = KeyValueDatabaseEventSource.Log;
        await using var engine = KeyValueDatabaseEngine.Create(UniqueEngineName(), new KeyValueDatabaseEngineOptions());
        var session = new StubServerSession();
        var database = new DatabaseName("db");
        var failure = new DatabaseParseException("syntax", [new Types.Diagnostic { Code = "CV00003", Severity = Types.DiagnosticSeverity.Error }]);

        EventThrottleAssertions.Verify(source, 2, EventLevel.Warning, () => source.TotalRejectedSessions,
            timestamp => source.SessionRejected(engine, "SessionLimit", 1, 1, timestamp));
        EventThrottleAssertions.Verify(source, 3, EventLevel.Warning, () => source.TotalRefusedHandshakes,
            timestamp => source.HandshakeRefused(session, "db", "user", ProtocolErrorCode.AuthenticationFailed, "refused", timestamp));
        EventThrottleAssertions.Verify(source, 4, EventLevel.Warning, () => source.TotalHandshakeTimeouts,
            timestamp => source.HandshakeTimedOut(session, TimeSpan.FromSeconds(1), timestamp));
        EventThrottleAssertions.Verify(source, 6, EventLevel.Warning, () => source.TotalProtocolViolations,
            timestamp => source.SessionProtocolViolation(session, "violation", timestamp));
        EventThrottleAssertions.Verify(source, 10, EventLevel.Error, () => source.TotalStatementParseFailures,
            timestamp => source.StatementParseFailed(session, database, failure, timestamp));
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A database closed beside a session ends it without an error event")]
    public Task SessionClosed_DatabaseClosedBesideSession_ShouldNotReportFault()
    {
        // Arrange / Act / Assert
        return DatabaseContractTests.AssertClosedDatabaseEventsAsync(KeyValueDatabaseEventSource.Log, 5, 7);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Each unexpected session fault remains visible")]
    public void SessionFaulted_RepeatedFault_ShouldReportBothOccurrences()
    {
        var source = KeyValueDatabaseEventSource.Log;
        var session = new StubServerSession();
        var failure = new InvalidOperationException("failure");
        using var recorder = new EventSourceRecorder(source, EventLevel.Error);

        source.SessionFaulted(session, failure);
        source.SessionFaulted(session, failure);

        recorder.Events.Count(e => e.EventId == 7 && Equals(e.Payload![0], session.Id)).ShouldBe(2);
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [KeyValuePair] - A failed primary bootstrap emits one unsuccessful end (#1808)")]
    public async Task CreateDatabaseAsync_FailedBootstrap_ShouldEndBuildOnce()
    {
        // Arrange: fail after the begin event, inside the first physical build commit.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var events = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Informational);
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = KeyValueDatabaseEngine.Create("failed-bootstrap-event", new() { StorageStrategy = strategy });
        int failures = 0;
        FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () =>
        {
            if (failures != 0 || !events.Events.Any(item => item.EventId == 13)) { return; }
            failures++;
            throw new IOException("injected primary root failure");
        };

        // Act.
        try { await Should.ThrowAsync<Exception>(async () => await engine.CreateDatabaseAsync("failed", guard.Token)); }
        finally { FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null; }

        // Assert.
        failures.ShouldBe(1);
        events.Events.Where(item => item.EventId == 13).ShouldHaveSingleItem().Opcode.ShouldBe(EventOpcode.Info);
        var ended = events.Events.Where(item => item.EventId == 14).ShouldHaveSingleItem();
        ended.EventName.ShouldBe("IndexBuildEnded");
        ended.Opcode.ShouldBe(EventOpcode.Info);
        ended.Payload![2].ShouldBe(false);
    }

    [Fact(DisplayName = "Cohesion Test [KeyValuePair] - Primary bootstrap owns separate pages and reports one build activity (#1808)")]
    public async Task CreateDatabaseAsync_PrimaryTree_ShouldSeparateOwnerAndReportBuild()
    {
        // Arrange.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var events = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Informational);
        await using var engine = KeyValueDatabaseEngine.Create("primary-owner", new());

        // Act.
        var database = await engine.CreateDatabaseAsync("primary", guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        await database.PutAsync(session, "k"u8.ToArray(), "v"u8.ToArray(), cancellationToken: guard.Token);

        // Assert.
        var registration = database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
        registration.ObjectId.ShouldBeGreaterThan(1UL);
        database.DataStorage.GetOwnerPages(1).ShouldNotBeEmpty();
        database.DataStorage.GetOwnerIndexPages(1).ShouldBeEmpty();
        database.DataStorage.GetOwnerIndexPages(registration.ObjectId).ShouldHaveSingleItem();
        events.Events.ShouldNotContain(item => item.EventId == 0);
        var start = events.Events.Where(item => item.EventId == 13).ShouldHaveSingleItem();
        start.EventName.ShouldBe("IndexBuildBegan");
        start.Opcode.ShouldBe(EventOpcode.Info);
        start.PayloadNames.ShouldBe(["database", "objectId"]);
        var stop = events.Events.Where(item => item.EventId == 14).ShouldHaveSingleItem();
        stop.EventName.ShouldBe("IndexBuildEnded");
        stop.Opcode.ShouldBe(EventOpcode.Info);
        stop.PayloadNames.ShouldBe(["database", "objectId", "succeeded"]);
        stop.Payload![2].ShouldBe(true);
    }

    [Theory(DisplayName = "Cohesion Test [KeyValuePair] - Every orphan reclamation commit converges without touching the registered primary tree (#1808)")]
    [InlineData(false, false)] [InlineData(true, false)] [InlineData(false, true)]
    public async Task OpenDatabaseAsync_OrphanCrashImages_ShouldReclaimExactOwnerAndKeepPrimary(bool intervalCheckpoint, bool pendingCheckpoint)
    {
        // Arrange: an interrupted bootstrap can leave more than one batch of index pages.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = KeyValueDatabaseEngine.Create("orphan-crashes", new()
        {
            StorageStrategy = strategy, MaintenanceInterval = TimeSpan.FromHours(1),
            CheckpointInterval = TimeSpan.FromHours(1), CheckpointJournalSize = 0,
            PageWriteBackInterval = TimeSpan.FromHours(1),
        });
        var source = await engine.CreateDatabaseAsync("source", guard.Token);
        await using (var writer = await source.CreateSessionAsync(guard.Token))
        { await source.PutAsync(writer, "k"u8.ToArray(), "v"u8.ToArray(), cancellationToken: guard.Token); }
        var registration = source.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
        var primaryPages = source.DataStorage.GetOwnerIndexPages(registration.ObjectId).ToArray();
        ulong orphan = (ulong)source.DataStorage.ReserveTransactionSequence();
        for (int start = 0; start < 130; start += 64)
        {
            using var admission = TransactionCheckpointInterlock.ForStorage(source.DataStorage).Enter("OrphanSeed", cancellationToken: guard.Token);
            using var bracket = source.DataStorage.BeginTransaction();
            for (int page = start; page < Math.Min(start + 64, 130); page++)
            {
                using var handle = source.DataStorage.AllocatePageForWrite(bracket, PageType.Index, ownerId: orphan);
                handle.MarkDirty();
            }
            bracket.Commit();
        }
        source.DataStorage.GetOwnerIndexPages(orphan).Count.ShouldBe(130);
        source.Coordinator.Checkpoint(guard.Token);
        strategy.CopyDatabase("source", "reclaim");
        int images = 0;
        using var releaseCheckpoint = new ManualResetEventSlim();
        var checkpointEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var checkpointPump = intervalCheckpoint || pendingCheckpoint ? WorkerPumpObservation.Create(engine.Workers.OfType<KeyValueCheckpointWorker>().Single(), _ => { },
            _ => { checkpointEntered.TrySetResult(); releaseCheckpoint.Wait(guard.Token); }) : null;
        if (intervalCheckpoint || pendingCheckpoint)
        {
            engine.CheckpointNeededSignal.Set();
            await checkpointEntered.Task.WaitAsync(guard.Token);
            if (intervalCheckpoint) { engine.EngineOptions.CheckpointInterval = TimeSpan.FromTicks(1); }
            if (pendingCheckpoint) { engine.CheckpointNeededSignal.Set(); }
        }
        using var checkpoints = new EventSourceRecorder(EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Storage"), EventLevel.Informational);
        using var events = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Informational);
        FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () =>
            strategy.CopyDatabase("reclaim", "boundary" + images++);

        // Act: capture each durable boundary before the opened database is published.
        KeyValueDatabase current;
        int openCheckpointCount = 0;
        try
        {
            current = await engine.OpenDatabaseAsync("reclaim", guard.Token);
            openCheckpointCount = checkpoints.Events.Count(item => item.EventId == 5 && Equals(item.Payload![0], current.DataStorage.Name.ToString()));
        }
        finally
        {
            engine.EngineOptions.CheckpointInterval = TimeSpan.FromHours(1);
            releaseCheckpoint.Set(); FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null;
        }

        // Assert: every captured prefix converges twice to exactly the original live tree.
        images.ShouldBeGreaterThanOrEqualTo(3);
        if (intervalCheckpoint || pendingCheckpoint)
        {
            // The worker stayed paused until this count was captured. Two nonempty
            // inter-batch journals require interval checkpoints; recovery may add one.
            openCheckpointCount.ShouldBeGreaterThanOrEqualTo(2);
        }
        current.DataStorage.GetOwnerIndexPages(orphan).ShouldBeEmpty();
        current.DataStorage.GetOwnerIndexPages(registration.ObjectId).ShouldBe(primaryPages);
        events.Events.Where(item => item.EventId == 15).Sum(item => (int)item.Payload![2]!).ShouldBe(130);
        for (int image = 0; image < images; image++)
        {
            string name = "boundary" + image;
            for (int reopen = 0; reopen < 2; reopen++)
            {
                var recovered = await engine.OpenDatabaseAsync(name, guard.Token);
                recovered.DataStorage.GetOwnerIndexPages(orphan).ShouldBeEmpty();
                recovered.DataStorage.GetOwnerIndexPages(registration.ObjectId).ShouldBe(primaryPages);
                recovered.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(registration);
                await using (var reader = await recovered.CreateSessionAsync(guard.Token))
                {
                    (await recovered.GetAsync(reader, "k"u8.ToArray(), cancellationToken: guard.Token)).ShouldNotBeNull().Value.ToArray().ShouldBe("v"u8.ToArray());
                    await KeyValueStatisticsTests.AssertMatchesScanAsync(reader, guard.Token);
                }
                await recovered.DisposeAsync();
            }
        }
    }

    private static readonly string[] _sessionClosedPayload = ["sessionId", "reason", "durationMilliseconds"];

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should be named for its assembly")]
    public void GetName_KeyValueDatabaseEventSource_ShouldEqualAssemblyName()
    {
        // Act
        string name = EventSource.GetName(typeof(KeyValueDatabaseEventSource));

        // Assert
        name.ShouldBe(typeof(KeyValueDatabaseEventSource).Assembly.GetName().Name);
        name.ShouldBe("Assimalign.Cohesion.Database.KeyValuePair");
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should generate a manifest in strict mode")]
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "Test-only manifest validation reflects over the event source; test assemblies are not trimmed.")]
    [UnconditionalSuppressMessage("Trimming", "IL2111:DynamicallyAccessedMembers", Justification = "Test-only manifest validation reflects over the event source; test assemblies are not trimmed.")]
    public void GenerateManifest_StrictMode_ShouldSucceed()
    {
        // Act
        string? manifest = EventSource.GenerateManifest(typeof(KeyValueDatabaseEventSource), assemblyPathToIncludeInManifest: null, EventManifestOptions.Strict);

        // Assert
        manifest.ShouldNotBeNull();
        manifest.ShouldContain("Assimalign.Cohesion.Database.KeyValuePair", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should report an accepted session and its close once each and restore the gauge")]
    public async Task SessionLifecycle_AcceptAndTerminate_ShouldReportEachOnceAndRestoreTheGauge()
    {
        // Arrange
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        long currentBefore = KeyValueDatabaseEventSource.Log.CurrentServerSessions;
        long totalBefore = KeyValueDatabaseEventSource.Log.TotalServerSessions;
        long currentWhileOpen;

        // Act
        await using (var harness = await KeyValueServerHarness.StartAsync(engineName: engineName))
        {
            await using var client = await harness.DialAsync();
            await client.HandshakeAsync();
            currentWhileOpen = KeyValueDatabaseEventSource.Log.CurrentServerSessions;
            await client.SendAsync(ProtocolMessageType.Terminate);
            (await client.ReadAsync()).ShouldBeNull();
            await KeyValueServerHarness.WaitUntilAsync(() => harness.Server.Sessions.Count == 0);
        }

        Guid sessionId = await AcceptedSessionAsync(recorder, engineName);
        var closed = await recorder.WaitForAsync(e => IsFor(e, 5, sessionId), TestTimeout.Token(30));

        // Assert
        currentWhileOpen.ShouldBe(currentBefore + 1);
        KeyValueDatabaseEventSource.Log.CurrentServerSessions.ShouldBe(currentBefore);
        KeyValueDatabaseEventSource.Log.TotalServerSessions.ShouldBe(totalBefore + 1);
        recorder.Events.ShouldNotContain(e => e.EventId == 0, "EventSource reported an instrumentation error.");

        var accepted = recorder.Events.Where(e => e.EventId == 1 && Equals(e.Payload![0], engineName)).ShouldHaveSingleItem();
        accepted.EventName.ShouldBe("SessionAccepted");
        accepted.Level.ShouldBe(EventLevel.Verbose);
        (accepted.Keywords & KeyValueDatabaseEventSource.Keywords.Sessions).ShouldBe(KeyValueDatabaseEventSource.Keywords.Sessions);
        accepted.PayloadNames.ShouldBe(["engineName", "sessionId", "activeSessions"]);
        accepted.Payload![2].ShouldBe(1);

        recorder.Events.Where(e => IsFor(e, 5, sessionId)).ShouldHaveSingleItem();
        closed.EventName.ShouldBe("SessionClosed");
        closed.Level.ShouldBe(EventLevel.Verbose);
        closed.PayloadNames.ShouldBe(_sessionClosedPayload);
        closed.Payload![1].ShouldBe("Terminated");
        ((double)closed.Payload[2]!).ShouldBeGreaterThan(0);
        recorder.Events.Where(e => IsForSession(e, sessionId)).Select(e => e.EventId).ShouldBe([5]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should report a connection beyond the session limit as rejected once")]
    public async Task SessionRejected_BeyondMaxSessions_ShouldBeReportedOnce()
    {
        // Arrange
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        long rejectedBefore = KeyValueDatabaseEventSource.Log.TotalRejectedSessions;
        await using var harness = await KeyValueServerHarness.StartAsync(options => options.MaxSessions = 1, engineName: engineName);
        await using var first = await harness.DialAsync();
        await first.HandshakeAsync();

        // Act
        await using var second = await harness.DialAsync();
        await second.ExpectAsync(ProtocolMessageType.Error);
        var rejected = await recorder.WaitForAsync(e => e.EventId == 2 && Equals(e.Payload![0], engineName), TestTimeout.Token(30));

        // Assert
        recorder.Events.Where(e => e.EventId == 2 && Equals(e.Payload![0], engineName)).ShouldHaveSingleItem();
        rejected.EventName.ShouldBe("SessionRejected");
        rejected.Level.ShouldBe(EventLevel.Warning);
        rejected.PayloadNames.ShouldBe(["engineName", "reason", "activeSessions", "maxSessions", "suppressedCount"]);
        rejected.Payload.ShouldBe([engineName, "SessionLimit", 1, 1, 0]);
        KeyValueDatabaseEventSource.Log.TotalRejectedSessions.ShouldBe(rejectedBefore + 1);
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should report each handshake refusal once with its code")]
    [InlineData("StartupExpected", nameof(ProtocolErrorCode.ProtocolViolation))]
    [InlineData("UnsupportedVersion", nameof(ProtocolErrorCode.UnsupportedVersion))]
    [InlineData("DatabaseNotFound", nameof(ProtocolErrorCode.DatabaseNotFound))]
    [InlineData("InvalidDatabaseName", nameof(ProtocolErrorCode.DatabaseNotFound))]
    [InlineData("AuthenticateResponseExpected", nameof(ProtocolErrorCode.ProtocolViolation))]
    [InlineData("AuthenticationFailed", nameof(ProtocolErrorCode.AuthenticationFailed))]
    [InlineData("DatabaseOffline", nameof(ProtocolErrorCode.Unavailable))]
    public async Task HandshakeRefused_EachRefusal_ShouldBeReportedOnceWithItsCode(string refusal, string code)
    {
        // Arrange
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        await using var harness = await KeyValueServerHarness.StartAsync(
            options => options.Authenticator = refusal == "AuthenticationFailed" ? new RejectingAuthenticator() : null,
            engineName: engineName);
        if (refusal == "DatabaseOffline")
        {
            var open = await harness.Engine.OpenDatabaseAsync(KeyValueServerHarness.DatabaseName);
            open.DataStorage.TakeOffline(StorageOfflineCause.CheckpointFailures, "the test took the storage offline", new IOException("Injected device failure")).ShouldBeTrue();
        }

        await using var client = await harness.DialAsync();
        // A name the area's name rule refuses (#1392) names no database, so it is not found either.
        string database = refusal switch { "DatabaseNotFound" => "no-such-db", "InvalidDatabaseName" => "CON", _ => KeyValueServerHarness.DatabaseName };

        // Act
        if (refusal == "StartupExpected")
        {
            await client.SendAsync(ProtocolMessageType.Ping);
        }
        else
        {
            var startup = new ProtocolStartupMessage(ProtocolVersion.Current, database, "mallory").Encode();
            if (refusal == "UnsupportedVersion") { startup[1] = 99; }
            await client.SendAsync(ProtocolMessageType.Startup, startup);
            if (refusal is "AuthenticateResponseExpected" or "AuthenticationFailed" or "DatabaseOffline")
            {
                await client.ExpectAsync(ProtocolMessageType.Authenticate);
                await client.SendAsync(refusal == "AuthenticateResponseExpected" ? ProtocolMessageType.Ping : ProtocolMessageType.AuthenticateResponse);
            }
        }

        var error = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        (await client.ReadAsync()).ShouldBeNull();
        Guid sessionId = await AcceptedSessionAsync(recorder, engineName);
        await recorder.WaitForAsync(e => IsFor(e, 5, sessionId), TestTimeout.Token(30));

        // Assert
        error.Code.ToString().ShouldBe(code);
        var refused = recorder.Events.Where(e => IsFor(e, 3, sessionId)).ShouldHaveSingleItem();
        refused.EventName.ShouldBe("HandshakeRefused");
        refused.Level.ShouldBe(EventLevel.Warning);
        refused.PayloadNames.ShouldBe(["sessionId", "database", "principal", "code", "detail", "suppressedCount"]);
        refused.Payload![1].ShouldBe(refusal == "StartupExpected" ? string.Empty : database);
        refused.Payload[2].ShouldBe(refusal == "StartupExpected" ? string.Empty : "mallory");
        refused.Payload[3].ShouldBe(code);
        if (refusal == "DatabaseOffline")
        {
            const string fileDetail = " (Injected device failure)";
            var detail = refused.Payload[4].ShouldBeOfType<string>();
            detail.ShouldContain(fileDetail, Case.Sensitive);
            error.Message.ShouldBe(detail.Replace(fileDetail, string.Empty, StringComparison.Ordinal));
        }
        else { refused.Payload[4].ShouldBe(error.Message); }
        recorder.Events.Where(e => IsFor(e, 5, sessionId)).ShouldHaveSingleItem().Payload![1].ShouldBe("HandshakeRefused");
        recorder.Events.Where(e => IsForSession(e, sessionId)).Select(e => e.EventId).ShouldBe([3, 5]);
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should report a handshake that outlives the authentication timeout once")]
    public async Task HandshakeTimedOut_SilentPeer_ShouldBeReportedOnce()
    {
        // Arrange
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        await using var harness = await KeyValueServerHarness.StartAsync(options => options.AuthenticationTimeout = TimeSpan.FromMilliseconds(200), engineName: engineName);
        await using var client = await harness.DialAsync();

        // Act: send nothing.
        (await client.ReadAsync()).ShouldBeNull();
        Guid sessionId = await AcceptedSessionAsync(recorder, engineName);
        await recorder.WaitForAsync(e => IsFor(e, 5, sessionId), TestTimeout.Token(30));

        // Assert
        var timedOut = recorder.Events.Where(e => IsFor(e, 4, sessionId)).ShouldHaveSingleItem();
        timedOut.EventName.ShouldBe("HandshakeTimedOut");
        timedOut.Level.ShouldBe(EventLevel.Warning);
        timedOut.PayloadNames.ShouldBe(["sessionId", "timeoutMilliseconds", "suppressedCount"]);
        timedOut.Payload![1].ShouldBe(200d);
        recorder.Events.Where(e => IsFor(e, 5, sessionId)).ShouldHaveSingleItem().Payload![1].ShouldBe("HandshakeTimedOut");
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should report a handshake whose authenticator outlives the authentication timeout once")]
    public async Task HandshakeTimedOut_StallingAuthenticator_ShouldBeReportedOnce()
    {
        // Arrange: the timeout lapses inside the authenticator, not at a read.
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        await using var harness = await KeyValueServerHarness.StartAsync(
            options =>
            {
                options.Authenticator = new StallingAuthenticator();
                options.AuthenticationTimeout = TimeSpan.FromSeconds(2);
            },
            engineName: engineName);
        await using var client = await harness.DialAsync();

        // Act
        await client.SendAsync(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, KeyValueServerHarness.DatabaseName, "ada").Encode());
        await client.ExpectAsync(ProtocolMessageType.Authenticate);
        await client.SendAsync(ProtocolMessageType.AuthenticateResponse);
        (await client.ReadAsync()).ShouldBeNull();
        Guid sessionId = await AcceptedSessionAsync(recorder, engineName);
        await recorder.WaitForAsync(e => IsFor(e, 5, sessionId), TestTimeout.Token(30));

        // Assert: dropped without an error frame and reported as the timeout, not as a cancellation.
        recorder.Events.Where(e => IsFor(e, 4, sessionId)).ShouldHaveSingleItem().Payload![1].ShouldBe(2000d);
        recorder.Events.Where(e => IsFor(e, 5, sessionId)).ShouldHaveSingleItem().Payload![1].ShouldBe("HandshakeTimedOut");
        recorder.Events.Where(e => IsForSession(e, sessionId)).Select(e => e.EventId).ShouldBe([4, 5]);
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should cut the names an unauthenticated peer sent to their bound in a handshake refusal")]
    public async Task HandshakeRefused_OversizedStartup_ShouldWriteBoundedNames()
    {
        // Arrange: a startup refused before any lookup, naming a database and principal far past
        // the 256-character payload bound.
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        await using var harness = await KeyValueServerHarness.StartAsync(engineName: engineName);
        await using var client = await harness.DialAsync();

        // Act
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, new string('d', 100_000), new string('p', 100_000)).Encode();
        startup[1] = 99;
        await client.SendAsync(ProtocolMessageType.Startup, startup);
        var error = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        (await client.ReadAsync()).ShouldBeNull();
        Guid sessionId = await AcceptedSessionAsync(recorder, engineName);
        await recorder.WaitForAsync(e => IsFor(e, 5, sessionId), TestTimeout.Token(30));

        // Assert
        var refused = recorder.Events.Where(e => IsFor(e, 3, sessionId)).ShouldHaveSingleItem();
        refused.Payload.ShouldBe([sessionId, new string('d', 256) + "...", new string('p', 256) + "...", nameof(ProtocolErrorCode.UnsupportedVersion), error.Message, 0]);
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should report a session the idle timeout evicts as closed once")]
    public async Task SessionClosed_IdleTimeout_ShouldBeReportedOnceWithItsReason()
    {
        // Arrange
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        await using var harness = await KeyValueServerHarness.StartAsync(options => options.IdleTimeout = TimeSpan.FromMilliseconds(200), engineName: engineName);
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        // Act: go idle.
        await client.ExpectAsync(ProtocolMessageType.Error);
        (await client.ReadAsync()).ShouldBeNull();
        Guid sessionId = await AcceptedSessionAsync(recorder, engineName);
        var closed = await recorder.WaitForAsync(e => IsFor(e, 5, sessionId), TestTimeout.Token(30));

        // Assert
        closed.Payload![1].ShouldBe("IdleTimeout");
        recorder.Events.Where(e => IsForSession(e, sessionId)).Select(e => e.EventId).ShouldBe([5]);
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should report a protocol violation once and the session closed for it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionProtocolViolation_ReadyState_ShouldBeReportedOnce(bool malformedParameter)
    {
        // Arrange
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        await using var harness = await KeyValueServerHarness.StartAsync(engineName: engineName);
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        // Act: a frame the ready state does not take, or an execute whose parameter fails to decode.
        if (malformedParameter)
        {
            var message = new ProtocolExecuteMessage("GET @broken", new Dictionary<string, byte[]> { ["broken"] = [] });
            await client.SendAsync((ProtocolMessageType)KeyValueProtocolMessageType.Execute, message.Encode());
        }
        else
        {
            await client.SendAsync(ProtocolMessageType.Authenticate);
        }

        var error = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        (await client.ReadAsync()).ShouldBeNull();
        Guid sessionId = await AcceptedSessionAsync(recorder, engineName);
        await recorder.WaitForAsync(e => IsFor(e, 5, sessionId), TestTimeout.Token(30));

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
        var violation = recorder.Events.Where(e => IsFor(e, 6, sessionId)).ShouldHaveSingleItem();
        violation.EventName.ShouldBe("SessionProtocolViolation");
        violation.Level.ShouldBe(EventLevel.Warning);
        violation.PayloadNames.ShouldBe(["sessionId", "exceptionMessage", "suppressedCount"]);
        violation.Payload![1].ShouldBe(error.Message);
        recorder.Events.Where(e => IsFor(e, 5, sessionId)).ShouldHaveSingleItem().Payload![1].ShouldBe("ProtocolViolation");
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should report an unexpected fault in the exchange as an error once")]
    public async Task SessionFaulted_ThrowingAuthenticator_ShouldBeReportedOnce()
    {
        // Arrange
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        await using var harness = await KeyValueServerHarness.StartAsync(options => options.Authenticator = new FaultingAuthenticator(), engineName: engineName);
        await using var client = await harness.DialAsync();

        // Act
        await client.SendAsync(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, KeyValueServerHarness.DatabaseName, "ada").Encode());
        await client.ExpectAsync(ProtocolMessageType.Authenticate);
        await client.SendAsync(ProtocolMessageType.AuthenticateResponse);
        var error = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        (await client.ReadAsync()).ShouldBeNull();
        Guid sessionId = await AcceptedSessionAsync(recorder, engineName);
        await recorder.WaitForAsync(e => IsFor(e, 5, sessionId), TestTimeout.Token(30));

        // Assert: the peer gets an internal error only; the event carries the failure.
        error.Code.ShouldBe(ProtocolErrorCode.Internal);
        error.Message.ShouldNotContain(FaultingAuthenticator.FaultMessage);
        var faulted = recorder.Events.Where(e => IsFor(e, 7, sessionId)).ShouldHaveSingleItem();
        faulted.EventName.ShouldBe("SessionFaulted");
        faulted.Level.ShouldBe(EventLevel.Error);
        faulted.PayloadNames.ShouldBe(["sessionId", "exceptionType", "exceptionMessage"]);
        faulted.Payload.ShouldBe([sessionId, typeof(InvalidOperationException).FullName, FaultingAuthenticator.FaultMessage]);
        recorder.Events.Where(e => IsFor(e, 5, sessionId)).ShouldHaveSingleItem().Payload![1].ShouldBe("Faulted");
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should report the sessions a lapsed drain aborts once")]
    public async Task SessionsAborted_DrainTimesOut_ShouldBeReportedOnce()
    {
        // Arrange: a session held inside its handshake, which the soft stop cannot end.
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        var authenticator = new BlockingAuthenticator();
        await using var harness = await KeyValueServerHarness.StartAsync(
            options =>
            {
                options.Authenticator = authenticator;
                options.ShutdownDrainTimeout = TimeSpan.FromMilliseconds(100);
            },
            engineName: engineName);
        await using var client = await harness.DialAsync();
        await client.SendAsync(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, KeyValueServerHarness.DatabaseName, "ada").Encode());
        await client.ExpectAsync(ProtocolMessageType.Authenticate);
        await client.SendAsync(ProtocolMessageType.AuthenticateResponse);
        await authenticator.Entered.WaitAsync(TestTimeout.Token(30));

        // Act
        Task stop = harness.Server.StopAsync();
        var aborted = await recorder.WaitForAsync(e => e.EventId == 9 && Equals(e.Payload![0], engineName), TestTimeout.Token(30));
        authenticator.Release(authenticated: true);
        await stop.WaitAsync(TestTimeout.Token(30));
        Guid sessionId = await AcceptedSessionAsync(recorder, engineName);
        await recorder.WaitForAsync(e => IsFor(e, 5, sessionId), TestTimeout.Token(30));

        // Assert
        recorder.Events.Where(e => e.EventId == 9 && Equals(e.Payload![0], engineName)).ShouldHaveSingleItem();
        aborted.EventName.ShouldBe("SessionsAborted");
        aborted.Level.ShouldBe(EventLevel.Warning);
        aborted.PayloadNames.ShouldBe(["engineName", "sessions", "drainTimeoutMilliseconds"]);
        aborted.Payload.ShouldBe([engineName, 1, 100d]);
        harness.Server.Sessions.ShouldBeEmpty();
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should report a wire command that fails to parse once, before the root sees it")]
    public async Task StatementParseFailed_WireSyntaxError_ShouldBeReportedOnce()
    {
        // Arrange
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        await using var harness = await KeyValueServerHarness.StartAsync(engineName: engineName);
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();
        Guid sessionId = await AcceptedSessionAsync(recorder, engineName);

        using var root = new EventSourceRecorder(EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database"), EventLevel.Verbose);

        // Act
        await client.SendAsync((ProtocolMessageType)KeyValueProtocolMessageType.Execute, new ProtocolExecuteMessage("FROB @k", new Dictionary<string, byte[]>()).Encode());
        var error = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        await client.SendAsync(ProtocolMessageType.Ping);
        await client.ExpectAsync(ProtocolMessageType.Pong);

        // Assert: one parse failure, carrying what the client was told, and the session ready.
        error.Code.ShouldBe(ProtocolErrorCode.ParseFailure);
        var failed = recorder.Events.Where(e => e.EventId == 10 && Equals(e.Payload![0], sessionId)).ShouldHaveSingleItem();
        failed.EventName.ShouldBe("StatementParseFailed");
        failed.Level.ShouldBe(EventLevel.Error);
        failed.PayloadNames.ShouldBe(["sessionId", "database", "code", "exceptionType", "suppressedCount"]);
        failed.Payload!.Take(4).ShouldBe([sessionId, KeyValueServerHarness.DatabaseName, "CV00003", typeof(DatabaseParseException).FullName]);
        failed.Payload![4].ShouldBeOfType<int>().ShouldBe(0);
        failed.Payload!.OfType<string>().ShouldNotContain(error.Message, "A parse error quotes the command; the event writes its type only.");
        recorder.Events.ShouldNotContain(e => e.EventId == 0);

        // The root's StatementStart (event 25) and StatementFailed (event 28) are not written for it:
        // the command failed before the session's typed member saw it. This collection isolates
        // the recorder, which starts after the handshake, from other statement writes.
        root.Events.ShouldNotContain(e => e.EventId == 25 || e.EventId == 28);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should publish its server-session counters")]
    public async Task Counters_EnabledWithInterval_ShouldPublishServerSessionCounters()
    {
        // Arrange
        string[] counters = ["current-server-sessions", "total-server-sessions", "total-rejected-sessions",
            "total-refused-handshakes", "total-handshake-timeouts", "total-protocol-violations", "total-statement-parse-failures"];

        // Act
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.LogAlways, counterInterval: TimeSpan.FromMilliseconds(100));

        // Assert
        await recorder.WaitForCountersAsync(counters, TestTimeout.Token(30));
        var sample = await recorder.WaitForCounterAsync("total-statement-parse-failures", recorder.CounterSequence, TestTimeout.Token(30));
        sample.Value.ShouldBe((double)KeyValueDatabaseEventSource.Log.TotalStatementParseFailures);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should allocate nothing on any write while nobody listens")]
    public async Task Writes_NoListener_ShouldAllocateNothing()
    {
        // Arrange: a disabled source. Disposing the last listener already disables it; the explicit
        // disable below is redundant but harmless.
        await using var engine = KeyValueDatabaseEngine.Create(UniqueEngineName(), new KeyValueDatabaseEngineOptions());
        var session = new StubServerSession();
        var failure = new InvalidOperationException("failure");
        using (var listener = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose))
        {
            listener.DisableEvents(KeyValueDatabaseEventSource.Log);
        }

        KeyValueDatabaseEventSource.Log.IsEnabled().ShouldBeFalse();
        WriteEveryEvent(engine, session, failure);

        // Act: the fewest bytes of three rounds. A write that allocates does so in every round, while
        // the runtime can now and then charge an allocation of its own to this thread.
        long allocated = long.MaxValue;
        long timestamp = 0;
        for (int round = 0; round < 3; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            timestamp |= WriteEveryEvent(engine, session, failure);
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        // Assert: no round read a timestamp.
        allocated.ShouldBe(0);
        timestamp.ShouldBe(0);
    }

    private static long WriteEveryEvent(DatabaseEngine engine, DatabaseServerSession session, Exception failure)
    {
        var log = KeyValueDatabaseEventSource.Log;
        log.StatementParseFailed(session, new DatabaseName("kv"), failure);
        long timestamp = log.SessionTimestamp();
        log.SessionAccepted(engine, session, 1);
        log.SessionRejected(engine, KeyValueDatabaseEventSource.RejectReason.SessionLimit, 1, 1);
        log.HandshakeRefused(session, "kv", "ada", ProtocolErrorCode.AuthenticationFailed, "refused");
        log.HandshakeTimedOut(session, TimeSpan.FromSeconds(1));
        log.SessionProtocolViolation(session, "violation");
        log.SessionFaulted(session, failure);
        log.SessionCleanupFailed(session, failure);
        log.SessionClosed(session, KeyValueDatabaseEventSource.CloseReason.Terminated, timestamp);
        log.SessionsAborted(engine, 1, TimeSpan.FromSeconds(1));
        return timestamp;
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should close a session whose peer reset its TCP connection with a transport reason, not a fault")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionClosed_PeerResetsTcpConnection_ShouldReportATransportReasonAndNoFault(bool whileServerWrites)
    {
        // Arrange: a real TCP listener; the in-memory driver cannot reset a connection.
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        TcpConnectionListener listener = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var harness = await KeyValueServerHarness.StartAsync(options => options.Listener = listener, engineName: engineName);

        // Act: the peer completes its handshake, then resets the connection: while the session idles
        // in its ready loop, or while the server's pong writes fill the socket buffers the peer
        // never drains, so the reset fails a send the pump is blocked in.
        using (Socket socket = await TcpResetPeer.ConnectReadyAsync(listener.EndPoint, KeyValueServerHarness.DatabaseName, TestTimeout.Token()))
        {
            Task? flood = whileServerWrites ? TcpResetPeer.FloodPingsAsync(socket, 4_000_000) : null;
            if (flood is not null)
            {
                await TcpResetPeer.WaitUntilServerStalledAsync(socket, TimeSpan.FromSeconds(15));
            }

            TcpResetPeer.Reset(socket);
            if (flood is not null)
            {
                // Whether the kernel took the whole flood before the reset does not matter.
                await Record.ExceptionAsync(() => flood);
            }
        }

        Guid sessionId = await AcceptedSessionAsync(recorder, engineName);
        var closed = await recorder.WaitForAsync(e => IsFor(e, 5, sessionId), TestTimeout.Token(30));

        // Assert: a peer that hung up is an expected outcome (plan D9), never a server fault. The
        // write case accepts only the transport reasons: a PeerClosed there means the flood no
        // longer blocked the pump in a send, and the case stopped testing the classification.
        string seen = string.Join("; ", recorder.Events.Where(e => IsForSession(e, sessionId)).Select(e => e.EventName + "(" + string.Join(", ", e.Payload!.Skip(1)) + ")"));
        recorder.Events.Where(e => IsFor(e, 7, sessionId)).ShouldBeEmpty("The pump reported the reset as a fault: " + seen);
        string[] expected = whileServerWrites
            ? ["TransportFailed", "ConnectionAborted"]
            : ["PeerClosed", "TransportFailed", "ConnectionAborted", "Cancelled"];
        ((string)closed.Payload![1]!).ShouldBeOneOf(expected, seen);
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - KeyValueDatabaseEventSource: Should close a session once and restore the gauge when its connection's disposal throws")]
    public async Task SessionClosed_ConnectionDisposalThrows_ShouldStillCloseOnceAndRestoreTheGauge()
    {
        // Arrange: every accepted connection throws from its disposal.
        string engineName = UniqueEngineName();
        using var recorder = new EventSourceRecorder(KeyValueDatabaseEventSource.Log, EventLevel.Verbose);
        await using var inner = new Assimalign.Cohesion.Connections.InMemory.InMemoryConnectionListener();
        var listener = new DisposeFailingConnectionListener(inner);
        await using var harness = await KeyValueServerHarness.StartAsync(options => options.Listener = listener, engineName: engineName);
        long currentBefore = KeyValueDatabaseEventSource.Log.CurrentServerSessions;

        // Act: a session that terminates cleanly, whose cleanup then meets the failing disposal.
        await using (var client = new KeyValueProtocolClient(await inner.CreateFactory().ConnectAsync(inner.EndPoint, TestTimeout.Token())))
        {
            await client.HandshakeAsync();
            await client.SendAsync(ProtocolMessageType.Terminate);
            Guid sessionId = await AcceptedSessionAsync(recorder, engineName);
            await recorder.WaitForAsync(e => IsFor(e, 5, sessionId), TestTimeout.Token(30));
            await KeyValueServerHarness.WaitUntilAsync(() => harness.Server.Sessions.Count == 0);

            // Assert: the session left the server once, whatever its disposal threw.
            recorder.Events.Where(e => IsFor(e, 5, sessionId)).ShouldHaveSingleItem().Payload![1].ShouldBe("Terminated");
        }

        KeyValueDatabaseEventSource.Log.CurrentServerSessions.ShouldBe(currentBefore);
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    private static string UniqueEngineName() => "kv-events-" + Guid.NewGuid().ToString("N");

    private static async Task<Guid> AcceptedSessionAsync(EventSourceRecorder recorder, string engineName)
    {
        var accepted = await recorder.WaitForAsync(e => e.EventId == 1 && Equals(e.Payload![0], engineName), TestTimeout.Token(30));
        return (Guid)accepted.Payload![1]!;
    }

    // The session events whose first payload field is the session's id.
    private static bool IsForSession(EventWrittenEventArgs written, Guid sessionId)
        => written.EventId is >= 3 and <= 8 && written.Payload is { Count: > 0 } payload && Equals(payload[0], sessionId);

    private static bool IsFor(EventWrittenEventArgs written, int eventId, Guid sessionId)
        => written.EventId == eventId && IsForSession(written, sessionId);

    /// <summary>A server session with no pump, for the writes the allocation check makes.</summary>
    private sealed class StubServerSession : DatabaseServerSession
    {
        public override DatabaseSession? DatabaseSession => null;

        protected override ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;
    }
}
