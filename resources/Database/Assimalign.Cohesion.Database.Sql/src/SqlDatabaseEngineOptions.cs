using System;
using System.IO;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql;

/// <summary>
/// Configures a SQL database engine instance: values only, which the engine copies when it is
/// created or built.
/// </summary>
/// <remarks>
/// The options carry no engine name (B3 of the engine extensibility design): the engine is named
/// once, by the first argument of <c>AddSqlEngine(name, …)</c>, <see cref="SqlDatabaseEngine.CreateBuilder(string)"/>
/// or <see cref="SqlDatabaseEngine.Create(string, SqlDatabaseEngineOptions)"/> (owner decision 52 of
/// 2026-10-09).
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlDatabaseEngineOptions")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.SqlDatabaseEngineOptions.DebugView))]
public sealed class SqlDatabaseEngineOptions
{
    // Test override: the undo bytes of a transaction, in memory and in temporary files.
    internal int? UndoLedgerLimit { get; set; }

    // Test override: the undo bytes a transaction keeps in memory before it uses temporary files.
    internal int? UndoMemoryLimit { get; set; }

    /// <summary>
    /// Gets or sets how commits reach stable storage across every database this
    /// engine opens. When unset, each storage file set selects
    /// <see cref="StorageCommitDurability.Synchronous"/> if its backing supports
    /// durable flushes, or <see cref="StorageCommitDurability.None"/> otherwise.
    /// Explicit synchronous or grouped durability requires durable backing and is
    /// rejected when the database opens if that backing cannot provide it.
    /// Grouped commits share the engine's write-ahead flush worker; both durable
    /// modes acknowledge a commit only after its records reach stable storage.
    /// </summary>
    public StorageCommitDurability? Durability { get; set; }

    /// <summary>
    /// Gets or sets the bounded window a grouped commit waits for the flush worker
    /// before flushing inline itself. Also the flush worker's wake cadence.
    /// </summary>
    public TimeSpan GroupCommitWindow { get; set; } = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// Gets or sets the maximum statement execution time. Zero (the default) disables the timer.
    /// Must be non-negative and at most <see cref="int.MaxValue"/> milliseconds. A session may
    /// override it through <see cref="SqlDatabaseSession.StatementTimeout"/>. A started commit
    /// always completes; this timeout only cancels execution before that boundary.
    /// </summary>
    public TimeSpan StatementTimeout { get; set; }

    /// <summary>
    /// Gets or sets the maximum duration of each individual lock wait, including unique-index
    /// key waits. Zero (the default) disables the timer. Must be non-negative and at most
    /// <see cref="int.MaxValue"/> milliseconds. A session may override it through
    /// <see cref="SqlDatabaseSession.LockTimeout"/>.
    /// </summary>
    public TimeSpan LockTimeout { get; set; }

