using System;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

[System.Diagnostics.DebuggerDisplay("SQL hash spill metrics")]
[System.Diagnostics.DebuggerTypeProxy(typeof(SqlHashSpillMetrics.DebugView))]
internal sealed class SqlHashSpillMetrics
{
    private static readonly ConditionalWeakTable<SqlStatementMetrics, SqlHashSpillMetrics> _values = new();
    internal long PhysicalBytes { get; private set; }
    internal long PeakBytes { get; private set; }
    internal long Runs { get; private set; }
    internal long Batches { get; private set; }
    internal int Passes { get; private set; }
    internal int MergePasses { get; private set; }
    internal long ProbeChunkReads { get; private set; }
    internal long ProbeBytesRead { get; set; }
    internal void ReadJoinChunk() => ProbeChunkReads++;
    internal void BeginFullJoin() => _fullJoinDebts++;
    internal void EndFullJoin() => _fullJoinDebts--;
    internal bool JoinSpilled => _joinPhysicalBytes != 0;
    internal bool HasOperatorSpill => JoinSpilled || Batches != 0 || Runs != 0;
    internal StorageTempStatement? JoinStatement { get; private set; }
    internal bool FullJoin => _fullJoinDebts != 0;
    internal Exception? JoinCleanupFailure { get; private set; }
    private long _joinPhysicalBytes;
    private int _fullJoinDebts;
    private SqlHashJoinSpill? _optionalArenas;
    internal SqlSpillHashSet? SeenFilterOwner { get; set; }
    private bool _yielding;
    private bool _resultOwner;
    internal bool HasOptionalArenas => _optionalArenas is not null;
    internal void AddOptionalArena(SqlHashJoinSpill arena)
    { arena.NextOptionalArena = _optionalArenas; _optionalArenas = arena; }
    internal void RemoveOptionalArena(SqlHashJoinSpill arena)
    {
        SqlHashJoinSpill? previous = null;
        for (var current = _optionalArenas; current is not null; current = current.NextOptionalArena)
        {
            if (!ReferenceEquals(current, arena)) { previous = current; continue; }
            if (previous is null) { _optionalArenas = current.NextOptionalArena; }
            else { previous.NextOptionalArena = current.NextOptionalArena; }
            current.NextOptionalArena = null; return;
        }
    }
    internal static void YieldOptionalMemory(SqlStatementMetrics metrics, long bytes, long budget)
    {
        var state = For(metrics);
        if (state is null || state._yielding) { return; }
        state._yielding = true;
        try
        {
            long available = budget - metrics.HashMemoryBytes + (state.SeenFilterOwner?.OptionalMemoryBytes ?? 0);
            for (var arena = state._optionalArenas; arena is not null; arena = arena.NextOptionalArena)
            { available += arena.OptionalArenaBytes; }
            if (bytes > available) { return; }
            state.SeenFilterOwner?.ReleaseSeenFilter();
            while (bytes > budget - metrics.HashMemoryBytes && state._optionalArenas is { } arena)
            { arena.YieldOptionalArena(); }
        }
        finally { state._yielding = false; }
    }
    internal static void JoinCleanup(SqlStatementMetrics metrics, Exception failure)
    { Begin(metrics); For(metrics)!.JoinCleanupFailure ??= failure; }
    internal static SqlHashSpillMetrics? For(SqlStatementMetrics metrics) => _values.TryGetValue(metrics, out var value) ? value : null;
    internal static void Begin(SqlStatementMetrics metrics) => _values.GetValue(metrics, _ => new());
    internal static StorageTempStatement JoinTemp(SqlStatementMetrics metrics, SqlDatabaseSession owner, bool reportJoin = true)
    {
        Begin(metrics);
        var value = For(metrics)!;
        if (reportJoin || value.JoinStatement is null) { value._resultOwner = !reportJoin; }
        return value.JoinStatement ??= owner.Database.Engine.TempSpace!.CreateStatement(owner.Database.Engine.StatementTempSpaceQuota);
    }
    internal static bool AdoptTemp(SqlStatementMetrics metrics, StorageTempStatement statement)
    {
        Begin(metrics);
        var value = For(metrics)!;
        if (value.JoinStatement is null) { value.JoinStatement = statement; value._resultOwner = true; }
        return ReferenceEquals(value.JoinStatement, statement);
    }
    internal static StorageTempStatement? DetachJoinTemp(SqlStatementMetrics metrics)
    {
        var value = For(metrics);
        if (value is null) { return null; }
        var statement = value.JoinStatement; value.JoinStatement = null; return statement;
    }
    internal static void Batch(SqlStatementMetrics metrics, int pass)
    { var value = For(metrics)!; value.Batches++; value.Passes = Math.Max(value.Passes, pass); }
    internal static void Sort(SqlStatementMetrics metrics, StorageTempStatement statement, StorageTempSorter sorter)
    {
        var value = For(metrics)!; value.Runs += sorter.RunsCreated; value.MergePasses += sorter.MergePasses;
        Refresh(metrics, statement);
    }
    internal static void Refresh(SqlStatementMetrics metrics, StorageTempStatement statement)
    { var value = For(metrics)!; value.PhysicalBytes = statement.PhysicalBytes; value.PeakBytes = statement.PeakBytes; }
    internal static void RefreshJoin(SqlStatementMetrics metrics, StorageTempStatement statement)
    {
        var value = For(metrics)!;
        if (value._resultOwner) { Refresh(metrics, statement); return; }
        value._joinPhysicalBytes = Math.Max(value._joinPhysicalBytes, statement.PhysicalBytes);
        value.PhysicalBytes = Math.Max(value.PhysicalBytes, value._joinPhysicalBytes);
        value.PeakBytes = statement.PeakBytes;
    }
    private sealed class DebugView { public DebugView(SqlHashSpillMetrics target) { } }
}
