# Blob engine design

## Engine root permissions (owner decisions 115 and 121)

The model constructors prepare their roots before other file work through the internal
DatabaseRootDirectory helper in Database/shared/Engine. All five engines already compile this
stateless module; no new reference or public preparation API is needed.

A new Unix root is created with mode 0700. An existing root is admitted unchanged when it has
no group write and no access to others. The setuid, setgid and sticky bits are not checked, so
02700, 02750 and 01700 are admitted, including a new root under a setgid parent. A wider root
is changed to exactly 0700 only when it holds only engine data. One model Warning event,
EngineRootPermissionsTightened, reports the absolute path and old/new octal modes after the change.

Engine data includes lower-case storage-name directories holding any model's data file:
sql.dat, keyvalue.dat, document.dat, graph.dat or blob.dat. An empty storage-name directory or
one holding only files of an interrupted create or drop is also recognized. Those names
use the same five stems and the extensions .dat, .log and .bak.
The default .cohesion-temp directory is
recognized by name; this model has no configurable temp directory.
.DS_Store files are recognized. Other root entries, including reparse points, are foreign.

A foreign entry refuses construction with DatabaseException and structured CK06007. The message
names the first blocking entry and says the engine will not change the mode of a directory holding it. Run
`chmod 700 "<path>"` if the directory belongs to this engine, or point RootPath at a new subdirectory,
which the engine creates with mode 0700. A failed mode change uses the same code, retains its cause
as the inner exception, and says this account cannot change the root's mode. Point RootPath at a
new subdirectory, or make this account the directory's owner and run `chmod 700 "<path>"`. A failed
inspection has its own message naming the directory that could not be listed: the engine
cannot confirm that the root holds only engine data, so it will not change the root's mode.
It also uses CK06007, retains the I/O cause as the inner exception, and gives the same remedy.

Only the root mode is checked; child directory/file modes retain process defaults. Inspection
and the change both work on the path, leaving a check-then-change window; the change can only
narrow a mode. The mask agrees with PostgreSQL src/include/common/file_perm.h:29, applied at
src/backend/utils/init/miscinit.c:354. Two differences remain: the engine can tighten a wider
root holding only engine data instead of refusing it, and it does not check the owner's user ID
as PostgreSQL does at miscinit.c:334-339, because .NET has no managed API for that ID.

On Windows missing parents are created with Directory.CreateDirectory and inherit normally.
Only a new root receives a protected ACL granting inheritable full control to the current user,
SYSTEM and BUILTIN\Administrators. Existing Windows roots are used unchanged. The helper uses
guarded framework APIs without reflection. For admitted roots, temporary-space rules and
open/create/drop behavior are unchanged; persisted formats are unchanged.

| Code | Root condition |
|---|---|
| CK06007 | Unix root grants group write or access to others and cannot be tightened automatically |

The existing Blob event source reports each successful tightening exactly once:

| ID | Event | Level | Payload |
|---|---|---|---|
| 16 | EngineRootPermissionsTightened | Warning | path, oldMode (octal), newMode (0700) |

## Journal admission backstop (#1283, EN-C2)

At ceil(JournalSizeLimit / 2), appended bytes request a sharp checkpoint even when the
ordinary size trigger is disabled. New physical brackets wait while that checkpoint is
pending. A long holder or a checkpoint that has not run never takes the database offline,
regardless of the pause's duration. Undo and nested brackets drain; health reports
Degraded/CK06006 while admission is paused.

Checkpoint and page write-back failures retain owner decisions 25, 41 and 42: every operational
failure counts while paused too. A persistent failure takes its database offline after the
failure window (100 seconds by default, across at least three failed passes); two failed
checkpoints with a journal past the cap can take it offline sooner. Every parked writer wakes
with the existing offline error. A successful checkpoint inside the window resumes admission;
a reopen recovers an offline database. Blob refuses its failing database while its worker
failure is held. Storage safety fences and single-admitted-bracket/mandatory-undo overshoot
remain. Reads retain ordinary MVCC and model-lock rules while the database remains online.

The free-run four-writer phase asserts zero pauses. Three repeated blocked-checkpoint episodes
compare the internal switch on/off with the same four writers: each writer records admission
waits with the switch on and the peak stays at or below J; without the switch the peak passes J.
Writers' wait counts and total pause duration per episode are diagnostics; no duration decides
a test. Transactions DESIGN records the lock order, events and exact counters. No format change. Stream chunk admission retains upload lifetime
cancellation through final Flush/Dispose; only two distinct cancellable tokens allocate a link.

The four writers of the blocked probe write different blobs, so all four wait for admission at the
same time, each with the locks of its own blob.

## Refused opens preserve every file (#1744)

