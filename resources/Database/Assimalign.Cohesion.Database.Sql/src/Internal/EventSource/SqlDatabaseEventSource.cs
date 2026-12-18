using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Threading;

using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The SQL model's diagnostics: its wire server's accept loop and the lifecycle of each server
/// session (accepted, rejected, refused at the handshake, timed out, closed, terminated by a
/// protocol violation or an unexpected fault, aborted at shutdown), and the server-session counters.
/// </summary>
/// <remarks>
/// <para>
/// Internal by the repository's EventSource convention (<c>.claude/rules/event-source.md</c>). Tools
/// enable it by its assembly name, <c>Assimalign.Cohesion.Database.Sql</c>; applications forward it
/// into their logging with <c>Assimalign.Cohesion.Logging.EventSource</c>. The Key-value, Graph and
/// Blob servers write events 1-9 with the same ids, names and payloads from their own sources
/// (database event-sources plan, D2), so one provider list and one log query cover all four.
/// </para>
/// <para>
/// Provisioning uses ids 13-15 and 17-20. Statement execution detail and
/// extension registration use ids 10-12 and 16. A statement's own outcome is the root source's
/// (<c>Assimalign.Cohesion.Database</c>), so the server does not repeat it. Every write sits
/// behind <see cref="EventSource.IsEnabled(EventLevel, EventKeywords)"/>, and every argument that
/// allocates is computed inside that check. The counters' backing fields are maintained whether or
/// not anyone listens, including failures whose reports are suppressed.
/// </para>
/// </remarks>
[EventSource(Name = "Assimalign.Cohesion.Database.Sql")]
internal sealed class SqlDatabaseEventSource : EventSource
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

    [Event(30, Level = EventLevel.Warning, Message = "Engine root directory '{0}' permissions tightened from {1} to {2}.")]
    private void EngineRootPermissionsTightened(string path, string oldMode, string newMode)
        => WriteEvent(30, path, oldMode, newMode);

    public static readonly SqlDatabaseEventSource Log = new();

    // The longest name (database, principal) and text (a refusal's detail, a violation) a payload
    // carries. Each can quote what a peer sent, before authentication too, and a frame may hold
    // 16 MB, so a longer value is cut and marked (event-source.md rule 11: bounded payloads).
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
    private readonly DatabaseEventThrottle _complexityRefusalThrottle = new();

    private PollingCounter? _refusedHandshakesCounter;
    private PollingCounter? _handshakeTimeoutsCounter;
    private PollingCounter? _protocolViolationsCounter;
    private PollingCounter? _statementComplexityRefusalsCounter;
    private long _refusedHandshakes;
    private long _handshakeTimeouts;
    private long _protocolViolations;
    private long _statementComplexityRefusals;

    internal long TotalRefusedHandshakes => Volatile.Read(ref _refusedHandshakes);
    internal long TotalHandshakeTimeouts => Volatile.Read(ref _handshakeTimeouts);
    internal long TotalProtocolViolations => Volatile.Read(ref _protocolViolations);
    internal long TotalStatementComplexityRefusals => Volatile.Read(ref _statementComplexityRefusals);

    private PollingCounter? _terminalDrainTimeoutsCounter;
    private long _terminalDrainTimeouts;
    private long _lastTerminalDrainWarning;
    private int _suppressedTerminalDrainWarnings;

    internal long TotalTerminalDrainTimeouts => Volatile.Read(ref _terminalDrainTimeouts);

    private SqlDatabaseEventSource()
    {
    }

    [NonEvent]
    internal void ResetThrottlesForTest()
    {
        _rejectionThrottle.ResetForTest();
        _handshakeRefusalThrottle.ResetForTest();
        _handshakeTimeoutThrottle.ResetForTest();
        _protocolViolationThrottle.ResetForTest();
        _complexityRefusalThrottle.ResetForTest();
    }

    /// <summary>
    /// The source's keywords: explicit bits below the reserved top 16.
    /// </summary>
    public static class Keywords
    {
        /// <summary>The per-session lifecycle detail: accepted and closed sessions.</summary>
        public const EventKeywords Sessions = (EventKeywords)0x1;

        /// <summary>Per-statement access paths and catalog self-commits.</summary>
        public const EventKeywords Statements = (EventKeywords)0x2;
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
    /// <param name="detail">The error frame's message. Written cut to 1024 characters.</param>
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

    [NonEvent]
    public void StatementPlanned(DatabaseName database, SqlStatementMetrics metrics)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Statements))
        {
            StatementPlanned(database.ToString(), Bound(metrics.AccessPath, maxNameLength), metrics.RecordsExamined);
        }
    }

    [NonEvent]
    public void StatementTooComplex(DatabaseName database, int depth)
        => StatementTooComplex(database, depth, timestamp: null);

    [NonEvent]
    internal void StatementTooComplex(DatabaseName database, int depth, long? timestamp)
    {
        Interlocked.Increment(ref _statementComplexityRefusals);
        if (IsEnabled(EventLevel.Warning, EventKeywords.None) &&
            _complexityRefusalThrottle.TryReport(timestamp ?? Stopwatch.GetTimestamp(), out int suppressedCount))
        {
            StatementTooComplex(database.ToString(), depth, suppressedCount);
        }
    }

    [NonEvent]
    public void DdlSelfCommitted(DatabaseName database, SqlQueryCommandType commandType)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Statements))
        {
            DdlSelfCommitted(database.ToString(), commandType.ToString());
        }
    }

    [NonEvent]
    public void ExtensionRegistered(SqlFunction function)
    {
        if (IsEnabled(EventLevel.Verbose, EventKeywords.None))
        {
            ExtensionRegistered(function.Kind.ToString(), Bound(function.Name, maxNameLength));
        }
    }

    [NonEvent]
    public void ExtensionRegistered(SqlType type)
    {
        if (IsEnabled(EventLevel.Verbose, EventKeywords.None))
        {
            ExtensionRegistered("Type", Bound(type.Name, maxNameLength));
        }
    }

    [NonEvent]
    public void ExtensionRegistered(SqlCast cast)
    {
        if (IsEnabled(EventLevel.Verbose, EventKeywords.None))
        {
            ExtensionRegistered("Cast", Bound(cast.Source.Name, maxNameLength) + " -> " + Bound(cast.Target.Name, maxNameLength));
        }
    }

    [NonEvent]
    public long ProvisioningStart(SqlDatabase database, SqlCompiledSchema schema, string mode)
    {
        if (!IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            return 0;
        }
        ProvisioningStart(database.Engine.Name, database.Name.ToString(), Bound(schema.Name, maxNameLength), schema.Hash, mode, -1);
        return Stopwatch.GetTimestamp();
    }

    [NonEvent]
    public void ProvisioningStop(SqlDatabase database, SqlProvisioningTrace trace)
    {
        if (trace.Started != 0 && IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ProvisioningStop(database.Engine.Name, database.Name.ToString(), Bound(trace.Schema.Name, maxNameLength), trace.Schema.Hash,
                trace.StepCount, trace.Outcome, Stopwatch.GetElapsedTime(trace.Started).TotalMilliseconds);
        }
    }

    [NonEvent]
    public void ProvisioningFailed(SqlDatabase database, SqlProvisioningTrace trace)
    {
        if (trace.Failure is { } failure && IsEnabled(EventLevel.Error, EventKeywords.None))
        {
            ProvisioningFailed(database.Engine.Name, database.Name.ToString(), Bound(trace.Schema.Name, maxNameLength),
                trace.Position, trace.Kind, trace.Code, failure.GetBaseException().GetType().FullName ?? failure.GetBaseException().GetType().Name);
        }
    }

    [NonEvent]
    public long DeferredStepBound(SqlDatabase database, SqlProvisioningTrace trace)
    {
        if (!IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            return 0;
        }
        DeferredStepBound(database.Engine.Name, database.Name.ToString(), Bound(trace.Table, maxNameLength), Bound(trace.ObjectName, maxNameLength),
            trace.Kind, trace.Position, trace.StepCount, trace.RowsProcessed, trace.TotalRows);
        return Stopwatch.GetTimestamp();
    }

    [NonEvent]
    public void DeferredStepProgress(SqlDatabase database, SqlProvisioningTrace trace)
    {
        if (IsEnabled(EventLevel.Verbose, EventKeywords.None))
        {
            DeferredStepProgress(database.Engine.Name, database.Name.ToString(), Bound(trace.Table, maxNameLength), Bound(trace.ObjectName, maxNameLength),
                trace.Kind, trace.Position, trace.StepCount, trace.RowsProcessed, trace.TotalRows);
        }
    }

    [NonEvent]
    public void DeferredStepCompleted(SqlDatabase database, SqlProvisioningTrace trace)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            DeferredStepCompleted(database.Engine.Name, database.Name.ToString(), Bound(trace.Table, maxNameLength), Bound(trace.ObjectName, maxNameLength),
                trace.Kind, trace.Position, trace.StepCount, trace.RowsProcessed, trace.TotalRows, trace.Outcome,
                trace.Started == 0 ? 0 : Stopwatch.GetElapsedTime(trace.Started).TotalMilliseconds);
        }
    }

    [NonEvent]
    public void DeferredStepFailed(SqlDatabase database, SqlProvisioningTrace trace, Exception failure)
    {
        if (IsEnabled(EventLevel.Error, EventKeywords.None))
        {
            DeferredStepFailed(database.Engine.Name, database.Name.ToString(), Bound(trace.Table, maxNameLength), Bound(trace.ObjectName, maxNameLength),
                trace.Kind, trace.Position, trace.StepCount, trace.RowsProcessed, trace.TotalRows,
                database.Provisioning?.FailureCode ?? SqlProvisioningCodes.JointFailed, failure.GetBaseException().GetType().FullName ?? failure.GetBaseException().GetType().Name);
        }
    }

    /// <summary>Reports a completed declared script without logging its SQL body.</summary>
    /// <param name="database">The provisioned database.</param>
    /// <param name="name">The stable script name.</param>
    /// <param name="hash">The body SHA-256.</param>
    [NonEvent]
    public void ScriptApplied(SqlDatabase database, string name, string hash)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ScriptApplied(database.Engine.Name, database.Name.ToString(), Bound(name, maxNameLength), hash);
        }
    }

    [Event(21, Level = EventLevel.Informational, Message = "Applied declared script {0}/{1}/{2} ({3}).")]
    private void ScriptApplied(string engineName, string database, string script, string hash)
        => WriteEvent(21, engineName, database, script, hash);

    [NonEvent]
    internal void TableReclamationStarted(SqlDatabase database, ulong objectId)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            TableReclamationStarted(database.Engine.Name, database.Name.ToString(), objectId);
        }
    }

    [Event(22, Level = EventLevel.Informational, Message = "Reclaiming dropped owner {2} in {0}/{1}.")]
    private void TableReclamationStarted(string engineName, string database, ulong objectId)
        => WriteEvent(22, engineName, database, objectId);

    [NonEvent]
    internal void TableReclamationCompleted(SqlDatabase database, ulong objectId, long pages)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            TableReclamationCompleted(database.Engine.Name, database.Name.ToString(), objectId, pages);
        }
    }

    [Event(23, Level = EventLevel.Informational, Message = "Reclaimed dropped owner {2} in {0}/{1}: {3} pages in this process.")]
    private void TableReclamationCompleted(string engineName, string database, ulong objectId, long pages)
        => WriteEvent(23, engineName, database, objectId, pages);

    [NonEvent]
    internal void TableReclamationYielded(SqlDatabase database, ulong objectId)
    {
        if (IsEnabled(EventLevel.Verbose, EventKeywords.None))
        { TableReclamationYielded(database.Engine.Name, database.Name.ToString(), objectId); }
    }

    [Event(26, Level = EventLevel.Verbose, Message = "Reclamation of owner {2} in {0}/{1} yielded to a checkpoint.")]
    private void TableReclamationYielded(string engineName, string database, ulong objectId)
        => WriteEvent(26, engineName, database, objectId);

    [NonEvent]
    internal void IndexBuildBegan(string engineName, global::Assimalign.Cohesion.Database.Storage.Storage storage, ulong objectId)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        { IndexBuildBegan(engineName, storage.Name.ToString(), unchecked((long)objectId)); }
    }

    [Event(27, Level = EventLevel.Informational, Message = "Database '{0}/{1}' started building index object {2}.")]
    private void IndexBuildBegan(string engineName, string database, long objectId) => WriteEvent(27, engineName, database, objectId);

    [NonEvent]
    internal void IndexBuildEnded(string engineName, global::Assimalign.Cohesion.Database.Storage.Storage storage, ulong objectId, bool succeeded)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        { IndexBuildEnded(engineName, storage.Name.ToString(), unchecked((long)objectId), succeeded); }
    }

    [Event(28, Level = EventLevel.Informational, Message = "Database '{0}/{1}' stopped building index object {2}; succeeded: {3}.")]
    private void IndexBuildEnded(string engineName, string database, long objectId, bool succeeded) => WriteEvent(28, engineName, database, objectId, succeeded);

    [NonEvent]
    internal void PagesReclaimed(string engineName, global::Assimalign.Cohesion.Database.Storage.Storage storage, ulong objectId, int pages)
    {
        if (pages != 0 && IsEnabled(EventLevel.Informational, EventKeywords.None))
        { PagesReclaimed(engineName, storage.Name.ToString(), unchecked((long)objectId), pages); }
    }

    [Event(29, Level = EventLevel.Informational, Message = "Database '{0}/{1}' reclaimed {3} pages of object {2}.")]
    private void PagesReclaimed(string engineName, string database, long objectId, int pages) => WriteEvent(29, engineName, database, objectId, pages);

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

    [Event(10, Level = EventLevel.Verbose, Keywords = Keywords.Statements, Message = "Database '{0}' executed access path '{1}', examining {2} record(s).")]
    private void StatementPlanned(string database, string accessPath, long recordsExamined)
        => WriteEvent(10, database, accessPath, recordsExamined);

    [Event(11, Level = EventLevel.Warning, Message = "Database '{0}' refused a statement too complex to execute (depth {1}; -1 means unknown); {2} repeat(s) suppressed.")]
    private void StatementTooComplex(string database, int depth, int suppressedCount)
        => WriteEvent(11, database, depth, suppressedCount);

    [Event(12, Level = EventLevel.Verbose, Keywords = Keywords.Statements, Message = "Database '{0}' self-committed catalog changes for {1}.")]
    private void DdlSelfCommitted(string database, string commandType)
        => WriteEvent(12, database, commandType);

    [Event(13, Level = EventLevel.Informational, Message = "Provisioning {0}/{1} schema {2} ({3}), mode {4}, steps {5} (-1 before planning).")]
    private void ProvisioningStart(string engineName, string database, string schema, string schemaHash, string mode, int stepCount)
        => WriteEvent(13, engineName, database, schema, schemaHash, mode, stepCount);

    [Event(14, Level = EventLevel.Informational, Message = "Provisioned {0}/{1} schema {2} ({3}): {4} steps, {5}, {6} ms.")]
    private void ProvisioningStop(string engineName, string database, string schema, string schemaHash, int stepCount, string outcome, double durationMilliseconds)
        => WriteEvent(14, engineName, database, schema, schemaHash, stepCount, outcome, durationMilliseconds);

    [Event(15, Level = EventLevel.Error, Message = "Provisioning {0}/{1} schema {2} failed at step {3} ({4}): {5}, {6}.")]
    private void ProvisioningFailed(string engineName, string database, string schema, int position, string kind, string code, string exceptionType)
        => WriteEvent(15, engineName, database, schema, position, kind, code, exceptionType);

    [Event(16, Level = EventLevel.Verbose, Message = "Registered SQL extension {0} '{1}'.")]
    private void ExtensionRegistered(string kind, string name)
        => WriteEvent(16, kind, name);

    [Event(17, Level = EventLevel.Informational, Message = "DeferredStepBound {0}/{1}, {2}.{3}, {4} step {5} of {6}, {7} of {8} rows.")]
    private void DeferredStepBound(string engineName, string database, string table, string objectName, string kind, int position, int stepCount, long rowsProcessed, long totalRows)
        => WriteEvent(17, engineName, database, table, objectName, kind, position, stepCount, rowsProcessed, totalRows);

    [Event(18, Level = EventLevel.Verbose, Message = "DeferredStepProgress {0}/{1}, {2}.{3}, {4} step {5} of {6}, {7} of {8} rows.")]
    private void DeferredStepProgress(string engineName, string database, string table, string objectName, string kind, int position, int stepCount, long rowsProcessed, long totalRows)
        => WriteEvent(18, engineName, database, table, objectName, kind, position, stepCount, rowsProcessed, totalRows);

    [Event(19, Level = EventLevel.Informational, Message = "DeferredStepCompleted {0}/{1}, {2}.{3}, {4} step {5} of {6}, {7} of {8} rows.")]
    private void DeferredStepCompleted(string engineName, string database, string table, string objectName, string kind, int position, int stepCount, long rowsProcessed, long totalRows, string outcome, double durationMilliseconds)
        => WriteEvent(19, engineName, database, table, objectName, kind, position, stepCount, rowsProcessed, totalRows, outcome, durationMilliseconds);

    [Event(20, Level = EventLevel.Error, Message = "DeferredStepFailed {0}/{1}, {2}.{3}, {4} step {5} of {6}, {7} of {8} rows.")]
    private void DeferredStepFailed(string engineName, string database, string table, string objectName, string kind, int position, int stepCount, long rowsProcessed, long totalRows, string code, string exceptionType)
        => WriteEvent(20, engineName, database, table, objectName, kind, position, stepCount, rowsProcessed, totalRows, code, exceptionType);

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

    [Event(25, Level = EventLevel.Warning, Message = "Session {0} exceeded its {1} ms terminal drain deadline; aborting transport ({2} warnings suppressed).")]
    private void TerminalDrainTimedOut(Guid sessionId, double drainTimeoutMilliseconds, int suppressedCount)
        => WriteEvent(25, sessionId, drainTimeoutMilliseconds, suppressedCount);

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
        _statementComplexityRefusalsCounter ??= new PollingCounter("total-statement-complexity-refusals", this, () => TotalStatementComplexityRefusals)
        {
            DisplayName = "Total Statement Complexity Refusals",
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
    /// <summary>Records cleanup that failed after a statement fault without replacing its cause.</summary>
    /// <param name="transaction">The transaction whose statement failed.</param>
    /// <param name="exception">The secondary cleanup failure.</param>
    [NonEvent]
    public void TransactionCleanupFailed(DatabaseTransaction transaction, Exception exception)
    {
        if (IsEnabled(EventLevel.Warning, EventKeywords.None))
        {
            TransactionCleanupFailed(transaction.Id.ToString(), exception.GetType().FullName ?? exception.GetType().Name,
                Bound(exception.Message, maxTextLength));
        }
    }

    [Event(24, Level = EventLevel.Warning, Message = "Transaction {0} failed to release a resource after a statement failure: {1}: {2}")]
    private void TransactionCleanupFailed(string transactionId, string exceptionType, string exceptionMessage)
        => WriteEvent(24, transactionId, exceptionType, exceptionMessage);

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