    /// <summary>
    /// Gets or sets the byte limit for parsing statement text and for execution buffers and writes.
    /// Parsing and execution each have a separate allowance of this size, and the parse allowance
    /// is never below 1 MiB. Parsing reports <c>CS05114</c> if its estimate exceeds the limit.
    /// </summary>
    /// <remarks>Defaults to 64 MiB. Must be positive. Joined DML charges retained inputs,
    /// associations and selected writes. CREATE TABLE AS charges retained query output and batch
    /// buffers. Grouping sets charge group and aggregate state. Plain SELECT charges nested-loop
    /// and normalized join buffers, staged matches, group keys and aggregate state, sorting and
    /// top-N entries, output rows, DISTINCT state, relation and subquery caches, and set operands
    /// and state. Each buffer reserves before retaining a row and releases when consumed or its
    /// owning scope ends. Consumers re-admit materialized results after child execution releases
    /// its charge. Charges follow retained rows, never collection capacity. A cell of at least 256
    /// bytes charges its payload once per buffer owner by reference identity plus a fixed 64-byte
    /// entry; further references pay only array slots. Smaller cells pay per reference. Two live
    /// buffers each charge their retained wide identities, so payload overcharge is bounded by live
    /// buffers rather than row count. Hash builds still charge each reference. Ordered sequence
    /// deferral retains its source buffers. CTAS sources charge like any SELECT; CTAS itself admits
    /// only output rows kept after pagination. Window buffers outside its ledger also charge, while
    /// ledger-owned rows and subquery vectors retain that owner. Independent caches created in a
    /// window remain charged for the statement. When plain bytes fill the grant first, refusal
    /// reports CS05067, even where the earlier ledger would later refuse with CS05079 or CS05094.
    /// Without plain bytes live, those grants retain their specific diagnostic.
    /// Subquery sources of UPDATE, DELETE and MERGE keep their rows in memory under the same grant.
    /// INSERT SELECT shares the grant with its SELECT source and retained RETURNING rows.
    /// Eligible source operators can spill to temporary space. Batches take up to 1,024 rows,
    /// targeting 1/64 of this budget. The first row charges at most the remaining grant.
    /// Two non-null INTs cost 272 bytes per batch row (input and write) or about 136 bytes
    /// per materialized aggregate input before group and output state. ON CONFLICT, immediate
    /// self-references and RETURNING sequence calls require the full input to fit in one batch.
    /// A retained batch or RETURNING result that exceeds the grant fails with CS05067.
    /// Unordered sequence projection streams without retaining inputs.
    /// UPDATE and DELETE of more rows than one such batch keep only the places of the rows, about
    /// one to ten bytes each. Places past a quarter of this budget go to temporary space. An engine
    /// without temporary space keeps them in memory and fails with CS05067 when the budget is used up.
    /// Plain ON DELETE CASCADE closures charge about 840 bytes per two-column row: the default
    /// 64 MiB grant caps such a closure at about 79,900 rows, less when other work retains memory.
    /// A 100,000-row chain needs about 84 MB and a larger StatementMemoryBudget.
    /// Budget exhaustion refuses the statement unless an eligible root hash join, ORDER BY, DISTINCT or fixed-state GROUP BY, including a permitted CTAS source root, hands off to configured temporary space.
    /// Nested plans, window and recursive sources, the sources of UPDATE, DELETE and MERGE, grouping sets and ordered sequence deferral retain their current memory policy.
    /// Spill requires fixed ordering collations, supported codecs and enough memory for complete logical records.
    /// Each merge head uses one page plus the largest framed record. A sort can reduce fan-in to two.
    /// Hash joins require at least 262144 bytes. Their merge allowance includes 48 bytes of framing per build row,
    /// and each decoded build record plus 152 bytes of chunk overhead must fit one quarter of the grant.
    /// CTAS publishes only after all copying succeeds.
    /// The parameter values of one wire request have a separate allowance of this size, with a floor
    /// of 1 MiB. A request over it is refused with CS05067 before its values are decoded.</remarks>
    public long StatementMemoryBudget { get; set; } = 64L * 1024 * 1024;

    // A grant too small to hold an ordinary statement's tree still has to parse the statement
    // that execution then refuses, so the parse allowance has a floor.
    internal const long MinimumParseMemoryLimit = 1024 * 1024;

    internal SqlQueryParserOptions CreateParserOptions() => new()
    {
        ExpressionNestingLimit = ExpressionNestingLimit,
        ParseMemoryLimit = Math.Max(StatementMemoryBudget, MinimumParseMemoryLimit),
    };

    /// <summary>Gets or sets a dedicated spill directory. File engines default to RootPath/.cohesion-temp;
    /// an override must remain below RootPath, with a first segment no database could take (a leading dot is safe) and without
    /// link components. In-memory engines have no spill space unless set.</summary>
    /// <remarks>One directory belongs to one spilling engine; choose a different TempDirectory for
    /// each engine. A lease conflict warns at startup and refuses a later spill with CK05005.
    /// Unix directories are created 0700, files 0600; group/other-writable directories are refused.
    /// On Windows an explicit directory keeps its inherited ACL. Data is unencrypted. Unix runs survive a kill until the next sweep; Windows
    /// deletes runs on process exit. Power loss can leave runs on every OS. OS backups of RootPath can capture live temp files.
    /// File engines reserve about 1.29 GiB per open database at defaults. For N = max(1, open databases),
    /// C = 1 MiB + N * (BufferPoolCapacity + resolved JournalSizeLimit +
    /// reclamation bracket bytes for 32 pages), the floor is C + max(1 MiB, ceil(C / 4)).
    /// An in-memory engine reserves only 1 MiB on this volume.</remarks>
    public FileSystemPath? TempDirectory { get; set; }

