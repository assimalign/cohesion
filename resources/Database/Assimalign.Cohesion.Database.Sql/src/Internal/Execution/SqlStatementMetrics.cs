using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Per-statement execution observability: how the statement reached its rows and
/// how many stored records it had to examine. This is the behavioral proof
/// surface for access-path work — a seek must demonstrably examine O(matches)
/// records where the equivalent scan examines O(table) — consumed by tests
/// through the session's last-statement view.
/// </summary>
/// <remarks>
/// It also records the catalog changes a self-committing statement (DDL) committed by itself,
/// which decide how the session reports the statement's failure on an offline storage (#1272).
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlStatementMetrics")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementMetrics.DebugView))]
internal sealed class SqlStatementMetrics
{
    // Bit zero records the catalog image; bits 1-15 count shared operand stages,
    // and bits 16-30 count internally consumed results without changing temp ownership.
    // Bit 31 marks final set output, whose spill permission is also new.
    // Reuse the existing flag slot so fitting statement objects do not grow.
    private uint _contextFlags;
    internal bool IsStageResult => (_contextFlags & 0xFFFE) != 0;
    internal bool IsInternalResult => (_contextFlags & 0x7FFFFFFE) != 0;
    internal bool IsSetOutput
    {
        get => (_contextFlags & 0x80000000) != 0;
        set => _contextFlags = value ? _contextFlags | 0x80000000 : _contextFlags & 0x7FFFFFFF;
    }
    internal void BeginStageResult() => _contextFlags += 2;
    internal void EndStageResult() => _contextFlags -= 2;
    internal void BeginInternalResult() => _contextFlags += 0x10000;
    internal void EndInternalResult() => _contextFlags -= 0x10000;

    // One slot for a scalar path or ordered join paths: plain stored queries pay no extra field.
    private object _accessPath = string.Empty;

    /// <summary>The shared catalog image, supplied at BEGIN or captured lazily by binding.</summary>
    internal SqlCatalogSnapshot? CatalogSnapshot { get; set; }

    /// <summary>Catalog images captured by binding; zero when using a BEGIN-time image.</summary>
    internal int CatalogSnapshotCaptures => (int)(_contextFlags & 1);

    internal void CaptureCatalogSnapshot(SqlCatalog catalog)
    {
        if (CatalogSnapshot is null)
        {
            CatalogSnapshot = catalog.CaptureSnapshot();
            _contextFlags |= 1;
        }
    }

    /// <summary>
    /// Whether the statement runs in an explicit transaction, so that later statements read after it.
    /// </summary>
    internal bool IsInTransaction { get; set; }

    /// <summary>Whether the planner produced a plan, including one whose execution later failed.</summary>
    internal bool IsPlanned { get; set; }

    /// <summary>
    /// Gets or sets the number of stored records the statement examined: the versions
    /// a scan met, hidden ones included, or the entries an index seek fetched.
    /// </summary>
    internal long RecordsExamined { get; set; }

    /// <summary>Peak ordered candidate rows retained by any SELECT collector in this statement.</summary>
    internal int PeakOrderedRows { get; set; }

    // A standalone table SELECT never performs foreign-key checks. Share these two
    // counters with statement-local constraint work to preserve the allocation footprint.
    private long _indexEntriesOrConstraintVisits;
    private long _baseFetchesOrConstraintProbes;
    private bool _measureSelectReads;
    internal void MeasureSelectReads() => _measureSelectReads = true;
    internal long IndexEntriesRead => _measureSelectReads ? _indexEntriesOrConstraintVisits : 0;
    internal long BaseRowsFetched => _measureSelectReads ? _baseFetchesOrConstraintProbes : 0;
    internal void RecordIndexEntry(SqlReadColumns? reads = null, long count = 1)
    {
        if (_measureSelectReads) { _indexEntriesOrConstraintVisits += count; }
        if (IsAnalyzing && reads is not null) { Analysis(reads)!.IndexEntriesRead += count; }
    }
    internal void RecordBaseFetch(SqlReadColumns? reads = null)
    {
        if (_measureSelectReads) { _baseFetchesOrConstraintProbes++; }
        if (IsAnalyzing && reads is not null) { Analysis(reads)!.BaseRowsFetched++; }
    }