The strategy opens the three files once. Every open is
[checked](../../Assimalign.Cohesion.Database.Storage/docs/DESIGN.md#checked-open-2277): Storage
plans the recovery, shows the recovered pages, and calls `BlobDatabase.EnsureFormats` before it
writes any of them. One storage serves the check and the database, so the journal is replayed once.
A torn page is rebuilt from the journal before the check reads it. An open that has started ignores
its cancellation token: a handshake that runs out of time must not send the next client back to the
start of a long recovery.

A refused open releases the three files and changes none of them, committed and uncommitted crash
records included. It reports a recovery that started and did not succeed, and counts no open. The
Storage DESIGN records the replay rules, the retained-byte bound and the inventory of the checks.

The check decodes owner-zero catalog metadata, including the catalog record version. Chunk pages
have no format check of their own at an open. BlobCatalog.Open decodes the catalog again after the
scrub. Cache stores no format that an open could check.

## Checkpoint bracket attribution (#1283, EN-C1)

Chunk and metadata write brackets already route through ApplyStatementAsync; the raw-path audit
found no additional normal-operation Blob bracket. They now share the extracted per-storage
TransactionCheckpointInterlock with undo and pruning, so every releasing holder can service a
deferred checkpoint. The four-writer load asserts the exact journal high-water mark and complete
deferral attribution. No streaming, crash, format or durability contract changes.

## Named savepoint integration (#1726, XT-4)

The explicit transaction binds its kernel coordinator/context to the root base, so incomplete
partial undo also fences typed reads and commit. This model gains no text grammar.
Existing streamed-write control refusals and statement failure rules are unchanged.

Incomplete undo is different: CK04009 fences every statement except ROLLBACK TO the same or an
outer retained scope and whole ROLLBACK; reads cannot observe partially undone own work. The
root reports Faulted while the kernel remains Active and retryable. Pre-canceled controls change
no scope; admitted undo ignores later cancellation. Root ends/disposal drain it. No disk or wire
format changes are needed (storage format 5). Rollback-on-pool-return discards every named scope.

A direct transaction refusal or commit probes disposal/offline state outside root state before
reporting a live partial-undo fence. Memory-only create/release allocation faults retain the
model's ordinary statement policy.

| Code | Savepoint condition |
|---|---|
| CK04009 | Incomplete undo requires retry of its target/outer scope or whole rollback |
| CK04012 | A savepoint command requires an explicit bound transaction |
| CK04013 | The named savepoint does not exist |

The shared eleven-stage schedule includes four late index/memory adapter failures after real
undo brackets have committed. Each requires a separate physical-progress observation before
adapter failure, followed by exact target, outer and root recovery. The Transactions design
records the covered cells and transport-specific exclusions.

## Borrowed wire transaction scopes (#1726, XT-5)

The Blob protocol has no transaction-control messages and its pump serializes exchanges, so
pipelined frames cannot execute a COMMIT or ROLLBACK during a transfer. The host can nevertheless
end the server session's transaction between container lookup and stream admission; connection
lifetime cancellation and session disposal can also end it. Upload admission checks the captured
transaction identity under the existing operation reservation and refuses a stale host with
CK04005 instead of starting autocommit. Every failed upload aborts the destination's own operation
before buffered stream disposal, including protocol validation failures with a live lifetime token.
Pre-operation protocol failures also abort the host before terminal I/O, retaining their exact cause.

Downloads select metadata and content from one catalog record and pinned operation snapshot,
including READ COMMITTED during a concurrent replacement. EOF releases the operation before
TransferComplete is written, so immediate host COMMIT cannot encounter the read hold. Protocol
acknowledgement failures abort the borrowed read operation before disposal and retain their cause.
Only an automatically created envelope is committed/disposed by the server. No monitor spans a
transport await; the XT-4 admission and end ordering, public API and storage format 5 are unchanged.
Deterministic tests cover both transports, stale host COMMIT/ROLLBACK, wrong-length completion
while the lifetime is live, pre-operation failure, failed downloads, immediate commit, and replacement
of a 20,000-byte version by a 30,000-byte version while the original download remains pinned.

## Savepoint conformance (#1726, XT-5)

SavepointMatrixTests applies the shared undo-failure schedule to real Blob mutations,
checks retry/outer/root recovery and exact committed contents, and reopens live crash images
captured during undo before source cleanup. The Transactions design records the complete
cross-model matrix and the existing reader, lock, cancellation and lifecycle suites.
Stream saturation also proves CK04011, CK04010 and complete registration drain.

## Anonymous savepoint adapters (#1726, XT-3)

The catalog keeps the versions that a writer has replaced itself while the writer has a savepoint.
An undo changes the version directory record by record, before the storage: a created version
leaves, and a deletion is taken back, so the earlier container or blob shows again (see [Directory
and visibility](#catalog-directory-and-visibility)). An open upload refuses marker controls with
CK04010 because buffered data and in-place chunk links cannot be bisected. Completion, failure,
cancellation and repeated disposal settle registration exactly once. Completed multi-chunk uploads
and old-chain tombstones use the shared reverse ledger. Chunks are not reported to the catalog.

Markers remain memory-only. Storage uses format 5. This requires no model record, catalog, index or wire
format changes. Named controls and language/session admission are provided by XT-4. The engine tests
exercise real writes before/after a marker, undo, write-again and copied live crash images with
and without the root commit. Live-catalog tests cover full rollback and rollback-to followed by
full rollback. Pinned Snapshot and fresh READ COMMITTED readers must progress within physical undo.

| Code | Condition |
|---|---|
| CK04010 | An open write stream prevents marker create, release or rollback-to |
| CK04011 | The transaction already has 65,535 open write streams |

## Worker lane isolation (#1279)

Checkpoint, page write-back, WAL group flush and version purge run one database's work at a
time on worker-owned dedicated lanes, with no process-wide scheduling atomic. Idle runners
retire after 30 seconds.

Admission is round-robin, starting after the last database admitted, including after a
collected WAL flush rechecks late commits. The working cap is 64 non-stuck operations per
engine and worker kind. An operation releases its admission slot after four worker intervals,
clamped to 1–4 seconds (the checkpoint poll is at most one second). It retains its lane and
storage ownership until I/O returns. A hard ceiling of 128 dedicated threads (twice the cap),
including parked and stuck runners, bounds replacement cost. Capacity deferral and each newly
stuck lane report observational failures and root event 35, naming the database and worker kind;
these reports never take a database offline or replace an unresolved operational fault.
Warnings repeat at most once per second per database. At the hard ceiling progress waits for a
runner to return, with an explicit health signal rather than silent loss of maintenance.

Idle visits check pending grouped commits, the constant-time dirty-page count, deferred undo
and owed purge work. They allocate nothing and dispatch no lane. The purge
worker revisits a database after 25 ms while a row round is open or, after its first full pass,
while pages are left to search for old deletions. A failed continuation owes a full pass after the
worker backoff.
A detached write-back completion wakes collection without advancing other databases' interval;
the next regular write-back deadline remains absolute, including a stuck-detection timeout.
Work deferred by capacity remains owed and can use reclaimed slots on these early wakes. Runner parking and result publication
share one critical section. Provisional and published storage share a flush lane in SQL and
KeyValuePair. The provisional collection path rechecks later registrations.

Disposal continues joining every lane before storage closes. Root event 36 names each database
and worker kind still running, once per second while disposal waits. **Open owner question:
bounded disposal** would need retained storage ownership for abandoned I/O; no timeout abandons
I/O or closes its storage. The defaults (64 slots, 128 threads, 30-second idle retirement and the
1–4-second stuck threshold) need owner review against expected database counts and device latency.


A collected WAL flush rechecks later commit registrations before the group window; provisional
SQL/Key-Value file sets do the same, preventing a reset signal from leaving construction to self-help.
Only the pump collects outcomes and calls the root failure/reporting methods, preserving per-database
backoff, give-up fault retention and observational purge refusals. Purge retry and refusal state
is pump-owned; lanes return full-pass, undo and reclamation facts. A full pass becoming due while
an earlier lane runs remains owed and wakes the pump after collection. SQL/Key-Value provisional flushes also use lanes, keeping a
stalled constructor from holding back published databases. Engine disposal joins all lane runners
before closing storages. Lock order is the root pass gate, then the lane monitor; no lane monitor
spans model/apply/storage locks, failure reporting or observer callbacks.

The shared DatabaseLaneWorker publishes opt-in DatabaseWorkerPass observations for all kinds.
Checkpoint failure tests assert requested waits, due visits, completed work and runner availability
at publication, including a delayed observer; elapsed times are diagnostic. Deferred-undo tests
require a recorded undo-only worker completion, a positive-work DeferredUndoCompleted event and a
released writer with 30-second hang guards,
independently of the hour-long full-maintenance interval.
Checkpoint due evidence remains optional checkpoint-specific data. Resilience tests hold the actual
page-write/fsync faults (purge/index use the internal dispatch hook), require K = 4 healthy
positive-work completions while exactly one runner remains held, and assert lane-wait counters.
Page-write setup holds dispatch while preparing the dirty page, then releases it into the device gate.
A 30-second hang guard bounds each phase; elapsed durations are diagnostic only. After release,
the held worker must complete and clear any stuck-lane advisory before a second stall exercises disposal. They do not credit
committer self-help or a statement's
checkpoint as worker progress. Cancellation, completion, failed thread start, capacity and disposal
are exercised in the non-parallel lane stress tests. Each runner starts without caller ExecutionContext and restores a clean context after each job,
preventing apply-gate reentrancy or other AsyncLocal state from crossing databases.
The index maintenance lane processes queued B+Tree leaves in SQL, Key-Value, Documents and
Graph. Blob has no B+Tree lane. Grouped-commit resilience uses worker flush and self-help
events. Hung-checkpoint progress uses a 30-second hang guard instead of a short
throughput window. Slow-cadence, producer and observer regressions cover runner pauses.
No public type, visibility grant, project reference or storage format changed. Storage exposes
its pending-commit and dirty-page scheduling hints without exposing buffer-pool frames.

## Upload and begin failures (#1247, #1364)

Upload state failures originate in the stream's failed/inactive guards, through a dedicated
internal `BlobUploadException` carrying `CB02007`. The engine translates only that type
into area Diagnostics; the guarded stream's inactive-operation check uses the same translation.
A writable guarded stream marks its operation as an upload, so the upload code remains
specific to uploads. The storage component retains its independent vocabulary. Unrelated `InvalidOperationException`
and `ObjectDisposedException` pass through unchanged. An upload cannot accept buffered writes
after rollback or a failed write, and cannot publish its partial content. Both explicit and
automatic begin use the full failure translator. Wire exchange failures retain Blob's terminal
connection rule. Aborted-transaction refusals carry `CB04001` in Diagnostics.
The internal begin seam exercises both callers without a new
coordinator API or visibility grant.

## Create and open failures

Under the [shared failure rules](../../Assimalign.Cohesion.Database/docs/DESIGN.md#create-and-open-failures),
a failed file, storage or index operation raises `DatabaseException` with `CB06005`. The message
names the operation to retry once the condition is resolved. If storage goes offline, create
reports the same storage failure and open raises `DatabaseOfflineException` with `CB06002`.
This holds whether or not a commit record was written.

A malformed catalog carries `CB06006`. An I/O failure inside a catalog or index-registration
wrapper carries `CB06005`.
Any failure during construction takes the acquired storage offline before disposal.
This preserves the journal without checkpointing an unfinished creation or partial recovery.
If taking the storage offline fails, the engine leaves it open.

## Storage corruption (#1160)

The engine reports `CK06008` immediately for a sharing violation.
The process-crash harness retries open only for an underlying sharing or lock
violation (HRESULT 0x80070020/0x80070021, or the current platform's EWOULDBLOCK/EAGAIN errno:
11 on Linux, 35 on macOS), including coded wrappers (#1713). .NET 10's Unix FileShare advisory
lock path stores the raw errno in IOException.HResult (see .NET 10's
[advisory lock handling](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/Microsoft/Win32/SafeHandles/SafeFileHandle.Unix.cs#L312-L325)
and [errno translation](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/Common/src/Interop/Unix/Interop.IOErrors.cs#L133-L136)).
Classification tests cover each platform's codes and reject foreign Unix errnos. The test-only
`CrashReopen` source is linked into the Blob.Client tests and Documents/Graph verifier fixtures
through the existing Compile/Link mechanism. A successful open decides readiness; retries are
paced at 25 ms with a 30-second hang guard naming the file and last error. Each attempt runs on
the thread pool and is raced against both guard and caller cancellation, including an open
that blocks synchronously or ignores its token. A detached observer consumes a late failure or
disposes a late successful database/engine (asynchronously when supported). Mid-open regressions
hold both synchronous and asynchronous opens past cancellation and verify late disposal. Other
I/O, corruption, permission and mixed aggregate failures propagate immediately.
A held-file regression proves refusal before release and
successful retry after release, while a persistent-failure test pins timeout diagnostics.

The [root corruption rules](../../Assimalign.Cohesion.Database/docs/DESIGN.md#storage-corruption-1160)
preserve the original cause and page context. A reclaimed slot reads as absent.
On create or open, a storage corruption report also carries `CB06004` for unrecoverable files.

## Wire contract ownership

`Assimalign.Cohesion.Database.Blob.Protocol` owns this model's wire messages, codecs, family singleton and transferred value shapes. Both engine and remote client reference that one assembly. Its public namespace and RootNamespace equal its project name. Engine requests, planning, catalog, storage and server lifecycle stay in `Assimalign.Cohesion.Database.Blob`. This extraction preserves wire bytes and validation; moved public types intentionally change namespace and assembly identity with no forwarders.


## Model component boundaries

The engine's catalog and storage components are internal. Both `src/Internal/Catalog/`
and `src/Internal/Storage/` use the `Assimalign.Cohesion.Database.Blob.Internal` namespace.

The architecture test checks that the engine keeps storage strategies, codecs and
catalog-aware persistence in `src/Internal/Engine/Storage/`. Transaction record spaces
and helpers for packing physical locations belong to `src/Internal/Storage/`.

The dependency direction is engine → catalog → storage → shared kernel. Storage cannot
reference the catalog or the engine. The catalog cannot reference the engine. The architecture
test uses Roslyn to resolve references against the compiler inputs, including partial and
generated types. It checks source folders and the assembly rules in the
[area README](../../README.md). Generated resource accessors and assembly metadata are
shared infrastructure.


## String comparison and collation (#1025)

Blob remains ordinal-only. Container and blob names, equality, sorted listings,
and prefix filtering use case-sensitive .NET ordinal string rules, with no case
or accent folding. Administrative database lookup remains ordinal-ignore-case.
Blob content is opaque bytes and is never linguistically compared. SQL database
defaults and column/expression `COLLATE` have no effect on names, metadata, or
content; configurable blob-name collation is deferred.

## Composition and lifetime

The engine owns one `BlobStorage` file set, one `TransactionCoordinator` and one `BlobCatalog`
per logical database. Metadata and content share the same data file and journal so a blob’s
head pointer and its chunk chain commit together. All paging, CRC checks, page allocation, WAL records, recovery,
transaction coordination, locks, and version reclamation come from the shared kernels.

The model client depends on the Blob.Protocol-owned message family and the shared connection client;
the engine server depends only on transport abstractions. These are reference directions.

```mermaid
flowchart LR
    Client["Database.Blob.Client"] --> Wire["Database.Blob.Protocol"]
    Blob["Database.Blob"] --> Wire
    Client --> SharedClient["Database.Client"]
    Blob --> Protocol["Database.Protocol"]
    SharedClient --> Protocol
    Blob --> Connections["Connections"]
    Blob --> Catalog["Blob Catalog component"]
    Blob --> Storage["Blob Storage component"]
    Blob --> Transactions["Database.Transactions"]
```

| Component or package | Responsibility |
| --- | --- |
| `Assimalign.Cohesion.Database.Blob` | Database/session/container lifetimes, ownership, publication and wire server |
| `Assimalign.Cohesion.Database.Blob.Client` | Typed streaming operations over shared connection exchanges |
| `Assimalign.Cohesion.Database.Blob.Protocol` | Shared Blob message family, codecs and transferred values |
| `Assimalign.Cohesion.Connections` | Generic connection and listener contracts; no concrete transport |
| `Assimalign.Cohesion.Database.Protocol` | Shared framing, handshake, versioning, errors and family-bound channels |
| `Internal/Catalog/` in Database.Blob | Metadata versions, directory and ordered listings |
| `Storage/` in Database.Blob | Stream adapters and chunk encoding |
| `Assimalign.Cohesion.Database.Transactions` | MVCC contexts, coordinator, locks and version ledger |
| `Assimalign.Cohesion.Database.Storage` | Shared page pool, allocator, WAL, CRC and physical recovery |

Engine creation starts four dedicated background threads: checkpoint, WAL flush, page
write-back, and version purge. Each worker is exposed through `Workers`. The engine reports
Running, Faulted while a worker keeps failing, and Disposed after disposal. Disposal
is idempotent, stops and joins every worker, then aborts active transactions and durably closes
all open databases. It attempts every database close even if one fails. Synchronous and grouped
commit modes both wait for durable commit; grouped commits use the engine's flush signal and
the kernel's bounded self-help window.

The shared checkpoint worker rechecks due work when it collects a deferred lane (#1283),
closing a consumed-wake retry gap without imposing a journal bound. The four-writer growth
measurement is opt-in (`COHESION_DB_PROBES=1`); deterministic lane and outside-bracket controls
remain in default CI. It reports existing `BracketOpen` skips and test-only process-wide
first-chance `StorageTransactionException` counts. Affinity is enforced for the Windows process
only: Linux affinity is per-thread, so no workload CPU limit is claimed there. Blob chunk and
metadata writes use the coordinator's apply gate; the observed 544 MB growth remains unattributed
and #1283 remains open.

A worker failure never ends a worker (#1268). Each worker catches per database: a failed
checkpoint, page write-back or group flush of one database is reported
(`DatabaseEngineWorker.ReportFailure`, the worker's `Fault`), the pass goes on to the next
database, and later passes skip that database for `DatabaseEngineWorker.FailureBackoff` (one
second, PostgreSQL's error sleep, `src/backend/postmaster/checkpointer.c:286-346`,
`bgwriter.c:154-205`) while every other database keeps the worker's full pace (#1268 review); the
first pass that finishes that database's work clears its record. A failure that took a database offline — a
failed durable flush (#1243) or drain of the journal's append buffer (#1252), or a header slot
write that failed (#1268), after which no checkpoint could truncate its journal — is not the
worker's: every later operation is refused
with `CB06002`, the workers skip the database, and the engine lists it in `OfflineDatabases`.
The root engine base's pump runs a worker again after the backoff if its loop ever ends early,
and the engine then reports Faulted until disposal; a `DatabaseEngineWorker`, the only kind the
engine attaches since phase 4 of the concrete-types plan, records a failed pass instead and its
loop lets nothing escape. Each pump thread is named for its worker (`{engine}/wal-flush` and its
siblings; it was `{engine}/{kind}` before phase 4). Before #1268 one unexpected exception ended a
worker for good.
`BlobWorkerResilienceTests` covers each case, a group flush's drain and its fsync both. It also
checks that a database whose checkpoints keep failing leaves the other database a pace a
worker-wide backoff cannot reach: over a shared six-second window more than twice the backoff's
checkpoints, the floor that fails every worker-wide backoff or stall of one backoff a pass, with
the median second's share of the no-fault checkpoints as a secondary signal. A smaller worker-wide
slowdown can pass; the deterministic signal that would catch it is required follow-up work (the
SQL engine's DESIGN.md, "Engine-owned background workers"). It also checks that a writer queued
behind another writer of the same blob when the database goes offline (a
header slot write, a journal fsync or a journal drain failing) gets the coded refusal at once
instead of waiting for the reopen: an offline database undoes nothing, so the writer holding the
lock keeps it, and the coordinator ends every lock wait instead
(`TransactionCoordinator.AbandonLockWaits`, wired to the storage's offline hook). The holder keeps
the lock even when its own upload's journal drain takes the database offline: the failed upload
aborts its explicit transaction (#1225), and the abort rolls nothing back and releases nothing (the
holder's context stays open and active, and no undo waits for a retry), so the queued writer is
refused, never granted. The queued writer queues before the fault and does
nothing that drains: a container lookup is an autocommit read whose commit drains the journal, and
one that commits after the fault gets the unconfirmed commit of #1243 instead of the refusal.

**A failure that persists takes the database offline (owner decisions 25 of 2026-10-06 and
42 of 2026-10-07).** When
the checkpoint, page write-back, write-ahead flush or version-purge worker keeps failing on one
database for `WorkerFailureWindow` across at least `WorkerFailureMinimumPasses` failed passes in a
row (engine options, 100 s and three by default since owner decision 42 of 2026-10-07, which
replaced decision 35's count of a hundred passes: the window of Neo4j's ten failed checkpoints,
`community/kernel/src/main/java/org/neo4j/wal/checkpoint/CheckPointScheduler.java:41-42`, at its
ten-second checkpoint check, `CheckPointThreshold.java:40`, measured on the engine's clock from
the first failed pass, so every worker gives up about that long after its first failure: about
100 s for a failing checkpoint, page write-back or write-ahead flush, about 101 s for a version purge's
full pass and about 102 s for a deferred undo, where the count took about 100 and 92 minutes;
the root `DESIGN.md`, "Why time, not a count"),
the root worker base asks the engine to give up on it, and
`BlobDatabaseEngine.TakeDatabaseOfflineCore` takes the database's storage offline with the
`StorageOfflineCause` that names the worker (`CheckpointFailures` and its siblings). A second checkpoint in a row
that fails while the database's journal holds `JournalSizeLimit` bytes (an engine option; zero, the
default, means four times `CheckpointJournalSize`, 1 GiB at its default) takes it offline with
`JournalSizeLimit`; one failure of a journal that reached the cap with no failure at all (#1283)
is retried like any other. Either way the database goes offline through the #1243 machinery: every
operation is refused with `CB06002`, its lock waits end, nothing more is written to it, and the
engine lists it in `OfflineDatabases` until `OpenDatabaseAsync` reopens it (a hosted engine's
application reopens it with backoff, owner decision 22). The engine takes it offline on a thread-pool thread, never the worker's,
so a give-up that waits for a hung fsync of that database holds back none of the others, and it
finds the database in its published snapshot, without its registry lock.
Once the database is offline, or whenever it closes, the engine ends every
worker's failure record of it, so the engine reports `Running` at once and a reopened database
starts a new streak; a database already offline or closed is not counted. Until the
failing database's work succeeds or it goes offline the engine is `Faulted`, but
`BlobDatabaseServer` refuses only that database ("Server lifecycle and failure semantics", owner
decision 42). `BlobWorkerResilienceTests` pins it: a checkpoint failure that persists takes only its
database offline once it lasted the window across the minimum of passes (on a clock the test
moves; the minimum of passes inside the window leaves it online), a journal past the cap does on its second
failed checkpoint in a row, one transient failure of a journal already past the cap does not,
and a transient failure under the window does not (the window starts again once a checkpoint
finishes). A database opened from a copied file set, whose storage carries the original's name
in its file header, goes offline for its own write-back failures, never the original: the
write-back and flush workers visit the engine's databases and report under the database's
name, not the storage's (owner decision 25 review). The
suite's other engines set the minimum of passes and the journal cap out of reach, since
they keep a database failing on purpose.

**A database closed outside the engine is forgotten once its close ends** (owner decision 33 of
2026-10-06, #1289). A holder may dispose a database directly or through `session.Database`; the
close then tells the engine (`BlobDatabaseEngine.ForgetClosedDatabaseCore`), which stops tracking
it, so a later `OpenDatabaseAsync` opens
it again from its files: a new instance with every committed blob. An in-memory database reopens
with its blobs too, because the engine keeps each in-memory file set's streams until its own
disposal releases them (`DatabaseMemoryFiles`) and the open copies the closed streams' bytes and
runs the same recovery over them (#1272); before #1272 an in-memory reopen got empty storage.
While the close runs, the engine still tracks the closing database, so the workers'
closed-database skips ("Concrete types", option B) still cover it; an open waits for the close,
`TryGetDatabase` does not report
the database, and a drop or the engine's disposal waits for it, so nothing reuses the files under
the close. The forget removes the instance under the lock of the registry, and only when the
registry still holds that same instance. A holder's close that stalls (a fsync that does not
answer) holds back the creates, opens and drops of this database and the engine's disposal, and no
other database (root `DESIGN.md`, "A stalled close holds back its own database").
`BlobEngineTests.OpenDatabaseAsync_DatabaseClosedOutsideTheEngine_ShouldReopenItWithItsBlobs`
closes a database both ways, in memory and on disk, with an upload of an uncommitted transaction:
the reopened instance is new, holds the committed blobs (a small one and a 100,000-byte one)
byte for byte and not the uncommitted one, takes uploads, and a second close and open keeps them.
The server test that closes a database outside the engine asserts that the reopen serves it
again over the wire and in process.

File-backed databases use `<RootPath>/<storage name>/blob.dat`, `blob.log`, and `blob.bak`,
where the storage name is the invariant lower case of the database's name (#1392). Database names
compare ignoring case, so every spelling of a name reaches that one directory on every OS: on Linux
an open of `SALES` finds `sales`, a create of `SALES` after `sales` is refused as existing, and a
drop of `SALES` drops `sales`. Every model uses the same mapping in
`DatabaseFileNames` (see §3.3 of the area design). A name
follows the area's one rule, with the same verdict on every OS: 1 to 128 ASCII letters, digits,
`_`, `-` and `.`; no leading, trailing or doubled dot; no Windows device name before the first
dot. Database enumeration includes persisted databases and opens them through recovery; health
uses the non-opening OpenDatabases snapshot described below. Enumeration takes
each directory that is a lower-case valid name holding `blob.dat`, so it skips a case-variant
directory made outside the engine (outside the contract: on Windows and macOS the file system
resolves an open's lower-case path to it). An open needs `blob.dat` too, so a directory without it,
left by an interrupted create or drop, receives a coded `DatabaseNotFoundException`. Only a
declared create can retry in an empty directory. An explicit drop removes the directory.
`TryGetDatabase` returns false when a name breaks the rule. A database reports the spelling its storage header kept from
its create, whatever spelling opened or listed it. In memory the engine's `DatabaseMemoryFiles`
keys the file set by the same storage name. `BlobDatabaseNameTests` pins each case in memory and on
disk, asserting the exact directory names it leaves with ordinal comparison.
`TryGetDatabase` addresses the open instance set. Container and blob names are ordinal and
case-sensitive; a slash in a blob name is ordinary name content, never a database selector.
A file set in another storage format (#1251) is refused by the storage before its journal is
read, and the engine names the database: "Database 'x' cannot be opened. CK06001: …", the
storage's `StorageFormatException` as its inner exception, the files byte-identical
(`BlobEngineTests`).

GetDatabasesAsync opens stored databases through recovery, skipping only names whose open throws
DatabaseNotFoundException, while health reads the OpenDatabases snapshot without recovery.
Health never opens, reopens or waits for a database and takes no engine lock. A stored database
never attempted by this process is absent from health. A failed stored open contributes an
Unhealthy component from DatabaseEngine.FailedOpens, including when GetDatabasesAsync attempted
it. Successful open/create/drop, absence or engine disposal clears that failure record (#1790).
OpenDatabases retains offline open instances and excludes closing ones.

After startup version negotiation, a disposed engine or engine-wide failure gets
`Unavailable` first. The server then checks the shared `DatabaseFileNames` rule before
authentication. An invalid name gets `DatabaseNotFound` with the same reason as
`AddDatabase` and the SDK.

### Interrupted creation (#1421)

A missing journal or backup beside an established data file gives `CB06004` in
`DatabaseException.Diagnostics`. A complete header proves the sidecars existed at creation.
Their absence can mean an interrupted drop or lost acknowledged commits. The engine never
silently recreates a sidecar, even beside an empty closed database. Preserve ambiguous
files and restore a complete backup. This follows Neo4j's
missing-log refusal (community/configuration/src/main/java/org/neo4j/configuration/GraphDatabaseSettings.java:697-698;
community/kernel/src/main/java/org/neo4j/kernel/recovery/Recovery.java:1146-1153).
Before any header slot verifies, only a declared create can start over, subject to
the [shared restart rule](../../Assimalign.Cohesion.Database/docs/DESIGN.md#interrupted-create).
An empty directory or only empty sidecars give `CB06004` on ordinary open or create.
With no data file, sidecar bytes or foreign entries give `CK06004`. Finish a known drop
with `DropDatabaseAsync` on an engine that does not declare the database. Otherwise
preserve all files and restore the complete set from backup. A clean-close journal
beside a truncated header also requires preservation.

See [file ownership](../../Assimalign.Cohesion.Database/docs/DESIGN.md#file-ownership)
for open conflicts, unrelated entries and the behavior when exclusive locks are unavailable.

A partial final data page proceeds through WAL recovery. Recovery may leave an uncommitted extension torn
at the tail; storage ignores that tail and overwrites it at the next allocation, preserving all
committed data. Only corruption is classified as unrecoverable damage. Transient storage I/O
failures, including a full pinned buffer pool, ask callers to retry open after the condition is
resolved, without drop or backup advice. No record or storage format changes.

## Chunk chain and disk compatibility

A visible catalog metadata version references the head of an immutable content chain. Each
chunk references its successor; zero ends the chain. Empty objects have zero head and length.
Replacement metadata references a new chain; readers holding an older snapshot continue to
reference the old chain until their streams close. The diagram shows those references.

```mermaid
flowchart TD
    Cur["Current blob metadata"] --> Head["New head chunk"]
    Head --> Next["Next chunk"]
    Next --> End["Last chunk; next = 0"]
    Old["Older metadata version"] --> Prev["Previous content chain"]
    Reader["Reader snapshot"] --> Old
```

The [storage](#storage-component) and [catalog](#catalog-component) sections specify the byte layouts.
Both use kernel slotted pages and a 16-byte prefix: little-endian UInt64 writer at offset 0
and UInt64 deleter at offset 8. The record kind at offset 16 distinguishes container metadata
(1), blob metadata (2), and chunks (3). Metadata uses owner-zero pages; content uses nonzero
owners. Packed locations store the page identifier in the high 48 bits and slot in the low
16 bits. The catalog carries content length, content type, original creation and latest
modification timestamps, a durable unique entity tag, CRC-32C and the head location. The chunk
format specifies its own format byte and link/payload offsets in the storage document.

## Atomic publication and recovery

An upload holds one logical `TransactionContext`. Its chunks apply in physical
statement brackets through `TransactionCoordinator.ApplyStatementAsync`; each created record
is tracked by the shared version store. The stream holds one chunk buffer, not the object, and
during a write up to 16 encoded chunks beside it.
Flush can persist chunks while leaving them unpublished. Successful disposal finishes the last
chunk, tombstones replaced content, saves metadata, and commits the automatic transaction.
Inside an explicit transaction it only finishes the statement; transaction commit publishes
all its changes together. Entity tags reserve values from the durable storage sequence allocator,
so repeated writes in one transaction also get distinct tags.

Failure or cancellation aborts the logical transaction; inside an explicit transaction the
transaction then waits, Faulted, for the caller's rollback (see
[Failed operations in explicit transactions](#failed-operations-in-explicit-transactions-1225)).
The storage stream hands its abort callback the failure it throws to its caller, so the
transaction can report what aborted it. On restart the shared page recovery
replays physical brackets, then the coordinator classifies logical transactions and scrubs
uncommitted writer stamps before catalog loading. Checkpoints go through the coordinator so
the checkpoint record preserves every active logical sequence across WAL truncation. A crash
after some chunk brackets commit therefore leaves no visible partial blob. The metadata directory
is rebuilt from metadata pages after recovery and listing never scans content pages.

Deletion tombstones metadata and all chunks in the same logical transaction. Version purge
reclaims them after every reader snapshot that could see them ends, returning empty pages to
the kernel free-space map. Undo, purge, and recovery operate in bounded physical batches, and
the kernel reads recovery journal frames sequentially rather than retaining their page images.
The version ledger and page directory retain small per-record/page identifiers; the payload
itself stays on disk. File-backed storage is required when content exceeds available memory.

### Chunks per bracket

All writers of a database share one apply gate, and a turn at a contended gate costs more than a
free one: the next writer spins for it or has to be woken. The engine therefore takes as few turns
as it can:

- A write call stores the chunks that it completes in brackets of up to 16
  (`BlobStorage.ChunksPerBracket`, about 128 KiB). None of them waits for the next call, so a slow
  source holds no complete chunk in memory. A bracket of more chunks would save little and make
  the other writers wait longer.
- The bytes behind the last complete chunk are stored in the bracket that changes the catalog.
  An upload below one chunk is one bracket.
- A replacement and a delete tombstone the old chunks in brackets of 16. The last ones go into the
  bracket that changes the catalog, so the delete of a blob of up to 16 chunks is one bracket.

A bracket that fails leaves none of its chunks and none of their entries in the undo ledger.

With this, the locks on names and an apply gate that a running writer may take before a sleeping
one, measured on 4 cores with the files on a disk, against the engine that let one writer at a time
into a database (uploads per second, measured 2026-12-28):

| Load | Clients | Before | Now |
| --- | --- | --- | --- |
| Small uploads | 1 | 5,900 | 6,200 |
| | 4 | 4,100 | 6,600 |
| | 16 | 3,700 | 8,500 |
| Uploads of 1 MiB | 1 | 143 | 149 |
| | 4 | 142 | 139 |
| Transactions of 50 small uploads | 1 | 38,700 | 41,600 |
| | 4 | 35,200 | 37,600 |
| | 8 | 34,700 | 38,100 |

Differences below about 10 % are within the spread of the runs.

The price is in the last two rows, and it is processor time. Several clients whose transactions
hold many small uploads used to take turns with whole transactions. Now they take turns with every
upload. They store as many blobs as before, but keep 2.3 cores busy in place of 0.8. Where the
files cost nothing the hand-over still shows: on a memory file system 4 clients store 41,100 blobs
per second in place of 55,100, and 8 clients 37,900 in place of 54,900. A client that waits behind
another client's slow upload gains more: a small upload beside it waited for its end and now takes
2 milliseconds.

## Sessions, concurrency and ownership

Container operations exist only on the session (owner decision 32 of 2026-10-06):
`BlobDatabaseSession.CreateContainerAsync`, `GetContainerAsync`, `DropContainerAsync` and
`GetContainersAsync` run in its active transaction when one is open, and otherwise each in an
automatic transaction; containers it returns are bound to it and use the same coordinator and
explicit transaction, without a session parameter on their operations. Until decision 32 the
database carried session-less copies whose containers used automatic transactions outside any
session. The engine had one writer at a time then, so a write through one of them (a create, a drop,
an upload or a delete) while the caller's own session held an explicit transaction's writer lock
waited for that transaction, and a caller that awaited it before ending the transaction waited
until the call's token was canceled. With the session as the one entry point that self-wait
cannot happen. `session.Database` is the unbound database. Disposing it closes the
database for every session, never the session itself. Once that
close ends the engine forgets the database, and a later `OpenDatabaseAsync` opens it again with
its blobs, in memory as on disk ("Composition and lifetime", owner decision 33). Session
disposal invalidates bound containers and streams.
Snapshot and ReadCommitted isolation are supported; unsupported isolation is
rejected rather than weakened. Read operations pin the selected snapshot until stream disposal.
An explicit ReadCommitted operation also retains a fixed snapshot pin so an earlier writer
committing during download cannot advance the purge horizon past its selected content.
Statement pins use `TransactionCoordinator.BeginSnapshotPinAsync` (#1351), retaining their
manager registration, fixed snapshot and existing rollback/disposal release paths. Pins remain
in the current-transactions gauge but move none of the begin, commit or rollback rates and
emit no Verbose kernel lifecycle events. A real explicit rollback still counts. Read-only pins
append no lifecycle records (#1280); registered statement snapshots are outside this change.

**A download whose transaction ends during a read reports the end.** The content stays only as long
as the transaction runs. When another thread ends it, the version purge can take the content while
the read takes its chunks, and a rollback takes back the content that the transaction wrote itself.
The chunks are then gone, or their places hold another blob. `BlobGuardedStream` therefore checks
after every read, before it hands out the bytes or the error, whether the operation has ended
(`BlobOperation.HasEnded`). If so, it clears the caller's buffer, and the caller gets what a read
after the end gets: `CK04002`, `CK07004` for a closed session, or an `ObjectDisposedException` for a
closed database or stream. A rollback and the disposal of the database count from their start,
because the kernel keeps the transaction active while it takes back the changes.

**A writer locks what it changes.** It keeps the lock until its transaction ends, and another
writer waits for it only when it changes the same thing. An upload therefore stops no other upload
for as long as it takes, and the commits of several clients can share one flush of the journal.

| Change | Database | Name of the container | Name of the blob |
| --- | --- | --- | --- |
| Upload, delete a blob | Intent exclusive | Intent exclusive | Exclusive |
| Create, drop a container | Intent exclusive | Exclusive | |
| Declared containers | Exclusive | | |

- The drop of a container waits for the writers of its blobs, and a writer of a blob waits for the
  drop. The declared containers of a database wait for all of its writers.
- A lock is on the name and not on the identity, because a container that is being created has no
  identity that another transaction can see. The lock table holds a 64-bit FNV-1a hash of the name.
  Two names with one hash wait for each other, which is safe.
- Snapshot readers take no lock.
- A wait has no time limit of its own. It ends with the token of the caller, with the end of the
  waiter's transaction, or when the database goes offline.
- An explicit transaction keeps one lock for each blob that it writes, as one of the Key-Value model
  does for each key.
- **An operation that waits holds none of its own locks meanwhile.** `BlobDatabase.LockAsync` tries
  all of them. When one is not free, it gives the others back, waits for that one, and tries again.
  A writer that waited for a blob with a mark on the container would keep the transaction that has
  changed this blob from dropping the container, and each would wait for the other.
- So only the locks that an explicit transaction keeps from its earlier operations can close a
  circle. Two of them can wait for each other when they change the same names in different orders. A
  drop counts as a change of every blob of the container that another transaction has written. The lock
  manager refuses the request that would close the circle, and that transaction aborts with
  `DatabaseTransactionDeadlockException` (`CK04015`). The caller can run it again. An operation
  outside an explicit transaction is never refused this way.
- The lock queue is first come, first served. While a drop waits for a slow upload, later writers of
  that container wait behind the drop. While the declared containers wait, all later writers do.
- An upload keeps its transaction open until its stream is disposed. The version purge keeps what a
  snapshot of that age can see, so the replaced and deleted content of all blobs stays in the file
  until the upload ends.

Before, every writer took one exclusive lock on the database for the lifetime of its upload. The
SQL engine locks a table and its rows in the same two steps.

Under its locks, a write in a transaction at `Snapshot` compares snapshot-visible metadata with
the latest state and is rejected when it is stale. Every other write takes its snapshot after the
locks and has nothing to compare ([Write conflicts](#write-conflicts-1470)). Latest snapshots
exclude committed contexts still tracked between lock release and coordinator untracking (#1664),
mirroring
Documents' filter (db1a2e3bf) while preserving caller-owned writes and excluding every
other tracked context; this applies to container creation/deletion, container metadata,
blob replacement metadata and blob deletion. PostgreSQL likewise ends transaction
visibility before lock release (`src/backend/access/transam/xact.c:2425-2430`).
A session admits only one active operation/stream.
This avoids overlapping uploads in the same transaction replacing the same original version.
When a transaction ends, the lock manager releases its grants and fails the requests it still has
queued, so an operation whose session closes or whose transaction rolls back while it waits for
a lock fails at once. A request queued just after that release is granted later, so
the operation also checks its context once the grant arrives and releases the grant if the
transaction has ended (`BlobLifecycleTests`); without that check the lock stayed
granted to an ended transaction and every later writer of the name waited forever. The kernel sets
an ended transaction's state before it releases its locks, which is what makes the check
sufficient. The Documents and Graph engines have the same check, and KeyValuePair has it for key locks. The
release goes through the coordinator's lock manager, which leaves it to the transaction manager
while the manager still tracks the transaction: a rolled-back transaction whose undo the kernel
had to defer keeps its locks until the version-purge pass completes the undo, so a late
operation's clean-up cannot hand the next writer the lock over blob versions the undo has not
removed yet (#1226, `Database.Transactions` DESIGN.md, "Ending a transaction").

### Failed operations in explicit transactions (#1225)

The [transaction undo ledger](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#transaction-undo-ledger)
holds the packed locations of content chunks and catalog records, 17 bytes each. Blob content
stays in storage. Replacing a blob records both the old and the new chunk chains. A file engine
moves undo past 64 MiB to `RootPath/.cohesion-temp/blob`. CB05001 means that the temporary
space is full or unavailable. It gives the reason and the bytes already charged
and advises committing in smaller transactions. This refusal follows the same
abort rule as any other failed operation.

An operation that fails inside an explicit transaction still aborts the whole transaction
(owner, 2026-10-25, #1726). An upload writes its chunks in physical brackets of up to 16, and a
delete tombstones a chain in the same way. The partial-undo substrate
preserves this failure rule; marker controls also refuse while a write stream is open (CK04010). Until #1225 the session then
dropped the rolled-back transaction from view, so the next operation silently ran in autocommit
and the caller's `RollbackAsync` threw. The session now follows the contract the Graph engine set
in #1188 (Graph [DESIGN.md](../../Assimalign.Cohesion.Database.Graph/docs/DESIGN.md#failed-statements-in-explicit-transactions-1188)),
with its own code, `CB04001`; the Documents engine follows the same contract with `CD04101`,
and its [DESIGN.md](../../Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#failed-statements-in-explicit-transactions-1225)
records the reference-engine evidence (PostgreSQL, Neo4j, RavenDB) both engines follow.

1. The failure rolls the transaction's work back at once and releases its locks, so the aborted
   transaction blocks no other writer while it waits for the caller. (When the undo itself fails,
   the kernel keeps the locks until its version-purge pass completes the undo; see
   `Database.Transactions` DESIGN.md, "Ending a transaction".)
2. The transaction stays the session's `CurrentTransaction` and reports `TransactionState.Faulted`.
   Every later operation on the session fails with `CB04001`: `OpenWriteAsync`,
   `OpenReadAsync`, `GetPropertiesAsync`, `DeleteAsync`, `GetBlobsAsync` and `GetOwnershipAsync`
   on session-bound containers, and the session's own container operations
   (`CreateContainerAsync`, `GetContainerAsync`, `DropContainerAsync`, `GetContainersAsync`).
   `BeginTransactionAsync` fails with
   `CB04001` too. The error names the original failure in its message (`Cause: ...`) and carries
   it as `InnerException`. A refused operation does not change the transaction.
3. `RollbackAsync` succeeds, leaves none of the transaction's writes, and returns the session to
   autocommit. Disposing the transaction or the session ends it the same way. A rollback of any
   transaction that did not commit may be repeated and raises nothing; a rollback of a committed
   transaction is refused. This holds when the rollback, or the session's disposal, runs while an
   operation of the transaction is still running on another thread (a large delete tombstoning
   its chain, an upload between two writes): the kernel admits no physical bracket of a
   transaction whose end has begun and waits for the one already applying before it undoes the
   transaction (Transactions [DESIGN.md](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#ending-a-transaction-under-a-running-statement)),
   so the running operation fails with `DatabaseTransactionAbortedException` and writes nothing
   that outlives the rollback. Before that rule, the operation went on stamping chunks with the
   rolled-back sequence after the undo; once a checkpoint truncated the abort record, recovery
   read those tombstones as committed and the purge reclaimed the content of a blob that was never
   deleted. An operation still waiting for a lock fails at once.
4. `CommitAsync` fails with `CB04001`, commits nothing, and ends the transaction (`RolledBack`).
   It keeps that answer after the transaction has ended some other way, so a host's commit gets
   `CB04001` whether it runs before or after the server session's teardown disposed the
   transaction. A commit after the session closed fails with `CB04001` too, naming the closure
   ("The session closed before the transaction ended.") when no operation failed first, or the
   operation the closure aborted ("The blob session closed while the operation was running.",
   an open stream included). A
   commit the kernel aborts throws `DatabaseTransactionAbortedException` and leaves the
   transaction `Faulted` and ended. A commit while an operation of the transaction still runs (a
   stream still open, or an operation waiting for a lock) is refused before it starts
   ("An operation of the transaction is still running; commit after it completes.") and leaves
   the transaction active.
5. Every failure of an operation that started counts: an unknown container, an upload refused
   because the blob exists and `Overwrite` is false, a snapshot conflict, an upload stream whose
   chunk write, publication or cancellation fails after it persisted chunks, a canceled wait for
   a lock, a read stream whose read fails (a canceled `ReadAsync`, a checksum mismatch, a
   storage error), and a stream whose disposal fails. These failures leave the transaction
   unchanged: argument validation (a null, empty or whitespace name, an invalid read buffer), a read
   on an operation that already ended or that ends during the read, `ExecuteAsync` (Blob has no
   statement language), and the refusal of a second concurrent operation on the session.
6. Autocommit operations are unaffected: a failure ends only its own operation transaction.
7. A rollback or commit observes its cancellation token only before it starts, and one that has
   started runs to completion and always ends the transaction (#1226): the transaction kernel
   completes a started rollback whatever fails (a lost abort record is ignored, and a failed undo
   is retried by the kernel with the locks held), and it aborts a commit it cannot complete.
   Until #1226 a journal or storage failure could leave the context active behind a failed
   rollback, and the session kept the transaction `Faulted`, refusing work with `CB04001`, until a
   later rollback completed; that end-failure state is gone, as it is in Graph. The kernel still
   refuses a rollback before it starts while the database closes (`ObjectDisposedException`: the
   manager's disposal flags itself before it claims any end, so every end refused during the
   close fails this way); the context then stays active only until disposal's own abort ends it,
   the session refuses operations in the ended transaction ("being committed or rolled back;
   start the operation after it ends."),
   another `RollbackAsync` fails the same way while the close runs and is accepted once the
   close's abort ended the context, and a `CommitAsync` commits nothing.

Transaction-kernel failures cross the engine boundary translated (`DatabaseTransactionDeadlockException`,
`DatabaseTransactionAbortedException`, and `DatabaseTransactionCommitUnconfirmedException` for a
commit whose record was written but could not be made durable, which leaves the transaction
`Committed`), never as the kernel's own exception types, for operations
and for every end of the explicit transaction: commit, rollback, disposal, the session's closure,
and the abort an operation failure starts. One translation (`BlobDatabase.TranslateKernelFailure`)
serves them all. The unconfirmed commit's Diagnostics carry the model's code on every path, the
explicit commit and an upload's own commit alike (owner decision 24 of 2026-10-06, #1272):
`Database '{name}' went offline while a transaction was committing: ...`, built by the
root's `DatabaseTransactionCommitUnconfirmedException.Create(code, database, cause)` with the
kernel's `TransactionCommitUnconfirmedException` as its inner exception; before #1272 this path
carried the kernel's message alone. The lifecycle is the Documents state diagram with operations
in place of statements. Since phase 4 of the concrete-types plan the end state machine this
section describes is the root `DatabaseTransaction` base's, and the session state, the "already active" check and the
one-operation hold are the root `DatabaseSession` base's; the model supplies `CB04001`,
`CB06002`, the kernel calls and this translation ([Concrete types](#concrete-types-concrete-types-plan-phase-4-1260)).

Over the wire a failure is terminal (see "Server lifecycle and failure semantics"): the server
writes `ExecutionFailure` and closes the connection, and the session's teardown disposes the
engine session and so ends the transaction. That includes a failure that came before an
operation started, which leaves an in-process transaction unchanged: over the wire every failure,
pre-start refusals included, ends a host-opened transaction, because the connection ends with it.
So that the outcome never depends on timing, the server aborts a still-usable host transaction
with the failure before it writes `ExecutionFailure`. No later request can reach that transaction
over the same connection, and a request on a new connection runs in a new session. A host that
opened the transaction on `DatabaseServerSession.DatabaseSession` sees the contract's ROLLBACK
and COMMIT answers whichever of its call and the teardown runs first: ROLLBACK raises nothing,
and COMMIT fails with `CB04001` naming the failure. A teardown without a failure (the client
disconnects, a protocol violation, a server stop) ends the transaction too, and a later COMMIT
fails with `CB04001` naming the session's closure (`BlobTransactionFailureWireTests` in
`Blob.Client`). An upload borrows the server session's open host transaction. If none is open,
the server begins and commits its own transaction for the upload.
The exchanges run the bound session's own container operations (option B), so they join that
session's transaction.

Containers carry stable identities distinct from their names, so a dropped and recreated
container cannot be addressed through an obsolete handle. Runtime creation marks them Adhoc.
Dropping a Schema-owned container throws `DatabaseObjectLockedException` with its name,
owning schema, and `DROP CONTAINER`, matching SQL's ownership semantics. There is no Blob
schema provisioner; tests directly save a Schema marker through the catalog.

## Verification and limits

### Container ownership discovery (C2)

`GetContainersAsync` (on the session or the database), `BlobContainer.GetBlobsAsync`, and
`BlobContainer.GetPropertiesAsync` already provide object discovery. Ownership is the only
additional surface: `BlobContainer.GetOwnershipAsync()` reads a read-only property
bag containing `OWNER` (`DatabaseObjectOwner.Adhoc` or `DatabaseObjectOwner.Schema`) and
`OWNING_SCHEMA` (the owning schema name, or null). These names and meanings match SQL's
`COHESION_SCHEMA.OBJECT_OWNERSHIP`; the existing container handle supplies the object identity.
No replacement listing API or Blob statement language is introduced. Until phase 4 of the
concrete-types plan the member was an extension over the former `IBlobContainer` interface that
cast to the internal implementation, so the interface did not widen; the sealed `BlobContainer`
carries it as an instance member.

The member reads the container's current catalog version through the same operation snapshot
as blob reads. Explicit Snapshot transactions retain their visibility; ReadCommitted operations
read fresh metadata. Automatic operations read current committed metadata. Results are detached
read-only dictionaries, never stored metadata copies that require synchronization. Mutation
through `IDictionary` (assignment, add, remove, or clear) throws the documented BCL diagnostic
`NotSupportedException`. Its explanatory message is localized by the runtime. The engine
builder sets and releases ownership in its provisioning transaction.

Ownership remains scoped to the handle's database and session. The stable container id is
checked before reading, so a dropped and recreated container cannot be inspected through a
stale handle; disposed sessions and canceled operations retain their ordinary diagnostics. The
extension's two refusals are gone with it: a null container and a foreign implementation of the
interface ("This blob container does not support ownership discovery.") cannot reach an instance
member of the sealed type.

The Shouldly suites cover chunk boundaries, empty objects, replacements, metadata/prefix
listing, page and content CRC, snapshots, rollback, stale writers, cancellation, ownership,
logical database lifecycle and scope guards. A child process round-trips a 128 MiB object with
a 64 MiB managed heap and reopens the persisted object. A separate fixture is killed with
unfinished replacement and new-object chains after checkpoint/write-back passes; restart keeps
the committed object and hides both unfinished writes.

### Container statistics

`BlobConnection.GetContainerStatisticsAsync` dispatches to the session's internal
`GetContainerStatisticsAsync`, which resolves the container name and its blob versions under one
operation snapshot. Each visible blob contributes once, including zero-length blobs. The result
sums content lengths and takes the maximum modification timestamp
among the visible versions. An empty container returns zero for both totals and a null timestamp.
Staged chunks have no published catalog entry. A read in another transaction sees committed
versions according to its snapshot, including across a concurrent replacement or delete.

The version directory keeps the blob names of a container under its identity, with the length and
the modification time of each version. Statistics walk these names and read no page. The work grows
with the names of the container and, for an older snapshot, with the versions that are newer than
it. The walk holds no lock while it adds up, and checks cancellation at each name. It uses the same
session admission, connection lifetime and shutdown bounds as listing. A client can supply an
exchange deadline through its cancellation token. Container listing reads the names of the
containers only.

## Blob wire family

Blob.Protocol owns the Blob message family; `Database.Protocol` supplies framing and the
immutable family seam. `BlobProtocol.Family` binds one `ProtocolChannel` to Blob for its entire
lifetime. The listener endpoint selects this family before reading startup; no model discriminator
is added to the handshake. All family identifiers below are model-scoped: another model may use
the same byte on its own endpoint, but the Blob channel cannot switch interpreters during a session.
An independent client must connect to a configured Blob endpoint and complete the shared
Startup → Authenticate → AuthenticateResponse → Ready exchange before sending a Blob request.
Startup selects the database; container and object names never select or switch databases.

The shared envelope uses frame bytes 0–3 for a big-endian UInt32 payload byte count, frame byte 4
for the message type, and frame byte 5 onward for exactly that many payload bytes. The shared
envelope caps payloads at 16 MiB. Blob content
instead uses nonempty chunks of at most 65,536 bytes, so an object can exceed both a frame and
available memory. No object-sized allocation or seeking is needed by either transfer helper.
The sender retains one reusable 65,536-byte array; the receiver materializes and writes one
bounded frame at a time. Incoming framing still enforces the shared 16 MiB ceiling before
allocation, and Blob decoding rejects a content frame larger than its stricter 65,536-byte bound.

The Blob family defines the following complete payload layouts. Integers are big-endian. A `text`
field is an Int32 UTF-8 byte length followed by exactly that many UTF-8 bytes, without a
terminator. Each text field is limited to 65,535 bytes, and invalid UTF-8, negative lengths,
missing bytes, and trailing bytes are protocol violations. Container and object names must
be nonempty and compare ordinally, case-sensitively. No Unicode normalization is applied.

| Byte | Message | Direction | Payload in order |
| --- | --- | --- | --- |
| 64 | `Read` | Client → server | `text container`, `text name` |
| 65 | `Write` | Client → server | `text container`, `text name`, UInt8 overwrite (`0` or `1`) |
| 66 | `TransferStart` | Content sender → receiver | Int64 length (`-1` unknown, otherwise nonnegative), `text contentType` (empty means unspecified) |
| 67 | `Chunk` | Content sender → receiver | 1–65,536 raw content bytes; no inner prefix |
| 68 | `TransferComplete` | Content sender → receiver, or server → client upload acknowledgement | Int64 actual content byte count, nonnegative |
| 69 | `ChunkAcknowledgement` | Content receiver → sender | Int64 cumulative accepted content byte count, nonnegative |
| 70 | `Delete` | Client → server | `text container`, `text name` |
| 71 | `GetProperties` | Client → server | `text container`, `text name` |
| 72 | `List` | Client → server | `text container`, `text prefix` (empty selects every object) |
| 73 | `Properties` | Server → client | `text name`, Int64 nonnegative length, UInt8 content-type presence (0 or 1), optional `text contentType`, UInt64 ETag, Int64 creation UTC ticks, Int64 modification UTC ticks, UInt32 CRC-32C |
| 74 | `OperationComplete` | Server → client | Int64 nonnegative result count |
| 75 | `ListContainers` | Client → server | Empty |
| 76 | `ContainerProperties` | Server → client | `text name`, UInt8 owner (`0` ad hoc, `1` schema), `text owningSchema` only for owner `1` |
| 77 | `GetContainerStatistics` | Client → server | `text container` |
| 78 | `ContainerStatistics` | Server → client | Int64 blob count, Int64 total content bytes, Int64 latest UTC modification ticks only for positive count |

Payload offsets restart at byte 0 after the shared five-byte frame header. `TransferStart` type 66
uses payload bytes 0–7 for a signed big-endian Int64 declared length (`-1` for unknown or a
nonnegative value), bytes 8–11 for a signed big-endian Int32 content-type byte length `N` from 0
through 65,535, and exactly `N` strict UTF-8 bytes starting at byte 12; its payload is therefore
exactly `12 + N` bytes. `TransferComplete` type 68 ends after payload byte 7 and uses that same
eight-byte signed big-endian Int64 slot for a nonnegative actual byte count.
`ChunkAcknowledgement` type 69 also ends after payload byte 7 and uses the slot for a nonnegative
cumulative accepted byte count. These decoders reject missing or trailing bytes. `Chunk` type 67
does not use this integer shape: its whole payload is 1–65,536 raw content bytes at offsets 0
through `N - 1`, with no inner length prefix.

This packet view shows the fixed transfer-control fields shared by those three control messages and
the `TransferStart`-only extension; its UTF-8 tail and the raw `Chunk` variant are specified above.

```mermaid
packet-beta
0-63: "TransferStart declared / Ack accepted / Complete actual length (i64, big-endian)"
64-95: "TransferStart only: content-type byte length N (i32, big-endian)"
```

`BlobPropertiesMessage` ends with the CRC-32C of the complete blob as a big-endian UInt32.
To verify a download, process the concatenated `Chunk` payloads in order, excluding frame headers
and metadata. Use Castagnoli with reflected polynomial `0x82F63B78`, initial value `0xFFFFFFFF`
and final XOR `0xFFFFFFFF`. The ASCII bytes `123456789` give `0xE3069283`.

Properties timestamps are ticks since 0001-01-01 UTC, limited to the DateTime range.
Content-type presence distinguishes null from an explicitly empty string. ETags retain all 64 bits.
Delete returns completion count 0 (absent) or 1 (deleted). Property reads return either completion
count 0, or one Properties frame followed by completion count 1. Listings emit one Properties
frame per object in ordinal name order, then completion with the exact object count. An error
replaces completion; no partial listing is a successfully completed result.

`ListContainers` dispatches through the authenticated Blob session. It pins one operation
snapshot and iterates the containers in ordinal order, including the session's own
changes when the host has opened a transaction. Nothing of the catalog is held while the server
writes a frame. It sends one
`ContainerProperties` per row and releases the operation before `OperationComplete`. The
row count is zero for an empty catalog. The listing reads only container metadata, including
builder-owned containers.

`GetContainerStatistics` sends one `ContainerStatistics` frame, then `OperationComplete` with count
one, including when the container is empty. A missing container sends `ExecutionFailure` with
`CB01001`, the diagnostic used by the other named container operations.

`Read` returns `TransferStart`, zero or more chunks, and `TransferComplete`. A `Write` request
is immediately followed by that transfer in the opposite direction. The sender waits for a
`ChunkAcknowledgement` after every chunk before reading more source content. The receiver writes
the chunk to its destination before acknowledging the cumulative count. Duplicate, out-of-order,
or incorrect acknowledgement counts fail the transfer. This one-chunk window bounds content in
flight even on transports without backpressure, including `Connections.InMemory`. The accepted
tradeoff is one round trip per chunk; a future window extension would require explicit negotiation
rather than silently increasing memory requirements.

The receiver checks cumulative content against a declared nonnegative length before writing an
excess chunk and checks completion against both the actual count and the declared count. With
unknown length, the completion count still must equal actual received bytes. Empty objects send
start and completion with no chunks. Chunk acknowledgement means the destination accepted the
bytes; it never means the object was published or durably committed. On upload, after receiving
and verifying `TransferComplete`, the server disposes the destination, commits only if it owns
the transaction, then sends its own `TransferComplete` with the verified length.

This exchange shows the upload request, the bounded content flow, and publication
acknowledgement when the server owns the transaction.

```mermaid
sequenceDiagram
    participant C as Blob client
    participant S as Blob endpoint
    participant D as Destination stream
    C->>S: Shared startup and authentication
    S-->>C: Ready
    C->>S: Write(container, name, overwrite)
    C->>S: TransferStart(length, contentType)
    loop One chunk in flight
        C->>S: Chunk(content)
        S->>D: Write content
        D-->>S: Write completed
        S-->>C: ChunkAcknowledgement(cumulative length)
    end
    C->>S: TransferComplete(actual length)
    S->>D: Publish upload
    D-->>S: Commit completed
    S-->>C: TransferComplete(actual length)
```

Only one request or transfer is active per connection; no transfer IDs or multiplexing exist.
Shared Ping/Pong are used between operations. A shared Error frame may terminate an exchange;
`BlobProtocolTransfer` converts it to `ProtocolException` including its stable code and message.
Any unexpected frame, EOF before completion, malformed payload, source failure, destination
failure, or cancellation aborts the transfer. Discard that connection instead of attempting to
resume at an uncertain frame boundary. A server must abort the associated upload transaction,
never publish a partial destination through successful stream disposal. Connection closure also
cancels a sender waiting for acknowledgement. Callers should supply cancellation deadlines.

`BlobProtocolTransfer` owns only the content sequence. It neither authenticates nor dispatches
requests, commits destination storage, sends the final upload acknowledgement, closes the
channel, or disposes caller streams. `ReceiveAsync` returns the content type and verified actual
length, replacing an initially unknown length. Reader/writer overloads consume the shared
`DatabaseProtocolExchange` frame endpoints without requiring ownership of its ProtocolChannel.
The overload accepting pre-read metadata resumes immediately after a validated TransferStart;
the server uses it to open storage with the declared content type before accepting content.
The caller must retain exclusive access throughout and discard the exchange after failure.
No concrete transport is referenced here.
Public codecs use explicit binary operations and strict UTF-8, with no reflection or object
serialization. Every Blob connection supports container listing (75–76) and statistics (77–78). See the
[Blob.Protocol design](../../Assimalign.Cohesion.Database.Blob.Protocol/docs/DESIGN.md#message-identifiers-and-protocol-version)
for negotiation and frame examples.

`BlobProtocolTests` use `Connections.InMemory` for authenticated request/transfer exchanges in
both directions. A generated non-seekable source and validating non-seekable destination move
16 MiB + 173 bytes without owning payload arrays. They verify content and a maximum 65,536-byte
gap between source reads and destination acceptance, even though that transport has no automatic
pipe backpressure. Additional tests fix independent wire vectors and cover empty/unknown lengths,
short reads, malformed encodings, completion-count mismatches, and cancellation while awaiting
an acknowledgement. Existing Blob test source files are unchanged.

Names and metadata must fit one kernel record. Streams are sequential and not thread-safe.
Applications must dispose them; no finalizer commits a forgotten upload. Blob has no query
language, built-in authorization policy, replication, or compiled schema provisioning here.
The wire family widened no engine type, and the builder verb references only the area root seam.


## Server lifecycle and failure semantics

The server batches properties and statistics with OperationComplete in writes of up to
64 KiB. A listing flushes available rows before it waits for more. Ready belongs to the
handshake. TransferStart, each chunk, its acknowledgment and TransferComplete have their
own flushes so each side can continue the transfer. Error flushes immediately.

Terminal shared Errors (#1087) use one ShutdownDrainTimeout deadline starting before the
write. The pump flushes the complete frame, completes connection Output, consumes remaining
peer input until close, TerminalDrainLinger or deadline, then disposes. Deadline and hard-abort callbacks abort the
transport to release tokenless output completion; teardown joins that I/O and detaches callbacks
before disposing their token sources. Abort is claimed atomically before lifetime cancellation;
no lock is held across callbacks or transport I/O. Soft stop permits the graceful notice to drain. A stop racing the final Ready flush
retains that notice after authentication, even before the ready loop begins.
Capacity refusals follow the same rule without creating a session. They enter the rejection
registry before I/O, and Stop joins them after joining the accept loop. Every resource release is
attempted even when an earlier disposal fails.

TerminalDrainLinger defaults to two seconds and begins after output completion, including for
capacity refusals. It bounds only the peer-close wait; ShutdownDrainTimeout remains the outer
bound starting before any terminal write. An unread idle pooled client therefore cannot occupy
a MaxSessions slot or hold soft stop until the outer budget. Both options are positive, finite,
and at most 4,294,967,294 ms, checked at construction in every model. Rejection setup, including
linked-token creation and CancelAfter, is inside its cleanup boundary: setup failure still
disposes the transport and completes/removes the registry entry. ObjectDisposedException while
draining input means the transport closed, including a TLS reader closed by output completion;
it is not SessionCleanupFailed.

From the moment a session appears in `Sessions`, its `Completion` task belongs to that
session's pump. Both `Completion` and `DisposeAsync` wait for teardown, including rollback
of any open transaction, removal from `Sessions` and the `SessionClosed` event.

StopCoreAsync intentionally joins all session and rejection completions after hard abort,
without another timeout. Abort must release transport I/O, and teardown must join that I/O
before disposing its token sources, transport and engine session. Abandoning the final join
would release resources still owned by pending I/O. A transport or execution that ignores abort
can therefore delay the final join; ShutdownDrainTimeout bounds graceful work, not an unsafe
abandonment of cleanup. The controlled unwind gate verifies this ordering with the 20 s safety
token, without elapsed-time margins.

TerminalDrainTimedOut warns when the outer terminal deadline aborts a session. Event 15 carries
sessionId, drainTimeoutMilliseconds and suppressedCount, at most once per second per source.
The total-terminal-drain-timeouts counter counts every expiry, including suppressed warnings.
Normal peer-close linger expiry and a server hard abort do not emit this event.

`BlobDatabaseServer` owns one generic `IDuplexConnectionListener` and a concurrent session table.
It follows the SQL/Graph per-model server placement rather than depending on a shared server
implementation, and since phase 4 of the concrete-types plan its lifecycle is the root
`DatabaseServer` base's state machine, the one the SQL, KeyValuePair and Graph servers carried.
The engine stays owned by the composition root. Start binds the listener;
a bind failure attempts listener cleanup and is terminal. Stop and disposal are idempotent;
restart requires a fresh server and listener. The server's `Sessions` exposes a point-in-time
active-session snapshot (and its `Context` did until phase 6 of the concrete-types plan deleted
the server context).

**A failing worker refuses its database alone (owner decision 42 of 2026-10-07).** The server
reads the engine's per-database view of its workers' failures, not its state:

- While a background worker whose failures can take a database offline (checkpoint, page
  write-back, write-ahead flush, version purge) holds a failure of one database
  (`DatabaseEngine.HasFailingWorker`), that database's handshakes, after authentication, and the
  exchanges of its sessions already open are refused with `Unavailable` and a message led by
  `CB06003` ("Database '{name}' is unavailable while its engine's background work on it keeps
  failing; …"), and the session closes, as on every refusal. Every other database of the engine
  is served: the server starts, accepts connections, completes their handshakes and runs their
  exchanges. The refusal ends with the failure (the next pass that finishes the database's
  work), or turns into the offline refusal, `CB06002`, once the engine gives up on the
  database and takes it offline. A give-up the engine's leaf could not complete is that
  database's failure too, and keeps refusing it alone.
- The offline refusal wins: a database that is offline is refused with `CB06002` even while a
  worker's record of it lingers. A database a failure of its own storage took offline (a failed
  fsync, journal write or header write), not the engine's give-up, keeps the record until that
  worker's next pass, which for the version purge is a full pass's retry a `FailureBackoff` after
  its failure (owner decisions 42 review and 46).
- A version purge whose full pass failed keeps its failure until a later full pass completes:
  the passes between them only retry deferred undo, which does not redo the full pass's work
  (owner decision 42 review). That later full pass is the database's own retry, a
  `FailureBackoff` after the failure, not the next `MaintenanceInterval` (owner decision 46 of
  2026-10-08), so a full pass whose fault cleared stops refusing its database within a backoff,
  and one that keeps failing takes the database offline at about 101 s, like the other workers.
  Before the decision it refused the database for at least one `MaintenanceInterval` (a minute by
  default), and until its third failed full pass (two minutes).
- An index-maintenance worker's failure refuses nothing: its work costs space, not durability,
  and never takes a database offline, so a refusal would last for as long as the work kept
  failing. Blob ships no such worker; one attached through `AddWorker` still makes the engine
  `Faulted` and Hosting's health `Degraded`.
- The server refuses everything, its start, new connections, every handshake before it reads
  the database and every exchange, only while the engine is disposed or has failed as a whole
  (`DatabaseEngine.HasEngineWideFailure`: a worker's pass that failed before it settled its
  databases, a trigger wait that failed, or a worker loop that escaped). Nothing then tells
  which databases the failing work concerns. The messages name the state: "The Blob engine is
  {State} and cannot accept sessions." for a start, "The Blob engine is {State}." for a
  handshake or an exchange.
- A worker refusal uses `CB06003` (owner decision 43, 2026-10-08). A refused exchange closes the
  session (decision 44, same date). It also ends a host-opened transaction: the
  server aborts the session's still-usable transaction with the refusal before it writes the
  error, and the host's COMMIT fails with `CB04001` naming the refusal whichever of the commit
  and the teardown runs first ("Failed operations in explicit transactions", above).

`BlobDatabaseEngine.RefusesEveryDatabase` and `BlobDatabase.GetWorkerFailureRefusal` hold the two
checks. Until the decision the server refused its start, connections, handshakes and exchanges
while the engine was not `Running`, and a failure of any one database's checkpoint, page
write-back, flush or purge made it `Faulted`: one failing database made the whole server
unavailable until the engine gave up on it (about a hundred seconds for a checkpoint, about a
hundred maintenance intervals for a version purge at owner decision 35's count). The refusal
concerns the wire server only: the engine's in-process API never gated on the engine's state.
Hosting's health still reports the engine `Degraded` and names the failing worker.

A start refused because the engine is disposed or failed as a whole is terminal like any failed
start of the base: the start core disposes the listener before the refusal propagates, and a
later start throws `ObjectDisposedException`. Before phase 4 that refusal left the server inert,
so a later start could retry and a later stop disposed the listener. Owner decision 31 (2026-10-06) kept the
base's terminal start.

A connection must finish startup and authentication within AuthenticationTimeout, or within twice
that when its database is still being opened
([The open of a database at login](../../Assimalign.Cohesion.Database/docs/DESIGN.md#the-open-of-a-database-at-login)).
The configured authenticator receives the selected database, claimed principal and opaque evidence.
A login with a password is checked against the keys that the database stores.
Only after successful authentication, and only for a caller that a principal of the database stands
for, does the server create an engine session. All request handlers run
that `BlobDatabaseSession`'s own container operations; request payloads cannot switch databases,
create/drop them, or address another engine. A caller's role comes from the principals that the
database stores. Every request needs the owner's role
([Principals and roles](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-and-roles)),
and a refused request ends the connection, as every failed request does.
MaxSessions includes connections awaiting authentication. Over-limit
connections receive Unavailable without becoming sessions. Rejection work is tracked and drained;
a blocked rejection write is bounded to five seconds and aborts on hard shutdown.

IdleTimeout applies while awaiting the next request, not to an active transfer. Shared Ping/Pong
is available between requests. Soft shutdown stops acceptance and idle/handshake waits; an active
exchange may finish, including transaction publication and its acknowledgement. Once
ShutdownDrainTimeout expires (or the Stop token is canceled after shutdown starts), the server
cancels active operations and aborts every remaining connection, then awaits cleanup before
releasing its listener. Authentication and idle timers may be infinite; shutdown drain and peer-close linger must be positive and finite.
A [listener failure](../../Assimalign.Cohesion.Database/docs/DESIGN.md#a-listener-that-fails-under-a-running-server-2316)
is thrown by Stop only after accepted sessions and rejection work have drained or been aborted
and the listener has been released.

Every upload runs inside an explicit existing engine transaction. After validating TransferStart,
the server opens the session-bound destination using its content type and overwrite flag. It
consumes the existing one-chunk-window transfer helper. Only a verified TransferComplete permits
successful destination disposal. On failure the upload handler aborts any open destination
operation before disposal. It rolls back an active or faulted transaction only if it owns it.
New failed objects remain absent; failed replacements leave the previous committed object
readable. The terminal upload acknowledgement confirms commit for a server-owned transaction
and completion of the write for a host transaction. Loss of that acknowledgement can
leave the client uncertain even though the complete object committed; there is no exactly-once
retry or transfer-resumption guarantee.

Downloads read properties and content in one Snapshot transaction so a concurrent replacement
cannot mix old metadata with new bytes. Disposal releases the read snapshot. EOF before a valid
TransferComplete is always failure. Engine/storage errors during an exchange send the shared
ExecutionFailure error and close the session; protocol violations send ProtocolViolation and
close it. A broken transport may prevent delivery of the error itself, in which case the client
still observes premature closure rather than successful EOF. Every failure, caller cancellation,
or early client stream disposal discards the connection, allowing server lifetime cancellation to
abort work. Already delivered download bytes are provisional until successful EOF.

The Blob server tests cover all five operations against another database and another server with
matching names, authenticator evidence, session limits, idle/authentication timeouts, terminal
lifecycle, engine-state rejection (a start refused for an engine failed as a whole disposes the
listener once and stays stopped), a worker failing on one database (the engine `Faulted`, the
server started, the healthy database written and read over the wire, the failing one refused at
its handshake and at an open session's next exchange with `CB06003`, and served again once its
work succeeds; `Server_WorkerFailingOnOneDatabase_ShouldRefuseOnlyThatDatabase`), an offline
database refused with `CB06002` while a worker's record of it lingers
(`Server_FailingDatabaseGoesOffline_ShouldRefuseItAsOffline`), a refused exchange that aborts the
host's transaction first (`Server_ExchangeRefusedForAFailingWorker_ShouldAbortTheHostTransactionFirst`),
an index-maintenance worker's failure that refuses nothing
(`Server_IndexMaintenanceWorkerFailing_ShouldServeTheDatabase`), both drain phases, and a blocked
over-limit rejection. Hosting's
`DatabaseWorkerHealthTests.CheckAsync_BlobWorkerFailingOnOneDatabase_ShouldBeDegradedWhileTheServerServesTheOthers`
runs the same refusal through a hosted application whose health is `Degraded`. The
client suite supplies in-memory end-to-end failure cases and the constrained-heap wire round trip.

## Storage operations (#1243, #1254, #1226)

**A failed fsync takes the database offline (#1243).** When a durable flush of the
database's journal or data file fails, the storage goes offline (`Database.Storage`
DESIGN.md, "A failed durable flush takes the storage offline") and nothing more is written to
the file set, closing included — PostgreSQL's `PANIC` on a failed WAL fsync (`issue_xlog_fsync`,
`src/backend/access/transam/xlog.c:9877-9937`; the commit critical section in
`RecordTransactionCommit`, `src/backend/access/transam/xact.c:1470-1583`; and `data_sync_retry`
off, `src/backend/storage/file/fd.c:3966-3987`), scoped to the database.

- The upload whose commit flush failed gets `DatabaseTransactionCommitUnconfirmedException` from
  its stream's disposal, its message leading with `CB06002` (owner decision 24). Before #1243
  an upload's completion failures reached the caller untranslated (the kernel's own exception
  types) because the upload stream's callbacks bypassed the engine's translation; `BlobGuardedStream` now translates every write, flush, read and
  disposal failure the way the other operations' failures are translated, and the upload's abort
  records the translated cause.
- Every later operation — a new session, a container call, `OpenWriteAsync`, `OpenReadAsync`, a
  read from a download stream opened before the failure, that stream's disposal, BEGIN, and the
  COMMIT or ROLLBACK of a transaction open at the failure — is refused with
  `DatabaseOfflineException`, code `CB06002`, carrying the storage's `StorageOfflineException`.
- `BlobDatabaseServer` answers an operation on an existing session, and a handshake for the
  database, with `Unavailable` and the coded message.
- An operation on the published database whose bracket wrote a commit record before
  its flush failed is reported as unconfirmed (`StorageOfflineException.CommitRecordWritten`).
- The engine stays `Running`; `BlobDatabaseEngine.OfflineDatabases` names the database, and
  `Database.Hosting` reports the application unhealthy while it is listed.
- The workers skip the database; closing its sessions, transactions and streams writes nothing.
  `BlobDatabaseEngine.OpenDatabaseAsync(name)` disposes the offline instance without writing and
  reopens the file set, whose recovery keeps the unconfirmed upload if its commit record's bytes
  reached the media and aborts every transaction that was open.

`BlobStorageOperationsTests` covers it in process and over the wire with a fault-injecting
strategy over durable in-memory handles, reopening with and without the unconfirmed record's
bytes; the open transaction and the download are readers.

**Buffer pool and checkpoint options (#1254).** `BlobDatabaseEngineOptions` (and
`BlobDatabaseEngineBuilder`) carry `BufferPoolCapacity` (32 MiB; whole 8 KiB pages, at least
1 MiB), `CheckpointJournalSize` (256 MiB; zero for time only; not negative) and
`CheckpointInterval` (5 minutes, was 30 seconds), all validated by `Create`. The checkpoint worker
checkpoints a database when its journal reaches the size (its storage wakes the worker at once)
or when the interval passed and its journal received records, looking at most once a second
otherwise, through the transaction coordinator's apply gate. The worker never waits for the gate:
a statement that holds it runs the checkpoint as it ends (`TransactionCoordinator.TryCheckpoint`),
so a long upload bracket in one database cannot stop the other databases' checkpoints. An upload
of one large object is a
single transaction whose chunk brackets journal at least twice the object's size (the 128 MiB
streaming fixture's upload reached the 256 MiB default), so a size-triggered checkpoint can run
in the middle of it (a sharp checkpoint keeps the in-flight writer in its
anchor); the streaming fixture, whose recovery image must keep a 128 MiB object's whole journal,
sets `CheckpointJournalSize = 0`. An open database costs up to about 33 MiB of pool memory once it
touched that many pages, plus, in memory, its data and its journal (up to the checkpoint size,
briefly twice that while the buffer doubles past it, released by the checkpoint); the
constrained-heap wire round trip (a 256 MiB object through a 64 MiB heap) passes with the default
pool. The reasoning is in `Database.Storage` DESIGN.md ("Capacity", "Checkpoint triggers").

Persistent storage refusals (#1277) are reported once through the worker's per-database
failure path after at least three refused attempts spanning FailureBackoff on the engine clock
against the same blocked page and owning bracket. Not-due retries do not count. A changed blocker
or completion of the refused work resets the episode; unrelated writes and WAL activity do not.
This follows PostgreSQL's retry bound for the conflicting lock
(src/backend/access/heap/vacuumlazy.c:3205-3219). A busy full pass retries after FailureBackoff,
so a client bracket can clear without waiting a MaintenanceInterval. Close, drop or replacement
ends the episode. This report sets the
observational worker fault until the work completes, but never starts the offline window or
increments its minimum-pass count or makes HasFailingWorker true (owner default). Clients remain
served throughout an observational refusal. A foreign-storage refusal is an operational error
and is reported immediately through the normal offline-capable failure path. The shared
checkpoint worker makes the same distinction; a statement-deferred foreign-storage checkpoint
failure reaches the next checkpoint call rather than being swallowed as busy.

Engine tests also force COMMIT's pre-append full-buffer drain to fail: no commit LSN is
assigned, the kernel transaction ends Faulted, storage goes offline with JournalFlush, and
the model's existing offline diagnostic reaches the caller. Reopen scrubs the uncommitted
writer. This is distinct from a failed drain after buffering COMMIT, whose outcome is
committed-unconfirmed. The journal-buffer fault helper uses only the public journal API.

**Deferred undo is retried on its own backoff (#1226).** The version-purge worker retries a
rollback's failed undo about 100 ms after the deferral, then at doubling delays up to
`MaintenanceInterval`, so a transient failure releases the locks of the transaction within about a
second (`Database.Transactions` DESIGN.md). A retry that fails makes the engine report
`Faulted`; the first pass with no failure and no undo still deferred clears it. A full pass that
fails keeps the database's failure, and the server's `CB06003` refusal of it, until a later
full pass completes: the retries between full passes do not redo its work (owner decision 42
review; "Server lifecycle and failure semantics", above). That later full pass is the database's
own retry, a `FailureBackoff` after the failure (owner decision 46).


## Phase 29: deferred hosting composition

The owner-approved [Database hosting composition](../../../../docs/programs/DATABASE_HOSTING_DESIGN.md)
is implemented as `AddBlobEngine(name, engine => ...)` on
`IDatabaseApplicationBuilder`. This replaces `AddBlobDatabase`. The engine name is the
verb's first argument (owner decision 52 of 2026-10-09): the verb reserves it through the root
seam's named `AddEngine(name, factory)`, so a duplicate fails at the call, and the builder
created for it reports it as `Name`; no options type carries the name (B3 of the engine extensibility design). The model callback
runs during application Build and receives the sealed `BlobDatabaseEngineBuilder`.
It sets the engine's settings on `Options`, a `BlobDatabaseEngineOptions` with the complete
option set, including `FileSystemPath? RootPath`, durability and worker intervals; it neither
binds configuration nor accesses a service container. Since B3 the builder has the SQL builder's
engine-level shape:

- `Options` is values only. `Build` copies it before anything is created and checks the copy, so a
  change made after the build began never reaches the engine; the properties that mirrored the
  options on the builder are gone.
- `AddDatabase(name, configure)` declares a database the engine owns. The build opens it or creates
  it when `OpenDatabaseAsync` throws the root's `DatabaseNotFoundException`. It opens databases in
  declaration order after the workers and servers are attached. A failure disposes the engine.
  A second declaration of the same name (ignoring case) is refused at the call, and the built
  engine refuses to drop a declared database with `DatabaseObjectLockedException` (owner decision
  56 of 2026-10-09), worded as the
  SQL engine words it.
- During the build, each supplied database callback runs once, before the engine is created. A
  declaration that fails therefore leaves no database behind. The callback's `BlobDatabaseBuilder`
  accepts the principals of the database and its
  container names, by the same nonblank-name check as runtime creation. Names compare ordinally,
  and a duplicate is refused at `AddContainer`.
- Provisioning waits for every writer of the database and reconciles its container declarations in
  one transaction. It creates missing containers and adopts existing containers by writing a
  `Schema` ownership version with the database name as `OWNING_SCHEMA`. A container previously owned by
  this database that is absent from the declarations becomes `Adhoc`. Both ownership changes
  retain the container identity and its blobs. A failed transaction rolls back the entire set.
  Opening with identical declarations appends no provisioning records to the catalog or journal.
  Runtime drop refuses every `Schema`-owned container with `DatabaseObjectLockedException`.
- The build stores the
  [principals](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-stored-in-a-database)
  of a database before its containers, right after it opened the database, in a storage
  transaction of their own.
- `AddServer(Action<BlobDatabaseServerOptions>)` creates a `BlobDatabaseServer` over the
  engine from options the callback configures, and disposes the listener the options carry when
  the server cannot be created. The server keeps its own copy of the options, as the engine does.
- `Build()` bridges `BuildAsync(CancellationToken)` on the thread pool; the token is observed
  before the engine is created and before each declared database. Factories and declarations
  reject mutation after the first build attempt.

`AddWorker` and `AddServer` take factories typed over the engine
(`Func<BlobDatabaseEngine, DatabaseEngineWorker>`,
`Func<BlobDatabaseEngine, DatabaseServer>`) whose engine argument exists before
the factory runs, so a model-specific factory needs no cast. A factory runs when
its product is attached, so it sees the products attached before it; every worker
is attached before any server. The engine schedules custom workers through the
root `DatabaseEngineWorker` base, and refuses a worker whose name another worker
of the engine has. The engine owns successful factory products and cleans them up
on subsequent construction failure. Nested servers must front that exact engine.
The application snapshots each engine's Servers for start/stop; disposing the
engine disposes its servers and custom workers.

`BlobDatabaseEngine.Create(name, options)` remains the standalone entry point; it keeps a copy of
its options, and every option refusal names the engine and the option
(`Blob engine '{name}': CheckpointJournalSize must not be negative.`).
Application factory registrations are application-owned; instance registrations
remain caller-owned, including their nested components. All four named database
operations now take `DatabaseName`, with the existing implicit string conversion
preserving ordinary literal call sites. Empty/default names are rejected.

The explicit requirement for StorageStrategy superseded the draft's statement
that this model lacks a storage injection parameter. The internal
`BlobStorageStrategy` provides create/open/drop, existence and discovery using
the existing `BlobStorage` product. It overrides RootPath without allocating
default files; returned storage is engine-owned and the strategy itself is
borrowed. Durability is supplied explicitly, and opening must defer
checkpointing until engine recovery. Default file/memory selection remains
unchanged. Since phase 4 of the concrete-types plan the strategy is
`internal abstract` (D9): no shipped code implemented the former public
`IBlobStorageStrategy`, so the options and builder property are internal and
only this assembly's test doubles (fault-injecting and recording) supply one.

`BlobDatabaseEngine.CreateBuilder(name)` exposes the model builder for the
concrete hosting builder's `AddEngine(name, build => ...)` overload. The consumer
assigns resolved configuration/service values, registers nested server/worker
factories, and returns `Build()`; the model package still never sees DI. The
builder implements no root interface: no Hosting code consumed
`IDatabaseEngineBuilder`.

## Concrete types (concrete-types plan, phase 4, #1260)

The engine, database, session and transaction are sealed leaves of the root bases.
`BlobCatalog.Open` constructs the internal sealed catalog.

| Type | Base | Was |
|---|---|---|
| `BlobDatabaseEngine` | `DatabaseEngine` | a sealed `IDatabaseEngine` |
| `BlobDatabase` | `DatabaseInstance` | `IBlobDatabase`, the internal `BlobDatabaseInstance`, and the session-bound view `BlobSessionDatabase` a session returned as its database |
| `BlobDatabaseSession` | `DatabaseSession` | an internal `IDatabaseSession` |
| `BlobDatabaseTransaction` | `DatabaseTransaction` | an internal `IDatabaseTransaction` |
| `BlobDatabaseServer` | `DatabaseServer` | a sealed `IDatabaseServer` |
| `BlobDatabaseServerSession` (internal) | `DatabaseServerSession` | an internal `IDatabaseServerSession` |
| `BlobContainer` | none | `IBlobContainer`, its internal implementation, and the `GetOwnershipAsync` extension |
| `BlobDatabaseEngineBuilder` | none | `IBlobDatabaseEngineBuilder` and its internal implementation |
| `BlobStorageStrategy` (internal abstract) | none | `IBlobStorageStrategy` |

- **The session's database.** The session-bound view gave `Dispose` two
  meanings: disposing a session's database closed the session, disposing the database itself
  closed the database. The session now runs its container operations itself
  (`CreateContainerAsync`, `GetContainerAsync`, `DropContainerAsync`, `GetContainersAsync`,
  in its transaction), and `session.Database` is the unbound `BlobDatabase`, whose disposal closes
  the database. So `session.Database` creates sessions after the session closed (the view refused
  with "The blob session is closed."), and disposing it closes the database for every session,
  not the session. Since owner decision 33 the engine forgets the closed database once its close
  ends and the next open opens it again; until then it refused the reopen with
  `ObjectDisposedException` until the database was dropped or the engine recreated, as a directly
  disposed database always was. Phase 4 also kept the database's own container operations, in
  autocommit; owner decision 32 removed them, so the session is the one entry point and a write
  can no longer wait on its caller's own explicit transaction ("Sessions, concurrency and
  ownership"). Its workers leave a closed database alone
  (`BlobDatabase.IsClosed`, and `BlobDatabaseEngine.IsOpen` is false for it), so the engine stays
  `Running` and its server keeps serving the other databases: the version-purge worker skips it in
  its pass and its trigger wait, and the checkpointer through `BlobCheckpointWorker.IsCheckpointDue`,
  which is false for a closed database (the pass is the engines' shared one, and its `IsOpen` check
  covers only a checkpoint that raced the close). The flush and write-back workers skip it too
  (`BlobDatabase.IsClosed`), and tolerate an `ObjectDisposedException` from a close that raced
  their visit through `IsOpen(BlobDatabase)`. Until owner decision 25's review they visited the
  engine's storages rather than its databases, and reported under the storage's name, which a
  storage reads from its file header: a database opened from a copied directory carries the
  original's, so its persistent failures would have taken the original offline. Without the skip, the
  version-purge worker failed on the closed database's disposed coordinator every pass, which left
  the engine `Faulted` for good and its server refusing every start, connection and handshake;
  option B made that reachable from a session's own property. The checkpointer's skip came with
  #1289: a close that was not idle leaves the journal untruncated (when its retry of a deferred
  undo still fails, the close keeps that writer in flight, #1226), so the closed storage stayed due
  for a checkpoint it refuses with `StorageTransactionException`, and a checkpoint failure recorded
  for the database before the close never ended, which kept the engine `Faulted`.
  `BlobWorkerResilienceTests.CheckpointWorker_FailingDatabaseClosedWithAWriterInFlight_ShouldEndItsFailureAndLeaveTheEngineRunning`
  records a checkpoint failure for a database whose page writes fail, closes it with a rolled-back
  transaction's undo deferred behind a bracket that holds every page, and asserts that the
  checkpointer's failure ends and the engine runs again (without the skip it stayed `Faulted` for
  the test's 30 seconds). The wire server runs the session's operations.
- **Typed surface without casts.** The engine re-exposes `CreateDatabaseAsync`,
  `OpenDatabaseAsync` and `GetDatabasesAsync` typed (`BlobDatabase`) with `new` members over the
  base's public members; a database re-exposes its `Engine` and `CreateSessionAsync`
  (`BlobDatabaseSession`); a session its `Database`, `CurrentTransaction` and both
  `BeginTransactionAsync` overloads (`BlobDatabaseTransaction`); the server its `Engine`; the
  internal server session its `DatabaseSession`, covariantly. Each `new` member awaits or reads the
  base's public member and casts once, so the base's checks always run.
  `TryGetDatabase(DatabaseName, out BlobDatabase)` is a typed overload of the base's lookup, not a
  `new` member: an `out var` call binds it, and an explicitly typed `out DatabaseInstance` binds
  the base's.
- **What the bases own now.** The engine base owns the name, the model, the workers' pumps (the
  model no longer compiles `shared/DatabaseEngineWorkerPump.cs`), the state fold, composition and
  the disposal order; the database base owns the disposed flag; the session base owns the session
  state, the session's transaction, the "already active" check and the operation hold (the
  model's former reservation flag and operation set, at most one operation at a time, a stream's
  until its disposal); the transaction base owns the whole end state machine, the admission of
  operations (the model's former operation counter) and the abort; the server base owns the
  lifecycle; the server session base owns the identity, the negotiated version and the
  authenticated principal (owner decision 30, 2026-10-06). The model supplies its
  vocabulary: `CB04001`, `CB06002`, the kernel calls and the translation of the kernel's
  exceptions. It keeps its per-operation rule (#1225): a failed operation aborts the explicit
  transaction through the base's `AbortAsync`, and an operation holds the session from its start
  to its end.
- **What changed for a caller** (#1260): a closed session fails every operation with "The
  session is closed." (was "The blob session is closed."); BEGIN refuses a closed session, then
  an active transaction or operation ("A transaction or operation is already active on this
  session.", was "A transaction or stream is already active on this session."), then a canceled
  token, before the isolation-level and offline refusals, which came first; on an offline database
  BEGIN from the session that holds an open transaction fails "already active" (was `CB06002`),
  and a canceled token is refused by `CreateSessionAsync`, both execute seams and BEGIN before
  `CB06002`, and so are the seams' argument errors, a null request and a blank statement (the
  container and blob operations keep their order, the offline refusal first); BEGIN refuses a
  transaction the kernel ended under its caller with `CB04001`, where it reported the disposed
  database; BEGIN and both execute seams refuse a closed session as closed before they check its
  database, so a closed session of a dropped or closed database reports "The session is closed."
  where it reported `ObjectDisposedException` (the container and blob operations check the
  database first and still report it); the request seam's refusal names the session's container
  operations ("Blob sessions have no query language. Use the session's container operations.",
  was "… Use the IBlobDatabase exposed by session.Database."); a commit after the session closed an
  active transaction names "The session closed before the transaction ended." (was "The blob
  session closed before the transaction ended."); a commit while an operation of the transaction
  runs fails with "An operation of the transaction is still running; commit after it completes."
  (was "Dispose every blob stream before committing its transaction."); an operation refused after
  the caller's own end says the transaction "ended before the operation started" where it
  reported `CB04001` without a cause; a session that fails to close reports "The session failed
  to close." (was "One or more blob operations failed to close."); and the engine's disposal
  aggregate is "One or more components of engine '{name}' failed to close." (was "One or more blob
  engine components failed to close."), with the databases that fail to close as one component,
  nested in "One or more blob databases failed to close." when there are several. The engine's
  guards check an empty name, then disposal, then the token, and the model's
  single-file-name-component rule after them (it checked the whole name, then the token, then
  disposal); `GetDatabasesAsync` checks disposal when it is called; a blank engine name is refused by `Create` and
  `CreateBuilder` (`ArgumentException`, parameter `name`; it was the options' `EngineName` until B3); a worker whose
  name another worker of the engine has is refused (the model never checked names); each worker's
  pump thread is named for the worker (it was `{engine}/{kind}`); and a server start refused for
  the engine's state is terminal ("Server lifecycle and failure semantics").
- **Unchanged for Blob**, though the bases now carry it: every commit of an aborted transaction,
  a second one and one after the teardown included, reporting `CB04001` with the cause (the
  model's teardown already closed the transaction with a cause); the `Faulted` state of a
  transaction whose session closed while its database was offline; the one-operation hold's
  refusal, "Dispose the active blob stream before starting another operation on this session.";
  the refusal of an operation while the caller's commit or rollback runs ("… start the operation
  after it ends.", which the model already worded for operations);
  the worker disposal order (last attached first); the server's accept-loop failure rethrown by
  stop after the drain; and the database's disposal steps (the coordinator, then the storage),
  which a disposal through the engine now awaits asynchronously.

## Diagnostics

After a successful automatic commit, snapshot cleanup failures preserve the committed result
and emit `StatementCleanupFailed` (14), following Graph's guard. `OutOfMemoryException` still
propagates; cleanup failures before a successful commit or in an explicit transaction still fail
the operation. The session hold is released in all cases. `BlobOperationOutcomeTests` injects
failures at the internal cleanup boundary and checks warnings and reopen persistence.
The warning carries only the exception type because its message may echo blob input.
The late-flush and explicit-transaction `BlobCommitCancellationTests` are regression guards;
SQL and Key-Value execution-completion cases prove the session cancellation fix (#1246).

Child-root storage and catalog failures cross the engine boundary as DatabaseException with
Error entries in Diagnostics and the original InnerException (#1247). Offline and common
CK06003 corruption translations take precedence. A failed operation aborts an explicit
transaction; after rollback the in-process session remains usable. Blob sends Diagnostics before a coded Error and closes the connection.


| Code | Meaning |
| --- | --- |
| `CB06002` | Storage went offline during open or while the database was in use |
| `CB06004` | Unfinished creation, a missing sidecar or unrecoverable data. |
| `CB06005` | Storage operation failure, including denied access, an ordinary index failure during create or open, or storage going offline during creation |
| `CB06006` | Malformed or unsupported catalog/index metadata |
| `CB02007` | Upload stream is failed or its transaction is no longer active |

The create core accepts the root's explicit `object? creationState` parameter (#1349 review).
This model's public create uses null/defaults; the root continues to own validation and
create telemetry, with no per-call options allocation or additional model event.

The model raises its own events through one internal event source, named for the assembly:
`Assimalign.Cohesion.Database.Blob` (`src/Internal/EventSource/BlobDatabaseEventSource.cs`). It reports the wire server and its sessions, the
server's refusals of one database or of the whole engine, and the exchange failures it absorbs.
The model has no statements: a container operation's transaction is the Transactions source's,
and the engine, its databases and its workers are the root source's
(`Assimalign.Cohesion.Database`), whose `ServerStartFailed` reports a start refused for the
engine's state. The SQL, Key-value and Graph servers write events 1-9 with the same ids, names
and payloads from their own sources (plan, D2), so one provider list and one log query cover the
four servers.

| Id | Event | Level | Keyword | Payload |
| --- | --- | --- | --- | --- |
| 15 | TerminalDrainTimedOut | Warning | — | sessionId, drainTimeoutMilliseconds, suppressedCount |
| 1 | `SessionAccepted` | Verbose | `Sessions` | `engineName`, `sessionId`, `activeSessions` (this one included, as the accept loop counted them) |
| 2 | `SessionRejected` | Warning | — | `engineName`, `reason` (`SessionLimit` or `EngineRefused`), `activeSessions`, `maxSessions`, `suppressedCount` (int) |
| 3 | `HandshakeRefused` | Warning | — | `sessionId`, `database` and `principal` (as the startup named them, cut to 256 characters; empty before it was read), `code` (the `ProtocolErrorCode` name), `detail` (the server's reason with what the error frame leaves out, which is file details, what was wrong with a password, or the issuer, the subject and the number of groups of a caller without a principal; cut to 1024 characters), `suppressedCount` (int) |
| 4 | `HandshakeTimedOut` | Warning | — | `sessionId`, `timeoutMilliseconds` (the timeout lapsed anywhere in the handshake: at a read, or while a frame was written, the authenticator ran or the session was created), `suppressedCount` (int) |
| 5 | `SessionClosed` | Verbose | `Sessions` | `sessionId`, `reason`, `durationMilliseconds` (zero for a session accepted while the event was off) |
| 6 | `SessionProtocolViolation` | Warning | — | `sessionId`, `exceptionMessage` (cut to 1024 characters), `suppressedCount` (int) |
| 7 | `SessionFaulted` | Error | — | `sessionId`, `exceptionType` (full name), `exceptionMessage` |
| 8 | `SessionCleanupFailed` | Warning | — | `sessionId`, `exceptionType`, `exceptionMessage` |
| 9 | `SessionsAborted` | Warning | — | `engineName`, `sessions`, `drainTimeoutMilliseconds` |
| 10 | `DatabaseRefused` | Warning | — | `sessionId`, `database` (cut to 256 characters), `phase` (`Handshake` or `Exchange`), `detail` (the refusal, led by `CB06003`; cut to 1024 characters), `suppressedCount` (int) |
| 11 | `EngineRefused` | Warning | — | `engineName`, `phase` (`Accept`, `Handshake` or `Exchange`), `state` (the `EngineState` name), `suppressedCount` (int) |
| 12 | `HostTransactionAbortFailed` | Warning | — | `sessionId`, `exceptionType`, `exceptionMessage` |
| 13 | `TransferFailed` | Error | — | `sessionId`, `container` (cut to 256 characters), `code` (the error frame's `ProtocolErrorCode`: `ExecutionFailure`, or `Unavailable` for an offline database; empty for the guarded stream, which sends none), `exceptionType`, `suppressedCount` (int) |
| 14 | `StatementCleanupFailed` | Warning | — | `database`, `exceptionType`; snapshot cleanup failed after a successful automatic commit |

The source reports `SessionRejected` (2), `HandshakeRefused` (3), `HandshakeTimedOut` (4),
`SessionProtocolViolation` (6), `DatabaseRefused` (10), `EngineRefused` (11) and
`TransferFailed` (13) at most once per second per event, with the suppressed count on the next report.
Each event has its own `DatabaseEventThrottle` across all sessions. The final
`suppressedCount` field saturates at `int.MaxValue`. The totals count every occurrence,
including suppressed reports and failures while nobody listens.

`SessionClosed`'s `reason` is `PeerClosed`, `Terminated`, `IdleTimeout`, `Shutdown` (the
graceful drain closed it at a frame boundary), `HandshakeTimedOut`, `HandshakeRefused`,
`ProtocolViolation`, `Cancelled` (the server stopped or aborted the session mid-frame),
`ConnectionAborted`, `TransportFailed`, `DatabaseClosed` (the session's database was closed or
dropped beside it), `Faulted`, `ExchangeRefused` (an exchange refused for the engine's or the
database's state), `ExchangeFailed`, or `Unknown` (an out-of-memory failure,
which the pump does not catch). The handshake refuses with `ProtocolViolation` a first frame that
is not Startup, an answer that is not AuthenticateResponse and a malformed login message, with
`UnsupportedVersion`,
`DatabaseNotFound` and `AuthenticationFailed`, with `Unavailable` an engine that refuses
every database, a database a failing worker refuses (owner decision 42), or a database that
cannot open, is still being opened or is offline (#1243), and with `NotAuthorized` a caller that no
principal of the database stands for. An engine refusal counts alongside `SessionRejected` at accept
or `HandshakeRefused` at handshake. A database refusal at handshake counts alongside
`HandshakeRefused`. Each refusal event shares one interval across its phases.

**A peer that hangs up is not a fault** (#1343 D9). A transport failure from the peer's side
reaches the pump as the TCP driver's raw `SocketException`, a `ConnectionException`
(`ConnectionResetException`, `ConnectionAbortedException`), or an `IOException` that wraps one.
All five model servers use the same `TransportCloseReason` rule. A direct
`ConnectionAbortedException` closes the session with `ConnectionAborted`. The other matched
exceptions close it with `TransportFailed`. Neither path writes
`SessionFaulted` or an error frame. A bare `IOException` stays a fault: it can be the storage
device's. The TCP driver reports a reset its receive sees as the end of the stream, so a session
idle in its ready loop that the peer resets closes as `PeerClosed`; a reset that fails a send the
pump is blocked in raises the raw `SocketException`, which was a `SessionFaulted` (Error) before
this rule. Under the duplex contracts (#1459) a transport signals `ConnectionClosed` as soon as it sees
the close, and the session's lifetime follows that token, so a reset can also end the blocked read
or write as a cancellation the server did not request: the pump reports it as `TransportFailed`
too, and keeps `Cancelled` for the server's own stop or abort. Cleanup reports each disposal
failure other than `OutOfMemoryException` and attempts the remaining releases. Its `finally`
notifies the server. Only a successful removal frees the slot and records `SessionClosed`,
so the session is counted out once even when disposal throws.

`TransferFailed` reports failed exchanges, including a read of a missing blob. The pump
counts each failed exchange once. When the event is enabled the pump reads the container
from the request frame and calls `TransferFailed`, which increments the total before
throttling. Otherwise it calls `TransferFailedUnreported` to increment the total without
decoding the frame. The guarded stream also calls `TransferFailed` for a completion
failure after a failed read. Its `sessionId` and `container` are empty.

An exchange the transport ends (the pump's rule: a peer that hung up or reset the connection, or the shutdown's
abort, which `SessionsAborted` reports) writes no `TransferFailed`; `SessionClosed` carries
`ConnectionAborted` or `TransportFailed` instead (#1343 D9). A bare `IOException` is still
reported: inside an exchange it can be the storage device's, not the peer's. It is an Error, as
every record of a failed operation is (#1343 D3): the exchange ends the session. No payload
carries a blob name, which may be user data (#1343 Q3): the engine's messages
quote one (`Blob 'x' does not exist.`, `Blob 'x' already exists.`), so `TransferFailed` writes the
code and the exception's type only, never the message (the area's failure rule,
`docs/resources/Database/DESIGN.md`, "Diagnostics"); the client's error frame still carries the
engine's message unchanged. `HostTransactionAbortFailed` and `SessionCleanupFailed` report
failures the session swallows; `SessionFaulted` is the catch-all that used to leave only an
internal-error frame.

**Counters.** `current-server-sessions` rises on registration and falls on removal.
`total-server-sessions` counts accepted sessions. Events 2, 3, 4 and 6 increment
`total-rejected-sessions`, `total-refused-handshakes`, `total-handshake-timeouts` and
`total-protocol-violations`, respectively. Events 10, 11 and 13 increment
`total-database-refusals`, `total-engine-refusals` and `total-failed-transfers`.
`total-rejected-sessions` covers the session limit and engine refusals at accept.
The source also publishes `total-terminal-drain-timeouts`.

Every write sits behind `IsEnabled(level, keywords)`, and a session reads its start timestamp
only while `SessionClosed` is on. A string a peer sent can reach a payload before
authentication, and a frame may hold 16 MB, so the handshake's `database` and `principal` and a
transfer's `container` are cut to 256 characters and a `detail` or violation message to 1024, marked with `...` (event-source.md rule 11). `BlobDatabaseEventSourceTests` checks the
name, the strict manifest, the gauge's return, the counters, that no write allocates while nobody
listens, events 1-7 and 9 once each with their payloads over real sessions on the in-memory
driver (every handshake refusal code, a timeout at a read and inside the authenticator, the bound
on an oversized startup), the `CB06003` refusal at the handshake and at an exchange, a disposed
engine's refusals at the handshake and at the accept, a read of a missing blob (its failure by
code and type, no blob name in any event), and a peer that resets its TCP connection while its
session idles and while the server writes (a transport reason, never `SessionFaulted`; the write
case, reset once the peer's unread pongs stop growing, accepts only `TransportFailed` or
`ConnectionAborted`, so it fails if the reset stops reaching a send). Not yet driven by a real operation: `SessionCleanupFailed`,
`HostTransactionAbortFailed` and the guarded stream's `TransferFailed`, which need test doubles
that fail a disposal, an abort or a stream's completion; they are covered by the allocation check
and, for the payload and bounds, by a direct write.

## Connection contracts

The server accepts `IDuplexConnection` values through `IDuplexConnectionListener`:
framed database traffic requires the byte-pipe contract. The transport listener's live
`Connections` collection is observational; the server owns every connection it accepts,
performs its I/O, and drains, aborts or disposes it during shutdown. Disposing the listener
alone does not close accepted connections. `ConnectionClosed` signals local close, abort,
peer close and, at the latest, completion of connection disposal.

## Session capability (#1576, 2026-10-16)

`BlobDatabaseSession` derives directly from `DatabaseSession` for lifecycle, state and
explicit transactions. Blob operations use its container API. It has no execute member
and inherits no unsupported query-language operation.

ProtocolPayload string decoding uses strict UTF-8. The shared startup/error reader refuses invalid
sequences with ProtocolException; the server reports fatal ProtocolViolation and closes the session.
Blob metadata already uses its own strict, length-bounded reader; content remains opaque bytes.

## Shared startup negotiation (#1105)

The endpoint uses protocol 4.0. Startup and handshake Ready each carry a mandatory
counted capability list. The agreed list is empty. An incompatible
version receives UnsupportedVersion before authentication.
ListContainers and GetContainerStatistics are available on every connection.
A coded failure sends Diagnostics before the terminal Error, including when a
database worker refuses a connection or an operation.


## Catalog component

The Catalog component is internal to `Assimalign.Cohesion.Database.Blob` and lives in `src/Internal/Catalog/`. The [model component boundaries](DESIGN.md#model-component-boundaries) govern its dependencies.

### Catalog: Blob catalog design

The catalog keeps container definitions and blob properties as first-class versioned records.
It shares one `BlobStorage` file set and one TransactionCoordinator with the content chains.
This gives metadata and content a single commit decision, including after a crash.

The catalog and storage components live in `Database.Blob`. Arrows below show their
internal dependencies and references to shared kernel packages.

```mermaid
flowchart LR
    Catalog["Blob Catalog component"] --> Root["Database root"]
    Catalog --> BlobStorage["Blob Storage component"]
    Catalog --> Transactions["Database.Transactions"]
    Catalog --> Storage["Database.Storage"]
```

| Component or package | Role |
| --- | --- |
| `src/Internal/Catalog/` in `Database.Blob` | Metadata format, and the directory of its versions |
| `src/Internal/Storage/` in `Database.Blob` | Metadata record access and chunk storage |
| `Assimalign.Cohesion.Database.Transactions` | Shared coordinator, snapshots, undo and purge ledger; the version directory as shared source |
| `Assimalign.Cohesion.Database.Storage` | Pages, page CRC, storage brackets and journal |
| `Assimalign.Cohesion.Database` | Shared object ownership vocabulary |

`BlobCatalog.Open` returns the sealed `BlobCatalog`, which has a private constructor; its record
and codec are internal. The former `IBlobCatalog` interface, `BlobCatalog` static factory and
internal `DefaultBlobCatalog` collapsed into it (concrete-types plan, phase 4, #1260); the members
and their argument checks are the implementation's, unchanged. The internal metadata records `BlobCatalogEntry` and `BlobContainerMetadata` are immutable values.

#### Catalog: Directory and visibility

The catalog keeps every stored version of its records in memory. There is one `RecordDirectory` for
the containers and one for the blobs; the blobs of a container lie under its identity. Lookups,
listings and statistics answer from there and read no page. The type is shared source of
`Database.Transactions` and is described in
[its design](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#version-directory-of-a-catalog):
the order of the versions of a name, the point at which each change enters, and what is locked. This
section says what the Blob catalog adds.

**One writer of a name.** A mutation holds the lock of the name that it changes to the end of its
transaction ([Sessions, concurrency and ownership](DESIGN.md#sessions-concurrency-and-ownership)).
The directory relies on it: the versions of one writer lie side by side in the history of a name.

**What a version holds.** A `BlobContentVersion` is the metadata of a blob without its container and
its name, which the directory holds once for all versions. A media type repeats from blob to blob,
and each record would bring its own copy of the text. The catalog therefore keeps the last 64 of
them by hash and gives a new version the text it already has.

**What reports a change.** `BlobTransactionRecordSpace` reports each owner-zero record that an undo
or the purge is about to change, and the catalog changes the directory first. Chunk pages have
nonzero owners and are not reported. No lookup and no worker has to search for versions that are
gone.

**Opening.** After the recovery scrub the catalog reads the owner-zero metadata pages once and adds
each version without a deleter. Metadata that references an unfinished chain is therefore absent
after a restart. Opening never reads chunk content.

**Writing.** Writers take the model locks in the engine before they reach the catalog. A save marks
the visible metadata record as deleted and inserts the new version in one statement bracket of the
coordinator, and the shared ledger records both. The directory changes when that bracket has
committed and before the transaction can end, so an undo finds the change in both places.

**Dropping a container.** In a transaction at `Snapshot`, `DropContainerAsync` refuses a container
whose blobs changed after that snapshot. `SeesSameBlobs` compares the version that the two
snapshots see for each name.

**Damage.** Opening decodes every metadata record, a change reads the record it replaces, and an
undo and the purge decode the record they change. A page that fails its checksum fails all of them,
and a malformed record fails those that decode it, with a catalog error that names its place.
Neither makes a blob absent. A lookup does not read the record, and its answer stays right.
A damaged content page does not stop an open that has no writer to undo. It fails the reads of its
blobs with `CK06003`.

**Memory.** The directory grows with the number of blobs and not with their size. A blob
with one version takes about 300 bytes, measured with 100,000 blobs whose names have 20 characters.

The catalog keeps references to the storage and the coordinator but does not own them; the engine
that opens it disposes them. This assembly contains no local pager, journal, transaction manager, or
model-lock implementation.

#### Catalog: Metadata disk format, version 2

Every record is one slotted-page record in the owner-zero record space. Multibyte numeric
values use little endian. Offsets are zero based. All records begin with the shared 16-byte
`RecordVersionStamp`: unsigned 64-bit writer sequence at offset 0, unsigned 64-bit deleter
sequence at offset 8; zero deleter means no tombstone. Offset 16 is the one-byte record kind
(`1` container, `2` blob); offset 17 is the one-byte format version (`2`).
Before recovery writes, `BlobDatabase.EnsureFormats` decodes these records through
`BlobCatalogCodec`. The engine refuses unsupported versions with `CB06006` and
has no upgrade path.

Strings consist of a signed 32-bit UTF-8 byte length followed by exactly that many bytes;
`-1` represents null. UTF-8 is strict. Names must be non-null and contain a non-whitespace
character. Identities occupy 16 bytes in .NET `Guid.ToByteArray()` ordering: the first 4, 2,
and 2 byte components are little endian, followed by the final 8 bytes in display order.
Identities cannot be empty. All fields below occur sequentially starting at offset 18.

| Container field | Encoding |
| --- | --- |
| Container identity | 16-byte GUID |
| Name | Non-null string |
| Owner | One byte: `0` Adhoc, `1` Schema |
| Owning schema | Nullable string; required and nonempty for Schema ownership |

| Blob field | Encoding |
| --- | --- |
| Container identity | 16-byte GUID |
| Name | Non-null string |
| Content length | Signed 64-bit nonnegative byte count |
| Content type | Nullable string |
| Entity tag | Unsigned 64-bit value |
| Created time | Signed 64-bit UTC ticks since 0001-01-01, then signed 16-bit offset minutes |
| Modified time | Same 10-byte encoding as created time |
| Content checksum | Unsigned 32-bit CRC-32C |
| Head location | Unsigned 64-bit packed chunk record reference, as defined by `BlobStorage` |

A head of zero is valid exactly when content length is zero. There is no trailing padding or
extension area. Unknown versions, kinds, invalid ownership, truncated fields, or trailing bytes
raise `BlobCatalogException`. Kernel corruption and I/O errors remain kernel errors and are
never interpreted as absent metadata. Individual metadata records must fit one kernel page;
the content they reference has no corresponding one-page limit.

The [storage design](DESIGN.md#storage-component)
defines location packing and the separate chunk record format. The Blob engine preserves the
original created time across replacements and enforces `DROP CONTAINER` ownership restrictions.
The catalog intentionally has no provisioning, hosting, wire protocol, or security policy.

#### Catalog: Verification and compatibility

Co-located Shouldly tests cover ordinal prefix/container isolation, complete metadata and
ownership round trips, old snapshots, logical rollback, purge, and restart from live copies of
the data and journal before disposal. The restart case retains committed metadata and removes
an uncommitted replacement and unpublished name. A test with random saves, deletes, savepoints,
rollbacks, failing undos, purges and reopens compares each answer with one computed from the stored
records, for old and new snapshots in both isolation levels. Lookups and listings also run beside a
writer, and a lookup is checked to need no page. Unsupported disk versions and malformed
live metadata records are rejected.
Serialization uses explicit BCL primitives with no reflection or generated runtime code.


## Storage component

The engine keeps storage internal in `src/Internal/Storage/`. The
[model component boundaries](DESIGN.md#model-component-boundaries) govern its dependencies.

### Storage: Blob storage design

#### Storage: Shared kernel composition

`BlobStorage` derives from the shared `Storage` implementation. It adds record
encoding and bounded content streams; it does not implement another allocator,
page cache, journal, lock manager, or recovery system. `BlobTransactionRecordSpace`
implements the existing `TransactionRecordSpace` seam for the coordinator's
`RecordSpaceVersionStore`. All catalog records and chunk records begin with the
same 16-byte writer/deleter prefix.

These dependencies show the components within `Database.Blob` and their shared kernel references.

```mermaid
flowchart LR
    Blob["Blob engine component"] --> BS["Blob Storage component"]
    Cat["Blob Catalog component"] --> BS
    BS --> S["Database.Storage"]
    BS --> T["Database.Transactions"]
    T --> S
```

The engine and catalog components use Blob storage within the same assembly. Blob storage references shared
Storage and Transactions, and Transactions references Storage. The Storage component has
no Hosting or wire-client dependency.

#### Storage: File and record format

A database has the kernel's data, journal, and backup streams. Data pages are
8192 bytes, with the unchanged 96-byte kernel page header and four-byte slotted
record directory entries. Kernel page CRC covers every persisted page, including
the chunk header and content. Blob adds no separate physical file header.

Catalog records occupy owner-zero data pages. The database's
[principals](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-stored-in-a-database)
have the owner that every engine reserves for them. Every chunk page carries one
content owner, `1UL << 63` (`BlobStorage.ContentOwner`), which separates payload
pages from metadata. All transactions share it. The kernel fills only an owner's
current write page, so the former owner per creating transaction gave every
upload a fresh page: a 2 KiB blob took a whole 8 KiB page, 1.012 pages per
upload. With the shared owner three such chunks fill a page, as PostgreSQL's
per-relation insert target packs tuples (`src/backend/access/heap/hio.c:571-596`,
`RelationGetBufferForTuple`). Owner IDs are locality hints, never content
identity or visibility proofs: visibility is per record, and every chunk bracket
runs under the coordinator's apply gate. A full 8,064-byte chunk still takes a
page alone; the partly filled page it passes over is not revisited until the
kernel tracks partial free space (Database.Storage DESIGN.md, "Per-owner record
chains").

Every integer in a chunk record is unsigned little-endian unless stated otherwise.
The chunk format is version 1:

| Record byte offset | Size | Meaning |
| --- | --- | --- |
| 0 | 8 | Writer transaction sequence |
| 8 | 8 | Deleter sequence, zero when not tombstoned |
| 16 | 1 | Record kind: `3` for a chunk (`1` and `2` belong to catalog records) |
| 17 | 1 | Chunk format version: `1` |
| 18 | 2 | Payload byte count, between 1 and 8064 |
| 20 | 8 | Next chunk's packed location, zero at the end |
| 28 | Payload byte count | Content bytes |

A packed location contains the page number in its high 48 bits and the zero-based
slot in its low 16 bits. Data pages start at page 1, so zero is an unambiguous null
location. The maximum record is 8092 bytes: 8064 content bytes and the 28-byte
chunk header. There is no padding inside a record. No empty chunk is emitted.
Empty content is represented by a zero head, zero length, and zero CRC-32C.

The catalog stores the head, signed nonnegative 64-bit total length, and CRC-32C
of all content bytes in chain order. Both streams use the shared `Crc32C`
implementation (Castagnoli, reflected polynomial `0x82F63B78`, initial value
`0xFFFFFFFF` and final XOR `0xFFFFFFFF`). A read checks page
CRC through the kernel, validates each chunk's kind/version/length/link, and
checks the complete content checksum when it reaches the catalog length. Early
termination, an extra link after the declared length, a cycle, or a checksum
mismatch is corruption. Closing a partially consumed download does not claim
that the unread suffix's aggregate checksum was checked.

On x64 Linux with SSE4.2, writing and fully verifying one 64 MiB blob in memory
took 815.86 ms with IEEE CRC-32 and 550.84 ms with CRC-32C (process CPU 827.56
and 557.65 ms respectively, medians of 15 [Release measurements](../../Assimalign.Cohesion.Database.Storage/docs/DESIGN.md#content-checksum-measurements)).

The head references the first chunk; every nonfinal chunk references the next.

```mermaid
flowchart TD
    Meta["Catalog metadata: head, length, CRC-32C"] --> A["Chunk: stamp, next, content"]
    A --> B["Chunk: stamp, next, content"]
    B --> C["Final chunk: stamp, zero next, content"]
```

#### Storage: Upload and publication

An upload retains one 8064-byte content buffer, the head and tail locations, a
length counter, and an incremental CRC register. A write or a flush creates its
chunks through `TransactionCoordinator.ApplyStatementAsync`, up to 16 in one
physical bracket ("Chunks per bracket"). In the same bracket it patches the next
pointer of the unpublished chunk before them. The version ledger records each new
chunk under the caller's logical transaction. No whole-object byte array is
retained, and no chunk payload outlives the call that wrote it.

Disposal invokes the engine's completion callback and hands it the write of the
bytes that are still in the buffer. The callback runs that write in the bracket
that publishes the metadata head, and commits an automatic transaction;
an explicit session transaction retains publication until its own commit. The
old chain remains untouched for readers. `Flush` alone never publishes metadata.
The kernel's logical commit record makes all preceding physical brackets durable.
A write/flush error, a publication failure or lifetime cancellation poisons the
stream and invokes the abort callback once, with the exception the stream then
throws to its caller, so an engine can record what aborted an explicit
transaction (#1225). Disposing a poisoned stream cannot publish it.

Read and write streams are sequential and do not support seeking or concurrent
operations on one stream. Metadata publication, overwrite locking, and session
lifetime checks belong to the engine. A read stream's caller retains its logical
snapshot until stream disposal, including across a concurrent overwrite/delete.

#### Storage: Deletion and bounded recovery

`TombstoneContentAsync` marks up to 16 old chunks in one physical bracket under
the deleting logical context, and returns the last ones for the bracket that changes
the catalog. The catalog tombstone shares that logical context, so rollback restores
both. It reads the chain outside the apply gate. When the transaction has ended on
another thread and the purge has taken a chunk since, the failed read is reported as
the abort and not as damage. Committed tombstones are reclaimed only after every
snapshot that could see their content has closed. The shared `DeleteRecord`
returns an empty page to the free-space map at physical commit; rollback restores
the page and its owner membership. A page holds chunks of several uploads, so it
is reclaimed only with the last of them. Reused pages can belong to another upload.

The version store batches undo, pruning, and recovery scrub at 64 mutations per
physical bracket so their retained pre-images cannot grow to object size (since #1253 a
bracket also spills pre-images past a budget to the journal, Storage DESIGN.md "The memory
bound of pre-images"). Journal recovery streams page records and retains only transaction
identities, the last applying LSN per page and a bounded page cache. Live ledger entries and page directories still use
memory proportional to chunk count, approximately one entry per 8 KB; payload
memory is bounded independently of the object length.

On reopen, physical kernel recovery runs first with checkpoint deferred. The
coordinator then scrubs chunks and metadata stamped by uncommitted writers,
including uploads whose physical chunk brackets had committed before the crash.
The final recovery checkpoint occurs only after that classification and scrub.
No partially written chain gains a visible metadata head.

#### Storage: Verification and scope

The co-located suite exercises chunk boundaries, CRC, cancellation, snapshot
retention, page reuse, and a crash image containing committed and abandoned
chains. The in-memory crash-image test uses an ordinary journal flush before
cloning serialized bytes: its MemoryStreams provide no durable-flush contract.
It verifies recovery replay and abandoned-chunk cleanup rather than physical
persistence. The engine's executable fixture additionally round-trips a file-backed
object larger than a constrained managed heap and reopens its files. The code
uses static calls and BCL types, with no reflection or `Microsoft.Extensions.*`.
Container ownership, listing, security, transport, and schema provisioning are
outside this component.


## Checkpoint progress observations (#1284)

The checkpoint lane rechecks the storage's due predicate after dispatch. A foreground holder
that already serviced the size crossing leaves no redundant sharp checkpoint for the lane;
one crossing produces one checkpoint. The deterministic lane-handoff regression counts the
completed storage checkpoints.


The shared checkpointer records the closed flag and storage due flags used by this model's
predicate before deciding whether to attempt work. The linked pace helper asserts due attempts,
worker completions and bounded recorded trigger/lane waits; statement-completed checkpoints do
not supply its progress count. The observation remains internal and opt-in; see the
[root worker design](../../Assimalign.Cohesion.Database/docs/DESIGN.md#why-this-not-that-decisions)
for publication scope, callback isolation and the limits of the wait budgets.

## Structured failure codes (#1350)

The root statement-failure event reads `DatabaseException.Diagnostics`, preferring the first
Error diagnostic and then the first entry. Offline refusals and unconfirmed commits carry the
model's existing code there, with unprefixed Message detail and the original cause. The wire carries the model code in structured diagnostic fields. No public signature, on-disk format, protocol version, event schema
or counter changes. See the root DESIGN, structured failure-event codes, for selection and
its PostgreSQL `src/backend/utils/error/elog.c:875-884` precedent; no reference code is copied.

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

Reference consulted: RavenDB test/StressTests/Voron/InvalidReleasesOfScratchPages.cs:39–68 and :71–103 use LongRunning stress drivers. No code was copied.

## Confirmed record decoding (D1, #1372)

Catalog open and cached metadata reads use confirmed copies and retain
BlobCatalogException while attaching page/slot corruption context. Chunk downloads and
tombstoning pass the chunk location into decoding. ReadCommitted streams retain their statement
snapshot pin. Blob/container writes of a `Snapshot` transaction compare statement metadata with
LatestSnapshot under their locks; this audit does not relax their conflict checks
(BlobContainer.cs, BlobDatabase.cs and BlobReadCommittedTests).

Reference consulted, without copying code: Neo4j
community/record-storage-engine/src/main/java/org/neo4j/kernel/impl/store/CommonAbstractStore.java:785–792
retries the page cursor before checking decoding errors; :861–865 checks bounds and cursor errors.
Its record/RecordLoad.java:155–163 retains the cursor failure as the invalid-record cause.
Cohesion uses the already-established D1 seqlock rather than adding a page read latch.

Stable malformed copies are reported without speculative retries or waiting for a whole
physical transaction. The existing storage read confirms both bytes and absence against
all page mutations (#1365), including the copy-to-confirm window. Storage I/O, cancellation,
timeout and existing storage exception identities are not caught by decoder-only wrappers.
No file format, version, protocol frame, event, counter or diagnostic number changes.

Recognized unsupported blob catalog versions keep the existing model refusal CB06006 and
terminal wire behavior. An internal format-refusal marker preserves that identity while the
original message gains page/slot context. Malformed current-format metadata still carries
located CK06003. No public type/member, format version or frame is added by this distinction.

Container names, blob names and content types use strict UTF-8. Invalid bytes in
these fields raise `CB06006` in the catalog with `CK06003` identifying the page
and slot. Blob contents remain opaque bytes.

## Shared server options and TCP composition (#1391, D7 B)

The five sealed model server-options types derive from root DatabaseServerOptions. The base owns
Listener, Authenticator, AcceptPasswords (off by default), MaxSessions, AuthenticationTimeout,
IdleTimeout and ShutdownDrainTimeout.
Defaults stay 100 sessions, ten seconds for authentication, thirty minutes idle and thirty seconds
for shutdown. TerminalDrainLinger remains on the model leaves, default two seconds. Each model
still snapshots every value before validation and owns the transferred listener through stop.
Server creation validates timer and session limits before checking for a configured listener.
No public Database interface is added; the count remains five.

Both [Database.Tcp listener methods](../../Assimalign.Cohesion.Database.Tcp/docs/DESIGN.md#listener-composition)
return the same concrete options instance. The application selects plain TCP or TLS.
The engine uses the generic connection contracts.

Missing Listener, invalid MaxSessions and invalid timers report model, engine and the exact
option as ParamName, with kernel resx codes CK08001, CK08002 and CK08003. Existing timer
policies are retained: Documents permits zero authentication/idle values; Blob requires positive
values; both accept InfiniteTimeSpan. SQL/Graph/KeyValue retain their existing authentication/
idle policy. All models require positive finite shutdown/linger values no greater than
4,294,967,294 milliseconds. Configuration ArgumentExceptions have no SQLSTATE. No wire,
protocol, storage format, event or counter changes.

The TCP address setup was compared with PostgreSQL src/backend/libpq/pqcomm.c:442-470
(AI_PASSIVE and pg_getaddrinfo_all) in the local clone. Cohesion deliberately keeps its existing
literal-only bind policy instead of copying hostname resolution. No reference-engine code is copied.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.
Shared Engine source uses the consuming assembly's generated accessor through the internal `EngineErrorMessages` binding; no public resource accessor or cross-assembly internal access is introduced.

## Blob diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.


## Write conflicts (#1470)

A write in an explicit transaction at `Snapshot` that finds a change another transaction committed
after its snapshot is refused with `DatabaseTransactionAbortedException` and `CB04002`: what the
transaction read before may be the state that somebody replaced. The message names what changed, so
a caller that retries knows what it competes for:

| Changed after the snapshot | Refused with `CB04002` |
| --- | --- |
| A blob | Writing or deleting that blob |
| The container: created, dropped or given another owner | Writing or deleting a blob in it, creating it, dropping it |
| Any blob of the container | Dropping the container |

Outside an explicit transaction and at `ReadCommitted` a write is never refused for that. It takes
its snapshot once it holds its locks (`BlobOperation.LockBlobAsync`, `LockContainerAsync` and
`LockDatabaseAsync`, a `TransactionContext.PinCommittedSnapshot` view). A writer leaves the active
transactions before it releases its locks, and nobody can change what is locked, so the write
decides by the present state: an upload replaces the blob that the other writer left, or fails with
`CB03002` when it may not overwrite, a deletion deletes it, a drop takes the new blobs along, and an
upload whose container was dropped or replaced fails with `CB09001`. Before that, the snapshot was
the one of the operation's start: of 8 clients that wrote one blob, 6 of 7 uploads waited for the
lock and were then refused.

The three throws are internal static extension members of the exception, whose defining assembly is
Database. Blob owns the messages and the failure conditions.


## Shared validation message completion (#1470)

Engine option requirements and portable database-name refusal reasons, including their rule
text, resolve through each consuming model's generated internal resources. Valid name checks
still avoid resource lookup; the engine-description template is cached for construction.
Existing message text, parameter names, refused values and pre-I/O validation order remain
unchanged. No public API, error identity, SQLSTATE, storage or wire format, event or counter changes.
Local predicate guards remain with the policies they validate; reusable unconditional catalog
throws use exception-type extension members. Private cold comparison and location-attachment
paths retain their allocation and exception-identity behavior.

## Internal convention maintenance

Catalog conflict extension members and assembly-local Engine resource bindings live under `src/Internal/`. The bindings retain the shared module's marked namespace exception. Public Storage types keep their namespace. Catalog conflicts retain their cached text and exception identity. Private identifiers follow the field and constant conventions; transport payload names and values are preserved.

## Direct catalog diagnostic carriers

The internal `BlobCatalogException` carries a non-null `IReadOnlyList<Diagnostic>` in
`Diagnostics`. Its message-only and message-and-cause constructors leave the collection empty.
Catalog producers attach `CB06006` for malformed or unsupported catalog data.
Exception types, message text, locations and inner causes remain intact. Engine boundaries
retain these diagnostics while applying their existing corruption/I/O translation. No catalog
format, protocol layout or version changes.

## Shared lifecycle diagnostic completion

Duplicate logical database/storage creation carries CK03001, whether the database is open or
represented only by its closed files. Ordinary logical absence remains the precise
DatabaseNotFoundException and carries CK03002. Each diagnostic has Error severity, the unchanged
unprefixed exception message and no statement span. Existing coded interrupted-creation failures
and original causes are retained. No ownership, file mutation, lifecycle ordering, format or
protocol message-kind change accompanies these diagnostics.

## Engine failure diagnostics

The engine attaches an Error diagnostic to each of the following failures. The code lives
in `Diagnostics`. These failures have no statement span, so `Start` and `End` are absent.
Argument, disposal and cancellation exceptions retain their identity. Transaction disposal
retains the original abort cause.

| Code | Failure |
| --- | --- |
| `CB01001` | Container does not exist |
| `CB01002` | Blob does not exist, including the wire download metadata check |
| `CB03001` | Container already exists |
| `CB03002` | Blob already exists and overwrite is disabled |
| `CB04002` | Write conflict, in an explicit transaction at `Snapshot`: the message names the blob, the container or its blobs ([Write conflicts](#write-conflicts-1470)); DatabaseTransactionAbortedException |
| `CB09001` | Container handle no longer identifies the snapshot-visible container |
| `CB09002` | The engine refuses server start because it is disposed or failed as a whole |
| `CK04001` | Unsupported transaction isolation |
| `CK04002` | Statement/operation transaction is no longer active |
| `CK07003` | Another statement/operation already holds the session |

The normal successful paths add no diagnostic allocation, counter or process-wide atomic.
There is no storage-format or protocol-version change and no new SQLSTATE mapping.
The server sends model codes in Diagnostics before Error. Blob statement errors
remain terminal. The existing `CB06003` worker refusal text is resource-backed and cached,
retaining its current prefix and offline precedence.
Handshake refusal descriptions resolve through resources with their existing text and numeric
protocol error categories. Authentication/version negotiation and refusal control flow are unchanged.

## Debugger inspection (#1470)

Blob debugger views expose stored catalog identities, session references and reviewed stream flags/lengths without reading blob content. Delegated stream operations, current-transaction synchronization and engine/session snapshots are omitted. Internal helpers with no safe public or protected data have empty views.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

## Service registration verb (2026-11-23)

`builder.Services.AddBlobEngine(string name, Action<BlobDatabaseEngineBuilder> configure)` is the same registration as
`builder.AddBlobEngine(name, configure)`, projected onto `IServiceProviderBuilder` as a component
integration (`src/Properties/ComponentIntegrations.cs`, `component-integration.md`), the way Web
feature packages register on `builder.Services`. The package takes no DI reference: it compiles
Core's `ComponentIntegration` shared-source module, and the generator emits the verb in every
compilation that references this package and `Assimalign.Cohesion.DependencyInjection`.

- **Static-factory template.** The engine name is a required argument, so the declaration uses the
  `Factory` template over the hidden `BlobComponents.CreateEngineRegistration(name, configure)`
  (`src/ComponentModel/`), the shape owner decision 39 of 2026-10-10 keeps for a required value. It
  returns a `DatabaseEngineRegistration` (area root), which the verb registers as a singleton
  instance. Creating it does no I/O; the engine is built once, during application Build.
- **One factory body.** The `extension(IDatabaseApplicationBuilder)` verb creates the same
  registration and hands its name and `CreateEngine` to the root seam's `AddEngine(name, factory)`,
  so both spellings build, abort and dispose the engine identically.
- **Name check.** The builder verb refuses a duplicate name when it is called. The services verb
  cannot read the container, so `Database.Hosting` refuses its duplicate when Build begins, still
  before any engine factory runs (owner decision 52 of 2026-10-09).