    /// <summary>Gets or sets the engine's physical temporary-byte quota. Null fixes the quota at
    /// min(10 GiB, 25% of available volume bytes), measured after startup sweeping; an unavailable probe uses zero until the first run retries.
    /// Zero refuses all growth. Must be nonnegative. The live free-space floor always applies.
    /// Queries share the quota with the undo that transactions keep past 64 MiB each.</summary>
    public long? TempSpaceQuota { get; set; }

    /// <summary>
    /// Gets or sets the statement's physical temporary-byte quota. Null uses a quarter of the engine's
    /// quota (see <see cref="TempSpaceQuota"/>), and at least four times <see cref="StatementMemoryBudget"/>,
    /// saturating at Int64.MaxValue. Zero refuses growth. Must be nonnegative.
    /// Eligible root SELECT and CTAS source-root sorts, plain fixed-state hash aggregation, unordered hash DISTINCT,
    /// hash joins and retained normalized join buffers spill. Their source, partition, index and sort files share this quota.
    /// Building a full-text or spatial index over more entries than the memory budget admits also sorts in these files.
    /// UPDATE and DELETE of many rows keep the places of these rows in them.
    /// Sealing a hash join releases consumed input pages as the packed index grows. Allow up to 48 additional
    /// pages for merge inputs and rounding, plus the chunk directory and any staged inputs of the statement.
    /// </summary>
    /// <remarks>Arena consolidation can raise CK05002 and can set the statement's peak in nested FULL joins.
    /// Optional arenas yield only if their total extra plus free memory can satisfy the reservation.
    /// An impossible reservation retains CS05067 without temp writes.</remarks>
    public long? StatementTempSpaceQuota { get; set; }

    /// <summary>
    /// Gets or sets the checkpoint time backstop: the longest a database whose
    /// journal received records waits for a checkpoint, which durably flushes its pages and
    /// truncates its journal. Defaults to 5 minutes, PostgreSQL's <c>checkpoint_timeout</c>;
    /// under load <see cref="CheckpointJournalSize"/> triggers checkpoints first. An idle file set
    /// is not checkpointed by time.
    /// </summary>
    public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets the journal size, in bytes, that triggers a checkpoint of a file set:
    /// 256 MiB by default, zero to rely on <see cref="CheckpointInterval"/> alone. It bounds the
    /// journal's disk use and the work a recovery replays. Must not be negative.
    /// </summary>
    /// <remarks>
    /// PostgreSQL triggers on WAL volume too (<c>max_wal_size</c>, 1 GB, about eight times its
    /// 128 MB <c>shared_buffers</c>). Cohesion keeps that ratio to its 32 MiB pool, and its sharp
    /// checkpoint truncates at once rather than spreading over the next cycle, so the size is close
    /// to the journal's bound: writes that land before the checkpoint runs overshoot it, and a
    /// single bracket can overshoot it. A checkpoint can run between INSERT SELECT batches. A recovery
    /// replays 5 to 8 ms per MB from a warm file cache in storage format 3 (Storage DESIGN.md,
    /// "Measurements (#1253)"), about two seconds at the bound. An in-memory database holds its
    /// journal in memory: up to the size, and briefly up to twice the size while the in-memory
    /// buffer doubles past it, until the checkpoint's truncation releases the buffer.
    /// </remarks>
    public long CheckpointJournalSize { get; set; } = 256L * 1024 * 1024;

