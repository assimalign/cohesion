using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database;

/// <summary>
/// The base of every database engine: a data machine that manages logical databases, owns its
/// background workers and the servers composed beneath it, and is disposed once.
/// </summary>
/// <remarks>
/// <para>
/// <b>An engine is a data machine, not a service.</b> It is operational from creation: a leaf
/// attaches its built-in workers from its constructor (<see cref="AttachWorker"/>), and each one
/// starts pumping on a dedicated background thread the engine owns. Disposal is the one lifecycle
/// transition, in a fixed order the base owns: the servers composed beneath the engine are disposed
/// (last attached first), the worker pumps are stopped and joined, the workers are disposed (last
/// attached first), and then the leaf closes its databases (<see cref="DisposeAsyncCore"/>). Every
/// step runs whatever an earlier one threw, and the failures are reported together. Disposal is
/// idempotent.
/// </para>
/// <para>
/// <b>Composition is attached, then frozen.</b> A leaf's internal build path attaches the workers
/// and servers composed for it (<see cref="AttachWorker"/>, <see cref="AttachServer"/>) and then
/// calls <see cref="CompleteComposition"/>; an attach after that, or after disposal, throws. The
/// products belong to the engine from the moment they are attached. A server must front this
/// engine, and no product is attached twice.
/// </para>
/// <para>
/// <b>A database closed outside the engine is forgotten</b> (owner decision 33 of 2026-10-06,
/// #1289). A holder may dispose a database directly, or through a session's database; when that
/// close ends, the database tells its engine, and the leaf stops tracking it
/// (<see cref="ForgetClosedDatabaseCore"/>), so a later <see cref="OpenDatabaseAsync"/> opens it
/// again from its files. Until the close ends the leaf still tracks the closing database, so its
/// workers keep skipping a closed one; <see cref="OpenDatabaseAsync"/> waits for such a close to
/// end before it opens the database again, <see cref="TryGetDatabase"/> does not report it, and
/// the leaf's own disposal of a database (a drop, a reopen after going offline, the engine's
/// disposal) waits for a close a holder started, so nothing reuses the database's files while
/// its close still runs.
/// </para>
/// <para>
/// <b>State.</b> <see cref="State"/> is folded from the engine's own life and its workers (#1268):
/// <see cref="EngineState.Disposed"/> once disposal started, <see cref="EngineState.Faulted"/>
/// while a worker holds a failure it has not worked off (<see cref="DatabaseEngineWorker.Fault"/>)
/// or a worker's loop escaped, and <see cref="EngineState.Running"/> otherwise. An offline database
/// is not a worker failure; <see cref="OfflineDatabases"/> lists it. A worker failure is either one
/// database's or the engine's as a whole, and the engine tells the two apart (owner decision 42 of
/// 2026-10-07): <see cref="HasFailingWorker"/> says whether a worker whose failures can take a
/// database offline holds a failure of a named database, and <see cref="HasEngineWideFailure"/>
/// whether one holds a failure no database owns, so a server can refuse only the database whose
/// work fails.
/// </para>
/// <para>
/// <b>Persistent worker failures take a database offline</b> (owner decisions 25 of 2026-10-06 and
/// 42 of 2026-10-07). When a checkpoint, page write-back, write-ahead flush or version-purge worker
/// keeps failing on one database for at least <see cref="WorkerFailureWindow"/> and across at least
/// <see cref="WorkerFailureMinimumPasses"/> failed passes in a row, or the database's journal passes
/// the engine's cap while its checkpoints keep failing, the engine gives up on that database: the
/// leaf takes it offline (<see cref="TakeDatabaseOfflineCore"/>) through the same machinery a failed
/// durable flush uses (#1243), with a storage cause that names the worker or the cap, and every
/// later operation on it is refused with the model's offline code until it is reopened. Neo4j
/// panics a database the same way once its checkpoint fails ten times in a row
/// (<c>community/kernel/src/main/java/org/neo4j/wal/checkpoint/CheckPointScheduler.java:41-75</c>,
/// <c>community/monitoring/src/main/java/org/neo4j/monitoring/DatabaseHealth.java:74-85</c>); until
/// then each failure is retried a second later, as PostgreSQL's background workers do
/// (<c>src/backend/postmaster/checkpointer.c:286-345</c>). Only that database goes offline: the
/// workers keep serving the engine's other databases, and a database already offline or closed is
/// never counted.
/// </para>
/// <para>
/// <b>The give-up never runs on a worker's thread.</b> Taking a database offline latches its
/// journal under the journal's lock, which a durable flush holds for as long as its fsync takes. A
/// worker that took a database offline on its own thread would therefore wait out a hung fsync of
/// that database, and every other database the worker serves would wait with it, the very stall
/// the checkpoint lanes isolate (#1268). The engine queues the give-up to the thread pool instead,
/// one at a time per database, and the worker's pass goes on at once. Once the database is offline
/// the engine forgets every worker's failure record of it, as it does whenever a database of the
/// engine closes, so the engine reports <see cref="EngineState.Running"/> again at once, and a
/// reopened database counts its failures from one. The engine's disposal waits for a give-up still
/// running before it closes its databases.
/// </para>
/// <para>
/// <b>Shape (concrete-types plan, phase 3, #1259).</b> Every public member is non-virtual and owns
/// the argument, disposed and cancellation checks before it calls a protected core, except that
/// <see cref="OpenDatabases"/> and <see cref="FailedOpens"/> remain readable after disposal.
/// Open inventory filters closing instances from its non-opening core snapshot.
/// <see cref="OfflineDatabases"/> is abstract public state the leaf computes. The leaves
/// live in the model assemblies, so the constructor is <c>protected</c>. A leaf re-exposes its
/// typed database with <c>new</c> members that await the public members here, never the cores.
/// The hosting layer composes every model through this base (concrete-types plan, phase 6, #1262).
/// </para>
/// <para>
/// <b>One operation per name.</b> The base runs one create, open or drop core of a database name
/// at a time, and the cores of different names side by side, so a long recovery of one database
/// delays no other one. A create and a drop run on their caller's thread. An open runs on a thread
/// of its own, and all callers that want the database meanwhile share it; each of them waits with
/// its own token. As many opens run at once as the machine has processors, at least two, and the
/// others wait in the order in which they came. The disposal refuses new operations, cancels the
/// opens that run, and waits for every operation before it stops the workers.
/// </para>
/// </remarks>
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract class DatabaseEngine : IAsyncDisposable, IDisposable
{
    /// <summary>Gets the immutable snapshot of the last failed opens of stored databases.</summary>
    /// <remarks>
    /// Contains names refused by the open core, excluding absence, name-validation errors, engine
    /// disposal and failures of an open that was cancelled. Successful open, create or drop and
    /// a missing-database result clear the name. Reading takes no lock, performs no I/O, and returns empty after disposal.
    /// </remarks>
    public IReadOnlyList<DatabaseOpenFailure> FailedOpens => IsDisposed ? Array.Empty<DatabaseOpenFailure>() : Volatile.Read(ref _failedOpens);

    /// <summary>
    /// Gets a read-only snapshot of only the databases already open, including offline instances.
    /// </summary>
    /// <remarks>
    /// Never opens, reopens or waits for a database, takes no engine lock, and excludes instances
    /// whose close has started. Stored databases this process has not opened are absent. A disposed
    /// engine returns an empty list. The returned list never exposes the leaf's snapshot array.
    /// </remarks>
    public IReadOnlyList<DatabaseInstance> OpenDatabases
    {
        get
        {
            var result = new List<DatabaseInstance>();
            if (!IsDisposed)
            {
                foreach (var database in GetOpenDatabasesCore())
                {
                    if (!database.IsClosing)
                    {
                        database.MarkExposed();
                        result.Add(database);
                    }
                }
                if (IsDisposed) { result.Clear(); }
            }
            return result.AsReadOnly();
        }
    }

    /// <summary>Reads the leaf's published instance snapshot without locks, I/O or lifecycle work.</summary>
    /// <returns>The current instances; the base filters closing instances and copies the collection.</returns>
    protected abstract IReadOnlyList<DatabaseInstance> GetOpenDatabasesCore();

    /// <summary>
    /// Configures journal admission for the database's storage and attaches its live state to the database.
    /// </summary>
    /// <param name="database">The newly constructed database, before publication to callers.</param>
    /// <param name="journalSizeLimit">The engine's resolved journal limit in bytes, or zero to disable the backstop.</param>
    /// <param name="storage">The database's storage.</param>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> or <paramref name="storage"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The limit is negative.</exception>
    /// <exception cref="InvalidOperationException">Admission was already configured for this database.</exception>
    protected void ConfigureJournalAdmission(DatabaseInstance database, long journalSizeLimit, Storage.Storage storage)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentOutOfRangeException.ThrowIfNegative(journalSizeLimit);
        var admission = TransactionCheckpointInterlock.ForStorage(storage);
        database.AttachJournalAdmission(admission);
        admission.JournalSizeLimit = journalSizeLimit;
        bool closing;
        // Root _sync protects only membership. It never spans gate notifications, model work or
        // joins.
        lock (_sync)
        {
            closing = IsDisposed || database.IsClosing;
            if (!closing) { _journalAdmissions.Add(database, admission); }
        }
        if (closing) { admission.JournalSizeLimit = 0; }
    }

    internal void DetachJournalAdmission(DatabaseInstance database)
    {
        lock (_sync) { _journalAdmissions.Remove(database); }
    }

    /// <summary>
    /// The fewest failed passes in a row of one database that the engine gives up on when its
    /// options state none: three (owner decision 42 of 2026-10-07). See
    /// <see cref="WorkerFailureMinimumPasses"/>.
    /// </summary>
    /// <remarks>
    /// The window does the work at every worker's pace (<see cref="DefaultWorkerFailureWindow"/>);
    /// the minimum is there for the slow ones. A worker that visits a failing database seldom, or
    /// whose one attempt took long, can see the window pass after one or two failures: a deferred
    /// undo on its doubling backoff, a checkpoint that hung on its lane for longer than the window
    /// before it failed. Three failed passes in a row mean the failure was retried,
    /// twice, before the database goes offline. The journal cap (owner decision 41) needs two
    /// failed checkpoints in a row and is not held back by this minimum.
    /// </remarks>
    public const int DefaultWorkerFailureMinimumPasses = 3;

    // The operation names DatabaseOperationFailed writes (event-sources plan, event 13).
    private const string createOperation = "Create";
    private const string openOperation = "Open";
    private const string dropOperation = "Drop";

    // The value DatabaseOpened's table of reported instances holds for each key.
    private static readonly object _reportedOpenMarker = new();

    private readonly string _name;
    private readonly EngineModel _model;
    private readonly TimeSpan _workerFailureWindow;
    private readonly int _workerFailureMinimumPasses;
    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();

    // One create, open or drop of a name at a time, and different names side by side. An operation
    // publishes its outcome in _failedOpens before it gives the name back.
    private readonly DatabaseOperations _operations;

    // Guards the changes of the snapshot below. Nothing else runs under it.
    private readonly object _failedOpensSync = new();
    private IReadOnlyList<DatabaseOpenFailure> _failedOpens = Array.Empty<DatabaseOpenFailure>();
    private readonly List<DatabaseEngineWorker> _workers = [];
    private readonly List<DatabaseServer> _servers = [];
    // Weak keys also cover a model's construction failure after admission was
    // attached but before the instance was published to its database registry.
    private readonly ConditionalWeakTable<DatabaseInstance, TransactionCheckpointInterlock> _journalAdmissions = new();
    private readonly List<Thread> _threads = [];
    private readonly CancellationTokenSource _stop = new();

    // The give-ups queued to the thread pool, one per database at most, each until it ended
    // (owner decision 25): the disposal waits for them before the leaf closes its databases.
    private readonly ConcurrentDictionary<string, Task> _givingUp = new(StringComparer.OrdinalIgnoreCase);

    // The inventories as published to readers: replaced whole on every attach, so a reader never
    // enumerates a list being changed.
    private IReadOnlyList<DatabaseEngineWorker> _workerView = [];
    private IReadOnlyList<DatabaseServer> _serverView = [];

    // The last exception that escaped a worker's Run: its pump ran it again after the backoff, and
    // the engine reports Faulted until it is disposed, because it cannot tell when such a worker
    // is healthy again. DatabaseEngineWorker's loop lets nothing escape, so this stays null for
    // every worker the base can attach; the frame is kept so the pump never ends early.
    private Exception? _workerRunFault;
    private bool _composed;
    private int _disposed;

    // The database instances a traced open reported (DatabaseOpened, event-sources plan event 10),
    // so concurrent opens that share one instance write it once. Created by the first traced open;
    // null while nobody listens. The keys are weak: a closed instance leaves with its last holder.
    private ConditionalWeakTable<DatabaseInstance, object>? _reportedOpens;

    /// <summary>
    /// Initializes a new engine with its name and its data model, and the default worker failure
    /// window and minimum (<see cref="DefaultWorkerFailureWindow"/>,
    /// <see cref="DefaultWorkerFailureMinimumPasses"/>), measured by the system clock.
    /// </summary>
    /// <param name="name">The logical name of the engine instance.</param>
    /// <param name="model">The data model the engine implements.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null, empty or white space.</exception>
    protected DatabaseEngine(string name, EngineModel model)
        : this(name, model, DefaultWorkerFailureWindow, DefaultWorkerFailureMinimumPasses)
    {
    }

    /// <summary>
    /// Initializes a new engine with its name, its data model, and when it gives up on a database
    /// whose worker failures persist (owner decision 42 of 2026-10-07).
    /// </summary>
    /// <param name="name">The logical name of the engine instance.</param>
    /// <param name="model">The data model the engine implements.</param>
    /// <param name="workerFailureWindow">
    /// How long a worker's failures of one database must persist before the engine takes the
    /// database offline (<see cref="WorkerFailureWindow"/>): positive, and at most
    /// <see cref="MaximumWorkerFailureWindow"/>.
    /// </param>
    /// <param name="workerFailureMinimumPasses">
    /// How many failed passes in a row those failures must span at least
    /// (<see cref="WorkerFailureMinimumPasses"/>): at least one.
    /// </param>
    /// <param name="timeProvider">
    /// The clock that measures the window; <see cref="TimeProvider.System"/> when null. A model's
    /// tests pass a clock they move by hand, so a test crosses the window without waiting for it.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null, empty or white space.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="workerFailureWindow"/> is not positive or is longer than
    /// <see cref="MaximumWorkerFailureWindow"/>; or <paramref name="workerFailureMinimumPasses"/> is
    /// less than one.
    /// </exception>
    protected DatabaseEngine(string name, EngineModel model, TimeSpan workerFailureWindow, int workerFailureMinimumPasses, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(workerFailureWindow, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(workerFailureWindow, MaximumWorkerFailureWindow);
        ArgumentOutOfRangeException.ThrowIfLessThan(workerFailureMinimumPasses, 1);
        _name = name;
        _model = model;
        _workerFailureWindow = workerFailureWindow;
        _workerFailureMinimumPasses = workerFailureMinimumPasses;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _operations = new DatabaseOperations(this, OpenEnteredAsync, DatabaseOperations.DefaultOpenLimit);
        DatabaseEventSource.Log.EngineCreated(this);
    }

    /// <summary>
    /// Gets how long a database's worker failures persist before an engine whose options state no
    /// window gives up on it: one hundred seconds, the window Neo4j tolerates checkpoint failures
    /// for (owner decisions 35 and 42 of 2026-10-07). See <see cref="WorkerFailureWindow"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Neo4j panics a database after ten consecutive checkpoint failures
    /// (<c>MAX_CONSECUTIVE_FAILURES_TOLERANCE</c>,
    /// <c>community/kernel/src/main/java/org/neo4j/wal/checkpoint/CheckPointScheduler.java:41-42</c>),
    /// and it checks for a checkpoint every ten seconds by default
    /// (<c>DEFAULT_CHECKING_FREQUENCY_MILLIS</c>,
    /// <c>community/kernel/src/main/java/org/neo4j/wal/checkpoint/CheckPointThreshold.java:40</c>),
    /// so its ten failures span about a hundred seconds. A device that stops answering for less
    /// than that (a storage path failover, say) therefore leaves the databases it holds online,
    /// and a hosted application reopens one that went offline once the device answers again (owner
    /// decision 22). An engine that must ride out longer outages widens its window; one that must
    /// give up sooner narrows it.
    /// </para>
    /// <para>
    /// The window is time, not a count of passes, so every worker keeps it whatever its pace.
    /// Owner decision 35 kept Neo4j's window as a hundred failed passes, which is a hundred seconds
    /// only for a worker that visits a failing database once a second; a version purge's full
    /// pass, once per maintenance interval, took about a hundred minutes to give up, and a
    /// rolled-back writer's deferred undo, retried at 100 ms doubling up to that interval, about an
    /// hour and a half while the writer kept its locks. Decision 42 measures the window instead: a
    /// database goes offline at the first failed pass at least this long after its first, once
    /// <see cref="DefaultWorkerFailureMinimumPasses"/> passes in a row failed. At the defaults
    /// that is about a hundred seconds for the checkpoint, page write-back and write-ahead flush
    /// workers, about 102 s for a deferred undo (its tenth retry) and about 101 s for a failing
    /// version purge's full pass, which the model engines retry a backoff after each failure (owner
    /// decision 46; two minutes, its third pass, while they retried it only at the next interval).
    /// </para>
    /// </remarks>
    public static TimeSpan DefaultWorkerFailureWindow { get; } = TimeSpan.FromSeconds(100);

    /// <summary>
    /// Gets the longest <see cref="WorkerFailureWindow"/> an engine accepts:
    /// <see cref="int.MaxValue"/> milliseconds (about 24.8 days), the bound the area puts on its
    /// longest timers (<see cref="Storage.Storage.MaximumGroupCommitWindow"/>). An engine that
    /// should never give up on a failing database by time alone sets this window, or a minimum of
    /// passes no worker reaches.
    /// </summary>
    public static TimeSpan MaximumWorkerFailureWindow { get; } = TimeSpan.FromMilliseconds(int.MaxValue);

    /// <summary>
    /// Gets the logical name of this engine instance.
    /// </summary>
    public string Name => _name;

    /// <summary>
    /// Gets the data model this engine implements.
    /// </summary>
    public EngineModel Model => _model;

    /// <summary>
    /// Gets how long a checkpoint, page write-back, write-ahead flush or version-purge worker's
    /// failures of one database must persist before the engine takes that database offline (owner
    /// decisions 25 of 2026-10-06 and 42 of 2026-10-07), as the constructor set it from the
    /// engine's options.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The window is measured from the first failed pass of the database's current streak, on the
    /// engine's clock; the engine gives up at the first failed pass at least this long after it,
    /// once the streak also spans <see cref="WorkerFailureMinimumPasses"/> failed passes in a row.
    /// A streak lasts from a worker's first failure on the database to the pass that finishes the
    /// database's work again; a pass that skips the database while its failure backs off counts
    /// neither way, and keeps the streak's start.
    /// </para>
    /// <para>
    /// The clock keeps running while the database is only busy: a pass that leaves its work
    /// unfinished without a failure (a storage busy with a transaction, a checkpoint deferred to a
    /// running statement or still running on its lane) neither ends the streak nor stops its clock,
    /// so three failed passes with a long busy stretch between them reach the window (owner decision
    /// 42 review).
    /// </para>
    /// <para>
    /// A failure on a database already offline, or one its holder closed, is not counted, and the
    /// streak ends when the engine takes the database offline or the database closes, so a
    /// reopened database starts a new one.
    /// </para>
    /// </remarks>
    public TimeSpan WorkerFailureWindow => _workerFailureWindow;

    /// <summary>
    /// Gets how many failed passes in a row a worker's failures of one database must span, besides
    /// lasting <see cref="WorkerFailureWindow"/>, before the engine takes that database offline
    /// (owner decision 42 of 2026-10-07), as the constructor set it from the engine's options.
    /// </summary>
    /// <remarks>
    /// Several failures of one database that one pass reports count once, as a
    /// failed pass.
    /// </remarks>
    public int WorkerFailureMinimumPasses => _workerFailureMinimumPasses;

    /// <summary>
    /// Gets the clock that measures <see cref="WorkerFailureWindow"/>, as the constructor set it.
    /// </summary>
    internal TimeProvider TimeProvider => _timeProvider;

    /// <summary>
    /// Gets the observational state of the engine: <see cref="EngineState.Running"/> from creation,
    /// <see cref="EngineState.Faulted"/> while a background worker keeps failing (the engine keeps
    /// serving), and <see cref="EngineState.Disposed"/> once disposal started.
    /// </summary>
    /// <remarks>
    /// <see cref="EngineState.Faulted"/> folds two kinds of failure: one database's
    /// (<see cref="HasFailingWorker"/>) and the engine's as a whole
    /// (<see cref="HasEngineWideFailure"/>). A component that refuses work for a failing worker
    /// reads those, not the state, so a failure of one database refuses no other (owner decision 42
    /// of 2026-10-07).
    /// </remarks>
    public EngineState State
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return EngineState.Disposed;
            }

            if (Volatile.Read(ref _workerRunFault) is not null)
            {
                return EngineState.Faulted;
            }

            var workers = Volatile.Read(ref _workerView);
            for (int index = 0; index < workers.Count; index++)
            {
                if (workers[index].Fault is not null)
                {
                    return EngineState.Faulted;
                }
            }

            return EngineState.Running;
        }
    }

    /// <summary>
    /// Gets whether the engine has failed as a whole: a worker holds a failure no database owns (a
    /// pass that failed before it settled its databases, or a trigger wait that failed), or a
    /// worker's loop escaped. A point-in-time read.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While it is true the engine is <see cref="EngineState.Faulted"/>, and nothing tells which
    /// databases the failing work concerns, so a server that refuses work for a failing worker
    /// refuses it for every database (owner decision 42 of 2026-10-07): Blob's server refuses its
    /// start, new connections, handshakes and exchanges. It turns false once the failing worker's
    /// next pass runs to its end; an escaped loop keeps it true until the engine is disposed. It
    /// does not read disposal: <see cref="State"/> says that.
    /// </para>
    /// <para>
    /// A failure of one database is not the engine's as a whole: <see cref="HasFailingWorker"/>
    /// reports it for that database alone. Nor is a give-up of one database that the leaf could not
    /// complete (<see cref="TakeDatabaseOfflineCore"/> threw): the worker holds it in its
    /// <see cref="DatabaseEngineWorker.Fault"/>, so the engine stays
    /// <see cref="EngineState.Faulted"/>, but it concerns that database, whose record still names it
    /// (owner decision 42 review).
    /// </para>
    /// </remarks>
    public bool HasEngineWideFailure
    {
        get
        {
            if (Volatile.Read(ref _workerRunFault) is not null)
            {
                return true;
            }

            var workers = Volatile.Read(ref _workerView);
            for (int index = 0; index < workers.Count; index++)
            {
                if (workers[index].HoldsOwnFailure)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Gets whether a background worker of the engine whose failures can take a database offline
    /// (a checkpoint, page write-back, write-ahead flush or version-purge worker) holds a failure of
    /// the named database that it has not worked off yet: its work on the database failed, and no
    /// pass has finished that work since (owner decision 42 of 2026-10-07). A point-in-time read
    /// over the workers' failure records, the per-database part of <see cref="EngineState.Faulted"/>
    /// that can end with the database offline.
    /// </summary>
    /// <param name="name">The name of the database.</param>
    /// <returns>
    /// True while such a worker holds a failure of the database; false once a pass finished the
    /// database's work again, once the engine gave up on the database and took it offline, or the
    /// database closed (the engine then ends every worker's record of it), and for a database no
    /// such worker failed on. A database that went offline for a failure of its own storage (a
    /// failed durable flush, journal write or header write) keeps a worker's record until that
    /// worker's next pass, which skips the offline database and so ends it.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <remarks>
    /// <para>
    /// A server that refuses work for a failing worker reads this for the database a session or
    /// exchange targets, so it refuses that database alone while the engine's other databases are
    /// served: Blob's server does, with its model's code, until the failure ends or the engine
    /// gives up on the database, which is then refused as offline. The server checks that the
    /// database is online first, so an offline database is refused as offline even while a
    /// worker's record of it lingers. A failure of the engine as a whole is not a database's:
    /// <see cref="HasEngineWideFailure"/> reports it.
    /// </para>
    /// <para>
    /// An index-maintenance worker's failures do not count (owner decision 42 review): they cost
    /// space, not durability, and never take a database offline, so a refusal they caused would
    /// last for as long as the work kept failing. They still make the engine
    /// <see cref="EngineState.Faulted"/> and show in the worker's
    /// <see cref="DatabaseEngineWorker.Fault"/>.
    /// </para>
    /// <para>
    /// It does not check disposal, as <see cref="State"/> does not, so a server's gate can read it
    /// beside the state without racing the engine's disposal; the disposal closes the databases,
    /// which ends their records.
    /// </para>
    /// </remarks>
    public bool HasFailingWorker(DatabaseName name)
    {
        if (name.IsEmpty) { DatabaseFileNames.ThrowIfInvalid(name); }
        var workers = Volatile.Read(ref _workerView);
        for (int index = 0; index < workers.Count; index++)
        {
            var worker = workers[index];
            if (worker.TakesDatabasesOffline && worker.HoldsFailure(name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets the engine-owned background workers, in the order they were attached: a point-in-time
    /// snapshot, for observability.
    /// </summary>
    public IReadOnlyList<DatabaseEngineWorker> Workers => Volatile.Read(ref _workerView);

    /// <summary>
    /// Gets the servers composed beneath this engine, in the order they were attached. The engine
    /// owns their disposal; an application snapshots the list and drives start and stop.
    /// </summary>
    public IReadOnlyList<DatabaseServer> Servers => Volatile.Read(ref _serverView);

    /// <summary>
    /// Gets the names of the open databases that are offline: a durable flush, a journal drain or a
    /// file header write of theirs failed, or the engine gave up on them after a worker's failures
    /// persisted (<see cref="WorkerFailureWindow"/>), and every operation on them is refused until
    /// <see cref="OpenDatabaseAsync"/> reopens them. Empty while every open database is online; a
    /// point-in-time snapshot. <see cref="GetOfflineError"/> says what took one offline.
    /// </summary>
    /// <remarks>
    /// State the leaf computes from its storages, so the one abstract public member (rule 4 of
    /// <c>database-area.md</c>). An offline database does not change <see cref="State"/>.
    /// </remarks>
    public abstract IReadOnlyList<DatabaseName> OfflineDatabases { get; }

    /// <summary>
    /// Gets whether disposal of the engine has started.
    /// </summary>
    protected bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Creates a new logical database with the specified name.
    /// </summary>
    /// <param name="name">The name of the database to create.</param>
    /// <param name="cancellationToken">
    /// Observed before the database is created, and while the call waits for another create, open or
    /// drop of the same name.
    /// </param>
    /// <returns>The newly created database.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the core ran.</exception>
    /// <exception cref="DatabaseException">A database with the same name already exists.</exception>
    /// <exception cref="DatabaseCorruptionException">Storage integrity validation failed (CK06003), naming the database and affected page.</exception>
    public ValueTask<DatabaseInstance> CreateDatabaseAsync(DatabaseName name, CancellationToken cancellationToken = default)
        => CreateDatabaseAsync(name, creationState: null, cancellationToken);

    /// <summary>
    /// Creates a logical database with model-supplied state through the root lifecycle.
    /// </summary>
    /// <param name="name">The name of the database to create.</param>
    /// <param name="creationState">Opaque model-owned state passed unchanged to the core, or null for the model's defaults.</param>
    /// <param name="cancellationToken">
    /// Observed before the database is created, and while the call waits for another create, open or
    /// drop of the same name.
    /// </param>
    /// <returns>The newly created database.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the core ran.</exception>
    /// <exception cref="DatabaseException">A database with the same name already exists.</exception>
    /// <exception cref="DatabaseCorruptionException">Storage integrity validation failed (CK06003), naming the database and affected page.</exception>
    /// <remarks>
    /// The model validates its state before calling this member. The root owns the common guards
    /// and telemetry; it neither inspects nor stores the state. The default create passes null
    /// without allocating, and reentrant calls each carry their own state.
    /// </remarks>
    protected ValueTask<DatabaseInstance> CreateDatabaseAsync(DatabaseName name, object? creationState, CancellationToken cancellationToken = default)
    {
        if (name.IsEmpty) { DatabaseFileNames.ThrowIfInvalid(name); }
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        // Integrity translation applies with or without tracing; only an enabled source pays
        // for the timing (event-sources plan, D5 a).
        if (!DatabaseEventSource.Log.IsEnabled(EventLevel.Error, EventKeywords.None))
        {
            return CreateCheckedAsync(name, creationState, cancellationToken);
        }

        return CreateDatabaseTraced(name, creationState, cancellationToken);
    }

    /// <summary>
    /// Opens an existing logical database by name. A database that went offline, or that a holder
    /// closed outside the engine, is reopened: the returned instance is a new one, opened again
    /// from its files.
    /// </summary>
    /// <param name="name">The name of the database to open.</param>
    /// <param name="cancellationToken">
    /// Observed before the database is opened, and while the call waits. When other callers wait
    /// for the same open, the open goes on without this one. Otherwise the open is cancelled, and
    /// the call ends when the open has let go of the files. It returns the database when the open
    /// succeeds in spite of the cancellation.
    /// </param>
    /// <returns>The opened database.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the open ended.</exception>
    /// <exception cref="DatabaseNotFoundException">The database does not exist.</exception>
    /// <exception cref="DatabaseCorruptionException">Storage integrity validation failed (CK06003), naming the database and affected page.</exception>
    /// <remarks>
    /// A holder may close the database while the open runs. When the leaf's core hands back an
    /// instance whose close has started, the open waits for that close to end, after which the
    /// engine no longer tracks it (<see cref="ForgetClosedDatabaseCore"/>), and opens the
    /// database again (owner decision 33, #1289). The open never returns a closed instance.
    /// <para>
    /// The call returns at once for a database that is open. Otherwise the open runs on a thread of
    /// its own, beside the opens of other databases, and calls for the same database share it. They
    /// get the same database, or the same failure, which <see cref="FailedOpens"/> counts once.
    /// </para>
    /// </remarks>
    public ValueTask<DatabaseInstance> OpenDatabaseAsync(DatabaseName name, CancellationToken cancellationToken = default)
    {
        if (name.IsEmpty) { DatabaseFileNames.ThrowIfInvalid(name); }
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (!DatabaseEventSource.Log.IsEnabled(EventLevel.Error, EventKeywords.None))
        {
            return OpenUnclosedAsync(name, waitedForClose: null, cancellationToken);
        }

        return OpenDatabaseTracedAsync(name, cancellationToken);
    }

    /// <summary>
    /// Drops an existing logical database and its storage.
    /// </summary>
    /// <param name="name">The name of the database to drop.</param>
    /// <param name="cancellationToken">
    /// Observed before the database is dropped, and while the call waits for another create, open or
    /// drop of the same name.
    /// </param>
    /// <returns>A task that completes once the database is dropped.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the core ran.</exception>
    public ValueTask DropDatabaseAsync(DatabaseName name, CancellationToken cancellationToken = default)
    {
        if (name.IsEmpty) { DatabaseFileNames.ThrowIfInvalid(name); }
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (!DatabaseEventSource.Log.IsEnabled(EventLevel.Error, EventKeywords.None))
        {
            return DropCheckedAsync(name, cancellationToken);
        }

        return DropDatabaseTraced(name, cancellationToken);
    }

    /// <summary>
    /// Enumerates all open and stored databases, opening each through <see cref="OpenDatabaseAsync"/>.
    /// The engine checks disposal and cancellation when called.
    /// </summary>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <returns>Each database once, with its original spelling, in ordinal name order ignoring case.</returns>
    /// <exception cref="ObjectDisposedException">The engine was disposed before or during enumeration.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before or during enumeration.</exception>
    /// <exception cref="DatabaseException">A database open failed for a reason other than absence.</exception>
    /// <remarks>
    /// The engine combines open and stored names, ignoring case when removing duplicates. It skips
    /// a name only when the open throws <see cref="DatabaseNotFoundException"/>, as after a drop
    /// or an unfinished creation of a declared database. An unfinished creation of an undeclared
    /// database ends enumeration with the model's refusal, except in the Key-Value model, which skips
    /// it and names it in <see cref="FailedOpens"/>. Other failures also propagate.
    /// Opening a stored database can run recovery, and it can wait for a turn among the opens that
    /// run at once. Use
    /// <see cref="OpenDatabases"/> for a snapshot of open instances without recovery or I/O.
    /// </remarks>
    public IAsyncEnumerable<DatabaseInstance> GetDatabasesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return GetDatabasesCore(cancellationToken);
    }

    /// <summary>
    /// Looks up a database only among those already open. This method never opens a stored database.
    /// </summary>
    /// <param name="name">The name of the database.</param>
    /// <param name="database">When this method returns true, the database.</param>
    /// <returns>
    /// True when the database is open in the engine; otherwise false, for a database a holder is
    /// closing too (owner decision 33, #1289).
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public bool TryGetDatabase(DatabaseName name, [MaybeNullWhen(false)] out DatabaseInstance database)
    {
        if (name.IsEmpty) { DatabaseFileNames.ThrowIfInvalid(name); }
        ThrowIfDisposed();
        if (TryGetDatabaseCore(name, out database) && !database.IsClosing)
        {
            database.MarkExposed();
            return true;
        }

        database = null;
        return false;
    }

    /// <summary>
    /// Gets the storage error that took an open database offline, or null when the database is
    /// online, or not open in the engine: its <see cref="StorageOfflineException.Cause"/> says which
    /// device operation failed, or which background worker's work the engine gave up on, or that
    /// the journal passed the engine's cap. Every operation on the database is refused with the
    /// model's <see cref="DatabaseOfflineException"/>, whose inner exception this is.
    /// </summary>
    /// <param name="name">The name of the database.</param>
    /// <returns>The error, or null.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <remarks>
    /// The lookup companion of <see cref="OfflineDatabases"/>: a database it lists has an error
    /// here until it is reopened. A database a holder is closing is not open, so it has none.
    /// </remarks>
    public StorageOfflineException? GetOfflineError(DatabaseName name)
    {
        if (name.IsEmpty) { DatabaseFileNames.ThrowIfInvalid(name); }
        ThrowIfDisposed();
        return GetOfflineErrorCore(name);
    }

    /// <summary>
    /// Disposes the engine: its servers, then its workers' pumps and the workers, then the leaf's
    /// databases. Idempotent; a call made while disposal runs returns at once.
    /// </summary>
    /// <exception cref="AggregateException">One or more components failed to close; every step ran.</exception>
    public void Dispose() => Task.Run(async () => await DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();

    /// <summary>
    /// Disposes the engine: its servers (last attached first), then its workers' pumps, then the
    /// workers (last attached first), then the leaf's databases (<see cref="DisposeAsyncCore"/>).
    /// Work committed before disposal is durable when the task completes. Idempotent; a call made
    /// while disposal runs returns at once.
    /// </summary>
    /// <returns>A task that completes once the engine is disposed.</returns>
    /// <exception cref="AggregateException">One or more components failed to close; every step ran.</exception>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _failedOpens, Array.Empty<DatabaseOpenFailure>());

        long disposeStarted = DatabaseEventSource.Log.EngineDisposeStart(this);
        List<Exception>? failures = null;
        bool stopped = false;
        try
        {
            DatabaseServer[] servers;
            DatabaseEngineWorker[] workers;
            Thread[] threads;
            TransactionCheckpointInterlock[] admissions;
            lock (_sync)
            {
                servers = [.. _servers];
                workers = [.. _workers];
                threads = [.. _threads];
                admissions = _journalAdmissions.Select(static entry => entry.Value).ToArray();
            }

            // Disable the backstop before servers or worker joins so accepted
            // writers and mandatory cleanup can finish before storage closes.
            // Engine entry points reject new work; model operations and migration
            // intent discard must still drain before storage closes. Snapshot under
            // root _sync, then notify with no root/model lock held.
            foreach (var admission in admissions) { admission.JournalSizeLimit = 0; }

            try
            {
                // The servers below may wait for a login whose database still opens.
                _operations.Close();
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                (failures ??= []).Add(failure);
            }

            // Servers release their listeners and sessions before the workers or the storages go.
            for (int index = servers.Length - 1; index >= 0; index--)
            {
                try
                {
                    await servers[index].DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    (failures ??= []).Add(failure);
                }
            }

            // A create, open or drop that still runs ends before the workers do, because its commits
            // may wait for them. It either publishes its database, which the leaf closes below, or
            // closes it itself.
            await _operations.WhenIdleAsync().ConfigureAwait(false);

            try
            {
                _stop.Cancel();
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                // A cancellation callback must not skip the joins.
                (failures ??= []).Add(failure);
            }

            foreach (var thread in threads)
            {
                try
                {
                    thread.Join();
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    (failures ??= []).Add(failure);
                }
            }

            // A give-up a worker queued before its pump stopped ends before the databases close, so it
            // never takes a database offline while the leaf closes it. One queued after disposal
            // started finds the engine disposing and does nothing; a give-up never faults.
            foreach (var givingUp in _givingUp.Values)
            {
                await givingUp.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            // A worker may hold work of its own (a checkpoint left running on its lane); it ends
            // before the storages close. The engine owns every worker it attached, so it releases each
            // through the worker's internal entry point, which runs the worker's DisposeAsyncCore once
            // (concrete-types plan, row 7); nothing outside the engine can release an owned worker.
            for (int index = workers.Length - 1; index >= 0; index--)
            {
                try
                {
                    await workers[index].ReleaseAsync().ConfigureAwait(false);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    (failures ??= []).Add(failure);
                }
            }

            try
            {
                await DisposeAsyncCore().ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                (failures ??= []).Add(failure);
            }

            _stop.Dispose();
            if (failures is not null)
            {
                DatabaseEventSource.Log.EngineDisposeFailed(this, failures.Count, failures[0]);
            }

            DatabaseEventSource.Log.EngineDisposeStop(this, failures is null ? DatabaseResultStatus.Success : DatabaseResultStatus.Error, failures?.Count ?? 0, disposeStarted);
            stopped = true;
        }
        finally
        {
            // Every step catches what it throws except an OutOfMemoryException, which leaves the
            // disposal here; its stop still closes the activity the start opened.
            if (!stopped)
            {
                DatabaseEventSource.Log.EngineDisposeStop(this, DatabaseResultStatus.Error, failures?.Count ?? 0, disposeStarted);
            }
        }

        if (failures is not null)
        {
            throw new AggregateException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseEngineDisposeAsyncAggregate, _name), failures);
        }
    }

    /// <summary>
    /// Attaches a background worker to the engine and starts its pump on a dedicated background
    /// thread. The engine owns the worker from then on: it claims the worker before the pump
    /// starts, and stops the pump and releases the worker (its
    /// <see cref="DatabaseEngineWorker.DisposeAsyncCore"/> hook) when the engine is disposed.
    /// </summary>
    /// <param name="worker">The worker.</param>
    /// <exception cref="ArgumentNullException"><paramref name="worker"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    /// Composition was completed (<see cref="CompleteComposition"/>), the worker is already attached,
    /// another attached worker has the same name, or the worker is not free: another engine owns
    /// it, or it was released.
    /// </exception>
    protected void AttachWorker(DatabaseEngineWorker worker)
    {
        ArgumentNullException.ThrowIfNull(worker);
        lock (_sync)
        {
            ThrowIfDisposed();
            ThrowIfComposed();
            foreach (var existing in _workers)
            {
                if (ReferenceEquals(existing, worker))
                {
                    throw new InvalidOperationException(ErrorMessages.DatabaseEngineAttachWorkerFailure);
                }

                if (string.Equals(existing.Name, worker.Name, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseEngineAttachWorkerFailure2, worker.Name));
                }
            }

            // The claim comes before the pump starts, so no one can release the worker while its
            // pump runs, and a worker belongs to one engine: one another engine owns, or one already
            // released, is refused before it is pumped.
            if (!worker.TryClaim(this))
            {
                throw new InvalidOperationException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseEngineAttachWorkerFailure3, worker.Name));
            }

            var thread = new Thread(() => Pump(worker))
            {
                IsBackground = true,
                Name = worker.Name,
            };

            _workers.Add(worker);
            _threads.Add(thread);
            try
            {
                thread.Start();
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                _workers.Remove(worker);
                _threads.Remove(thread);

                // Not attached after all: free again, so the builder that refused it releases it.
                worker.Unclaim();
                throw;
            }

            Volatile.Write(ref _workerView, Array.AsReadOnly(_workers.ToArray()));
        }
    }

    /// <summary>
    /// Releases a worker no engine owns: a product a model's builder refused, or one a failed
    /// composition left unattached. It runs the worker's
    /// <see cref="DatabaseEngineWorker.DisposeAsyncCore"/> once, and does nothing on a worker an
    /// engine owns (that engine releases it after it stopped the worker's pump) or one already
    /// released.
    /// </summary>
    /// <param name="worker">The worker.</param>
    /// <returns>A task that completes once the worker's resources are released.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="worker"/> is null.</exception>
    /// <remarks>
    /// The worker has no public disposal (concrete-types plan, row 7): <see cref="Workers"/> is
    /// public, and a public release would let outside code release a worker whose pump still runs.
    /// A model's builder cannot reach the root's internals, so each model engine re-exposes this
    /// member internally and hands it to the builder's rollback.
    /// </remarks>
    protected static ValueTask ReleaseUnownedWorkerAsync(DatabaseEngineWorker worker)
    {
        ArgumentNullException.ThrowIfNull(worker);
        return worker.ReleaseUnownedAsync();
    }

    /// <summary>
    /// Attaches a server composed beneath the engine. The engine owns the server from then on and
    /// disposes it first when the engine is disposed; starting and stopping it is the application's.
    /// </summary>
    /// <param name="server">The server, which must front this engine.</param>
    /// <exception cref="ArgumentNullException"><paramref name="server"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    /// Composition was completed (<see cref="CompleteComposition"/>), the server fronts another
    /// engine, or it is already attached.
    /// </exception>
    protected void AttachServer(DatabaseServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        lock (_sync)
        {
            ThrowIfDisposed();
            ThrowIfComposed();
            if (!ReferenceEquals(server.Engine, this))
            {
                throw new InvalidOperationException(ErrorMessages.DatabaseEngineAttachServerFailure);
            }

            foreach (var existing in _servers)
            {
                if (ReferenceEquals(existing, server))
                {
                    throw new InvalidOperationException(ErrorMessages.DatabaseEngineAttachWorkerFailure);
                }
            }

            _servers.Add(server);
            Volatile.Write(ref _serverView, Array.AsReadOnly(_servers.ToArray()));
        }
    }

    /// <summary>
    /// Freezes the engine's composition: every later <see cref="AttachWorker"/> or
    /// <see cref="AttachServer"/> throws <see cref="InvalidOperationException"/>. Idempotent.
    /// </summary>
    protected void CompleteComposition()
    {
        bool completed;
        int workerCount;
        int serverCount;
        lock (_sync)
        {
            completed = !_composed;
            _composed = true;
            workerCount = _workers.Count;
            serverCount = _servers.Count;
        }

        // The first call froze the composition: written once, outside the lock.
        if (completed)
        {
            DatabaseEventSource.Log.EngineComposed(this, workerCount, serverCount);
        }
    }

    /// <summary>
    /// Throws <see cref="ObjectDisposedException"/> once disposal of the engine has started.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    protected void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>
    /// Creates a database whose name and engine state the create NVI checked.
    /// </summary>
    /// <param name="name">The name of the database; never empty.</param>
    /// <param name="creationState">The model-supplied state, unchanged; null selects model defaults.</param>
    /// <param name="cancellationToken">Not canceled when the call starts.</param>
    /// <returns>The newly created database.</returns>
    /// <remarks>
    /// Runs on the caller's thread. No other create, open or drop core of this name runs
    /// meanwhile, but cores of other names may. The core must not create, open or drop this name
    /// through the engine, because that call would wait for the core itself.
    /// </remarks>
    protected abstract ValueTask<DatabaseInstance> CreateDatabaseCoreAsync(DatabaseName name, object? creationState, CancellationToken cancellationToken);

    /// <summary>
    /// Opens, or reopens when it is offline, a database whose name and engine state
    /// <see cref="OpenDatabaseAsync"/> checked.
    /// </summary>
    /// <param name="name">The name of the database; never empty.</param>
    /// <param name="cancellationToken">
    /// Canceled when no caller waits for the open any more, or when the engine is disposed.
    /// </param>
    /// <returns>
    /// The opened database; or the tracked instance a holder is closing, which the leaf returns
    /// as it is, without waiting and without touching the database's files:
    /// <see cref="OpenDatabaseAsync"/> waits for that close to end and calls the core again.
    /// </returns>
    /// <remarks>
    /// Runs on a thread of its own, so it may block on the files. No other create, open or drop
    /// core of this name runs meanwhile, but cores of other names may. The core must not create,
    /// open or drop this name through the engine, because that call would wait for the core itself.
    /// It must not wait for the open of another name either: that open waits for a turn, and
    /// this core has one.
    /// </remarks>
    protected abstract ValueTask<DatabaseInstance> OpenDatabaseCoreAsync(DatabaseName name, CancellationToken cancellationToken);

    /// <summary>
    /// Forgets a database whose close has ended: the leaf stops tracking it if it still tracks
    /// that instance, so a later open opens the database again from its files (owner decision 33,
    /// #1289). Called once per database, by its first <see cref="DatabaseInstance.Dispose"/> or
    /// <see cref="DatabaseInstance.DisposeAsync"/>, after the database's own disposal core, on the
    /// thread that ran the close.
    /// </summary>
    /// <param name="database">A database of this engine whose close has ended.</param>
    /// <remarks>
    /// <para>
    /// The leaf compares references: a database the leaf already let go (dropped, replaced by its
    /// reopen after going offline, or closed by the engine's disposal) is not tracked any more,
    /// and a newer instance of the same name is never removed.
    /// </para>
    /// <para>
    /// A leaf never disposes a database under the lock of its registry, because that disposal can
    /// wait for this very close, which takes the lock here.
    /// </para>
    /// </remarks>
    protected abstract void ForgetClosedDatabaseCore(DatabaseInstance database);

    /// <summary>
    /// Hands a database whose close has ended to the leaf (<see cref="ForgetClosedDatabaseCore"/>),
    /// and ends every worker's failure record of it: the entry <see cref="DatabaseInstance"/> calls
    /// once its close ran, whoever closed it (a holder, a drop, a reopen after it went offline, the
    /// engine's disposal, or cleanup when the engine fails to publish the instance).
    /// </summary>
    /// <param name="database">A database of this engine whose close has ended.</param>
    /// <remarks>
    /// The failures a worker counted belong to the instance that closed: a database reopened from its
    /// files counts its failures from one, so it is not taken offline on its first failure after a
    /// reopen, and a worker's failure on the closed instance no longer keeps the engine
    /// <see cref="EngineState.Faulted"/> (owner decision 25). A close always ends before a new
    /// instance of the same name is registered (the leaf waits for it), so this never ends a newer
    /// instance's record.
    /// </remarks>
    internal void ForgetClosedDatabase(DatabaseInstance database)
    {
        try
        {
            ForgetClosedDatabaseCore(database);
        }
        finally
        {
            ForgetWorkerFailures(database.Name);
            if (database.WasExposed) { DatabaseEventSource.Log.DatabaseClosed(this, database.Name); }
        }
    }

    /// <summary>
    /// Drops a database whose name and engine state <see cref="DropDatabaseAsync"/> checked.
    /// </summary>
    /// <param name="name">The name of the database; never empty.</param>
    /// <param name="cancellationToken">Not canceled when the call starts.</param>
    /// <returns>A task that completes once the database is dropped.</returns>
    /// <remarks>
    /// Runs as the create core does: on the caller's thread, alone for this name, and side by side
    /// with the cores of other names.
    /// </remarks>
    protected abstract ValueTask DropDatabaseCoreAsync(DatabaseName name, CancellationToken cancellationToken);

    /// <summary>
    /// Enumerates the engine's databases; <see cref="GetDatabasesAsync"/> checked the engine state
    /// and the token when the call was made.
    /// </summary>
    /// <param name="cancellationToken">Cancels the enumeration; not canceled when the call starts.</param>
    /// <returns>An async sequence of the databases.</returns>
    protected abstract IAsyncEnumerable<DatabaseInstance> GetDatabasesCore(CancellationToken cancellationToken);

    /// <summary>
    /// Looks up an open database whose name and engine state <see cref="TryGetDatabase"/> checked.
    /// </summary>
    /// <param name="name">The name of the database; never empty.</param>
    /// <param name="database">When this method returns true, the database.</param>
    /// <returns>True when the database is open in the engine; otherwise false.</returns>
    protected abstract bool TryGetDatabaseCore(DatabaseName name, [MaybeNullWhen(false)] out DatabaseInstance database);

    /// <summary>
    /// Gets the storage error that took an open database offline, for a name and engine state
    /// <see cref="GetOfflineError"/> checked.
    /// </summary>
    /// <param name="name">The name of the database; never empty.</param>
    /// <returns>The error, or null when the database is online, not open, or closing.</returns>
    protected abstract StorageOfflineException? GetOfflineErrorCore(DatabaseName name);

    /// <summary>
    /// Takes an open database offline because the engine gave up on it (owner decision 25 of
    /// 2026-10-06): a worker's failures of it lasted <see cref="WorkerFailureWindow"/> across at
    /// least <see cref="WorkerFailureMinimumPasses"/> failed passes in a row (owner decision 42 of
    /// 2026-10-07), or its journal passed the engine's cap while its checkpoints kept failing. The
    /// leaf takes the database's storage offline through
    /// <see cref="Storage.Storage.TakeOffline(StorageOfflineCause, string, Exception)"/>, so the
    /// database goes offline exactly as after a failed durable flush (#1243).
    /// </summary>
    /// <param name="name">The name of the database; never empty.</param>
    /// <param name="cause">The cause: the worker's, or <see cref="StorageOfflineCause.JournalSizeLimit"/>.</param>
    /// <param name="reason">What the engine gave up on, naming the worker, for the storage's message.</param>
    /// <param name="failure">The worker's last failure.</param>
    /// <returns>
    /// True when this call took the database offline; false when the database is not open, is
    /// closing, or is offline already: a failure of such a database does not count.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Called on a thread-pool thread, never a worker's: taking a storage offline latches its
    /// journal under the journal's lock, which a durable flush holds through its fsync, so the call
    /// may wait for a hung fsync of this database, and no worker waits with it (#1268's
    /// per-database isolation). The engine runs one call per database at a time, and none once its
    /// disposal started.
    /// </para>
    /// <para>
    /// The leaf finds the database in the published snapshot of its registry, without a lock.
    /// </para>
    /// </remarks>
    protected abstract bool TakeDatabaseOfflineCore(DatabaseName name, StorageOfflineCause cause, string reason, Exception failure);

    /// <summary>
    /// Gives up on a database for a worker this engine owns: queues the leaf's
    /// <see cref="TakeDatabaseOfflineCore"/> to the thread pool and returns at once. Once the leaf
    /// took the database offline, the engine ends every worker's failure record of it and writes
    /// the event. Nothing is queued on an engine whose disposal started, for a database name that is
    /// empty, or for a database whose give-up is still queued or running.
    /// </summary>
    /// <param name="worker">The worker whose work on the database kept failing.</param>
    /// <param name="database">The database's name, as the worker reported it.</param>
    /// <param name="cause">The cause.</param>
    /// <param name="reason">What the engine gave up on, for the storage's message.</param>
    /// <param name="failure">The worker's last failure.</param>
    /// <returns>True when this call queued the give-up; false when it queued nothing.</returns>
    /// <remarks>
    /// <para>
    /// The worker's thread never runs the leaf's core (the core's remarks say why), so the pass that
    /// gave up goes on to the engine's other databases at once. The database goes offline
    /// a moment later; until then the worker's record of it still backs it off, and a failure the
    /// worker reports meanwhile queues nothing more.
    /// </para>
    /// <para>
    /// A database whose close raced the give-up is not taken offline. Any other failure of the
    /// leaf's core is recorded on the worker (<see cref="DatabaseEngineWorker.Fault"/>, until its
    /// next pass runs to its end) as a failure of that database, not of the engine as a whole
    /// (owner decision 42 review): <see cref="HasFailingWorker"/> keeps naming the database, whose
    /// record stays, and <see cref="HasEngineWideFailure"/> does not turn true. The worker keeps
    /// running, and the database's next failure tries again.
    /// </para>
    /// </remarks>
    internal bool GiveUpOnDatabase(DatabaseEngineWorker worker, string database, StorageOfflineCause cause, string reason, Exception failure)
    {
        if (database.Length == 0 || IsDisposed)
        {
            return false;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_givingUp.TryAdd(database, completion.Task))
        {
            // The database's give-up is queued or running: one at a time.
            return false;
        }

        var request = new GiveUpRequest(this, worker, database, cause, reason, failure, completion);
        try
        {
            ThreadPool.UnsafeQueueUserWorkItem(static request => request.Engine.GiveUp(request), request, preferLocal: false);
        }
        catch
        {
            _givingUp.TryRemove(new KeyValuePair<string, Task>(database, completion.Task));
            completion.TrySetResult();
            throw;
        }

        return true;
    }

    // Observes the request already queued by a pass. Once its entry is removed, its state changes
    // are published and the next request may be queued, even if its completion is still being set.
    internal Task WaitForGiveUpAsync(string database)
        => _givingUp.TryGetValue(database, out var completion) ? completion : Task.CompletedTask;

    // The queued give-up: the leaf takes the database offline, then the engine forgets the
    // workers' records of it and writes the event. It ends its entry whatever happens, and lets
    // nothing escape the thread-pool thread but an OutOfMemoryException.
    private void GiveUp(GiveUpRequest request)
    {
        try
        {
            bool taken;
            try
            {
                // An engine whose disposal started closes its databases itself.
                taken = !IsDisposed && TakeDatabaseOfflineCore(request.Database, request.Cause, request.Reason, request.Failure);
            }
            catch (ObjectDisposedException)
            {
                // The database closed under the call: nothing is left to take offline.
                taken = false;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                request.Worker.RecordGiveUpFailure(request.Database, exception);
                return;
            }

            if (taken)
            {
                // The engine reports the offline database now, not the worker (the class remarks).
                ForgetWorkerFailures(request.Database);
                DatabaseEventSource.Log.DatabaseTakenOffline(this, request.Worker, request.Database, request.Cause, request.Failure);
            }
        }
        finally
        {
            _givingUp.TryRemove(new KeyValuePair<string, Task>(request.Database, request.Completion.Task));
            request.Completion.TrySetResult();
        }
    }

    // Ends every attached worker's failure record of a database the engine no longer holds as it
    // was: taken offline, or closed.
    private void ForgetWorkerFailures(string database)
    {
        var workers = Volatile.Read(ref _workerView);
        for (int index = 0; index < workers.Count; index++)
        {
            workers[index].ForgetDatabase(database);
        }
    }

    /// <summary>
    /// Closes the leaf's databases and releases what the leaf owns, once the servers, the worker
    /// pumps and the workers are gone. Durably flushes every open database according to its
    /// storage's durability policy. Called once.
    /// </summary>
    /// <returns>A task that completes once the leaf's part of disposal is done.</returns>
    protected abstract ValueTask DisposeAsyncCore();

    // The worker pump frame: runs the worker until the engine stops it, and never lets the thread
    // end before that. DatabaseEngineWorker.Run returns only on cancellation and records every
    // failure itself; should it ever throw or return early, the run is recorded (the engine reports
    // Faulted until it is disposed), the pump sleeps the backoff and runs it again. Only an
    // OutOfMemoryException escapes the thread, which ends the process.
    private void Pump(DatabaseEngineWorker worker)
    {
        var cancellationToken = _stop.Token;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                worker.Run(cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                RecordWorkerRunFault(worker, new InvalidOperationException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseEnginePumpFailure, worker.Name)));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                RecordWorkerRunFault(worker, exception);
            }

            cancellationToken.WaitHandle.WaitOne(DatabaseEngineWorker.FailureBackoff);
        }
    }

    /// <summary>
    /// Records what ended a worker's <see cref="DatabaseEngineWorker.Run"/> before the engine stopped
    /// it, which keeps the engine <see cref="EngineState.Faulted"/> until it is disposed, and writes
    /// it (<c>WorkerLoopFaulted</c>). The pump's two exits call it; the base's loop lets neither
    /// happen, so the engine's tests reach it directly.
    /// </summary>
    /// <param name="worker">The worker whose run ended.</param>
    /// <param name="fault">What escaped the run, or the failure recorded for an early return.</param>
    internal void RecordWorkerRunFault(DatabaseEngineWorker worker, Exception fault)
    {
        Volatile.Write(ref _workerRunFault, fault);
        DatabaseEventSource.Log.WorkerLoopFaulted(this, worker, fault);
    }

    // The traced create (event-sources plan, D5 a): entered only while the source is enabled, so its
    // timestamp costs nothing while nobody listens. It calls the core exactly as the untraced path
    // does, so a core that throws synchronously throws from the call whether or not anyone listens
    // (event-source.md, rule 12), and a core that completed returns without a wrapper; only a core
    // that has not completed successfully is awaited, in a pooled wrapper. A failure is captured by
    // the filter, which catches nothing, and written from the finally, once the core's own finally
    // blocks released the locks they held.
    private ValueTask<DatabaseInstance> CreateDatabaseTraced(DatabaseName name, object? creationState, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        ValueTask<DatabaseInstance> pending;
        Exception? thrown = null;
        try
        {
            pending = CreateCheckedAsync(name, creationState, cancellationToken);
        }
        catch (Exception exception) when (DatabaseEventSource.CaptureFailure(exception, out thrown))
        {
            throw;
        }
        finally
        {
            if (thrown is not null)
            {
                TraceDatabaseOperationFailure(name, createOperation, thrown);
            }
        }

        if (!pending.IsCompletedSuccessfully)
        {
            return AwaitCreateTracedAsync(pending, name, started);
        }

        var database = pending.Result;
        DatabaseEventSource.Log.DatabaseCreated(this, name, started);
        return new ValueTask<DatabaseInstance>(database);
    }

    // The rest of a traced create whose core did not complete successfully at once.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<DatabaseInstance> AwaitCreateTracedAsync(ValueTask<DatabaseInstance> pending, DatabaseName name, long started)
    {
        DatabaseInstance database;
        Exception? thrown = null;
        try
        {
            database = await pending.ConfigureAwait(false);
        }
        catch (Exception exception) when (DatabaseEventSource.CaptureFailure(exception, out thrown))
        {
            throw;
        }
        finally
        {
            if (thrown is not null)
            {
                TraceDatabaseOperationFailure(name, createOperation, thrown);
            }
        }

        DatabaseEventSource.Log.DatabaseCreated(this, name, started);
        return database;
    }

    // The traced open. The untraced open is asynchronous too (OpenUnclosedAsync), so this wrapper
    // changes no exception's delivery. The event is written once per instance an open made: not for
    // the instance the leaf already held before the call (an open of an open database writes
    // nothing), and once only for an instance that concurrent opens of a closed database share.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<DatabaseInstance> OpenDatabaseTracedAsync(DatabaseName name, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        var held = FindHeldDatabase(name);
        var waitedForClose = new StrongBox<bool>();
        DatabaseInstance database;
        Exception? thrown = null;
        try
        {
            database = await OpenUnclosedAsync(name, waitedForClose, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (DatabaseEventSource.CaptureFailure(exception, out thrown))
        {
            throw;
        }
        finally
        {
            if (thrown is not null)
            {
                TraceDatabaseOperationFailure(name, openOperation, thrown);
            }
        }

        if (!ReferenceEquals(held, database) && ClaimOpenReport(database))
        {
            DatabaseEventSource.Log.DatabaseOpened(this, name, waitedForClose.Value, started);
        }

        return database;
    }

    // The traced drop, shaped as the traced create.
    private ValueTask DropDatabaseTraced(DatabaseName name, CancellationToken cancellationToken)
    {
        ValueTask pending;
        Exception? thrown = null;
        try
        {
            pending = DropCheckedAsync(name, cancellationToken);
        }
        catch (Exception exception) when (DatabaseEventSource.CaptureFailure(exception, out thrown))
        {
            throw;
        }
        finally
        {
            if (thrown is not null)
            {
                TraceDatabaseOperationFailure(name, dropOperation, thrown);
            }
        }

        if (!pending.IsCompletedSuccessfully)
        {
            return AwaitDropTracedAsync(pending, name);
        }

        // Consumes the core's task, as the caller's await of it would.
        pending.GetAwaiter().GetResult();
        DatabaseEventSource.Log.DatabaseDropped(this, name);
        return ValueTask.CompletedTask;
    }

    // The rest of a traced drop whose core did not complete successfully at once.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask AwaitDropTracedAsync(ValueTask pending, DatabaseName name)
    {
        Exception? thrown = null;
        try
        {
            await pending.ConfigureAwait(false);
        }
        catch (Exception exception) when (DatabaseEventSource.CaptureFailure(exception, out thrown))
        {
            throw;
        }
        finally
        {
            if (thrown is not null)
            {
                TraceDatabaseOperationFailure(name, dropOperation, thrown);
            }
        }

        DatabaseEventSource.Log.DatabaseDropped(this, name);
    }

    // The instance the leaf held for the database before a traced open, closing or not: a read of
    // the leaf's lookup, made only while the source is enabled. A lookup that throws (a leaf's own
    // name or state check) reads as none; the open's core then runs as it would untraced and
    // decides.
    private DatabaseInstance? FindHeldDatabase(DatabaseName name)
    {
        try
        {
            return TryGetDatabaseCore(name, out var database) ? database : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    // Whether this traced open is the first to report the instance: concurrent first opens of a
    // closed database all find no instance before the call and return the same one. The table is
    // created by the first traced open and holds its instances weakly.
    private bool ClaimOpenReport(DatabaseInstance database)
    {
        var reported = LazyInitializer.EnsureInitialized(ref _reportedOpens, static () => new ConditionalWeakTable<DatabaseInstance, object>());
        return reported.TryAdd(database, _reportedOpenMarker);
    }

    // Writes a failed create, open or drop. A cancellation is not a failure, nor is a missing
    // database on open, which a server's database resolution expects.
    private void TraceDatabaseOperationFailure(DatabaseName name, string operation, Exception exception)
    {
        if (exception is not OperationCanceledException
            && !(exception is DatabaseNotFoundException && ReferenceEquals(operation, openOperation)))
        {
            DatabaseEventSource.Log.DatabaseOperationFailed(this, name, operation, exception);
        }
    }

    // The open behind OpenDatabaseAsync: never hands out a closed instance. A database the core
    // returns while a holder closes it is waited for, and opened again once its close ended and
    // the leaf forgot it; ForgetClosedDatabaseCore runs before the close's waiters resume. A traced
    // open passes a box that learns whether the open waited for a close; an untraced one passes null.
    private async ValueTask<DatabaseInstance> OpenUnclosedAsync(DatabaseName name, StrongBox<bool>? waitedForClose, CancellationToken cancellationToken)
    {
        var database = await OpenCheckedAsync(name, cancellationToken).ConfigureAwait(false);
        while (database.IsClosing)
        {
            if (waitedForClose is not null)
            {
                waitedForClose.Value = true;
            }

            var closing = database;
            await WaitForCloseAsync(closing.Closure, cancellationToken).ConfigureAwait(false);
            database = await OpenCheckedAsync(name, cancellationToken).ConfigureAwait(false);

            // The same instance again comes from an open that this call joined and that had opened it
            // before the close, or from a leaf that still tracks a database whose close ended. Only
            // the second is a defect, reported rather than retried forever.
            if (ReferenceEquals(database, closing) && TryGetDatabaseCore(name, out var tracked) && ReferenceEquals(tracked, closing))
            {
                throw RefuseClosedOpen(name, cancellationToken);
            }
        }

        return database;
    }

    // Keep the public completed-open state machine's shape unchanged; waiting is a cold path.
    private async Task WaitForCloseAsync(Task closure, CancellationToken cancellationToken)
    {
        await closure.WaitAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfDisposed();
    }

    private InvalidOperationException RefuseClosedOpen(DatabaseName name, CancellationToken cancellationToken)
    {
        var error = new InvalidOperationException(
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EngineOpenUnclosedAsyncFailure, _name, name));
        RecordFailedOpen(name, error, cancellationToken);
        return error;
    }

    // A create runs on its caller's thread. When the name is free, a core that throws at once
    // throws from the call, and a core that completed at once returns without a wrapper.
    private ValueTask<DatabaseInstance> CreateCheckedAsync(DatabaseName name, object? creationState, CancellationToken cancellationToken)
        => _operations.TryEnter(name) is { } other
            ? CreateAfterAsync(other, name, creationState, cancellationToken)
            : CreateEnteredAsync(name, creationState, cancellationToken);

    private async ValueTask<DatabaseInstance> CreateAfterAsync(Task other, DatabaseName name, object? creationState, CancellationToken cancellationToken)
    {
        await EnterAfterAsync(other, name, cancellationToken).ConfigureAwait(false);
        return await CreateEnteredAsync(name, creationState, cancellationToken).ConfigureAwait(false);
    }

    // Waits for the operations that have the name, and takes it.
    private async Task EnterAfterAsync(Task other, DatabaseName name, CancellationToken cancellationToken)
    {
        Task? running = other;
        while (running is not null)
        {
            await running.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            running = _operations.TryEnter(name);
        }
    }

    // The create has the name. Translation belongs above every model's cleanup, including failures
    // before publication.
    private ValueTask<DatabaseInstance> CreateEnteredAsync(DatabaseName name, object? creationState, CancellationToken cancellationToken)
    {
        bool ended = true;
        try
        {
            var pending = CreateDatabaseCoreAsync(name, creationState, cancellationToken);
            if (!pending.IsCompletedSuccessfully)
            {
                ended = false;
                return CompleteCreateAsync(pending, name);
            }

            var database = pending.Result;
            ClearFailedOpen(name);
            database.MarkExposed();
            return new ValueTask<DatabaseInstance>(database);
        }
        catch (Exception error) when (error is not DatabaseCorruptionException && StorageCorruptionException.Find(error) is { } corruption)
        {
            throw DatabaseCorruptionException.Create(name, corruption, GetCorruptionDiagnostics(error));
        }
        catch (DatabaseNotFoundException)
        {
            ClearFailedOpen(name);
            throw;
        }
        finally
        {
            if (ended)
            {
                _operations.Exit(name);
            }
        }
    }

    private async ValueTask<DatabaseInstance> CompleteCreateAsync(ValueTask<DatabaseInstance> pending, DatabaseName name)
    {
        try
        {
            var database = await pending.ConfigureAwait(false);
            ClearFailedOpen(name);
            database.MarkExposed();
            return database;
        }
        catch (Exception error) when (error is not DatabaseCorruptionException && StorageCorruptionException.Find(error) is { } corruption)
        {
            throw DatabaseCorruptionException.Create(name, corruption, GetCorruptionDiagnostics(error));
        }
        catch (DatabaseNotFoundException)
        {
            ClearFailedOpen(name);
            throw;
        }
        finally
        {
            await LeaveLeafAsync();
            _operations.Exit(name);
        }
    }

    // A leaf may complete a core under a lock of its own and run the continuation inline. The
    // caller must not resume there, whatever the outcome.
    private static ConfiguredTaskAwaitable LeaveLeafAsync() => Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

    // An open of a database that is open already needs neither the name nor a thread. Anything else
    // is one open per name, on a thread of its own, which all callers share.
    private async ValueTask<DatabaseInstance> OpenCheckedAsync(DatabaseName name, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (TryGetTracked(name, out var tracked))
            {
                return tracked;
            }

            if (await _operations.OpenAsync(name, cancellationToken).ConfigureAwait(false) is { } opened)
            {
                return opened;
            }
        }
    }

    // The database when an open has nothing to do for it: it is online, or a holder closes it and
    // the caller waits for that. An offline one is replaced by the open. The offline error is read
    // first: the open that replaces the instance lets it go before it closes it, and an instance
    // looked up before that would then look online.
    private bool TryGetTracked(DatabaseName name, [MaybeNullWhen(false)] out DatabaseInstance database)
    {
        bool isOffline = GetOfflineErrorCore(name) is not null;
        if (!TryGetDatabaseCore(name, out database))
        {
            return false;
        }

        if (!database.IsClosing)
        {
            if (isOffline)
            {
                return false;
            }

            ClearFailedOpen(name);
            database.MarkExposed();
        }

        return true;
    }

    // The open has the name, and this is its own thread. Its token is cancelled when no caller waits
    // any more, and by the engine's disposal.
    private async ValueTask<DatabaseInstance> OpenEnteredAsync(DatabaseName name, CancellationToken cancellationToken)
    {
        try
        {
            var database = await OpenDatabaseCoreAsync(name, cancellationToken).ConfigureAwait(false);
            if (!database.IsClosing)
            {
                ClearFailedOpen(name);
                database.MarkExposed();
            }

            return database;
        }
        catch (Exception error) when (error is not DatabaseCorruptionException && StorageCorruptionException.Find(error) is { } corruption)
        {
            var failure = DatabaseCorruptionException.Create(name, corruption, GetCorruptionDiagnostics(error));
            RecordFailedOpen(name, failure, cancellationToken);
            throw failure;
        }
        catch (Exception error)
        {
            RecordFailedOpen(name, error, cancellationToken);
            throw;
        }
    }

    // A drop runs on its caller's thread, as a create does.
    private ValueTask DropCheckedAsync(DatabaseName name, CancellationToken cancellationToken)
        => _operations.TryEnter(name) is { } other
            ? DropAfterAsync(other, name, cancellationToken)
            : DropEnteredAsync(name, cancellationToken);

    private async ValueTask DropAfterAsync(Task other, DatabaseName name, CancellationToken cancellationToken)
    {
        await EnterAfterAsync(other, name, cancellationToken).ConfigureAwait(false);
        await DropEnteredAsync(name, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask DropEnteredAsync(DatabaseName name, CancellationToken cancellationToken)
    {
        bool ended = true;
        try
        {
            var pending = DropDatabaseCoreAsync(name, cancellationToken);
            if (!pending.IsCompletedSuccessfully)
            {
                ended = false;
                return CompleteDropAsync(pending, name);
            }

            pending.GetAwaiter().GetResult();
            ClearFailedOpen(name);
            return ValueTask.CompletedTask;
        }
        catch (DatabaseNotFoundException)
        {
            ClearFailedOpen(name);
            throw;
        }
        finally
        {
            if (ended)
            {
                _operations.Exit(name);
            }
        }
    }

    private async ValueTask CompleteDropAsync(ValueTask pending, DatabaseName name)
    {
        try
        {
            await pending.ConfigureAwait(false);
            ClearFailedOpen(name);
        }
        catch (DatabaseNotFoundException)
        {
            ClearFailedOpen(name);
            throw;
        }
        finally
        {
            await LeaveLeafAsync();
            _operations.Exit(name);
        }
    }

    private bool ExcludeFailedOpen(Exception error, CancellationToken cancellationToken)
        => IsDisposed || cancellationToken.IsCancellationRequested || error is ArgumentException { ParamName: "name" } and not ArgumentOutOfRangeException;

    // Retains safe metadata only, never the exception. Every model checks that a database exists
    // before it opens the storage, so absence has a type of its own and clears the name.
    private void RecordFailedOpen(DatabaseName name, Exception error, CancellationToken cancellationToken)
    {
        if (ExcludeFailedOpen(error, cancellationToken)) { return; }
        if (error is DatabaseNotFoundException) { ClearFailedOpen(name); return; }
        string? code = GetOpenFailureCode(error);
        lock (_failedOpensSync)
        {
            var records = _failedOpens;
            var updated = new List<DatabaseOpenFailure>(records.Count + 1);
            long attempts = 1;
            foreach (var record in records)
            {
                if (record.Name == name) { attempts = record.Attempts + 1; }
                else { updated.Add(record); }
            }

            updated.Add(new DatabaseOpenFailure(name, code, error.GetType().Name, _timeProvider.GetUtcNow(), attempts));
            PublishFailedOpensLocked(updated);
        }
    }

    // Disposal clears the snapshot without the lock, so its empty snapshot must win here too.
    private void PublishFailedOpensLocked(List<DatabaseOpenFailure> updated)
    {
        Volatile.Write(ref _failedOpens, updated.AsReadOnly());
        if (IsDisposed) { Volatile.Write(ref _failedOpens, Array.Empty<DatabaseOpenFailure>()); }
    }

    private static string? GetOpenFailureCode(Exception error)
    {
        if (GetStructuredFailureCode(error) is { } direct) { return direct; }
        if (error.InnerException is null && error is not AggregateException) { return null; }
        var pending = new Stack<Exception>();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Push(error);
        while (pending.TryPop(out var next))
        {
            if (!visited.Add(next)) { continue; }
            if (GetStructuredFailureCode(next) is { } code) { return code; }
            if (next is AggregateException aggregate)
            {
                for (int index = aggregate.InnerExceptions.Count - 1; index >= 0; index--)
                { pending.Push(aggregate.InnerExceptions[index]); }
            }
            else if (next.InnerException is { } cause) { pending.Push(cause); }
        }
        return null;
    }

    private static string? GetStructuredFailureCode(Exception error)
    {
        if (error is DatabaseCorruptionException corruption) { return corruption.Code; }
        if (error is StorageFormatException) { return StorageFormatException.ErrorCode; }
        if (error is StorageOfflineException) { return StorageOfflineException.ErrorCode; }
        if (error is DatabaseException databaseError) { return databaseError.Diagnostics[0].Code; }
        return error is StorageTempException storageError ? storageError.Code : null;
    }

    // Only an operation that has the name adds a record of it, so an empty snapshot stays empty.
    private void ClearFailedOpen(DatabaseName name)
    {
        if (Volatile.Read(ref _failedOpens).Count == 0) { return; }
        lock (_failedOpensSync)
        {
            var records = _failedOpens;
            for (int index = 0; index < records.Count; index++)
            {
                if (records[index].Name != name) { continue; }
                var updated = new List<DatabaseOpenFailure>(records.Count - 1);
                foreach (var record in records) { if (record.Name != name) { updated.Add(record); } }
                PublishFailedOpensLocked(updated);
                return;
            }
        }
    }

    private static IEnumerable<Diagnostic> GetCorruptionDiagnostics(Exception error)
        => (error is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions.OfType<DatabaseException>().SelectMany(failure => failure.Diagnostics)
            : (error as DatabaseException)?.Diagnostics ?? [])
            .Where(diagnostic => diagnostic.Code != StorageCorruptionException.ErrorCode);

    private void ThrowIfComposed()
    {
        if (_composed)
        {
            throw new InvalidOperationException(ErrorMessages.DatabaseEngineThrowIfComposedFailure);
        }
    }

    /// <summary>
    /// A give-up queued to the thread pool (<see cref="GiveUpOnDatabase"/>), and the completion the
    /// engine's disposal waits for.
    /// </summary>
    private sealed record GiveUpRequest(
        DatabaseEngine Engine,
        DatabaseEngineWorker Worker,
        string Database,
        StorageOfflineCause Cause,
        string Reason,
        Exception Failure,
        TaskCompletionSource Completion);
}
