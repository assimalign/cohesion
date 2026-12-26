using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database.KeyValuePair.Client.Tests;

/// <summary>
/// End-to-end acceptance for the typed key-value client (#207): the full typed
/// surface over a live <c>KeyValueDatabaseServer</c> and engine on the in-memory
/// Connections driver — CRUD, etag compare-and-swap as first-class outcomes,
/// ordered/bounded scans, pooling, telemetry, and the error surface.
/// </summary>
public class KeyValueClientTests
{
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static string Text(ReadOnlyMemory<byte> bytes) => Encoding.UTF8.GetString(bytes.Span);

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - CRUD: put/get/exists/delete round-trip with etags")]
    public async Task Crud_PutGetExistsDelete_ShouldRoundTrip()
    {
        // Arrange
        await using var harness = await KeyValueClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());

        // Act / Assert: put returns the new etag; get reads it back.
        long etag = await connection.PutAsync(Bytes("user:1"), Bytes("ada"), KeyValueClientTestHarness.Timeout());

        KeyValueClientEntry? entry = await connection.GetAsync(Bytes("user:1"), KeyValueClientTestHarness.Timeout());
        entry.ShouldNotBeNull();
        Text(entry.Value.Key).ShouldBe("user:1");
        Text(entry.Value.Value).ShouldBe("ada");
        entry.Value.ETag.ShouldBe(etag);

        (await connection.ExistsAsync(Bytes("user:1"), KeyValueClientTestHarness.Timeout())).ShouldBeTrue();
        (await connection.TryDeleteAsync(Bytes("user:1"), KeyValueClientTestHarness.Timeout())).ShouldBeTrue();
        (await connection.GetAsync(Bytes("user:1"), KeyValueClientTestHarness.Timeout())).ShouldBeNull();
        (await connection.TryDeleteAsync(Bytes("user:1"), KeyValueClientTestHarness.Timeout())).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - CAS: conditional puts apply on match and miss as first-class outcomes")]
    public async Task Put_WithConditions_ShouldApplyOrMissFirstClass()
    {
        // Arrange
        await using var harness = await KeyValueClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());

        // Act: insert-only applies once, then misses with the current etag.
        KeyValueWriteResult first = await connection.PutAsync(
            Bytes("k"), Bytes("v1"), KeyValueWriteCondition.IfAbsent, KeyValueClientTestHarness.Timeout());
        KeyValueWriteResult absentMiss = await connection.PutAsync(
            Bytes("k"), Bytes("v2"), KeyValueWriteCondition.IfAbsent, KeyValueClientTestHarness.Timeout());

        // Assert
        first.Applied.ShouldBeTrue();
        first.ETag.ShouldNotBeNull();
        absentMiss.Applied.ShouldBeFalse();
        absentMiss.ETag.ShouldBe(first.ETag);

        // Act: compare-and-swap on the current etag applies; a stale one misses.
        KeyValueWriteResult swap = await connection.PutAsync(
            Bytes("k"), Bytes("v2"), KeyValueWriteCondition.IfETagMatches(first.ETag!.Value), KeyValueClientTestHarness.Timeout());
        KeyValueWriteResult stale = await connection.PutAsync(
            Bytes("k"), Bytes("v3"), KeyValueWriteCondition.IfETagMatches(first.ETag!.Value), KeyValueClientTestHarness.Timeout());

        // Assert
        swap.Applied.ShouldBeTrue();
        stale.Applied.ShouldBeFalse();
        stale.ETag.ShouldBe(swap.ETag);
        Text((await connection.GetAsync(Bytes("k"), KeyValueClientTestHarness.Timeout()))!.Value.Value).ShouldBe("v2");
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - CAS: conditional delete requires the matching etag")]
    public async Task TryDelete_WithETag_ShouldRequireMatch()
    {
        // Arrange
        await using var harness = await KeyValueClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());
        long first = await connection.PutAsync(Bytes("k"), Bytes("v1"), KeyValueClientTestHarness.Timeout());
        long second = await connection.PutAsync(Bytes("k"), Bytes("v2"), KeyValueClientTestHarness.Timeout());