    /// <summary>
    /// Gets or sets how long the checkpoint, page write-back, write-ahead flush or version-purge
    /// worker's failures of one database must persist before the engine takes that database offline
    /// (owner decisions 25 of 2026-10-06 and 42 of 2026-10-07), across at least
    /// <see cref="WorkerFailureMinimumPasses"/> failed passes in a row. Defaults to
    /// <see cref="DatabaseEngine.DefaultWorkerFailureWindow"/> (one hundred seconds, the window
    /// Neo4j's ten failures span at its ten-second checkpoint check). The window is time, measured
    /// from the first failed pass of the database's current streak, so every worker gives up about
    /// that long after its first failure whatever its pace: a failing checkpoint, page write-back or
    /// write-ahead flush after about a hundred seconds, a deferred undo on its tenth retry (about
    /// 102 s), and a version purge's full pass, retried a backoff after each failure rather than at the
    /// next <see cref="MaintenanceInterval"/> (owner decision 46), after about 101 s. Widen it to ride out a longer device outage, or narrow it
    /// to give up sooner. Must be positive and at most
    /// <see cref="DatabaseEngine.MaximumWorkerFailureWindow"/>.
    /// </summary>
    /// <remarks>
    /// An offline database refuses every operation with <c>CS04004</c> until it is reopened
    /// (<see cref="SqlDatabaseEngine.OpenDatabaseAsync(DatabaseName, System.Threading.CancellationToken)"/>),
    /// whose recovery reads its journal; a hosted engine is reopened by the hosting module with
    /// backoff. A pass that finishes the database's work ends the streak, and the window starts
    /// again at the next failure.
    /// </remarks>
    public TimeSpan WorkerFailureWindow { get; set; } = DatabaseEngine.DefaultWorkerFailureWindow;

    /// <summary>
    /// Gets or sets how many failed passes in a row a worker's failures of one database must span,
    /// besides lasting <see cref="WorkerFailureWindow"/>, before the engine takes that database
    /// offline (owner decision 42 of 2026-10-07). Defaults to
    /// <see cref="DatabaseEngine.DefaultWorkerFailureMinimumPasses"/> (three), so a worker that visits
    /// a failing database seldom, or whose one attempt outlasted the window, retries it before the
    /// engine gives up. Several failures one pass reports count once. Must be at least one.
    /// </summary>
    public int WorkerFailureMinimumPasses { get; set; } = DatabaseEngine.DefaultWorkerFailureMinimumPasses;

    /// <summary>
    /// Gets or sets the journal admission limit in bytes. With a checkpoint pending,
    /// new physical write brackets pause at half this limit until a checkpoint succeeds.
    /// Zero resolves to four times CheckpointJournalSize (1 GiB at its default, or with
    /// the size trigger disabled). Must be nonnegative and, when set, at least CheckpointJournalSize.
    /// </summary>
    /// <remarks>The pause keeps the database online and health Degraded. In-flight brackets and undo can finish;
    /// a single huge bracket can still overshoot. Storage-safety failures retain their offline fence.</remarks>
    public long JournalSizeLimit { get; set; }

    /// <summary>
    /// Gets or sets the buffer pool capacity of each database's data file set, in bytes: a whole
    /// number of 8 KiB pages, at least 1 MiB. Defaults to 32 MiB (4,096 pages).
    /// </summary>
    /// <remarks>
    /// The pool allocates its page buffers as pages are first loaded, so a database costs up to
    /// this much memory, plus about 160 bytes of bookkeeping per
    /// resident page (0.6 MiB at 4,096 pages), once it touched that many pages. A 4 MiB index did not fit the previous 128-page
    /// default, and random inserts into it paid a steal and a reload per touch (#1236, #1254).
    /// </remarks>
    public long BufferPoolCapacity { get; set; } = 32L * 1024 * 1024;

    /// <summary>
    /// Gets or sets the cadence of the engine's page write-back worker: how often a
    /// paced batch of dirty pages is written back between checkpoints.
    /// </summary>
    public TimeSpan PageWriteBackInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets or sets the maximum number of dirty pages the page write-back worker
    /// writes per pass, per storage file set.
    /// </summary>
    public int PageWriteBackBatchSize { get; set; } = 16;