    /// <summary>Candidate rows visited while building self-reference key sets.</summary>
    internal long SelfReferenceCandidateVisits
    {
        get => _measureSelectReads ? 0 : _indexEntriesOrConstraintVisits;
        set => _indexEntriesOrConstraintVisits = value;
    }

    /// <summary>Self-reference key-set membership probes, including misses.</summary>
    internal long SelfReferenceProbes
    {
        get => _measureSelectReads ? 0 : _baseFetchesOrConstraintProbes;
        set => _baseFetchesOrConstraintProbes = value;
    }

    /// <summary>Scalar key comparisons performed by constraint lookups, including hash collisions.</summary>
    internal long ConstraintKeyComparisons { get; set; }

    /// <summary>Catalog tables visited while discovering incoming references.</summary>
    internal long ReferenceCatalogTableVisits
    {
        get => References?.ReferenceCatalogTableVisits ?? 0;
        set => (References ??= new()).ReferenceCatalogTableVisits = value;
    }

    /// <summary>Incoming reference lists built for distinct tables in this statement.</summary>
    internal int IncomingReferenceBuilds
    {
        get => References?.IncomingReferenceBuilds ?? 0;
        set => (References ??= new()).IncomingReferenceBuilds = value;
    }

    internal int ReferenceIntentLockBatches
    {
        get => References?.ReferenceIntentLockBatches ?? 0;
        set => (References ??= new()).ReferenceIntentLockBatches = value;
    }

    internal int ConstraintLookupBuilds
    {
        get => References?.ConstraintLookupBuilds ?? 0;
        set => (References ??= new()).ConstraintLookupBuilds = value;
    }
    internal int LiveIndexBuilds
    {
        get => References?.LiveIndexBuilds ?? 0;
        set => (References ??= new()).LiveIndexBuilds = value;
    }

    // A fitting window needs neither a spill context nor a larger statement.
    // Promote the optional slot when two owners coexist or the first file opens.
    private object? _referencesOrSpill;
    internal SqlStatementReferences? References
    {
        get => _referencesOrSpill is SqlStatementSpill spill ? spill.References : _referencesOrSpill as SqlStatementReferences;
        set
        {
            if (_referencesOrSpill is SqlStatementSpill or SqlWindowMemory) { BeginSpill().References = value; }
            else { _referencesOrSpill = value; }
        }
    }

    internal SqlStatementSpill? Spill => _referencesOrSpill as SqlStatementSpill;
    internal SqlStatementSpill BeginSpill()
    {
        if (Spill is { } spill) { return spill; }
        var state = new SqlStatementSpill
        {
            References = References,
            ReusableLedger = ReusableLedger,
            PendingWindowOutput = PendingWindowOutput,
        };
        _referencesOrSpill = state;
        return state;
    }

    // The columns that temporary rows point into. A statement without such a row has none.
    internal SqlLargeValueSources? LargeValueSources => Spill?.LargeValues;

    // Keep wire-only state in the shared statement object, rather than every context copy.
    internal SqlResultPreparation? ResultPreparation { get; set; }

    // Joined execution shares its outer mark/root with WITH, subqueries and cascade retries.
    // The existing join-only state slot keeps ordinary statement instance sizes unchanged.
    internal (SqlPlan Plan, LockStatementMark Mark)? JoinedDmlStatement
    {
        get => (_accessPath as JoinedDmlWork)?.DmlStatement;
        set
        {
            if (_accessPath is not JoinedDmlWork work)
            {
                if (value is null) { return; }
                // Installed before WITH/subqueries or association enumeration do any work.
                work = new();
                if (_accessPath is JoinWork prior)
                {
                    work.Paths = prior.Paths;
                    work.ScalarPath = prior.ScalarPath;
                    work.CandidatePairs = prior.CandidatePairs;
                    work.ObservationState = prior.ObservationState;
                }
                _accessPath = work;
            }
            work.DmlStatement = value;
        }
    }