        // Act / Assert
        (await connection.TryDeleteAsync(Bytes("k"), first, KeyValueClientTestHarness.Timeout())).ShouldBeFalse();
        (await connection.ExistsAsync(Bytes("k"), KeyValueClientTestHarness.Timeout())).ShouldBeTrue();
        (await connection.TryDeleteAsync(Bytes("k"), second, KeyValueClientTestHarness.Timeout())).ShouldBeTrue();
        (await connection.ExistsAsync(Bytes("k"), KeyValueClientTestHarness.Timeout())).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - Write: puts and deletes apply together, or none of them does")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Write_SeveralKeys_ShouldApplyAllOrNothing(bool tcp)
    {
        // Arrange
        var observer = new RecordingObserver();
        await using var harness = await KeyValueClientTestHarness.StartAsync(observer: observer, tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());
        long changed = await connection.PutAsync(Bytes("changed"), Bytes("1"), KeyValueClientTestHarness.Timeout());
        long deleted = await connection.PutAsync(Bytes("deleted"), Bytes("1"), KeyValueClientTestHarness.Timeout());
        observer.Executing.Clear();
        observer.Executed.Clear();
        KeyValueWrite[] writes =
        [
            KeyValueWrite.Put(Bytes("new"), Bytes("2"), KeyValueWriteCondition.IfAbsent),
            KeyValueWrite.Put(Bytes("changed"), Bytes("2"), KeyValueWriteCondition.IfETagMatches(changed)),
            KeyValueWrite.Put(Bytes("free"), ReadOnlyMemory<byte>.Empty),
            KeyValueWrite.Delete(Bytes("deleted"), deleted),
            KeyValueWrite.Delete(Bytes("missing")),
        ];

        // Act
        var applied = await connection.WriteAsync(writes, KeyValueClientTestHarness.Timeout());
        var missed = await connection.WriteAsync(writes, KeyValueClientTestHarness.Timeout());

        // Assert: a miss has the current etag of each key.
        long etag = applied[0].ETag!.Value;
        applied.ShouldBe([new(true, etag), new(true, etag), new(true, etag), new(true, null), new(true, null)]);
        missed.ShouldBe([new(false, etag), new(false, etag), new(false, etag), new(false, null), new(false, null)]);
        (await connection.ScanAsync(cancellationToken: KeyValueClientTestHarness.Timeout()))
            .Select(entry => (Text(entry.Key), Text(entry.Value), entry.ETag)).ShouldBe([("changed", "2", etag), ("free", "", etag), ("new", "2", etag)]);
        const string command = "WRITE PUT @k0 @v0 IF ABSENT PUT @k1 @v1 IF @e1 PUT @k2 @v2 DELETE @k3 IF @e3 DELETE @k4";
        observer.Executing.ShouldBe([command, command, "SCAN"]);
        observer.Executed.ShouldBe([(command, 5, 4), (command, 5, 0), ("SCAN", 3, -1)]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - Write: a refused request leaves the connection usable")]
    public async Task Write_InvalidWrites_ShouldThrowAndKeepConnection()
    {
        // Arrange
        await using var harness = await KeyValueClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());
        KeyValueWrite put = KeyValueWrite.Put(Bytes("k"), Bytes("v"));

        // Act
        var none = await Should.ThrowAsync<ArgumentException>(async () => await connection.WriteAsync([], KeyValueClientTestHarness.Timeout()));
        await Should.ThrowAsync<ArgumentNullException>(async () => await connection.WriteAsync(null!, KeyValueClientTestHarness.Timeout()));
        var repeated = await Should.ThrowAsync<KeyValueClientException>(async () =>
            await connection.WriteAsync([put, KeyValueWrite.Delete(Bytes("k"))], KeyValueClientTestHarness.Timeout()));

        // Assert
        none.Message.ShouldStartWith("At least one put or delete is required.");
        repeated.Kind.ShouldBe(KeyValueClientErrorKind.ParseFailure);
        repeated.ConnectionUsable.ShouldBeTrue();
        (await connection.WriteAsync([put], KeyValueClientTestHarness.Timeout())).ShouldHaveSingleItem().Applied.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - Scan: ordered, prefixed, and bounded scans materialize in key order")]
    public async Task Scan_WithRanges_ShouldReturnOrderedEntries()
    {
        // Arrange: inserted out of order.
        await using var harness = await KeyValueClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());

        foreach (string key in new[] { "b:2", "a:1", "b:1", "c:1", "a:2" })
        {
            await connection.PutAsync(Bytes(key), Bytes("v-" + key), KeyValueClientTestHarness.Timeout());
        }

        // Act / Assert: unbounded scan is ascending.
        IReadOnlyList<KeyValueClientEntry> all = await connection.ScanAsync(cancellationToken: KeyValueClientTestHarness.Timeout());
        all.Count.ShouldBe(5);
        Text(all[0].Key).ShouldBe("a:1");
        Text(all[4].Key).ShouldBe("c:1");

        // Prefix scan covers exactly the prefixed keys.
        IReadOnlyList<KeyValueClientEntry> prefixed = await connection.ScanAsync(
            new KeyValueScanRange { Prefix = Bytes("b:") }, KeyValueClientTestHarness.Timeout());
        prefixed.Count.ShouldBe(2);
        Text(prefixed[0].Key).ShouldBe("b:1");
        Text(prefixed[1].Key).ShouldBe("b:2");

        // [start, end) with a limit truncates in order.
        IReadOnlyList<KeyValueClientEntry> bounded = await connection.ScanAsync(
            new KeyValueScanRange { Start = Bytes("a:2"), End = Bytes("c:1"), Limit = 2 }, KeyValueClientTestHarness.Timeout());
        bounded.Count.ShouldBe(2);
        Text(bounded[0].Key).ShouldBe("a:2");
        Text(bounded[1].Key).ShouldBe("b:1");
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - Scan: Empty bounds are omitted from wire commands (#1088)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scan_EmptyBounds_ShouldOmitClausesAndReturnMatchingKeys(bool emptyArray)
    {
        // Arrange
        var observer = new RecordingObserver();
        await using var harness = await KeyValueClientTestHarness.StartAsync(observer: observer);
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());
        foreach (string key in new[] { "a", "b", "user:1", "user:2", "z" })
        {
            await connection.PutAsync(Bytes(key), Bytes("v"), KeyValueClientTestHarness.Timeout());
        }
        observer.Executing.Clear();
        byte[]? bound = emptyArray ? Array.Empty<byte>() : null;

        // Act
        var all = await connection.ScanAsync(new() { Prefix = bound, Start = bound, End = bound }, KeyValueClientTestHarness.Timeout());
        var lower = await connection.ScanAsync(new() { Start = Bytes("b"), End = bound }, KeyValueClientTestHarness.Timeout());
        var prefixed = await connection.ScanAsync(new() { Prefix = Bytes("user:"), Start = bound, End = bound }, KeyValueClientTestHarness.Timeout());
        bool useBound = false;
        var conditional = await connection.ScanAsync(new() { End = useBound ? Bytes("b") : null }, KeyValueClientTestHarness.Timeout());
        var emptyPrefix = await connection.ScanAsync(new() { Prefix = bound, Start = Bytes("b") }, KeyValueClientTestHarness.Timeout());

        // Assert
        all.Select(entry => Text(entry.Key)).ShouldBe(["a", "b", "user:1", "user:2", "z"]);
        lower.Select(entry => Text(entry.Key)).ShouldBe(["b", "user:1", "user:2", "z"]);
        prefixed.Select(entry => Text(entry.Key)).ShouldBe(["user:1", "user:2"]);
        conditional.Select(entry => Text(entry.Key)).ShouldBe(all.Select(entry => Text(entry.Key)));
        emptyPrefix.Select(entry => Text(entry.Key)).ShouldBe(lower.Select(entry => Text(entry.Key)));
        observer.Executing.ShouldBe(["SCAN", "SCAN FROM @start", "SCAN PREFIX @prefix", "SCAN", "SCAN FROM @start"]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - Pooling: a returned connection's session is reused by the next rent")]
    public async Task ConnectAsync_AfterReturn_ShouldReuseSession()
    {
        // Arrange
        await using var harness = await KeyValueClientTestHarness.StartAsync();

        await using (var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout()))
        {
            await connection.PutAsync(Bytes("k"), Bytes("v"), KeyValueClientTestHarness.Timeout());
        }

        // Act: the pool should hand back the same authenticated session.
        await using (var reused = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout()))
        {
            Text((await reused.GetAsync(Bytes("k"), KeyValueClientTestHarness.Timeout()))!.Value.Value).ShouldBe("v");
        }

        harness.Server.Sessions.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - Pooling: a disposed connection refuses commands after the pool rents its session again")]
    public async Task GetAsync_AfterDisposeAndReRent_ShouldThrowObjectDisposedException()
    {
        // Arrange: one pooled session, so the second connect re-rents the first's.
        await using var harness = await KeyValueClientTestHarness.StartAsync(configureSettings: settings => settings.MaxPoolSize = 1);
        var first = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());
        await first.PutAsync(Bytes("k"), Bytes("v"), KeyValueClientTestHarness.Timeout());
        await first.DisposeAsync();
        await using var second = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());

        // Act: the stale handle is refused, and a second dispose must not return the new rental.
        await Should.ThrowAsync<ObjectDisposedException>(async () =>
            await first.GetAsync(Bytes("k"), KeyValueClientTestHarness.Timeout()));
        await first.DisposeAsync();

        // Assert: the second rental still owns the one session.
        first.IsOpen.ShouldBeFalse();
        second.IsOpen.ShouldBeTrue();
        Text((await second.GetAsync(Bytes("k"), KeyValueClientTestHarness.Timeout()))!.Value.Value).ShouldBe("v");
        harness.Server.Sessions.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - Telemetry: the observer sees command text, counts, and failures")]
    public async Task PutAsync_WithRecordingObserver_ShouldRecordOutcomes()
    {
        // Arrange
        var observer = new RecordingObserver();
        await using var harness = await KeyValueClientTestHarness.StartAsync(observer: observer);
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());

        // Act
        await connection.PutAsync(Bytes("k"), Bytes("v"), KeyValueClientTestHarness.Timeout());
        await connection.GetAsync(Bytes("k"), KeyValueClientTestHarness.Timeout());
        await connection.TryDeleteAsync(Bytes("k"), KeyValueClientTestHarness.Timeout());

        // Assert: grammar text only — no key or value bytes reach the observer.
        observer.Executing.ShouldBe(["PUT @k @v", "GET @k", "DELETE @k"]);
        observer.Executed.Count.ShouldBe(3);
        observer.Executed[0].AffectedCount.ShouldBe(1); // put applied
        observer.Executed[1].RowCount.ShouldBe(1);      // get returned the entry
        observer.Executed[2].AffectedCount.ShouldBe(1); // delete removed it
        observer.Failed.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - Telemetry: an observer overrides only the hooks it needs, and a throwing hook faults no command")]
    public async Task PutAsync_WithPartialThrowingObserver_ShouldNotFaultCommands()
    {
        // Arrange
        var observer = new ExecutedOnlyObserver();
        await using var harness = await KeyValueClientTestHarness.StartAsync(observer: observer);
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());

        // Act
        long etag = await connection.PutAsync(Bytes("k"), Bytes("v"), KeyValueClientTestHarness.Timeout());
        KeyValueClientEntry? entry = await connection.GetAsync(Bytes("k"), KeyValueClientTestHarness.Timeout());

        // Assert: the base's empty hooks ran for the rest, and the throwing hook changed no result.
        entry.ShouldNotBeNull();
        entry.Value.ETag.ShouldBe(etag);
        Text(entry.Value.Value).ShouldBe("v");
        observer.Executed.ShouldBe(2);
        connection.IsOpen.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - Errors: an authentication rejection maps to AuthenticationFailure")]
    public async Task ConnectAsync_WithRejectingAuthenticator_ShouldMapAuthenticationFailure()
    {
        // Arrange
        await using var harness = await KeyValueClientTestHarness.StartAsync(
            configureServer: options => options.Authenticator = new RejectingAuthenticator());

        // Act
        var failure = await Should.ThrowAsync<KeyValueClientException>(async () =>
            await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout()));

        // Assert
        failure.Kind.ShouldBe(KeyValueClientErrorKind.AuthenticationFailure);
        failure.Code.ShouldBe(ProtocolErrorCode.AuthenticationFailed);
        failure.ConnectionUsable.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - Errors: a caller without a principal gets no connection")]
    public async Task ConnectAsync_CallerWithoutPrincipal_ShouldMapNotAuthorized()
    {
        // Arrange
        await using var harness = await KeyValueClientTestHarness.StartAsync(
            configureServer: options => options.Authenticator = new AcceptingAuthenticator());

        // Act
        var failure = await Should.ThrowAsync<KeyValueClientException>(async () =>
            await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout()));

        // Assert
        failure.Kind.ShouldBe(KeyValueClientErrorKind.NotAuthorized);
        failure.Code.ShouldBe(ProtocolErrorCode.NotAuthorized);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK07107");
        failure.ConnectionUsable.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair.Client] - Errors: a client-side range violation never reaches the wire")]
    public async Task Scan_PrefixWithBounds_ShouldThrowArgumentException()
    {
        // Arrange
        await using var harness = await KeyValueClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(KeyValueClientTestHarness.Timeout());

        // Act / Assert
        await Should.ThrowAsync<ArgumentException>(async () =>
            await connection.ScanAsync(
                new KeyValueScanRange { Prefix = Bytes("p"), Start = Bytes("a") },
                KeyValueClientTestHarness.Timeout()));
    }

    private sealed class RejectingAuthenticator : DatabaseAuthenticator
    {
        protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal, ReadOnlyMemory<byte> evidence, System.Threading.CancellationToken cancellationToken)
            => ValueTask.FromResult<ClaimsPrincipal?>(null);
    }

    private sealed class AcceptingAuthenticator : DatabaseAuthenticator
    {
        protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal, ReadOnlyMemory<byte> evidence, System.Threading.CancellationToken cancellationToken)
            => ValueTask.FromResult<ClaimsPrincipal?>(new(new ClaimsIdentity([new Claim("sub", "svc-app")], "Test")));
    }

    // Overrides one hook; the base's empty bodies cover the other two.
    private sealed class ExecutedOnlyObserver : KeyValueClientObserver
    {
        internal int Executed { get; private set; }

        protected internal override void OnExecuted(string commandText, long rowCount, long affectedCount, TimeSpan elapsed)
        {
            Executed++;
            throw new InvalidOperationException("The observer failed.");
        }
    }
}