    /// <summary>
    /// Gets or sets the interval between full version purge passes. Each pass also
    /// sweeps the indexes. Old rows left in a round and leaves reported by deletes
    /// get earlier visits. This interval bounds the wait of the index worker.
    /// </summary>
    public TimeSpan MaintenanceInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets or sets the delay before the first retry of a rolled-back writer's undo that failed
    /// (#1226): 100 ms, doubling after each failed retry up to <see cref="MaintenanceInterval"/>.
    /// Internal: tests that drive the purge pass themselves set it out of their way.
    /// </summary>
    internal TimeSpan DeferredUndoRetryDelay { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Gets or sets the clock the engine measures <see cref="WorkerFailureWindow"/> on; the system
    /// clock when null. Internal: this assembly's tests set a clock they move by hand, so a test
    /// crosses the window without waiting for it (owner decision 42).
    /// </summary>
    internal TimeProvider? TimeProvider { get; set; }

    /// <summary>
    /// Gets or sets how many levels a SQL expression may nest in a statement this engine executes
    /// (#1151): the deepest expression tree, in which a chain of <c>AND</c> (or <c>OR</c>) terms is
    /// one level however many terms it has, and the deepest grouping parentheses. Deeper text is a
    /// parse failure (<c>CS00006</c>) before anything executes. Defaults to
    /// <see cref="SqlQueryParserOptions.DefaultExpressionNestingLimit"/> (256) and must lie within
    /// <see cref="SqlQueryParserOptions.MinimumExpressionNestingLimit"/> (32) and
    /// <see cref="SqlQueryParserOptions.MaximumExpressionNestingLimit"/> (4096), which
    /// <see cref="SqlDatabaseEngine.Create"/> checks.
    /// </summary>
    /// <remarks>
    /// The engine parses statement text, including every statement a wire client sends, with this
    /// limit, and refuses a typed request whose statement nests deeper
    /// (<see cref="SqlQueryStatement.ExpressionNestingDepth"/>). A typed request parses at the
    /// default limit unless its caller passes this one, through
    /// <see cref="SqlQueryRequest.FromSql(string, System.Collections.Generic.IReadOnlyDictionary{string, object?}?, SqlQueryParserOptions?)"/>
    /// or a <see cref="SqlQueryParser"/> of its own. A higher limit admits deeper
    /// statements but not more stack: a statement within the limit that needs more stack than the
    /// executing thread has left fails with <c>CS05004</c> (ISO SQLSTATE 54001), never a crash.
    /// Definitions the engine persists are read back at the highest limit, so a database written
    /// under one limit opens under any other.
    /// </remarks>
    public int ExpressionNestingLimit { get; set; } = SqlQueryParserOptions.DefaultExpressionNestingLimit;

    /// <summary>
    /// Gets or sets the root directory where per-database files are created.
    /// New Unix roots use mode 0700. Existing Unix roots with no group write or access to others
    /// are admitted unchanged; setuid, setgid and sticky bits are not checked. A wider root holding
    /// only engine data from any model, interrupted file sets, .DS_Store files, the default
    /// .cohesion-temp directory or the configured temp directory and its ancestors is tightened to
    /// exactly 0700 with a warning. Foreign entries, a failed inspection or a failed mode change refuse with CK06007,
    /// naming the entry or account failure and a chmod/RootPath remedy. New Windows roots grant
    /// inheritable full control only to the current user, SYSTEM and Administrators with inheritance
    /// disabled; missing parents inherit normally. Existing Windows roots are used unchanged.
    /// </summary>
    /// <remarks>
    /// When <see cref="StorageStrategy"/> is null and <see cref="RootPath"/> is provided,
    /// a file-based strategy is used automatically. When both are null, an in-memory
    /// strategy is used.
    /// While this engine has a database open on disk, another engine or process that tries
    /// to open it gets CK06008. The claim ends when the database closes or the process exits.
    /// </remarks>
    public FileSystemPath? RootPath { get; set; }

    /// <summary>
    /// Gets or sets the storage strategy for creating and opening database storage.
    /// </summary>
    /// <remarks>
    /// When null, the engine selects a default strategy based on <see cref="RootPath"/>:
    /// file-based if a path is provided, or in-memory otherwise. Internal (concrete-types plan,
    /// D9): the strategy base is internal, and this assembly's tests set their crash-capture and
    /// fault-injecting doubles here through the test-only grant.
    /// </remarks>
    internal SqlStorageStrategy? StorageStrategy { get; set; }

    /// <summary>
    /// Copies every option, the internal ones included, into a new object: what an engine keeps, so
    /// a later change to the caller's options cannot reach the running engine
    /// (<see cref="SqlDatabaseEngine.Create"/> and <see cref="SqlDatabaseEngineBuilder.Build"/>).
    /// </summary>
    /// <returns>The copy.</returns>
    /// <remarks>
    /// A new option is added here too: <c>SqlEngineProvisioningTests</c> sets every option to a value
    /// other than its default, checks that the engine kept each one, and counts the public ones.
    /// </remarks>
    internal SqlDatabaseEngineOptions Snapshot() => new()
    {
        Durability = Durability,
        GroupCommitWindow = GroupCommitWindow,
        StatementTimeout = StatementTimeout,
        LockTimeout = LockTimeout,
        StatementMemoryBudget = StatementMemoryBudget,
        TempDirectory = TempDirectory,
        TempSpaceQuota = TempSpaceQuota,
        StatementTempSpaceQuota = StatementTempSpaceQuota,
        CheckpointInterval = CheckpointInterval,
        CheckpointJournalSize = CheckpointJournalSize,
        WorkerFailureWindow = WorkerFailureWindow,
        WorkerFailureMinimumPasses = WorkerFailureMinimumPasses,
        JournalSizeLimit = JournalSizeLimit,
        BufferPoolCapacity = BufferPoolCapacity,
        PageWriteBackInterval = PageWriteBackInterval,
        PageWriteBackBatchSize = PageWriteBackBatchSize,
        MaintenanceInterval = MaintenanceInterval,
        UndoLedgerLimit = UndoLedgerLimit,
        UndoMemoryLimit = UndoMemoryLimit,
        DeferredUndoRetryDelay = DeferredUndoRetryDelay,
        TimeProvider = TimeProvider,
        ExpressionNestingLimit = ExpressionNestingLimit,
        RootPath = RootPath,
        StorageStrategy = StorageStrategy,
    };

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.SqlDatabaseEngineOptions _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.SqlDatabaseEngineOptions value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Storage.StorageCommitDurability? Durability => _target.Durability;
        public global::System.TimeSpan GroupCommitWindow => _target.GroupCommitWindow;
        public global::System.TimeSpan StatementTimeout => _target.StatementTimeout;
        public global::System.TimeSpan LockTimeout => _target.LockTimeout;
        public long StatementMemoryBudget => _target.StatementMemoryBudget;
        public global::System.IO.FileSystemPath? TempDirectory => _target.TempDirectory;
        public long? TempSpaceQuota => _target.TempSpaceQuota;
        public long? StatementTempSpaceQuota => _target.StatementTempSpaceQuota;
        public global::System.TimeSpan CheckpointInterval => _target.CheckpointInterval;
        public long CheckpointJournalSize => _target.CheckpointJournalSize;
        public global::System.TimeSpan WorkerFailureWindow => _target.WorkerFailureWindow;
        public int WorkerFailureMinimumPasses => _target.WorkerFailureMinimumPasses;
        public long JournalSizeLimit => _target.JournalSizeLimit;
        public global::System.TimeSpan PageWriteBackInterval => _target.PageWriteBackInterval;
        public int PageWriteBackBatchSize => _target.PageWriteBackBatchSize;
        public global::System.TimeSpan MaintenanceInterval => _target.MaintenanceInterval;
        public int ExpressionNestingLimit => _target.ExpressionNestingLimit;
        public global::System.IO.FileSystemPath? RootPath => _target.RootPath;
    }
}
