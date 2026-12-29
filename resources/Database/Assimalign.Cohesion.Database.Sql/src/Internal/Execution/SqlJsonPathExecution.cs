using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A scalar execution scope sharing the statement's retained memory ledger across JSON paths and regex matching.</summary>
[System.Diagnostics.DebuggerDisplay("SQL/JSON execution")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlJsonPathExecution : IDisposable
{
    // The limit stops one path, containment or overlap that runs away. It says nothing about a statement
    // with many rows: that one ends with its cancellation token, which every visit checks.
    internal const int EvaluationVisitLimit = 1_000_000;
    private static readonly AsyncLocal<SqlJsonPathExecution?> _current = new();
    private static readonly ConditionalWeakTable<SqlStatementMetrics, SqlJsonPathExecution> _statements = new();
    [ThreadStatic] private static SqlStatementMetrics? _planningMetrics;
    [ThreadStatic] private static long _planningBudget;
    [ThreadStatic] private static CancellationToken _planningToken;
    private SqlJsonPathExecution? _previous;
    // Only a statement using regex replaces its direct metrics reference with a cache.
    // Both scalar facilities continue charging the same ledger, and JSON-only scopes keep their size.
    private object? _ledger;
    private SqlStatementMetrics? Metrics => _ledger is SqlRegexCache cache ? cache.Metrics : _ledger as SqlStatementMetrics;
    private readonly long _budget;
    private readonly CancellationToken _cancellationToken;
    private long _reserved;
    private long _retained;
    private int _visits;
    private int _evaluations;

    internal static void CheckArraySize(long bytes)
    {
        long budget = _planningMetrics is not null ? _planningBudget : Current?._budget ?? long.MaxValue;
        var metrics = _planningMetrics ?? Current?.Metrics;
        long room = metrics?.Spill?.ExpressionRoom ?? 0;
        if (bytes > budget - (metrics?.HashMemoryBytes ?? 0) + room)
        {
            if (metrics is not null && bytes - room <= metrics.AvailableWithMembership(budget) &&
                bytes - room <= metrics.RemainingHashMemory(budget, bytes - room)) { return; }
            throw SqlExecutionException.StatementMemoryBudget(budget);
        }
    }

    internal static SqlRegexCache? ActiveRegexCache
    {
        get
        {
            var work = _planningMetrics is { } metrics ? ForStatement(metrics, _planningBudget, _planningToken) : Current;
            if (work is null) { return null; }
            if (work._ledger is SqlRegexCache cache) { return cache; }
            cache = new SqlRegexCache(work.Metrics, work._budget, work._cancellationToken);
            work._ledger = cache;
            return cache;
        }
    }

    internal static SqlRegexCache? RegexCacheFor(SqlStatementMetrics metrics)
        => _statements.TryGetValue(metrics, out var work) ? work._ledger as SqlRegexCache : null;

    internal SqlJsonPathExecution(SqlStatementMetrics? metrics = null, long budget = 64L * 1024 * 1024,
        CancellationToken cancellationToken = default, SqlJsonPathExecution? constructorStatement = null)
    { _ledger = constructorStatement is null ? metrics : constructorStatement; _budget = budget; _cancellationToken = cancellationToken; _previous = Current; }

    internal static SqlJsonPathExecution? Current => _current.Value;
    internal static bool IsStatement(SqlStatementMetrics metrics) => Current?.Metrics == metrics;
    internal static SqlJsonPathExecution ForStatement(SqlStatementMetrics metrics, long budget, CancellationToken token)
        => _statements.GetValue(metrics, key => new SqlJsonPathExecution(key, budget, token));
    // Read the same token as ForExpression without allocating an execution scope
    // for a comparison that needs no array workspace.
    internal static CancellationToken ExpressionToken(CancellationToken token)
        => _planningMetrics is not null ? _planningToken : Current?.CancellationToken ?? token;

    internal static SqlJsonPathExecution ForExpression(CancellationToken token)
        => _planningMetrics is { } metrics ? ForStatement(metrics, _planningBudget, _planningToken)
            : Current ?? new SqlJsonPathExecution(cancellationToken: token);
    // Planning is synchronous. A stack-owned scope preserves nested/reentrant
    // planning without an AsyncLocal allocation on ordinary statements.
    internal static PlanningScope BeginPlanning(SqlStatementMetrics metrics, long budget, CancellationToken token)
        => new(metrics, budget, token);
    // Of the running evaluation, or of the last one.
    internal long Visits => _visits;
    internal long Reserved => _reserved;
    internal long Retained => _retained;
    internal void Enter() { _previous = Current; _current.Value = this; }
    internal CancellationToken CancellationToken => _cancellationToken;
    internal void CheckCancellation() => _cancellationToken.ThrowIfCancellationRequested();
    internal void Visit() => Visit(1);
    internal void Visit(long units)
    {
        CheckCancellation();
        if (units > EvaluationVisitLimit - _visits)
        {
            throw new SqlExecutionException("CS05094", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.JsonEvaluationWorkLimit, EvaluationVisitLimit));
        }
        _visits += (int)units;
    }
    // An evaluation inside another one, such as a PASSING argument, counts for itself.
    internal EvaluationScope BeginEvaluation() => new(this);
    internal void Reserve(long bytes)
    {
        if (bytes < 0 || bytes > _budget - (Metrics is { } metrics
            ? metrics.HashMemoryBytes - metrics.PlainSelectMemoryBytes - (metrics.Spill?.ExpressionRoom ?? 0) : _reserved + _retained))
        { throw new SqlExecutionException("CS05094", ErrorMessages.JsonPathBudget); }
        if (_ledger is SqlJsonPathExecution statement) { statement.ReserveConstructor(bytes); }
        else if (Metrics is { } target) { Charge(target, bytes, _budget); }
        _reserved += bytes;
    }

    // Sort and hash workspace takes what the budget has left. A statement that may use
    // temporary files therefore sets a share aside before it reads a row: a full collector
    // moves to disk while the expressions of the next row still have room.
    internal static void SetAside(SqlStatementMetrics metrics, SqlDatabaseSession owner)
    {
        if (!IsStatement(metrics) || metrics.Spill?.ExpressionReserve > 0 || owner.Database.Engine.StatementTempSpaceQuota == 0) { return; }
        long budget = Current!._budget, bytes = Math.Min(budget / 8, budget - metrics.HashMemoryBytes);
        if (bytes <= 0) { return; }
        metrics.ReserveHashMemory(bytes, budget);
        var spill = metrics.BeginSpill();
        spill.ExpressionReserve = bytes;
        spill.ExpressionRoom = bytes;
    }

    internal static void Charge(SqlStatementMetrics metrics, long bytes, long budget)
    {
        long room = metrics.Spill is { } spill ? Math.Min(bytes, spill.ExpressionRoom) : 0;
        metrics.ReserveHashMemory(bytes - room, budget);
        if (room != 0) { metrics.Spill!.ExpressionRoom -= room; }
    }

    internal static void Credit(SqlStatementMetrics metrics, long bytes)
    {
        long room = metrics.Spill is { } spill ? Math.Min(bytes, spill.ExpressionReserve - spill.ExpressionRoom) : 0;
        metrics.ReleaseHashMemory(bytes - room);
        if (room != 0) { metrics.Spill!.ExpressionRoom += room; }
    }

    internal void ReserveArray(long bytes)
    {
        if (Metrics is { } metrics) { Charge(metrics, bytes, _budget); }
        else if (bytes > _budget - _reserved - _retained) { throw SqlExecutionException.StatementMemoryBudget(_budget); }
        _reserved += bytes;
    }

    // Constructor state uses the ordinary statement grant, including plain SELECT bytes.
    // A JSONB normalization also keeps its independent per-value admission limit.
    internal void ReserveConstructor(long bytes)
    {
        if (bytes == 0) { return; }
        if (Metrics is { } metrics) { Charge(metrics, bytes, _budget); }
        _retained += bytes;
    }
    internal void ReleaseConstructor(long bytes)
    {
        if (bytes != 0) { ReleaseRetainedTo(_retained - bytes); }
    }

    internal void ReserveConversion(SqlType target, object? value)
    {
        if (value is null) { return; }
        long length = value switch { string text => text.Length, SqlCharacter text => text.Text.Length, byte[] bytes => bytes.LongLength, SqlJsonbValue jsonb => jsonb.Text.LongLength, _ => 64 };
        if (target.Storage.Type == DatabaseType.Character && target.Storage.MaxLength is int padded)
        { length = Math.Max(length, padded); }
        long multiplier = target.Storage.Type is DatabaseType.Json or DatabaseType.JsonBinary ? 8
            : target.Storage.Type == DatabaseType.Binary ? 3 : 2;
        Reserve(128 + multiplier * length);
    }
    internal void ReleaseTo(long reserved)
    {
        if (_ledger is SqlJsonPathExecution statement) { statement.ReleaseConstructor(_reserved - reserved); }
        else if (Metrics is { } metrics) { Credit(metrics, _reserved - reserved); }
        _reserved = reserved;
    }
    internal void Release(long bytes) => ReleaseTo(_reserved - bytes);
    // Values cached on first variable lookup outlive individual predicate frames.
    internal void RetainSince(long reserved)
    { _retained += _reserved - reserved; _reserved = reserved; }
    internal void ReleaseRetainedTo(long retained)
    {
        if (Metrics is { } metrics) { Credit(metrics, _retained - retained); }
        _retained = retained;
    }
    public void Dispose()
    {
        (_ledger as SqlRegexCache)?.Dispose();
        ReleaseTo(0);
        ReleaseRetainedTo(0);
        if (Metrics?.Spill is { ExpressionReserve: > 0 } spill)
        {
            Metrics.ReleaseHashMemory(spill.ExpressionRoom);
            spill.ExpressionReserve = spill.ExpressionRoom = 0;
        }
        if (ReferenceEquals(Current, this)) { _current.Value = _previous; }
    }
    [System.Diagnostics.DebuggerDisplay("SQL/JSON planning scope")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(PlanningScope.DebugView))]
    internal readonly struct PlanningScope : IDisposable
    {
        private readonly SqlStatementMetrics? _previousMetrics;
        private readonly long _previousBudget;
        private readonly CancellationToken _previousToken;
        internal PlanningScope(SqlStatementMetrics metrics, long budget, CancellationToken token)
        {
            _previousMetrics = _planningMetrics; _previousBudget = _planningBudget; _previousToken = _planningToken;
            _planningMetrics = metrics; _planningBudget = budget; _planningToken = token;
        }
        public void Dispose()
        { _planningMetrics = _previousMetrics; _planningBudget = _previousBudget; _planningToken = _previousToken; }
        private sealed class DebugView { public DebugView(PlanningScope value) { _ = value; } }
    }
    [System.Diagnostics.DebuggerDisplay("SQL/JSON evaluation scope")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(EvaluationScope.DebugView))]
    internal readonly struct EvaluationScope : IDisposable
    {
        private readonly SqlJsonPathExecution _work;
        private readonly int _outerVisits;
        internal EvaluationScope(SqlJsonPathExecution work)
        { _work = work; _outerVisits = work._visits; work._visits = 0; work._evaluations++; }
        public void Dispose()
        { if (--_work._evaluations != 0) { _work._visits = _outerVisits; } }
        private sealed class DebugView { public DebugView(EvaluationScope value) { _ = value; } }
    }
    private sealed class DebugView { public DebugView(SqlJsonPathExecution value) { _ = value; } }
}
