using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Threading;

using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// The graph model's diagnostics: its wire server's accept loop and the lifecycle of each server
/// session (accepted, rejected, refused at the handshake, timed out, closed, terminated by a
/// protocol violation or an unexpected fault, aborted at shutdown), the index recovery a reopened
/// database runs, the wire statements that fail to parse, and the server-session counters.
/// </summary>
/// <remarks>
/// <para>
/// Internal by the repository's EventSource convention (<c>.claude/rules/event-source.md</c>). Tools
/// enable it by its assembly name, <c>Assimalign.Cohesion.Database.Graph</c>; applications forward
/// it into their logging with <c>Assimalign.Cohesion.Logging.EventSource</c>. The SQL, Key-value and
/// Blob servers write events 1-9 with the same ids, names and payloads from their own sources
/// (database event-sources plan, D2), so one provider list and one log query cover all four.
/// </para>
/// <para>
/// A statement's own outcome is the root source's (<c>Assimalign.Cohesion.Database</c>), so the
/// server does not repeat it; a wire statement that fails to parse never reaches the root, which is
/// why this source writes <c>StatementParseFailed</c> for it. Every write sits
/// behind <see cref="EventSource.IsEnabled(EventLevel, EventKeywords)"/>, and every argument that
/// allocates is computed inside that check. The counters' backing fields are maintained whether or
/// not anyone listens. Path phase counters also attribute execute, encode and send work (#1539).
/// </para>
/// </remarks>
[EventSource(Name = "Assimalign.Cohesion.Database.Graph")]
internal sealed class GraphDatabaseEventSource : EventSource
{
    [NonEvent]
    internal void RootPermissionsTightened(string path, System.IO.UnixFileMode oldMode, System.IO.UnixFileMode newMode)
    {
        if (IsEnabled(EventLevel.Warning, EventKeywords.None))
        {
            EngineRootPermissionsTightened(path, global::Assimalign.Cohesion.Database.Internal.DatabaseRootDirectory.Octal(oldMode),
                global::Assimalign.Cohesion.Database.Internal.DatabaseRootDirectory.Octal(newMode));
        }
    }

    [Event(19, Level = EventLevel.Warning, Message = "Engine root directory '{0}' permissions tightened from {1} to {2}.")]
    private void EngineRootPermissionsTightened(string path, string oldMode, string newMode)
        => WriteEvent(19, path, oldMode, newMode);

