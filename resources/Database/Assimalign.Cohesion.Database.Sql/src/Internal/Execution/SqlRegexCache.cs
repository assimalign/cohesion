using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>The statement's move-to-front compiled-pattern cache and per-match work admission.</summary>
[System.Diagnostics.DebuggerDisplay("SQL regex cache")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlRegexCache : IDisposable
{
    internal const int Capacity = 32;
    internal const long WorkLimit = 1_000_000;
    // Header, cache owner and up to 32 reference slots. Charge keys, entry objects and compiled patterns separately.
    private const long tableBytes = 128 + Capacity * 8;
    private readonly SqlStatementMetrics? _metrics;
    private readonly long _budget;
    private readonly CancellationToken _token;
    private readonly bool _skipCacheChargeForTest;
    private Entry?[]? _entries;
    private long _reserved;

    internal SqlRegexCache(SqlStatementMetrics? metrics, long budget, CancellationToken token, bool skipCacheChargeForTest = false)
    {
        _metrics = metrics;
        _budget = budget;
        _token = token;
        _skipCacheChargeForTest = skipCacheChargeForTest;
    }

    internal SqlStatementMetrics? Metrics => _metrics;
    internal CancellationToken CancellationToken => _token;
    internal int Count { get; private set; }
    internal long Compilations { get; private set; }
    internal long Hits { get; private set; }
    internal long Evictions { get; private set; }
    internal long LastWork { get; private set; }

    internal static void ValidateCollation(Collation collation)
    {
        if (!ReferenceEquals(collation, Collation.Binary))
        { throw new SqlPlanningException("CS02088", ErrorMessages.RegexCollationUnsupported); }
    }

    internal SqlRegexPattern Get(string pattern, bool ignoreCase, string? escape, Collation collation)
        => Get(pattern, ignoreCase, escape, collation, null, positions: false);

    internal SqlRegexPattern GetScalar(string pattern, SqlRegexOptions options, bool positions)
        => Get(pattern, options.IgnoreCase, null, Collation.Binary, options with { Global = false }, positions);

    private SqlRegexPattern Get(string pattern, bool ignoreCase, string? escape, Collation collation,
        SqlRegexOptions? scalarOptions, bool positions)
    {
        _token.ThrowIfCancellationRequested();
        // Negative keys retain the two operator modes. Bit 6 selects a positional
        // scalar matcher, independently of the five compile-option bits.
        int mode = ignoreCase ? -2 : -1;
        if (scalarOptions is { } options) { mode = options.CompilationKey | (positions ? 64 : 0); }
        for (int index = 0; index < Count; index++)
        {
            var item = _entries![index]!;
            if (mode == item.Mode && ReferenceEquals(collation, item.Collation) &&
                escape == item.Escape && pattern == item.Pattern)
            {
                if (index > 0)
                {
                    Array.Copy(_entries, 0, _entries, 1, index);
                    _entries[0] = item;
                }
                Hits++;
                return item.Compiled;
            }
        }
        return Compile(pattern, ignoreCase, escape, collation, scalarOptions, positions, mode);
    }

    private SqlRegexPattern Compile(string pattern, bool ignoreCase, string? escape, Collation collation,
        SqlRegexOptions? scalarOptions, bool positions, int mode)
    {
        long entryBytes = 96L + 2L * pattern.Length + (escape is null ? 0L : 32L + 2L * escape.Length);
        long reserved = 0;
        try
        {
            var compiled = SqlRegexPattern.Compile(pattern, ignoreCase, escape, reserveBeforeConstruction: bytes =>
            {
                entryBytes += bytes;
                if (Count == Capacity)
                {
                    var last = _entries![--Count]!;
                    _entries[Count] = null;
                    Release(last.Bytes);
                    Evictions++;
                }
                long charge = entryBytes + (_entries is null ? tableBytes : 0L);
                if (!_skipCacheChargeForTest) { Reserve(charge); reserved = charge; }
            }, scalarOptions: scalarOptions, positions: positions);
            _token.ThrowIfCancellationRequested();
            var entry = new Entry(pattern, mode, escape, collation, compiled, _skipCacheChargeForTest ? 0 : entryBytes);
            _entries ??= new Entry?[Capacity];
            Array.Copy(_entries, 0, _entries, 1, Count);
            _entries[0] = entry;
            Count++;
            Compilations++;
            reserved = 0; // Ownership transferred to the entry and table.
            return compiled;
        }
        finally { if (reserved > 0) { Release(reserved); } }
    }

    internal bool Match(SqlRegexPattern compiled, string subject)
    {
        _token.ThrowIfCancellationRequested();
        BeginWork(subject, compiled);
        long chars = compiled.MatchBufferLength(subject.Length);
        long bytes = chars == 0 ? 0 : 24L + 2L * chars;
        if (bytes != 0) { Reserve(bytes); }
        try
        {
            bool result = compiled.IsMatch(subject);
            _token.ThrowIfCancellationRequested();
            return result;
        }
        finally { if (bytes != 0) { Release(bytes); } }
    }

    internal object? Evaluate(SqlRegexPattern compiled, string function, string subject, string? replacement,
        int start, int occurrence, int endOption, int subexpression)
    {
        _token.ThrowIfCancellationRequested();
        BeginWork(subject, compiled);
        long bytes = compiled.PositionBufferBytes(subject.Length);
        Reserve(bytes);
        try
        {
            return compiled.Evaluate(function, subject, replacement, start, occurrence, endOption, subexpression,
                _token, ChargeWork);
        }
        finally { Release(bytes); }
    }

    internal IEnumerable<object> Scan(SqlRegexPattern compiled, string subject, bool split, bool global)
    {
        _token.ThrowIfCancellationRequested();
        // A scan can suspend while another pattern runs on the same cache.
        // Each cursor owns its work counter until the consumer disposes it.
        long units = 0;
        Charge((subject.Length + 1L) * compiled.WorkSize);
        long bytes = compiled.PositionBufferBytes(subject.Length);
        Reserve(bytes);
        try
        {
            foreach (var item in compiled.Scan(subject, split, global, _token, Charge)) { yield return item; }
        }
        finally { Release(bytes); }

        void Charge(long additional)
        {
            units += additional;
            LastWork = units;
            if (units > WorkLimit) { throw new SqlPlanningException("CS05099", ErrorMessages.RegexWorkLimit); }
        }
    }

    private void BeginWork(string subject, SqlRegexPattern compiled)
    {
        LastWork = 0;
        ChargeWork((subject.Length + 1L) * compiled.WorkSize);
    }

    private void ChargeWork(long units)
    {
        LastWork += units;
        if (LastWork > WorkLimit) { throw new SqlPlanningException("CS05099", ErrorMessages.RegexWorkLimit); }
    }

    private void Reserve(long bytes)
    {
        if (_metrics is not null) { SqlJsonPathExecution.Charge(_metrics, bytes, _budget); }
        else if (bytes > _budget - _reserved) { throw SqlExecutionException.StatementMemoryBudget(_budget); }
        _reserved += bytes;
    }

    private void Release(long bytes)
    {
        if (_metrics is not null) { SqlJsonPathExecution.Credit(_metrics, bytes); }
        _reserved -= bytes;
    }

    public void Dispose()
    {
        _entries = null;
        Count = 0;
        Release(_reserved);
    }

    [System.Diagnostics.DebuggerDisplay("SQL regex cache entry")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
    private sealed class Entry
    {
        internal Entry(string pattern, int mode, string? escape, Collation collation, SqlRegexPattern compiled, long bytes)
        { Pattern = pattern; Mode = mode; Escape = escape; Collation = collation; Compiled = compiled; Bytes = bytes; }
        internal string Pattern { get; }
        internal int Mode { get; }
        internal string? Escape { get; }
        internal Collation Collation { get; }
        internal SqlRegexPattern Compiled { get; }
        internal long Bytes { get; }

        private sealed class DebugView { public DebugView(Entry value) { _ = value; } }
    }

    private sealed class DebugView { public DebugView(SqlRegexCache value) { _ = value; } }
}
