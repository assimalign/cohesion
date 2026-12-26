using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Security.Internal;

namespace Assimalign.Cohesion.Database.Security.Tests;

/// <summary>
/// The security child root's event source against the repository's EventSource convention: one
/// event per authentication verdict or failure, never the evidence, and no cost while nobody listens.
/// </summary>
[Collection(nameof(DatabaseSecurityEventSourceCollection))]
public sealed class DatabaseSecurityEventSourceTests
{
    private readonly ITestOutputHelper _output;

    public DatabaseSecurityEventSourceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - DatabaseSecurityEventSource: Should be named for its assembly")]
    public void GetName_DatabaseSecurityEventSource_ShouldEqualAssemblyName()
    {
        // Act
        string name = EventSource.GetName(typeof(DatabaseSecurityEventSource));

        // Assert
        name.ShouldBe(typeof(DatabaseSecurityEventSource).Assembly.GetName().Name);
        name.ShouldBe("Assimalign.Cohesion.Database.Security");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - DatabaseSecurityEventSource: Should generate a manifest in strict mode")]
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "Test-only manifest validation reflects over the event source; test assemblies are not trimmed.")]
    [UnconditionalSuppressMessage("Trimming", "IL2111:DynamicallyAccessedMembers", Justification = "Test-only manifest validation reflects over the event source; test assemblies are not trimmed.")]
    public void GenerateManifest_StrictMode_ShouldSucceed()
    {
        // Act
        string? manifest = EventSource.GenerateManifest(typeof(DatabaseSecurityEventSource), assemblyPathToIncludeInManifest: null, EventManifestOptions.Strict);

        // Assert
        manifest.ShouldNotBeNull();
        manifest.ShouldContain("Assimalign.Cohesion.Database.Security", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - DatabaseSecurityEventSource: Should report each verdict and failure once with its declared payload")]
    public async Task AuthenticateAsync_Verdicts_ShouldReportEachOnce()
    {
        // Arrange
        string database = "db-" + Guid.NewGuid().ToString("N");
        var ada = CreatePrincipal(new Claim(ClaimTypes.NameIdentifier, "other"), new Claim("sub", "0b1c", null, "https://hub.example", "https://first.example"));
        var lin = CreatePrincipal(new Claim(ClaimTypes.NameIdentifier, "lin", null, "https://hub.example"));
        var max = new ClaimsPrincipal([new GenericIdentity("max"), new ClaimsIdentity([new Claim("sub", "0b1c")], "Test")]);
        var unproven = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "0b1c")]));
        var failure = new InvalidOperationException("the directory is unreachable");
        using var recorder = new SecurityEventRecorder(EventLevel.Verbose);

        // Act
        var accepted = await new RecordingAuthenticator(ada).AuthenticateAsync(database, "ada", new byte[] { 1, 2, 3 });
        var rejected = await new RecordingAuthenticator(null).AuthenticateAsync(database, "eve", new byte[] { 4, 5, 6 });
        var deferred = await new DeferredAuthenticator(lin).AuthenticateAsync(database, "lin", ReadOnlyMemory<byte>.Empty);
        await new RecordingAuthenticator(max).AuthenticateAsync(database, "max", ReadOnlyMemory<byte>.Empty);
        await new DeferredAuthenticator(unproven).AuthenticateAsync(database, "eve", ReadOnlyMemory<byte>.Empty);
        var thrown = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await new FaultedAuthenticator(failure).AuthenticateAsync(database, "mal", ReadOnlyMemory<byte>.Empty));

        // Assert: the outcomes are unchanged, and the failure reaches the caller as it was thrown.
        accepted.ShouldBeSameAs(ada);
        rejected.ShouldBeNull();
        deferred.ShouldBeSameAs(lin);
        thrown.ShouldBeSameAs(failure);

        var events = recorder.Events.Where(e => Equals(e.Payload?[1], database)).ToArray();
        recorder.Events.ShouldNotContain(e => e.EventId == 0, "EventSource reported an instrumentation error.");
        events.Select(e => (e.EventName, Principal: (string)e.Payload![2]!)).ShouldBe(
        [
            ("AuthenticationSucceeded", "ada"),
            ("AuthenticationRejected", "eve"),
            ("AuthenticationSucceeded", "lin"),
            ("AuthenticationSucceeded", "max"),
            ("AuthenticationRejected", "eve"),
            ("AuthenticationFailed", "mal"),
        ]);

        events[0].EventId.ShouldBe(1);
        events[0].Level.ShouldBe(EventLevel.Verbose);
        events[0].PayloadNames.ShouldBe(["authenticator", "database", "principal", "issuer", "subject"]);
        events[0].Payload.ShouldBe([nameof(RecordingAuthenticator), database, "ada", "https://hub.example", "0b1c"]);

        events[1].EventId.ShouldBe(2);
        events[1].Level.ShouldBe(EventLevel.Verbose);
        events[1].PayloadNames.ShouldBe(["authenticator", "database", "principal"]);

        // The subject is the claim `sub`, else the runtime's own. The event names none when the
        // primary identity has neither, and it names the issuer that wrote the claim.
        events[2].Payload.ShouldBe([nameof(DeferredAuthenticator), database, "lin", "https://hub.example", "lin"]);
        events[3].Payload.ShouldBe([nameof(RecordingAuthenticator), database, "max", "", ""]);
        events[4].Payload.ShouldBe([nameof(DeferredAuthenticator), database, "eve"]);

        events[5].EventId.ShouldBe(3);
        events[5].Level.ShouldBe(EventLevel.Error);
        events[5].PayloadNames.ShouldBe(["authenticator", "database", "principal", "exceptionType", "exceptionMessage"]);
        events[5].Payload.ShouldBe([nameof(FaultedAuthenticator), database, "mal", typeof(InvalidOperationException).FullName, "the directory is unreachable"]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - DatabaseSecurityEventSource: A core that throws synchronously still throws from the call itself, once reported")]
    public void AuthenticateAsync_CoreThrowsSynchronously_ShouldThrowFromTheCall()
    {
        // Arrange
        string database = "db-" + Guid.NewGuid().ToString("N");
        var failure = new InvalidOperationException("thrown before any task exists");
        var authenticator = new SynchronouslyThrowingAuthenticator(failure);
        using var recorder = new SecurityEventRecorder(EventLevel.Verbose);

        // Act: the call itself throws, as it does while nobody listens; no task is returned.
        var thrown = Should.Throw<InvalidOperationException>(() => authenticator.AuthenticateAsync(database, "ada", ReadOnlyMemory<byte>.Empty));

        // Assert
        thrown.ShouldBeSameAs(failure);
        recorder.Events.Where(e => Equals(e.Payload?[1], database)).Select(e => e.EventName).ShouldBe(["AuthenticationFailed"]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - DatabaseSecurityEventSource: A canceled authentication is not a failure")]
    public async Task AuthenticateAsync_CoreCanceled_ShouldNotReportFailure()
    {
        // Arrange
        string database = "db-" + Guid.NewGuid().ToString("N");
        using var recorder = new SecurityEventRecorder(EventLevel.Verbose);

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await new FaultedAuthenticator(new OperationCanceledException()).AuthenticateAsync(database, "ada", ReadOnlyMemory<byte>.Empty));

        // Assert
        recorder.Events.Where(e => Equals(e.Payload?[1], database)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - DatabaseSecurityEventSource: A core that throws synchronously is reported after its own finally blocks ran")]
    public void AuthenticateAsync_CoreThrowsInsideItsLock_ShouldReportAfterTheLockIsReleased()
    {
        // Arrange: a core that throws while it holds its own lock, and a listener that looks at the
        // lock when the failure is written.
        string database = "db-" + Guid.NewGuid().ToString("N");
        var authenticator = new LockingThrowingAuthenticator();
        using var recorder = new SecurityEventRecorder(EventLevel.Verbose, onWritten: _ => authenticator.LockHeldWhileWriting = Monitor.IsEntered(authenticator.Gate));

        // Act
        Should.Throw<InvalidOperationException>(() => authenticator.AuthenticateAsync(database, "ada", ReadOnlyMemory<byte>.Empty));

        // Assert
        recorder.Events.Where(e => Equals(e.Payload?[1], database)).Select(e => e.EventName).ShouldBe(["AuthenticationFailed"]);
        authenticator.LockHeldWhileWriting.ShouldBe(false);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - DatabaseSecurityEventSource: Should bound every name at 256 characters")]
    public async Task AuthenticateAsync_LongNames_ShouldWriteThemBounded()
    {
        // Arrange: names an unauthenticated peer may send, longer than any event writes.
        string database = new('d', 300);
        string principal = new('p', 300);
        var caller = CreatePrincipal(new Claim("sub", new string('s', 300), null, new string('i', 300)));
        using var recorder = new SecurityEventRecorder(EventLevel.Verbose);

        // Act
        await new RecordingAuthenticator(null).AuthenticateAsync(database, principal, ReadOnlyMemory<byte>.Empty);
        await new RecordingAuthenticator(caller).AuthenticateAsync(database, principal, ReadOnlyMemory<byte>.Empty);

        // Assert
        var events = recorder.Events.Where(e => Equals(e.Payload?[1], Bounded('d'))).ToArray();
        events.Select(e => e.EventName).ShouldBe(["AuthenticationRejected", "AuthenticationSucceeded"]);
        events[0].Payload.ShouldBe([nameof(RecordingAuthenticator), Bounded('d'), Bounded('p')]);
        events[1].Payload.ShouldBe([nameof(RecordingAuthenticator), Bounded('d'), Bounded('p'), Bounded('i'), Bounded('s')]);

        static string Bounded(char character) => new string(character, 256) + "...";
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - DatabaseSecurityEventSource: AuthenticateAsync allocates nothing while nobody listens")]
    public void AuthenticateAsync_NoListener_ShouldNotAllocate()
    {
        // Arrange: the core completes synchronously and refuses, so any allocation would be the
        // trace's: the runtime allocates when it is asked for the identity of an accepted principal.
        // Every call is measured without an await, and a call that did not complete synchronously
        // fails the test, so no work can move to a thread the per-thread count does not see.
        const int attempts = 1_000;
        DatabaseSecurityEventSource.Log.IsEnabled().ShouldBeFalse("A listener from another test is still attached.");
        var authenticator = new RecordingAuthenticator(null);
        for (int index = 0; index < 100; index++)
        {
            Completed(authenticator.AuthenticateAsync("app", "ada", ReadOnlyMemory<byte>.Empty)).ShouldBeNull();
        }

        // Act: the fewest bytes of three rounds. A trace that allocates does so in every round, while
        // the runtime can now and then charge an allocation of its own to this thread.
        long allocated = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int index = 0; index < attempts; index++)
            {
                _ = Completed(authenticator.AuthenticateAsync("app", "ada", ReadOnlyMemory<byte>.Empty));
            }

            long roundBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            _output.WriteLine($"Round {round}: AuthenticateAsync, {attempts} attempts, no listener: {roundBytes} bytes.");
            allocated = Math.Min(allocated, roundBytes);
        }

        // Assert
        allocated.ShouldBe(0L);
    }

    private static ClaimsPrincipal CreatePrincipal(params Claim[] claims) => new(new ClaimsIdentity(claims, "Test"));

    /// <summary>
    /// Returns the result of a call that completed synchronously, and throws when it did not.
    /// </summary>
    private static T Completed<T>(ValueTask<T> pending)
    {
        if (!pending.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("The measured call did not complete synchronously; its allocations are not on this thread.");
        }

        return pending.Result;
    }

    /// <summary>
    /// An authenticator whose core throws synchronously while it holds its own lock.
    /// </summary>
    private sealed class LockingThrowingAuthenticator : DatabaseAuthenticator
    {
        public object Gate { get; } = new();

        public bool? LockHeldWhileWriting { get; set; }

        protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal, ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
        {
            lock (Gate)
            {
                throw new InvalidOperationException("the directory is unreachable");
            }
        }
    }

    /// <summary>
    /// An authenticator whose core fails through its task.
    /// </summary>
    private sealed class FaultedAuthenticator : DatabaseAuthenticator
    {
        private readonly Exception _failure;

        public FaultedAuthenticator(Exception failure)
        {
            _failure = failure;
        }

        protected override async ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal, ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
        {
            await Task.Yield();
            throw _failure;
        }
    }

    /// <summary>
    /// An authenticator whose core throws before it returns a task.
    /// </summary>
    private sealed class SynchronouslyThrowingAuthenticator : DatabaseAuthenticator
    {
        private readonly Exception _failure;

        public SynchronouslyThrowingAuthenticator(Exception failure)
        {
            _failure = failure;
        }

        protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal, ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
            => throw _failure;
    }

    /// <summary>
    /// Records the events the security event source writes.
    /// </summary>
    private sealed class SecurityEventRecorder : EventListener
    {
        private readonly ConcurrentQueue<EventWrittenEventArgs> _events = new();
        private readonly Action<EventWrittenEventArgs>? _onWritten;

        public SecurityEventRecorder(EventLevel level, Action<EventWrittenEventArgs>? onWritten = null)
        {
            _onWritten = onWritten;
            EnableEvents(DatabaseSecurityEventSource.Log, level, EventKeywords.All);
        }

        public IReadOnlyList<EventWrittenEventArgs> Events => _events.ToArray();

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (ReferenceEquals(eventData.EventSource, DatabaseSecurityEventSource.Log))
            {
                _onWritten?.Invoke(eventData);
                _events.Enqueue(eventData);
            }
        }
    }
}