    /// <summary>
    /// All row reads during joined DML, including stamp checks and tombstone pre-images. A version
    /// its stamps hide is passed over and counts in <see cref="RecordsExamined"/> alone.
    /// </summary>
    internal long RowReads => (_accessPath as JoinedDmlWork)?.RowReads ?? 0;

    internal void RecordRowRead(long count = 1)
    {
        if (_accessPath is JoinedDmlWork work) { work.RowReads += count; }
    }

    /// <summary>Row reads while collecting target/source associations, before validation and apply.</summary>
    internal long DmlAssociationRowReads
    {
        get => (_accessPath as JoinedDmlWork)?.AssociationRowReads ?? 0;
        set { if (_accessPath is JoinedDmlWork work) { work.AssociationRowReads = value; } }
    }

    /// <summary>Peak target identities retained after the pushed target filter.</summary>
    internal int PeakDmlTargetRows => (_accessPath as JoinedDmlWork)?.PeakTargetRows ?? 0;

    internal void RecordDmlTargetRows(int count)
    {
        if (_accessPath is JoinedDmlWork work) { work.PeakTargetRows = Math.Max(work.PeakTargetRows, count); }
    }

    internal SqlDmlMemory? DmlMemory(long budget, bool referential = false)
    {
        if (referential) { EnableReferentialWork(); }
        if (_accessPath is ReferentialDmlWork { Attempt: { } attempt }) { return attempt.Memory; }
        if (_accessPath is not JoinedDmlWork work || (work.DmlStatement is null && work is not ReferentialDmlWork)) { return null; }
        if (work is not BudgetedDmlWork budgeted)
        {
            // Empty joined statements keep the original work object's size and allocation.
            var memory = new SqlDmlMemory(this, budget);
            budgeted = new(work) { Memory = memory };
            _accessPath = budgeted;
        }
        else if (budgeted.Memory is null) { budgeted.Memory = new SqlDmlMemory(this, budget); }
        return budgeted.Memory;
    }

    // Attempt buffers must leave the ledger before a refused lock is awaited. Direct
    // proposals remain in the outer ledger and survive the retry without a second charge.
    internal IDisposable BeginReferentialAttempt(long budget)
    {
        var work = EnableReferentialWork();
        return work.Attempt = new ReferentialAttempt(work, SqlDmlMemory.ForAttempt(this, budget, work.Memory));
    }

    internal bool HasReferentialAttempt => _accessPath is ReferentialDmlWork { Attempt: not null };

    private ReferentialDmlWork EnableReferentialWork()
    {
        if (_accessPath is ReferentialDmlWork current) { return current; }
        var previous = _accessPath as JoinedDmlWork ?? new JoinedDmlWork { ScalarPath = AccessPath };
        if (_accessPath is JoinWork prior && prior is not JoinedDmlWork)
        {
            previous.Paths = prior.Paths;
            previous.ScalarPath = prior.ScalarPath;
            previous.CandidatePairs = prior.CandidatePairs;
            previous.ObservationState = prior.ObservationState;
        }
        var work = new ReferentialDmlWork(previous);
        _accessPath = work;
        return work;
    }

    internal void ReleaseDmlMemory()
    {
        if (_accessPath is not BudgetedDmlWork work) { return; }
        work.Memory?.Dispose();
        work.Memory = null;
    }

    /// <summary>
    /// Gets or sets the access path the executor drove ("scan", or
    /// "seek:&lt;index&gt;", or one "join-scan"/"join-seek:&lt;index&gt;" entry per join step separated by semicolons), empty for
    /// statements with no table access.
    /// </summary>
    internal string AccessPath
    {
        get => _accessPath is string text ? text
            : _accessPath is JoinWork { Paths.Count: 0, ScalarPath: { } scalar } ? scalar
            : JoinAccessPaths is { Count: 1 } paths ? paths[0]
            : string.Join("; ", JoinAccessPaths);
        set
        {
            if (_accessPath is JoinWork work) { work.ScalarPath = value; }
            else { _accessPath = value; }
        }
    }

