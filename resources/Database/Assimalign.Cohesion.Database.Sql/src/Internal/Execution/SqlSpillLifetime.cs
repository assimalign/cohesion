using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Registries are allocated only after a spill; ordinary session/engine layouts stay unchanged.
[System.Diagnostics.DebuggerDisplay("SQL spill ownership")]
[System.Diagnostics.DebuggerTypeProxy(typeof(SqlSpillLifetime.DebugView))]
internal sealed class SqlSpillLifetime
{
    private static ConditionalWeakTable<SqlDatabaseSession, SqlSpillLifetime>? _sessions;
    private static ConditionalWeakTable<SqlDatabaseEngine, SqlSpillLifetime>? _engines;
    private readonly HashSet<SqlSpilledResultSet> _results = [];
    private Dictionary<StorageTempStatement, int>? _statements;
    private bool _closed;
    internal const int MaximumResultsPerSession = 8;
    internal static void CheckCapacity(SqlDatabaseSession owner)
    {
        if (_sessions?.TryGetValue(owner, out var session) == true)
        { lock (session._results) { session.CheckCapacity(); } }
    }
    private void CheckCapacity()
    {
        int count = 0;
        foreach (var result in _results) { if (!result.IsInternalResult) { count++; } }
        if (count < MaximumResultsPerSession) { return; }
        throw SqlExecutionException.UndisposedResults(MaximumResultsPerSession);
    }

    internal static void Attach(SqlDatabaseSession owner, SqlSpilledResultSet result)
    {
        LazyInitializer.EnsureInitialized(ref _sessions).GetValue(owner, _ => new()).Add(result, session: true);
        try { LazyInitializer.EnsureInitialized(ref _engines).GetValue(owner.Database.Engine, _ => new()).Add(result); result.CheckOwner(); }
        catch { Detach(owner, result); throw; }
    }
    private void Add(SqlSpilledResultSet result, bool session = false)
    {
        lock (_results) { ObjectDisposedException.ThrowIf(_closed, this); if (session && !result.IsInternalResult) { CheckCapacity(); } _results.Add(result); }
    }
    internal static void Detach(SqlDatabaseSession owner, SqlSpilledResultSet result)
    {
        if (_sessions?.TryGetValue(owner, out var session) == true) { lock (session._results) { session._results.Remove(result); } }
        if (_engines?.TryGetValue(owner.Database.Engine, out var engine) == true) { lock (engine._results) { engine._results.Remove(result); } }
    }

    // Partition stages can nest on the same statement quota. The storage engine
    // already owns every statement; its SQL session also closes active stage files.
    internal static SqlSpillLifetime AttachStatement(SqlDatabaseSession owner, StorageTempStatement statement)
    {
        var session = LazyInitializer.EnsureInitialized(ref _sessions).GetValue(owner, static _ => new());
        lock (session._results)
        {
            // Close can precede the first registry allocation. The session marks its
            // state closed before taking this registry lock.
            ObjectDisposedException.ThrowIf(session._closed || owner.State == SessionState.Closed, owner);
            var statements = session._statements ??= [];
            statements[statement] = checked(statements.GetValueOrDefault(statement) + 1);
        }
        return session;
    }

    internal void DetachStatement(StorageTempStatement statement)
    {
        lock (_results)
        {
            if (_statements is null || !_statements.TryGetValue(statement, out int count)) { return; }
            if (count == 1) { _statements.Remove(statement); }
            else { _statements[statement] = count - 1; }
        }
    }

    internal static void Close(SqlDatabaseSession owner) { if (_sessions?.TryGetValue(owner, out var value) == true) { value.Close(); } }
    internal static void Close(SqlDatabaseEngine owner) { if (_engines?.TryGetValue(owner, out var value) == true) { value.Close(); } }
    private void Close()
    {
        SqlSpilledResultSet[] results;
        Dictionary<StorageTempStatement, int>? statements;
        // Registry locks never enter results or storage. Result gate -> run -> probe -> space;
        // disposal snapshots here and releases the registry before entering any result gate.
        lock (_results)
        {
            _closed = true;
            results = [.. _results];
            _results.Clear();
            statements = _statements;
            _statements = null;
        }
        List<Exception>? failures = null;
        foreach (var result in results)
        {
            try { result.Dispose(); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { (failures ??= []).Add(exception); }
        }
        if (statements is not null)
        {
            foreach (var statement in statements.Keys)
            {
                try { statement.Dispose(); }
                catch (Exception exception) when (exception is not OutOfMemoryException) { (failures ??= []).Add(exception); }
            }
        }
        if (failures is not null) { throw new AggregateException(ErrorMessages.SpillCleanupFailed, failures); }
    }
    private sealed class DebugView { public DebugView(SqlSpillLifetime target) { } }
}