    [NonEvent]
    internal void DatabaseProvisioned(string engine, DatabaseName database, int statements)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            DatabaseProvisioned(engine, database.ToString(), statements);
        }
    }

    [Event(20, Level = EventLevel.Informational, Message = "Engine '{0}' provisioned database '{1}' with {2} statements.")]
    private void DatabaseProvisioned(string engine, string database, int statements)
        => WriteEvent(20, engine, database, statements);

    [NonEvent]
    internal void ScriptApplied(string engine, DatabaseName database, string script)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ScriptApplied(engine, database.ToString(), Bound(script, maxNameLength));
        }
    }

    [Event(21, Level = EventLevel.Informational, Message = "Engine '{0}' applied script '{2}' to database '{1}'.")]
    private void ScriptApplied(string engine, string database, string script)
        => WriteEvent(21, engine, database, script);

    public static readonly GraphDatabaseEventSource Log = new();

    private long _pathExecuteCalls;
    private long _pathEncodeCalls;
    private long _pathSendCalls;
    private long _pathExecuteTicks;
    private long _pathEncodeTicks;
    private long _pathSendTicks;
    private PollingCounter? _pathExecuteCounter;
    private PollingCounter? _pathEncodeCounter;
    private PollingCounter? _pathSendCounter;
    private PollingCounter? _pathExecuteTimeCounter;
    private PollingCounter? _pathEncodeTimeCounter;
    private PollingCounter? _pathSendTimeCounter;

    internal long PathExecuteCalls => Volatile.Read(ref _pathExecuteCalls);
    internal long PathEncodeCalls => Volatile.Read(ref _pathEncodeCalls);
    internal long PathSendCalls => Volatile.Read(ref _pathSendCalls);

    [NonEvent]
    internal void PathPhaseCompleted(Guid sessionId, int phase, long started)
    {
        long elapsed = Stopwatch.GetTimestamp() - started;
        switch (phase)
        {
            case 0: Interlocked.Increment(ref _pathExecuteCalls); Interlocked.Add(ref _pathExecuteTicks, elapsed); break;
            case 1: Interlocked.Increment(ref _pathEncodeCalls); Interlocked.Add(ref _pathEncodeTicks, elapsed); break;
            case 2: Interlocked.Increment(ref _pathSendCalls); Interlocked.Add(ref _pathSendTicks, elapsed); break;
        }
        if (IsEnabled(EventLevel.Verbose, Keywords.Sessions))
        {
            PathPhaseCompleted(sessionId, phase == 0 ? "Execute" : phase == 1 ? "Encode" : "Send",
                elapsed * 1000.0 / Stopwatch.Frequency);
        }
    }

    [Event(15, Level = EventLevel.Verbose, Keywords = Keywords.Sessions, Message = "Session {0} completed path phase {1} in {2} ms.")]
    private void PathPhaseCompleted(Guid sessionId, string phase, double durationMilliseconds)
        => WriteEvent(15, sessionId, phase, durationMilliseconds);

    // The longest name (database, principal) and text (a refusal's detail, a violation) a payload
    // carries. Each can quote what a peer sent, before authentication too,
    // and a frame may hold 16 MB, so a longer value is cut and marked (event-source.md rule 11:
    // bounded payloads).
    private const int maxNameLength = 256;
    private const int maxTextLength = 1024;

    private PollingCounter? _currentSessionsCounter;
    private PollingCounter? _totalSessionsCounter;
    private PollingCounter? _rejectedSessionsCounter;
    private long _currentSessions;
    private long _totalSessions;
    private long _rejectedSessions;

    private readonly DatabaseEventThrottle _rejectionThrottle = new();
    private readonly DatabaseEventThrottle _handshakeRefusalThrottle = new();
    private readonly DatabaseEventThrottle _handshakeTimeoutThrottle = new();
    private readonly DatabaseEventThrottle _protocolViolationThrottle = new();
    private readonly DatabaseEventThrottle _parseFailureThrottle = new();

    private PollingCounter? _refusedHandshakesCounter;
    private PollingCounter? _handshakeTimeoutsCounter;
    private PollingCounter? _protocolViolationsCounter;
    private PollingCounter? _statementParseFailuresCounter;
    private long _refusedHandshakes;
    private long _handshakeTimeouts;
    private long _protocolViolations;
    private long _statementParseFailures;

    internal long TotalRefusedHandshakes => Volatile.Read(ref _refusedHandshakes);
    internal long TotalHandshakeTimeouts => Volatile.Read(ref _handshakeTimeouts);
    internal long TotalProtocolViolations => Volatile.Read(ref _protocolViolations);
    internal long TotalStatementParseFailures => Volatile.Read(ref _statementParseFailures);

    private PollingCounter? _terminalDrainTimeoutsCounter;
    private long _terminalDrainTimeouts;
    private long _lastTerminalDrainWarning;
    private int _suppressedTerminalDrainWarnings;

    internal long TotalTerminalDrainTimeouts => Volatile.Read(ref _terminalDrainTimeouts);

    private GraphDatabaseEventSource()
    {
    }

    [NonEvent]
    internal void ResetThrottlesForTest()
    {
        _rejectionThrottle.ResetForTest();
        _handshakeRefusalThrottle.ResetForTest();
        _handshakeTimeoutThrottle.ResetForTest();
        _protocolViolationThrottle.ResetForTest();
        _parseFailureThrottle.ResetForTest();
    }

    /// <summary>
    /// The source's keywords: explicit bits below the reserved top 16.
    /// </summary>
    public static class Keywords
    {
        /// <summary>The per-session lifecycle detail: accepted and closed sessions.</summary>
        public const EventKeywords Sessions = (EventKeywords)0x1;
    }

    /// <summary>
    /// Why a server session ended, as <c>SessionClosed</c> reports it.
    /// </summary>
    internal static class CloseReason
    {
        /// <summary>The peer ended its stream at a frame boundary.</summary>
        public const string PeerClosed = "PeerClosed";

        /// <summary>The peer sent Terminate.</summary>
        public const string Terminated = "Terminated";

        /// <summary>The session idled past the server's idle timeout.</summary>
        public const string IdleTimeout = "IdleTimeout";

        /// <summary>The server's graceful drain closed the idle session at a frame boundary.</summary>
        public const string Shutdown = "Shutdown";

        /// <summary>The handshake did not complete within the authentication timeout.</summary>
        public const string HandshakeTimedOut = "HandshakeTimedOut";

        /// <summary>The handshake was refused with a coded error frame.</summary>
        public const string HandshakeRefused = "HandshakeRefused";

        /// <summary>A framing or message-order violation terminated the session.</summary>
        public const string ProtocolViolation = "ProtocolViolation";

        /// <summary>The session was aborted, its connection closed, or the stop arrived mid-frame.</summary>
        public const string Cancelled = "Cancelled";

        /// <summary>The connection was aborted under the session.</summary>
        public const string ConnectionAborted = "ConnectionAborted";

        /// <summary>The transport failed under the session.</summary>
        public const string TransportFailed = "TransportFailed";

        /// <summary>
        /// The session's database was closed or dropped beside it.
        /// </summary>
        public const string DatabaseClosed = "DatabaseClosed";

        /// <summary>An unexpected server error terminated the session.</summary>
        public const string Faulted = "Faulted";

        /// <summary>The pump ended without a classified outcome (an out-of-memory failure, which it does not catch).</summary>
        public const string Unknown = "Unknown";
    }

    /// <summary>
    /// Why the accept loop turned a connection away, as <c>SessionRejected</c> reports it.
    /// </summary>
    internal static class RejectReason
    {
        /// <summary>The server held its maximum of sessions.</summary>
        public const string SessionLimit = "SessionLimit";
    }

    /// <summary>The server sessions accepted and not yet completed.</summary>
    internal long CurrentServerSessions => Volatile.Read(ref _currentSessions);

    /// <summary>The server sessions accepted since the process started.</summary>
    internal long TotalServerSessions => Volatile.Read(ref _totalSessions);

    /// <summary>The connections the accept loop rejected since the process started.</summary>
    internal long TotalRejectedSessions => Volatile.Read(ref _rejectedSessions);

    /// <summary>
    /// Reads the timestamp a session's <c>SessionClosed</c> duration starts from, only while that
    /// event is enabled.
    /// </summary>
    /// <returns>A <see cref="Stopwatch"/> timestamp, or zero while the event is disabled.</returns>
    [NonEvent]
    public long SessionTimestamp()
        => IsEnabled(EventLevel.Verbose, Keywords.Sessions) ? Stopwatch.GetTimestamp() : 0;

    /// <summary>
    /// Writes that the accept loop made a connection a server session.
    /// </summary>
    /// <param name="engine">The engine the server fronts.</param>
    /// <param name="session">The accepted session.</param>
    /// <param name="activeSessions">The sessions the server holds, this one included, as the accept loop counted them.</param>
    [NonEvent]
    public void SessionAccepted(DatabaseEngine engine, DatabaseServerSession session, int activeSessions)
    {
        Interlocked.Increment(ref _currentSessions);
        Interlocked.Increment(ref _totalSessions);

        if (IsEnabled(EventLevel.Verbose, Keywords.Sessions))
        {
            SessionAccepted(engine.Name, session.Id, activeSessions);
        }
    }

    /// <summary>
    /// Writes that the accept loop turned a connection away before it became a session.
    /// </summary>
    /// <param name="engine">The engine the server fronts.</param>
    /// <param name="reason">A <see cref="RejectReason"/> value.</param>
    /// <param name="activeSessions">The sessions the server held.</param>
    /// <param name="maxSessions">The server's session limit.</param>
    [NonEvent]
    public void SessionRejected(DatabaseEngine engine, string reason, int activeSessions, int maxSessions)
        => SessionRejected(engine, reason, activeSessions, maxSessions, timestamp: null);

    [NonEvent]
    internal void SessionRejected(DatabaseEngine engine, string reason, int activeSessions, int maxSessions, long? timestamp)
    {
        Interlocked.Increment(ref _rejectedSessions);
        if (IsEnabled(EventLevel.Warning, EventKeywords.None) &&
            _rejectionThrottle.TryReport(timestamp ?? Stopwatch.GetTimestamp(), out int suppressedCount))
        {
            SessionRejected(engine.Name, reason, activeSessions, maxSessions, suppressedCount);
        }
    }

    /// <summary>
    /// Writes that the handshake refused a session with a coded error frame.
    /// </summary>
    /// <param name="session">The refused session.</param>
    /// <param name="database">The database the startup named; empty before the startup was read. Written cut to 256 characters.</param>
    /// <param name="principal">The principal the startup claimed; empty before the startup was read. Written cut to 256 characters.</param>
    /// <param name="code">The error frame's code.</param>
    /// <param name="detail">The server's reason, with the file details the error frame leaves out. Written cut to 1024 characters.</param>
    [NonEvent]
    public void HandshakeRefused(DatabaseServerSession session, string database, string principal, ProtocolErrorCode code, string detail)
        => HandshakeRefused(session, database, principal, code, detail, timestamp: null);

    [NonEvent]
    internal void HandshakeRefused(DatabaseServerSession session, string database, string principal, ProtocolErrorCode code, string detail, long? timestamp)
    {
        Interlocked.Increment(ref _refusedHandshakes);
        if (IsEnabled(EventLevel.Warning, EventKeywords.None) &&
            _handshakeRefusalThrottle.TryReport(timestamp ?? Stopwatch.GetTimestamp(), out int suppressedCount))
        {
            HandshakeRefused(session.Id, Bound(database, maxNameLength), Bound(principal, maxNameLength),
                code.ToString(), Bound(detail, maxTextLength), suppressedCount);
        }
    }

    /// <summary>
    /// Writes that a session did not complete its handshake within the authentication timeout and
    /// was dropped.
    /// </summary>
    /// <param name="session">The dropped session.</param>
    /// <param name="timeout">The server's authentication timeout.</param>
    [NonEvent]
    public void HandshakeTimedOut(DatabaseServerSession session, TimeSpan timeout)
        => HandshakeTimedOut(session, timeout, timestamp: null);

    [NonEvent]
    internal void HandshakeTimedOut(DatabaseServerSession session, TimeSpan timeout, long? timestamp)
    {
        Interlocked.Increment(ref _handshakeTimeouts);
        if (IsEnabled(EventLevel.Warning, EventKeywords.None) &&
            _handshakeTimeoutThrottle.TryReport(timestamp ?? Stopwatch.GetTimestamp(), out int suppressedCount))
        {
            HandshakeTimedOut(session.Id, timeout.TotalMilliseconds, suppressedCount);
        }
    }

    /// <summary>
    /// Writes that a server session completed and left the server.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="reason">A <see cref="CloseReason"/> value.</param>
    /// <param name="acceptedTimestamp">The session's <see cref="SessionTimestamp"/>; zero when it was accepted while the event was disabled, which writes a zero duration.</param>
    [NonEvent]
    public void SessionClosed(DatabaseServerSession session, string reason, long acceptedTimestamp)
    {
        Interlocked.Decrement(ref _currentSessions);

        if (IsEnabled(EventLevel.Verbose, Keywords.Sessions))
        {
            SessionClosed(session.Id, reason, acceptedTimestamp == 0 ? 0 : Stopwatch.GetElapsedTime(acceptedTimestamp).TotalMilliseconds);
        }
    }

    /// <summary>
    /// Writes that a framing or message-order violation terminated a session.
    /// </summary>
    /// <param name="session">The terminated session.</param>
    /// <param name="message">The violation, as the error frame states it. Written cut to 1024 characters.</param>
    [NonEvent]
    public void SessionProtocolViolation(DatabaseServerSession session, string message)
        => SessionProtocolViolation(session, message, timestamp: null);

    [NonEvent]
    internal void SessionProtocolViolation(DatabaseServerSession session, string message, long? timestamp)
    {
        Interlocked.Increment(ref _protocolViolations);
        if (IsEnabled(EventLevel.Warning, EventKeywords.None) &&
            _protocolViolationThrottle.TryReport(timestamp ?? Stopwatch.GetTimestamp(), out int suppressedCount))
        {
            SessionProtocolViolation(session.Id, Bound(message, maxTextLength), suppressedCount);
        }
    }

    /// <summary>
    /// Writes that an unexpected server error terminated a session; the peer receives an internal
    /// error frame only.
    /// </summary>
    /// <param name="session">The terminated session.</param>
    /// <param name="exception">The failure.</param>
    [NonEvent]
    public void SessionFaulted(DatabaseServerSession session, Exception exception)
    {
        if (IsEnabled(EventLevel.Error, EventKeywords.None))
        {
            SessionFaulted(session.Id, exception.GetType().FullName ?? exception.GetType().Name, exception.Message);
        }
    }

    /// <summary>
    /// Writes that a session failed to release a resource while it closed; the close continues.
    /// </summary>
    /// <param name="session">The closing session.</param>
    /// <param name="exception">The failure the close swallowed.</param>
    [NonEvent]
    public void SessionCleanupFailed(DatabaseServerSession session, Exception exception)
    {
        if (IsEnabled(EventLevel.Warning, EventKeywords.None))
        {
            SessionCleanupFailed(session.Id, exception.GetType().FullName ?? exception.GetType().Name, exception.Message);
        }
    }

    /// <summary>
    /// Writes that a stopping server aborted the sessions its drain budget did not close.
    /// </summary>
    /// <param name="engine">The engine the server fronts.</param>
    /// <param name="sessions">The sessions the server aborted.</param>
    /// <param name="drainTimeout">The server's drain budget.</param>
    [NonEvent]
    public void SessionsAborted(DatabaseEngine engine, int sessions, TimeSpan drainTimeout)
    {
        if (IsEnabled(EventLevel.Warning, EventKeywords.None))
        {
            SessionsAborted(engine.Name, sessions, drainTimeout.TotalMilliseconds);
        }
    }

    /// <summary>
    /// Writes that a reopened database starts recovering its indexes from the writers the
    /// journal's analysis found aborted.
    /// </summary>
    /// <param name="database">The database.</param>
    /// <param name="abortedWriters">The aborted writers whose index entries the recovery removes.</param>
    /// <returns>The timestamp <see cref="IndexRecoveryStop"/> measures from, or zero while the event is disabled.</returns>
    [NonEvent]
    public long IndexRecoveryStart(DatabaseName database, int abortedWriters)
    {
        if (!IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            return 0;
        }

        IndexRecoveryStart(database.ToString(), abortedWriters);
        return Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Writes that a reopened database's index recovery ended, whether it recovered the indexes or
    /// threw (the root's failed open reports the failure), so the activity its start opened always
    /// closes; written only for a recovery whose start was written.
    /// </summary>
    /// <param name="database">The database.</param>
    /// <param name="succeeded">False when the recovery threw: the stop is written with <c>Error</c>.</param>
    /// <param name="startTimestamp">The timestamp <see cref="IndexRecoveryStart(DatabaseName, int)"/> returned.</param>
    [NonEvent]
    public void IndexRecoveryStop(DatabaseName database, bool succeeded, long startTimestamp)
    {
        if (startTimestamp != 0 && IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            IndexRecoveryStop(database.ToString(), succeeded ? "Success" : "Error", Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
        }
    }

    /// <summary>
    /// Writes that a statement received over the wire failed to parse or validate into its request,
    /// before the root session saw it.
    /// </summary>
    /// <param name="session">The server session that received the statement.</param>
    /// <param name="database">The session's database.</param>
    /// <param name="exception">
    /// The parse or validation failure; it propagates unchanged. Written by its first Error
    /// diagnostic's code (otherwise its first diagnostic; empty when absent) and its type only.
    /// A parse error quotes the token it stopped at, so its message is never written.
    /// </param>
    [NonEvent]
    public void StatementParseFailed(DatabaseServerSession session, DatabaseName database, Exception exception)
        => StatementParseFailed(session, database, exception, timestamp: null);

    [NonEvent]
    internal void StatementParseFailed(DatabaseServerSession session, DatabaseName database, Exception exception, long? timestamp)
    {
        Interlocked.Increment(ref _statementParseFailures);
        if (IsEnabled(EventLevel.Error, EventKeywords.None) &&
            _parseFailureThrottle.TryReport(timestamp ?? Stopwatch.GetTimestamp(), out int suppressedCount))
        {
            StatementParseFailed(
                session.Id,
                database.ToString(),
                FailureCode(exception),
                exception.GetType().FullName ?? exception.GetType().Name,
                suppressedCount);
        }
    }

    [NonEvent]
    private static string FailureCode(Exception exception)
    {
        if (exception is not DatabaseException failure || failure.Diagnostics.Count == 0) { return string.Empty; }
        foreach (var diagnostic in failure.Diagnostics)
        {
            if (diagnostic.Severity == Types.DiagnosticSeverity.Error) { return diagnostic.Code ?? string.Empty; }
        }
        return failure.Diagnostics[0].Code ?? string.Empty;
    }

    [NonEvent]
    internal void IndexBuildBegan(global::Assimalign.Cohesion.Database.Storage.Storage storage, ulong objectId)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        { IndexBuildBegan(storage.Name.ToString(), unchecked((long)objectId)); }
    }

    [Event(16, Level = EventLevel.Informational, Message = "Database '{0}' started building index object {1}.")]
    private void IndexBuildBegan(string database, long objectId) => WriteEvent(16, database, objectId);

    [NonEvent]
    internal void IndexBuildEnded(global::Assimalign.Cohesion.Database.Storage.Storage storage, ulong objectId, bool succeeded)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        { IndexBuildEnded(storage.Name.ToString(), unchecked((long)objectId), succeeded); }
    }

    [Event(17, Level = EventLevel.Informational, Message = "Database '{0}' stopped building index object {1}; succeeded: {2}.")]
    private void IndexBuildEnded(string database, long objectId, bool succeeded) => WriteEvent(17, database, objectId, succeeded);

    [NonEvent]
    internal void PagesReclaimed(global::Assimalign.Cohesion.Database.Storage.Storage storage, ulong objectId, int pages)
    {
        if (pages != 0 && IsEnabled(EventLevel.Informational, EventKeywords.None))
        { PagesReclaimed(storage.Name.ToString(), unchecked((long)objectId), pages); }
    }

    [Event(18, Level = EventLevel.Informational, Message = "Database '{0}' reclaimed {2} pages of object {1}.")]
    private void PagesReclaimed(string database, long objectId, int pages) => WriteEvent(18, database, objectId, pages);

    [NonEvent]
    internal void IndexReclamationStarted(global::Assimalign.Cohesion.Database.Storage.Storage storage, ulong objectId)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            IndexReclamationStarted(storage.Name.ToString(), unchecked((long)objectId));
        }
    }

    [Event(22, Level = EventLevel.Informational, Message = "Database '{0}' started reclaiming index object {1}.")]
    private void IndexReclamationStarted(string database, long objectId)
        => WriteEvent(22, database, objectId);

    [NonEvent]
    internal void IndexReclamationCompleted(global::Assimalign.Cohesion.Database.Storage.Storage storage, ulong objectId, long pages)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            IndexReclamationCompleted(storage.Name.ToString(), unchecked((long)objectId), pages);
        }
    }

    [Event(23, Level = EventLevel.Informational, Message = "Database '{0}' reclaimed index object {1}: {2} pages in this process.")]
    private void IndexReclamationCompleted(string database, long objectId, long pages)
        => WriteEvent(23, database, objectId, pages);

    [NonEvent]
    internal void IndexReclamationFailed(global::Assimalign.Cohesion.Database.Storage.Storage storage, ulong objectId, Exception error)
    {
        if (IsEnabled(EventLevel.Warning, EventKeywords.None))
        {
            IndexReclamationFailed(storage.Name.ToString(), unchecked((long)objectId),
                error.GetType().FullName ?? error.GetType().Name, error.Message);
        }
    }

    [Event(24, Level = EventLevel.Warning, Message = "Database '{0}' could not reclaim index object {1}. {2}: {3}")]
    private void IndexReclamationFailed(string database, long objectId, string exceptionType, string exceptionMessage)
        => WriteEvent(24, database, objectId, exceptionType, exceptionMessage);

    [Event(1, Level = EventLevel.Verbose, Keywords = Keywords.Sessions, Message = "The server of engine {0} accepted session {1}; {2} session(s) active.")]
    private void SessionAccepted(string engineName, Guid sessionId, int activeSessions)
        => WriteEvent(1, engineName, sessionId, activeSessions);

    [Event(2, Level = EventLevel.Warning, Message = "The server of engine {0} rejected a connection ({1}): {2} of {3} session(s) active; {4} repeat(s) suppressed.")]
    private void SessionRejected(string engineName, string reason, int activeSessions, int maxSessions, int suppressedCount)
        => WriteEvent(2, engineName, reason, activeSessions, maxSessions, suppressedCount);

    [Event(3, Level = EventLevel.Warning, Message = "Session {0} was refused at its handshake for database '{1}' and principal '{2}' with {3}: {4}; {5} repeat(s) suppressed.")]
    private void HandshakeRefused(Guid sessionId, string database, string principal, string code, string detail, int suppressedCount)
        => WriteEvent(3, sessionId, database, principal, code, detail, suppressedCount);

    [Event(4, Level = EventLevel.Warning, Message = "Session {0} did not complete its handshake within {1} ms and was dropped; {2} repeat(s) suppressed.")]
    private void HandshakeTimedOut(Guid sessionId, double timeoutMilliseconds, int suppressedCount)
        => WriteEvent(4, sessionId, timeoutMilliseconds, suppressedCount);

    [Event(5, Level = EventLevel.Verbose, Keywords = Keywords.Sessions, Message = "Session {0} closed ({1}) after {2} ms.")]
    private void SessionClosed(Guid sessionId, string reason, double durationMilliseconds)
        => WriteEvent(5, sessionId, reason, durationMilliseconds);

    [Event(6, Level = EventLevel.Warning, Message = "Session {0} violated the protocol and was terminated: {1}; {2} repeat(s) suppressed.")]
    private void SessionProtocolViolation(Guid sessionId, string exceptionMessage, int suppressedCount)
        => WriteEvent(6, sessionId, exceptionMessage, suppressedCount);

    [Event(7, Level = EventLevel.Error, Message = "Session {0} was terminated by an unexpected server error: {1}: {2}")]
    private void SessionFaulted(Guid sessionId, string exceptionType, string exceptionMessage)
        => WriteEvent(7, sessionId, exceptionType, exceptionMessage);

    [Event(8, Level = EventLevel.Warning, Message = "Session {0} failed to release a resource while closing: {1}: {2}")]
    private void SessionCleanupFailed(Guid sessionId, string exceptionType, string exceptionMessage)
        => WriteEvent(8, sessionId, exceptionType, exceptionMessage);

    [Event(9, Level = EventLevel.Warning, Message = "The server of engine {0} aborted {1} session(s) its {2} ms drain did not close.")]
    private void SessionsAborted(string engineName, int sessions, double drainTimeoutMilliseconds)
        => WriteEvent(9, engineName, sessions, drainTimeoutMilliseconds);

    [Event(10, Level = EventLevel.Informational, Message = "Database '{0}' started recovering its indexes from {1} aborted writer(s).")]
    private void IndexRecoveryStart(string database, int abortedWriters)
        => WriteEvent(10, database, abortedWriters);

    [Event(11, Level = EventLevel.Informational, Message = "Database '{0}' ended its index recovery {1} after {2} ms.")]
    private void IndexRecoveryStop(string database, string status, double durationMilliseconds)
        => WriteEvent(11, database, status, durationMilliseconds);

    [Event(12, Level = EventLevel.Error, Message = "A statement session {0} received for database '{1}' failed to parse: code '{2}', exception '{3}'; {4} repeat(s) suppressed.")]
    private void StatementParseFailed(Guid sessionId, string database, string code, string exceptionType, int suppressedCount)
        => WriteEvent(12, sessionId, database, code, exceptionType, suppressedCount);

    [NonEvent]
    public void StatementCleanupFailed(DatabaseName database, Exception exception)
    {
        if (IsEnabled(EventLevel.Warning, EventKeywords.None))
        {
            StatementCleanupFailed(database.ToString(), exception.GetType().FullName ?? exception.GetType().Name);
        }
    }

    [Event(13, Level = EventLevel.Warning, Message = "Database '{0}' committed a statement whose snapshot cleanup failed: {1}.")]
    private void StatementCleanupFailed(string database, string exceptionType)
        => WriteEvent(13, database, exceptionType);

    [NonEvent]
    public void TerminalDrainTimedOut(DatabaseServerSession session, TimeSpan drainTimeout)
    {
        Interlocked.Increment(ref _terminalDrainTimeouts);
        if (!IsEnabled(EventLevel.Warning, EventKeywords.None)) { return; }

        long now = Stopwatch.GetTimestamp();
        long last = Volatile.Read(ref _lastTerminalDrainWarning);
        if ((last != 0 && now - last < Stopwatch.Frequency)
            || Interlocked.CompareExchange(ref _lastTerminalDrainWarning, now, last) != last)
        {
            Interlocked.Increment(ref _suppressedTerminalDrainWarnings);
            return;
        }

        TerminalDrainTimedOut(session.Id, drainTimeout.TotalMilliseconds,
            Interlocked.Exchange(ref _suppressedTerminalDrainWarnings, 0));
    }

    [Event(14, Level = EventLevel.Warning, Message = "Session {0} exceeded its {1} ms terminal drain deadline; aborting transport ({2} warnings suppressed).")]
    private void TerminalDrainTimedOut(Guid sessionId, double drainTimeoutMilliseconds, int suppressedCount)
        => WriteEvent(14, sessionId, drainTimeoutMilliseconds, suppressedCount);

    /// <inheritdoc />
    protected override void OnEventCommand(EventCommandEventArgs command)
    {
        if (command.Command != EventCommand.Enable)
        {
            return;
        }

        // Created on the first enable command and kept for the source's lifetime. The backing
        // fields are maintained whether or not anyone listens, so a tool that attaches late still
        // reads exact values.
        _pathExecuteCounter ??= new PollingCounter("path-execute-calls", this, () => PathExecuteCalls)
        { DisplayName = "Path Execute Calls" };
        _pathEncodeCounter ??= new PollingCounter("path-encode-calls", this, () => PathEncodeCalls)
        { DisplayName = "Path Encode Calls" };
        _pathSendCounter ??= new PollingCounter("path-send-calls", this, () => PathSendCalls)
        { DisplayName = "Path Send Calls" };
        _pathExecuteTimeCounter ??= new PollingCounter("path-execute-milliseconds", this,
            () => Volatile.Read(ref _pathExecuteTicks) * 1000.0 / Stopwatch.Frequency)
        { DisplayName = "Path Execute Milliseconds" };
        _pathEncodeTimeCounter ??= new PollingCounter("path-encode-milliseconds", this,
            () => Volatile.Read(ref _pathEncodeTicks) * 1000.0 / Stopwatch.Frequency)
        { DisplayName = "Path Encode Milliseconds" };
        _pathSendTimeCounter ??= new PollingCounter("path-send-milliseconds", this,
            () => Volatile.Read(ref _pathSendTicks) * 1000.0 / Stopwatch.Frequency)
        { DisplayName = "Path Send Milliseconds" };
        _refusedHandshakesCounter ??= new PollingCounter("total-refused-handshakes", this, () => TotalRefusedHandshakes)
        {
            DisplayName = "Total Refused Handshakes",
        };
        _handshakeTimeoutsCounter ??= new PollingCounter("total-handshake-timeouts", this, () => TotalHandshakeTimeouts)
        {
            DisplayName = "Total Handshake Timeouts",
        };
        _protocolViolationsCounter ??= new PollingCounter("total-protocol-violations", this, () => TotalProtocolViolations)
        {
            DisplayName = "Total Protocol Violations",
        };
        _statementParseFailuresCounter ??= new PollingCounter("total-statement-parse-failures", this, () => TotalStatementParseFailures)
        {
            DisplayName = "Total Statement Parse Failures",
        };
        _terminalDrainTimeoutsCounter ??= new PollingCounter("total-terminal-drain-timeouts", this, () => Volatile.Read(ref _terminalDrainTimeouts))
        {
            DisplayName = "Total Terminal Drain Timeouts",
        };
        _currentSessionsCounter ??= new PollingCounter("current-server-sessions", this, () => Volatile.Read(ref _currentSessions))
        {
            DisplayName = "Current Server Sessions",
        };
        _totalSessionsCounter ??= new PollingCounter("total-server-sessions", this, () => Volatile.Read(ref _totalSessions))
        {
            DisplayName = "Total Server Sessions",
        };
        _rejectedSessionsCounter ??= new PollingCounter("total-rejected-sessions", this, () => Volatile.Read(ref _rejectedSessions))
        {
            DisplayName = "Total Rejected Sessions",
        };
    }

    // Cuts a peer-supplied string to its payload bound and marks the cut; never splits a surrogate
    // pair. Called only inside an IsEnabled check.
    private static string Bound(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        int length = char.IsHighSurrogate(value[maxLength - 1]) ? maxLength - 1 : maxLength;
        return string.Concat(value.AsSpan(0, length), "...");
    }
}