    /// <summary>Gets the executed join access paths, one entry per step in written order, including empty inputs.</summary>
    internal IReadOnlyList<string> JoinAccessPaths
    {
        get => _accessPath is JoinWork work ? work.Paths : _accessPath as IReadOnlyList<string> ?? Array.Empty<string>();
        set
        {
            if (_accessPath is JoinWork work) { work.Paths = value; work.ScalarPath = null; }
            else { _accessPath = new JoinWork(value); }
        }
    }

    /// <summary>Actual joined candidates tested, including index-probe matches and hash collisions.</summary>
    internal long JoinCandidatePairs => (_accessPath as JoinWork)?.CandidatePairs ?? 0;

    internal void RecordJoinCandidate()
    {
        if (_accessPath is JoinWork work) { work.CandidatePairs++; }
    }

    private sealed class ReadWork : WindowFrameWork
    {
        internal long Descents;
        internal SqlPlanExecutor.IndexLoop? Head;
        internal HashSet<SqlPlanExecutor.ReadTrial>? Abandoned;
    }

    internal long IndexLoopDescents => ((_accessPath as JoinWork)?.ObservationState as ReadWork)?.Descents ?? 0;

    // No progress lives in a cached plan. Only an abandoned read needs
    // a statement-local record for the following outer rows.
    internal bool Abandoned(SqlPlanExecutor.ReadTrial trial)
        => ((_accessPath as JoinWork)?.ObservationState as ReadWork)?.Abandoned?.Contains(trial) == true;

    internal void Abandon(SqlPlanExecutor.ReadTrial trial)
        => (ReadState().Abandoned ??= new(ReferenceEqualityComparer.Instance)).Add(trial);

    private ReadWork ReadState()
    {
        if (_accessPath is not JoinWork state) { state = new([]) { ScalarPath = _accessPath as string }; _accessPath = state; }
        if (state.ObservationState is not ReadWork work)
        {
            work = new() { Visits = WindowFrameWorkVisits, Analysis = state.Operators };
            state.ObservationState = work;
        }
        return work;
    }

    internal void StartLoop(SqlPlanExecutor.IndexLoop loop)
    {
        var work = ReadState();
        loop.Previous = work.Head;
        work.Head = loop;
    }

    internal void EndLoop(SqlPlanExecutor.IndexLoop loop)
    {
        var work = (ReadWork)((JoinWork)_accessPath).ObservationState!;
        if (ReferenceEquals(work.Head, loop)) { work.Head = loop.Previous; }
        else
        {
            for (var item = work.Head; item is not null; item = item.Previous)
            {
                if (ReferenceEquals(item.Previous, loop)) { item.Previous = loop.Previous; break; }
            }
        }
        loop.Previous = null;
    }

    internal void DescendLoop() => ((ReadWork)((JoinWork)_accessPath).ObservationState!).Descents++;

    private long _memoryBytes;
    internal long PlainSelectMemoryBytes { get; private set; }
    private long _peakMemoryBytes;
    internal long HashMemoryBytes => _memoryBytes;
    internal long PeakHashMemoryBytes => _peakMemoryBytes;

    internal const long StatementWorkVisitLimit = 1_000_000;
    internal long WindowFrameWorkVisits => (_accessPath as JoinWork)?.ObservationState is WindowFrameWork work ? work.Visits : 0;

    internal void RestoreWindowFrameWorkVisits(long visits)
    { if ((_accessPath as JoinWork)?.ObservationState is WindowFrameWork work) { work.Visits = visits; } }

    internal void RecordWindowFrameRecomputation()
    {
        if (_accessPath is not JoinWork state) { state = new([]) { ScalarPath = _accessPath as string }; _accessPath = state; }
        if (state.ObservationState is not WindowFrameWork work)
        { work = new() { Analysis = state.Operators }; state.ObservationState = work; }
        if (work.Visits == StatementWorkVisitLimit)
        {
            throw new SqlExecutionException("CS05084", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.WindowFrameWorkLimit, StatementWorkVisitLimit));
        }
        work.Visits++;
    }

    internal bool IsAnalyzing => (_accessPath as JoinWork)?.Operators is not null;

    internal void BeginAnalysis()
    {
        if (_accessPath is not JoinWork work) { work = new([]); _accessPath = work; }
        work.Operators = new();
    }

    internal SqlOperatorWork? Analysis(object operation)
    {
        if ((_accessPath as JoinWork)?.Operators?.Scope.Work is not { } operators) { return null; }
        if (!operators.TryGetValue(operation, out var work)) { work = new(); operators.Add(operation, work); }
        return work;
    }

    // Execution copies with initialized or tightened counts belong to the original EXPLAIN node.
    internal void ShareAnalysis(SqlPlan plan, SqlPlan bounded)
    {
        if (!ReferenceEquals(plan, bounded) && (_accessPath as JoinWork)?.Operators?.Scope is { } scope)
        { scope.Work[bounded] = Analysis(plan)!; }
    }

    // The nested loop that runs in place of a planned hash counts its pairs for the planned step.
    // Every run of a correlated join shares one, so what the statement holds does not grow with the runs.
    internal SqlJoinStep CompareInsteadOfHash(SqlJoinStep step)
    {
        if ((_accessPath as JoinWork)?.Operators?.Scope is not { } scope) { return Spill?.Kept?.GetLoop(step) ?? step with { Hash = null }; }
        var policies = scope.HashPolicies ??= new(ReferenceEqualityComparer.Instance);
        policies.TryGetValue(step, out var policy);
        if (policy.Loop is null)
        {
            policy.Loop = step with { Hash = null };
            policies[step] = policy;
            scope.Work[policy.Loop] = Analysis(step)!;
        }
        return policy.Loop;
    }

    // The step as the statement writes it counts its pairs for the planned step, too.
    internal SqlJoinStep CompareAsWritten(SqlJoinStep step, SqlJoinStep written)
    {
        if ((_accessPath as JoinWork)?.Operators?.Scope is { } scope)
        {
            if (step.Hash is not null) { _ = CompareInsteadOfHash(step); }
            scope.Work[written] = Analysis(step)!;
        }
        return written;
    }

    internal bool ComparedInsteadOfHash(SqlJoinStep step)
        => (_accessPath as JoinWork)?.Operators?.Scope.HashPolicies is { } policies
            && policies.TryGetValue(step, out var policy) && policy.Loop is not null;

    internal long? ActualCandidates(object operation)
        => (_accessPath as JoinWork)?.Operators?.Scope.Work is { } operators && operators.TryGetValue(operation, out var work)
            ? work.Candidates : null;

    internal void RecordHashSpillPolicy(object operation, bool allowed)
    {
        if ((_accessPath as JoinWork)?.Operators?.Scope is not { } scope) { return; }
        var policies = scope.HashPolicies ??= new(ReferenceEqualityComparer.Instance);
        policies.TryGetValue(operation, out var policy);
        policies[operation] = policy with { Allowed = policy.Allowed || allowed };
    }

    internal bool AllowsHashSpill(object operation)
        => (_accessPath as JoinWork)?.Operators?.Scope.HashPolicies is { } policies
            && policies.TryGetValue(operation, out var policy) && policy.Allowed;

    internal void RecordHashSpillStatus(object operation, bool spilled)
    {
        if ((_accessPath as JoinWork)?.Operators?.Scope is not { } scope) { return; }
        var policies = scope.HashPolicies ??= new(ReferenceEqualityComparer.Instance);
        policies.TryGetValue(operation, out var policy);
        policies[operation] = policy with { IsBuilt = true, Spilled = policy.Spilled || spilled };
    }

    internal bool BuiltHash(object operation)
        => (_accessPath as JoinWork)?.Operators?.Scope.HashPolicies is { } policies
            && policies.TryGetValue(operation, out var policy) && policy.IsBuilt;

    internal bool SpilledHash(object operation)
        => (_accessPath as JoinWork)?.Operators?.Scope.HashPolicies is { } policies
            && policies.TryGetValue(operation, out var policy) && policy.Spilled;

    // Cached view bodies can appear at several relation paths. Each path owns its own
    // plan counters, while repeated correlated invocations at that path accumulate.
    internal IDisposable? EnterRelationAnalysis(SqlDerivedRelation relation)
    {
        if ((_accessPath as JoinWork)?.Operators is not { } state) { return null; }
        var parent = state.Scope;
        if (!parent.Relations.TryGetValue(relation, out var scope))
        { scope = new(); parent.Relations.Add(relation, scope); }
        state.Scope = scope;
        return new AnalysisLease(state, parent);
    }

    internal SqlAnalysisFrame BeginAnalysisFrame()
    {
        var state = ((JoinWork)_accessPath).Operators!;
        return state.Active = new(state.Active, RecordsExamined, JoinCandidatePairs);
    }

    internal void EndAnalysisFrame(SqlAnalysisFrame frame)
    {
        ((JoinWork)_accessPath).Operators!.Active = frame.Parent;
        if (frame.Parent is { } parent)
        {
            // Propagate inclusive work once to the immediate parent. Each node
            // subtracts its direct children's inclusive work from its own total.
            parent.ChildRecords += RecordsExamined - frame.StartRecords;
            parent.ChildPairs += JoinCandidatePairs - frame.StartPairs;
        }
    }

    internal static Action<SqlStatementMetrics, long>? AfterMemoryReservation { get; set; }

    // A reset window owns its arrays until the next partition fills them or
    // another grant needs their spare capacity. Size arenas from active demand.
    internal SqlWindowMemory.Stage? PendingWindowOutput
    {
        get => _referencesOrSpill is SqlWindowMemory.Stage { AwaitingOutput: true } input ? input : Spill?.PendingWindowOutput;
        set
        {
            if (_referencesOrSpill is null or SqlWindowMemory.Stage { AwaitingOutput: true }) { _referencesOrSpill = value; }
            else { BeginSpill().PendingWindowOutput = value; }
        }
    }

    internal SqlWindowMemory? ReusableLedger
    {
        get => _referencesOrSpill is SqlWindowMemory { AwaitingOutput: false } spare ? spare : Spill?.ReusableLedger;
        set
        {
            if (_referencesOrSpill is null or SqlWindowMemory { AwaitingOutput: false }) { _referencesOrSpill = value; }
            else { BeginSpill().ReusableLedger = value; }
        }
    }

    internal void ReserveHashMemory(long bytes, long budget)
    {
        ReusableLedger?.CheckLedgerHeadroom(bytes);
        Spill?.Kept?.Yield(bytes, budget);
        if (bytes > budget - _memoryBytes) { MakeRoom(bytes, budget); }
        if (bytes > budget - _memoryBytes)
        {
            throw SqlExecutionException.StatementMemoryBudget(budget);
        }
        _memoryBytes += bytes;
        _peakMemoryBytes = Math.Max(_peakMemoryBytes, _memoryBytes);
        try { AfterMemoryReservation?.Invoke(this, bytes); }
        catch { _memoryBytes -= bytes; throw; }
    }

    internal long RemainingHashMemory(long budget, long minimum)
    {
        ReusableLedger?.TrimLedger();
        if (minimum > budget - _memoryBytes) { MakeRoom(minimum, budget); }
        return budget - _memoryBytes;
    }

    private void MakeRoom(long bytes, long budget)
    {
        if ((_accessPath as JoinWork)?.ObservationState is ReadWork loops)
        {
            for (var item = loops.Head; item is not null; item = item.Previous)
            {
                item.Evict();
                if (bytes <= budget - _memoryBytes) { return; }
            }
        }
        // The input stays admitted in every frame sharing a membership lookup.
        if (Spill?.MembershipSets is { Count: > 0 } sets)
        {
            foreach (var pair in sets)
            {
                if (!pair.Value.IsOptional) { continue; }
                sets.Remove(pair.Key);
                ReleasePlainSelectMemory(pair.Value.ReservedBytes);
            }
            if (bytes <= budget - _memoryBytes) { return; }
        }
        SqlHashSpillMetrics.YieldOptionalMemory(this, bytes, budget);
        if (bytes > budget - _memoryBytes) { Spill?.CollectedInput?.Yield(); }
    }

    // The lookups of a statement's lists may take a sixteenth of its budget beside it. One
    // that fits stays as long as its list, so a large sort does not make every row walk it.
    internal bool FitsLookupAllowance(long bytes, long budget)
    {
        long free = budget / 16;
        if (Spill?.MembershipSets is { } sets)
        {
            foreach (var pair in sets) { if (!pair.Value.IsOptional) { free -= pair.Value.ReservedBytes; } }
        }
        return bytes <= free;
    }

    // A size check before reservation must count the same room that MakeRoom
    // can recover. Deferred index ranges take precedence over optional lookups.
    internal long AvailableWithMembership(long budget)
    {
        long available = budget - _memoryBytes;
        if ((_accessPath as JoinWork)?.ObservationState is ReadWork loops)
        {
            for (var item = loops.Head; item is not null; item = item.Previous) { available += item.OptionalBytes; }
        }
        if (Spill?.MembershipSets is { } sets)
        {
            foreach (var pair in sets) { if (pair.Value.IsOptional) { available += pair.Value.ReservedBytes; } }
        }
        return available;
    }

    // Window workspace can also count the recursive index's optional bytes. A
    // caller allocating metadata immediately must first make its minimum available.
    internal long AvailableWithSeenWorkspace(long budget, long minimum = 0)
    {
        ReusableLedger?.TrimLedger();
        long free = budget - _memoryBytes;
        long available = AvailableWithMembership(budget) + (SqlHashSpillMetrics.For(this)?.SeenFilterOwner?.OptionalMemoryBytes ?? 0);
        if (minimum > free && minimum <= available) { return RemainingHashMemory(budget, minimum); }
        return available;
    }

    internal void ReservePlainSelectMemory(long bytes, long budget)
    {
        ReserveHashMemory(bytes, budget);
        PlainSelectMemoryBytes += bytes;
    }

    internal void ReleasePlainSelectMemory(long bytes)
    {
        ReleaseHashMemory(bytes);
        PlainSelectMemoryBytes -= bytes;
    }

    internal void ReleaseHashMemory(long bytes)
    {
        _memoryBytes -= bytes;
    }

    // Join telemetry never owns the plain SELECT reservations. Reference-discovery
    // counters live in the existing reference state, keeping ordinary metrics compact.
    [global::System.Diagnostics.DebuggerDisplay("JoinWork")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementMetrics.JoinWork.DebugView))]
    private class JoinWork
    {
        internal JoinWork(IReadOnlyList<string> paths)
        {
            Paths = paths;
        }

        internal IReadOnlyList<string> Paths { get; set; }
        internal string? ScalarPath;
        internal long CandidatePairs;
        // Reuse the analysis reference slot for window work. Statements without OVER
        // keep their existing object sizes, including joins and EXPLAIN ANALYZE.
        internal object? ObservationState;
        internal AnalysisState? Operators
        {
            get => ObservationState is WindowFrameWork work ? work.Analysis : ObservationState as AnalysisState;
            set { if (ObservationState is WindowFrameWork work) { work.Analysis = value; } else { ObservationState = value; } }
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementMetrics.JoinWork value)
            {
                _ = value;
            }
        }
    }

    // Inherits the base's effective debugger display/proxy. Ordinary joins retain their
    // original instance layout; only joined DML carries the execution scope.
    private class JoinedDmlWork : JoinWork
    {
        internal JoinedDmlWork() : base([]) { }

        internal (SqlPlan Plan, LockStatementMark Mark)? DmlStatement;
        internal long RowReads;
        internal long AssociationRowReads;
        internal int PeakTargetRows;
    }

    private class BudgetedDmlWork : JoinedDmlWork
    {
        internal BudgetedDmlWork(JoinedDmlWork previous)
        {
            Paths = previous.Paths;
            ScalarPath = previous.ScalarPath;
            CandidatePairs = previous.CandidatePairs;
            ObservationState = previous.ObservationState;
            DmlStatement = previous.DmlStatement;
            RowReads = previous.RowReads;
            AssociationRowReads = previous.AssociationRowReads;
            PeakTargetRows = previous.PeakTargetRows;
        }

        internal SqlDmlMemory? Memory;
    }

    private sealed class ReferentialDmlWork : BudgetedDmlWork
    {
        internal ReferentialDmlWork(JoinedDmlWork previous) : base(previous)
        { Memory = (previous as BudgetedDmlWork)?.Memory; }

        internal ReferentialAttempt? Attempt;
    }

    [global::System.Diagnostics.DebuggerDisplay("ReferentialAttempt")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(ReferentialAttempt.DebugView))]
    private sealed class ReferentialAttempt : IDisposable
    {
        private readonly ReferentialDmlWork _work;
        internal ReferentialAttempt(ReferentialDmlWork work, SqlDmlMemory memory)
        { _work = work; Memory = memory; }

        internal SqlDmlMemory Memory { get; }
        public void Dispose() { _work.Attempt = null; Memory.Dispose(); }

        private sealed class DebugView
        {
            public DebugView(ReferentialAttempt value) { _ = value; }
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("WindowFrameWork")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(WindowFrameWork.DebugView))]
    private class WindowFrameWork
    {
        internal long Visits;
        internal AnalysisState? Analysis;

        private sealed class DebugView
        {
            public DebugView(WindowFrameWork value) { _ = value; }
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("AnalysisState")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementMetrics.AnalysisState.DebugView))]
    private sealed class AnalysisState
    {
        internal AnalysisScope Scope = new();
        internal SqlAnalysisFrame? Active;

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementMetrics.AnalysisState value)
            {
                _ = value;
            }
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("AnalysisScope")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(AnalysisScope.DebugView))]
    private sealed class AnalysisScope
    {
        internal readonly Dictionary<object, SqlOperatorWork> Work = new(ReferenceEqualityComparer.Instance);
        internal Dictionary<object, (bool Allowed, bool IsBuilt, bool Spilled, SqlJoinStep? Loop)>? HashPolicies;
        internal readonly Dictionary<SqlDerivedRelation, AnalysisScope> Relations = new(ReferenceEqualityComparer.Instance);

        private sealed class DebugView
        {
            public DebugView(AnalysisScope value) { _ = value; }
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("AnalysisLease")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(AnalysisLease.DebugView))]
    private sealed class AnalysisLease : IDisposable
    {
        private readonly AnalysisState _state;
        private readonly AnalysisScope _parent;

        internal AnalysisLease(AnalysisState state, AnalysisScope parent)
        { _state = state; _parent = parent; }

        public void Dispose() => _state.Scope = _parent;

        private sealed class DebugView
        {
            public DebugView(AnalysisLease value) { _ = value; }
        }
    }

    /// <summary>
    /// Gets the number of catalog changes the statement committed by itself that a reopened
    /// database shows: a DDL statement's catalog self-commits that publish, alter or remove a
    /// definition, each counted once its commit returned. A durable step nothing reaches before
    /// such a commit (a table's identity reservation, index trees not yet described) is not
    /// counted. Zero for every other statement, and for a DDL statement that met an offline storage
    /// before it committed such a change, which is then reported as refused rather than unconfirmed
    /// (#1272).
    /// </summary>
    internal int SelfCommits { get; private set; }

    /// <summary>
    /// Records one catalog change the statement committed by itself (<see cref="SelfCommits"/>).
    /// </summary>
    internal void RecordSelfCommit() => SelfCommits++;

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementMetrics value)
        {
            _ = value;
        }
    }
}
