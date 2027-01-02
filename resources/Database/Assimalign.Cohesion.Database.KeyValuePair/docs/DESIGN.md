# Assimalign.Cohesion.Database.KeyValuePair — Design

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
one holding only interrupted file sets is also recognized. For this model those files are
keyvalue.dat, keyvalue.log and keyvalue.bak. The shared engine design lists all recognized names.
The default .cohesion-temp directory is recognized by name. This model has no configurable temp directory.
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

The existing KeyValue event source reports each successful tightening exactly once:

| ID | Event | Level | Payload |
|---|---|---|---|
| 16 | EngineRootPermissionsTightened | Warning | path, oldMode (octal), newMode (0700) |

## Journal admission backstop (#1283, EN-C2)

The size trigger counts journal bytes since BEGIN. Admission and the hard limit
count the bytes after the checkpoint in the durable header, including appends during
WRITE. At ceil(JournalSizeLimit / 2) admission requests a checkpoint and pauses
new physical brackets even if the size trigger is disabled. A long holder or a checkpoint that has
not run never takes the database offline, regardless of the pause's duration. Undo and nested
brackets drain; health reports Degraded/CK06006 while admission is paused.

Checkpoint and page write-back failures retain owner decisions 25, 41 and 42: every operational
failure counts while paused too. A persistent failure takes its database offline after the
failure window (100 seconds by default, across at least three failed passes); two failed
checkpoints with a journal past the cap can take it offline sooner. Every parked writer wakes
with the existing offline error. A successful checkpoint inside the window resumes admission;
a reopen recovers an offline database. Blob refuses its failing database while its worker
failure is held. Storage safety fences and single-admitted-bracket/mandatory-undo overshoot
remain. Reads retain ordinary MVCC and model-lock rules while the database remains online.

The four-writer test uses a 64 KiB trigger and a 256 KiB limit. The journal
must stay within that limit and every pause must end. Disabling admission in
the test removes the peak bound, so the test checks mean bytes per worker
completion and requires zero pauses. Each of three blocked episodes must park
all four writers with admission enabled and exceed the limit with it disabled.
[Transactions DESIGN](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#bounded-journal-admission-1283-en-c2)
describes the measurements, lock order and events.

Catalog writers wait for admission without holding the catalog monitor. Bootstrap runs before
the size trigger is armed. The checkpointer never reads the catalog or exports registrations. The
B-tree keeps its root page id through splits, merges and purges, so the bootstrap registration stays
right for the life of the database. A close therefore writes no registration and waits for no
grouped flush of one (#2277). What it still does is the checkpoint of the storage.

## Refused opens preserve every file (#1744)

The engine returns a cached online instance without touching its files. After the creation check
the strategy [opens the three
files](../../Assimalign.Cohesion.Database/docs/DESIGN.md#file-ownership) once. Every open is
[checked](../../Assimalign.Cohesion.Database.Storage/docs/DESIGN.md#checked-open-2277): Storage
plans the recovery, shows the recovered pages, and calls `KeyValueCreation.Validate` before it
writes any of them. The check covers the catalog marker, bootstrap state, statistics, primary
registration and tree format. One storage serves the check and the database, so the journal is
replayed once (#2277). A refused open releases the three files and changes none of them.

The caller's token reaches every pass over the journal of a complete database. An open that is
canceled before the check has ended changes no file. A later cancel can leave recovered pages in the
data file, as a crash during recovery does, and the next open recovers them again.

A declared create of a database that exists answers `CK03001` from the two header slots. It reads no
journal and no other page.

The writable open defers checkpointing. It loads the reserved catalog chain and runs these
checks before attaching the primary tree. A format refusal preserves the data, journal and
backup byte for byte, including committed and uncommitted crash records. A refused check reports a
recovery that started and did not succeed, and counts no open. A corrupt page still emits
`PageChecksumFailed`. Storage's design describes journal analysis and read-only replay.

## Checkpoint bracket attribution (#1283, EN-C1)

Catalog writers take the `_writer` semaphore, then the database's
`TransactionCheckpointInterlock` (the statement apply gate), then storage and page latches.
`KeyValueCatalog.CommitRecord` appends the raw `KeyValuePairCatalog` bracket's commit
and samples the journal LSN while holding the gate. The writer releases the lease, which
can run a deferred BEGIN, then calls `EnsureCommitDurable` outside the gate.
Synchronous writes wait for the flush. Grouped writes wait for the flusher and can flush
inline if the group window expires. None requires no durable flush. A failure after
append fences the storage so another writer cannot reuse an uncertain record location.

Only then does the writer take `_sync` to publish the value and its location together. It
releases the monitor before returning the writer permit. Readers take only `_sync` and see
the published snapshot throughout the wait. Statements and checkpoints never take the writer
permit. No gate acquisition, checkpoint or durability wait holds the catalog monitor.

## Named savepoint integration (#1726, XT-4)

The explicit transaction binds its kernel coordinator/context to the root base, so incomplete
partial undo also fences typed reads and commit. This model gains no text grammar.
Existing streamed-write control refusals and statement failure rules are unchanged.

Incomplete undo is different: CK04009 fences every statement except ROLLBACK TO the same or an
outer retained scope and whole ROLLBACK; reads cannot observe partially undone own work. The
root reports Faulted while the kernel remains Active and retryable. Pre-canceled controls change
no scope; admitted undo ignores later cancellation. Root ends/disposal drain it. No disk or wire
format changes are needed for savepoints (storage format 7). Rollback-on-pool-return discards every
named scope.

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

## Savepoint conformance (#1726, XT-5)

SavepointMatrixTests applies the shared undo-failure schedule to real KeyValuePair mutations,
checks retry/outer/root recovery and exact committed contents, and reopens live crash images
captured during undo before source cleanup. The Transactions design records the complete
cross-model matrix and the existing reader, lock, cancellation and lifecycle suites.

## Anonymous savepoint adapters (#1726, XT-3)

The existing record-space and BTreeRecordVersionIndex adapters already cover every
transactional key/value effect. Their stable latch equality composes with marker lookup.
Replacement tombstones, newly created primary postings and uniqueness key locks undo through
the same shared reverse ledger, leaving pre-marker mappings and CAS stamps intact.
Catalog writes commit independently of entry transactions.

Markers remain memory-only. Storage uses format 7. This requires no model record, catalog, index or
wire format changes. Named controls and language/session admission are provided by XT-4. The engine
tests exercise real writes before/after a marker, undo, write-again and copied live crash images
with and without the root commit. The reader probe requires both pinned Snapshot and fresh READ
COMMITTED reads to start and finish inside physical undo after page latches are released.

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

Idle visits check pending grouped commits, the constant-time dirty-page count, deferred undo,
owed purge work and waiting index leaves. They allocate nothing and dispatch no lane. The purge
worker revisits a database after 25 ms while a row round is open or, after its first full pass,
while pages are left to search for old deletions. A failed continuation owes a full pass after the
worker backoff.
A detached write-back completion wakes collection without advancing other databases' interval;
the next regular write-back deadline remains absolute, including a stuck-detection timeout.
Work deferred by capacity remains owed and can use reclaimed slots on these early wakes. Runner parking and result publication
share one critical section. Provisional and published storage use the same flush lane.
The provisional collection path also rechecks later registrations.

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

## Row access contract (#1264)

KeyValueMaterializedRow supplies protected typed cores behind DatabaseRow's non-virtual
ordinal guards. Valid-ordinal invariant conversions, binary borrowing and CK02001/CK02002
type/NULL failures retain their existing results. Out-of-range value access now throws
ArgumentOutOfRangeException from the base instead of the array's IndexOutOfRangeException.
Its wrapper layout and GetRowsAsync remain unchanged. IsMissing retains its capability-first
NotSupportedException for every ordinal.

## Result diagnostics (#1264)

Key-value command and materialized row results return a non-null Diagnostics collection,
empty when there is nothing to report (#1264). Supplied command diagnostics remain intact.
`KeyValueCatalogException` is a sealed public exception leaf (#1264).

## Create and open failures

Under the [shared failure rules](../../Assimalign.Cohesion.Database/docs/DESIGN.md#create-and-open-failures),
a failed file, storage or index operation raises `DatabaseException` with `CV06105`. The message
names the operation to retry once the condition is resolved. If storage goes offline, create
reports the same storage failure and open raises `DatabaseOfflineException` with `CV06102`.
This holds whether or not a commit record was written.

A coded catalog refusal keeps its diagnostic, including `CV06105` for malformed metadata.

Any failure during recovery takes the storage offline before disposal. This preserves the
journal for the next open. If the engine cannot take the storage offline, it leaves it open.

## Wrapped child failures and abort evidence (#1364)

Otherwise unclassified `StorageException` subclasses and ordinary I/O, including wrapped
and aggregate causes, use `CV06105`. Offline and format refusals retain their specific codes.
Attached-index damage leads with `CK06003` and retains `CK06102` and `CV06105`;
other index failures use `CV06105`. Begin, command, commit and rollback share classification.
A failed command aborts an explicit transaction after releasing admission. If that abort
also fails, the exact coded exception remains primary, including its corruption type.
The model EventSource records the cleanup failure as `TransactionCleanupFailed`.
Transaction refusals retain their own code. Real
device-read regressions cover slot, journal and storage-transaction failures through both
wrapper shapes. A failed deferred-undo notification proves an abort cannot replace the read
diagnosis or its exception type.


## Wire contract ownership

`Assimalign.Cohesion.Database.KeyValuePair.Protocol` owns this model's wire messages, codecs, family singleton and transferred value shapes (6 public top-level types). Both engine and remote client reference that one assembly. Its public namespace and RootNamespace equal its project name. Engine requests, planning, catalog, storage and server lifecycle stay in `Assimalign.Cohesion.Database.KeyValuePair`. This extraction preserves wire bytes and validation; moved public types intentionally change namespace and assembly identity with no forwarders.


## Model component boundaries

Catalog and Storage are components of `Assimalign.Cohesion.Database.KeyValuePair`.
The catalog exposes only `KeyValueCatalogException`, in `src/Exceptions/` under the
model namespace. The engine keeps its catalog in `src/Internal/Catalog/` and
its storage in `src/Internal/Storage/`. Both are internal and use
`Assimalign.Cohesion.Database.KeyValuePair.Internal`.

Engine-owned storage strategies, entry codecs and bootstrap validation live in
`src/Internal/Engine/Storage`. The Storage layer owns `TransactionRecordSpace` implementations
and physical location helpers in `src/Internal/Storage/`. The architecture test enforces strategy and adapter placement.

The dependency direction is engine → catalog → storage → shared kernel. Storage cannot
reference the catalog or the engine. The catalog cannot reference the engine. The architecture
test uses Roslyn to resolve references against the compiler inputs, including partial and
generated types. It checks source folders and the assembly rules in the
[area README](../../README.md). Generated resource accessors and assembly metadata are
shared infrastructure.


The key-value engine (area architecture:
[docs/resources/Database/DESIGN.md](../../../../docs/resources/Database/DESIGN.md) §3.3, generality report §3.10):
an ordered key space over the shared kernel, and the **second model engine** —
built deliberately as the proof that the kernel is model-general, not SQL-shaped.

## String comparison and collation (#1025)

Key-Value remains binary-only for user data: keys and values are opaque bytes,
and key equality, ordering, uniqueness, and prefix ranges use unsigned
lexicographic byte comparison. Text supplied as a key is compared in its encoded
form without case or accent folding. Command keywords and administrative database
lookup remain ordinal-ignore-case; those identifier rules do not transform user
keys. SQL database defaults and column/expression `COLLATE` have no effect on
this model. Configurable text collation is deferred.

## Design intent

Compose kernel pieces, never re-implement them — and compose them in a
*different shape* than the SQL engine, because the difference is the point:

| | SQL engine | Key-value engine |
|---|---|---|
| Primary structure | the record space (scan-primary; indexes are secondary accelerators) | **the B+Tree primary key index** (index-primary; every read is a seek) |
| Record payload | object-id-prefixed typed tuple, schema from the catalog | key + value as two binary tuple components, self-describing |
| Conflict grain | table intent locks + per-row location locks + unique-key locks | **key locks only** (one per command) |
| Statement surface | the SQL dialect | [commands](COMMANDS.md#grammar) for data access, key-space discovery and function calls |
| Catalog | schemas/tables/columns/indexes | registrations + format marker only |

Both engines share, unchanged: the storage substrate (slotted pages, per-owner
chains, WAL, recovery), the MVCC discipline (16-byte writer/deleter stamp
prefix, snapshot visibility, first-updater-wins latest-state checks, logical
rollback via the version-store ledger, open-time recovery scrub), the B+Tree
(MVCC-stamped entries, latest-state uniqueness under hashed-key locks), the
one-sequence-namespace pairing, and the per-statement bracket/apply-gate model.

## Execution model

Automatic commit follows the same cancellation boundary as every other engine (#1246):
once command execution has completed, the session ends its context without forwarding the
caller token. A cancellation during that commit cannot change success into an abort; real
append and durability failures retain their existing outcomes. Explicit commit and rollback
observe cancellation only before their shared end starts. See the Transactions DESIGN,
"Ending a transaction", for the kernel rule.
`PutAsync` consumes its already materialized outcome without the command token after
execution completes, so cancellation during automatic commit cannot mask a committed write.

The execution-completion case in `KeyValueCommitCancellationTests` cancels inside the PUT
apply callback after its final effect, before coordinator/log commit entry. It proves the
session boundary through success, affected count and persistence across reopen. The late-flush
and explicit-transaction cases are regression guards, not proof of that session fix.

- **Index-primary reads.** `GET`/`EXISTS` seek the unique primary index
  (`key` → packed record location) through the command's snapshot; `SCAN` drives
  an incremental snapshot cursor over an `IndexKeyRange` (#1542). Open and each move receive the command token; LIMIT stops after its bounded batch, and disposal drops owned keys. Reads finish before any mutation applies. Keys go into `IndexKey` **raw** —
  the key-value ordering contract (unsigned lexicographic byte comparison) *is*
  `IndexKey`'s comparison, so no codec transformation applies to keys. Every
  fetched record's stamps are re-checked against the same snapshot (the SQL seek
  executor's defense-in-depth discipline: entries mirror record stamps by
  construction, so a divergence is a bug this filter contains). Prefix scans map
  to `[prefix, successor(prefix))` by byte-successor arithmetic; an all-0xFF
  prefix is unbounded above.
  Null or zero-length `Prefix`, `Start` and `End` mean absent, including an implicitly
  converted null `byte[]` (#1088). `KeyValueScanRequest` normalizes before checking
  prefix/range conflicts. Options retain presence until parsing finishes so repeated
  empty clauses still fail; a null grammar operand remains invalid. The typed client
  omits empty clauses. Empty point-operation keys remain invalid.
- **Entry records.** `[writer u64][deleter u64]` — the fixed 16-byte stamp
  header, the same layout the SQL record space and the B+Tree leaves carry —
  followed by the shared tuple codec payload (`key` binary component, `value`
  binary component). Entries live in the key space's per-object page chain
  (owner id 1), so a full scan of the database touches only entry pages. The
  key is stored in the record (not only in the index) so recovery scrubs and
  integrity checks are self-describing.
- **Entry-space format 5.** The catalog marker covers entries, the primary tree
  and the [statistics record](#database-statistics). Bootstrap writes the marker before
  registering the tree. An unsupported version or an absent marker on a registered tree
  reports `CV06107`. Indexing checks for B-tree page format 4 and reports `CK06101`
  on mismatch. Storage checks the file header before reading the journal and reports
  `CK06001` for a storage format mismatch. The engine names the database in each refusal.
  The [open checks](#refused-opens-preserve-every-file-1744) precede recovery writes.
  Entries sort by key, location, writer and step. Each version has its own location and
  uses step zero. A PUT descends to the location it tombstones. The unique insert prunes
  safely dead entries during its single cached descent (#1195, #1239).
- **Writes are two-phase, key-grain.** Phase one: acquire the key's Exclusive
  lock (`LockResource.Entry(keySpace, IndexKey.Hash())` — the same identity the
  B+Tree's unique enforcement locks internally, so its in-gate re-acquisition is
  a same-owner re-grant), take the snapshot of the write, resolve the visible
  version by index seek, and decide conditional writes. Phase
  two: the coordinator's gated apply bracket — tombstone the old version in
  place (same-length stamp write), insert the new version into the chain, mirror
  both in the primary index, ledger every effect.
  - **The snapshot comes after the locks.** Outside an explicit transaction and at
    `ReadCommitted`, a write sees what is committed once it holds the locks of all
    its keys (`KeyValueStatementContext.AfterLocks`, a
    `TransactionContext.PinCommittedSnapshot` view). A writer leaves the active
    transactions before it releases its locks, and nobody can change a locked key,
    so the write sees the present version of each key and has no conflict to
    report. Before that, the snapshot was the one of the command's start: of 8 clients that
    wrote one key, 4 of 5 puts waited for the lock and were then refused. The version that a
    write replaces can come from a transaction with a higher sequence, one that began
    later and took the key first. Visibility compares with the set of
    active transactions, so each older snapshot still reads its own version.
  - **An explicit `Snapshot` transaction keeps its snapshot and is refused.** Its
    earlier reads may have returned the version that somebody replaced since. So
    each write re-validates the **current** stamps of its visible version under the lock (a foreign
    committed deleter = first-updater-wins conflict, retryable). A unique violation
    on the insert is a committed writer its snapshot does not have, and
    is translated to the same conflict.
  - **Why no row/location locks (a deliberate divergence from SQL):** every
    key-value mutation is keyed by exactly one key, and every version of a key
    is only ever mutated by that key's writer — so the key lock subsumes
    per-location locks entirely. Key-grain locks are the model's whole
    user-visible conflict surface; deadlocks (multi-key transactions) surface
    through the shared lock manager's requester-closes-cycle detection.
  - **`WRITE` puts several keys through the same two phases.** `PUT` and `DELETE`
    run on the path of `WRITE`, as a command with one write. Phase one takes the
    lock of every key, resolves every key and decides every condition; phase two
    applies all changes in one bracket, with one update of the statistics. So a
    failure in the middle leaves nothing behind, and a missed condition changes
    nothing. The locks are taken in the order of the key's hash and not of the
    command: two auto-committed commands over the same keys wait for each other
    and never deadlock. Commands of explicit transactions still can, because such
    a transaction keeps the locks of its earlier commands.
  - **Why a command and not a transaction over the wire.** The protocol has no
    transaction frames. One command is one round trip, holds its locks only while
    it runs, and leaves no state on the connection. What it cannot do is decide a
    write by what another entry holds. The caller reads first, puts the etags into
    the conditions, and starts over when one of them misses. An entry that was
    only read is not checked.
  - **Why one row for each write.** On a miss the caller has to read again only
    the entries whose etag differs from the one it expected, so the current etag
    of every key comes back with the refusal.
  - **Why one write for a key at most.** Every condition is decided before
    anything changes, so a second write for a key could not see the first one.
- **Etags = writer sequences.** An entry's etag is the `TransactionSequence`
  that wrote its visible version — R1's "key/etag uniqueness" for free: the
  sequence namespace is unique per database, every applied write produces a new
  etag, and the stamp is already in the record. Surfaced as `long` (the wire's
  `Int64` component).
  - **Compare-and-swap is a conditional decision, not a conflict** (the
    recorded outcome-shape decision): `IF @etag` / `IF ABSENT` misses return
    first-class not-applied outcomes (`applied=false` + current etag, affected
    count 0) with **no mutation and no exception** — an etag mismatch means the
    caller's *own* view is stale, which is application flow, not contention.
    The condition is decided under the lock, on what is committed then, so a
    change that raced the command is a miss with the etag it left. Only a
    `Snapshot` transaction, whose visible version somebody replaced or deleted
    since, aborts with the root's retryable
    `DatabaseTransactionAbortedException`, as in SQL. A key inserted since is still
    absent for it: a deletion and an `IF @etag` miss, and a `PUT` meets the conflict.
    Rejected alternative: throwing on CAS misses (an exception storm on a hot
    upsert path).
- **Transactions.** Identical binding to the SQL engine's (§3.8): per-database
  `Database.Transactions.TransactionCoordinator` (manager + lock manager + record-space
  version store + gated journal-bound log, one sequence namespace with storage),
  explicit transactions and auto-commit both ride manager contexts, `Snapshot`
  default / `ReadCommitted` per-command refresh (each command captures its snapshot
  after the session begins a snapshot pin that holds that capture's floor until the
  command ends; see
  [Read-committed command pins](#read-committed-command-pins-1363)) / `Serializable` rejected,
  rollback is logical through the ledger, recovery classifies + scrubs record
  space and primary index at open. Kernel aborts are wrapped in the root's
  exceptions at the session boundary (the area error policy). A failed command
  leaves an explicit transaction active; see
  [Failed commands in explicit transactions](#failed-commands-in-explicit-transactions-1225).
- **Result shapes.** `GET`/`SCAN` return result sets (`key`, `value`, `etag`);
  `PUT` a one-row outcome set (`applied`, `etag`); `WRITE` the same set with a row
  for each put or delete; `EXISTS` a one-row boolean
  set; `DELETE` a plain result with its affected count. These shapes ride the
  wire's generic ResultHeader/Row/Complete framing untouched — a deliberate
  constraint so the model needs no protocol surface of its own.

## Failed commands in explicit transactions (#1225)

The #1225 audit asked whether this engine shares the Documents and Blob defect, where a failed
statement rolled the explicit transaction back underneath its caller so that later statements
silently autocommitted and `RollbackAsync` threw. For failed commands it does not, and it keeps
a different contract from Graph, Documents and Blob, deliberately:

- **CV05004** reports a write whose undo found no room in the
  [transaction undo ledger](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#transaction-undo-ledger).
  A file engine moves undo past 64 MiB to `RootPath/.cohesion-temp/keyvalue`, so the code
  means that the temporary space is full or unavailable. The command's bracket rolls back and
  its undo suffix is discarded. This includes the before-image of any statistics delta. Earlier
  commands remain intact and the session can continue, commit or roll back.
- **A command is statement-atomic.** Its writes (the old version's tombstone, the new record,
  both primary-index entries) share one physical bracket that the coordinator rolls back
  physically when the command fails (`TransactionCoordinator.ApplyStatementAsync`), and the
  ledger discards the failed bracket’s entries after restoring any callbacks. Lock
  waits, latest-version checks and conditional decisions run before the bracket. So a failed
  command writes nothing, and the explicit transaction stays `Active` with every earlier command's
  work intact: later commands run inside it, and `RollbackAsync` undoes all of them. This is the
  SQL session's contract (a failed statement writes nothing and the transaction stays open),
  which the Graph design names as the one it would keep if its storage could undo one statement.
  It holds for every failure: a grammar violation, a first-updater-wins conflict, a unique-index
  conflict found inside the bracket, a deadlock victim, a canceled lock wait. A conflict
  surfaces as the retryable `DatabaseTransactionAbortedException`, only under Snapshot isolation. A
  retry inside the same transaction meets the same conflict, so the caller rolls back and retries
  the transaction, as the MVCC tests do.
- **The transaction's own end follows the #1188 contract**, with the code `CV04101`, and since
  the concrete-types plan's phase 4 (#1260) the state machine is the root `DatabaseTransaction`'s
  (below, "Concrete types"): the model supplies only its kernel calls, its exception translation,
  its offline refusal and its `CV04101` error. A
  transaction that did not commit accepts any number of rollbacks (a catch-block rollback after a
  kernel-aborted commit raises nothing); a committed one refuses a rollback. A commit or rollback
  observes its cancellation token only before it starts, and one that started runs to completion:
  until #1225 a canceled commit token became a kernel abort ("the commit record could not be made
  durable"), and a canceled or failed rollback left the context active, usable and queued for the
  version-purge worker, which would undo work the session went on writing in it. A started
  rollback also always ends the transaction (#1226, [Transactions DESIGN.md](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#ending-a-transaction-a-started-rollback-always-completes-1226)):
  the kernel ignores a lost abort record, and when the undo itself fails it ends the
  transaction but keeps the key locks of what it wrote until the version-purge pass completes
  the undo. So the end-failure state #1225 first gave this engine, where a commit or rollback
  that failed with the context still active left the transaction `Faulted` and refusing work
  with `CV04101` until a later rollback completed, is gone, as it is in Graph. The kernel still
  refuses a rollback before it starts while the database closes (`ObjectDisposedException`: the
  manager's disposal flags itself before it claims any end); the session then refuses commands
  in the ended transaction ("The session's transaction is being committed or rolled back; start
  the operation after it ends."), another `RollbackAsync` fails the
  same way while the close runs and is accepted once the close's abort ended the context, and a
  `CommitAsync` commits nothing: it fails with `ObjectDisposedException` while the database
  closes, or reports the `Faulted` state once disposal's abort ended the context. A commit whose
  record was written but could not be made durable throws
  `DatabaseTransactionCommitUnconfirmedException` and leaves the transaction `Committed`
  (`Database.Transactions` DESIGN.md). Its Diagnostics carry the model's code on every path,
  the explicit commit and an autocommit command's own commit alike (owner decision 24 of
  2026-10-06, #1272): `Database '{name}' went offline while a transaction was
  committing: ...`, built by `KeyValueDatabase.CreateUnconfirmedCommit` through the root's
  `DatabaseTransactionCommitUnconfirmedException.Create(code, database, cause)`, with the kernel's
  `TransactionCommitUnconfirmedException` as its inner exception; before #1272 these paths carried
  the kernel's message alone. A transaction the kernel ended under its caller (disposal's abort, or a
  commit the kernel aborted) reports `Faulted` and refuses commands (typed and text, the text
  before it is parsed) and BEGIN with `CV04101` until the caller ends it. `CurrentTransaction`
  returns the transaction until the caller ends it, and null after a commit, rollback or disposal
  (it used to return the ended transaction). Disposing the session rolls back an open
  transaction, and a commit of that transaction afterwards fails with `CV04101` naming the
  closure ("The session closed before the transaction ended.").
- **A rollback leaves no write behind, even under a running command.** The transaction can end on
  another thread while one of its commands runs: the caller's rollback, the session closing, or a
  host rolling back a wire session's transaction while a wire command waits for a key lock. Until
  the #1225 review, a `PUT` or `DELETE` parked on the key lock was granted the lock later, after
  its transaction had ended; it then applied its write under the ended sequence, which every
  snapshot reads as committed, so a rolled-back write became visible, and the key lock stayed
  granted to a transaction that would never release it, so every later writer of the key waited
  until restart. Now three rules close it. The kernel admits no bracket of a transaction whose
  end has begun ([Transactions DESIGN.md](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#ending-a-transaction-under-a-running-statement)).
  The end fails the transaction's queued lock requests, so the parked command fails at once with
  `DatabaseTransactionAbortedException`, even when the kernel defers the rollback's undo and the
  transaction keeps the locks it was granted. And a request queued just after the end is checked once
  the grant arrives: the executor releases a grant made to an ended transaction and fails the
  command, as the Graph, Documents and Blob engines do for their writer locks; while the kernel
  still tracks the transaction (its undo deferred), the coordinator's lock manager leaves that
  release to the transaction manager, which makes it once the undo completes. A grant to a
  transaction that is still active is kept when the command then fails, because releasing all of
  the transaction's locks would expose the keys its earlier commands wrote.
- **A command whose transaction ends returns no result.** A rollback, and the close of the
  database, take back the entries of the transaction before the kernel transaction leaves
  `Active`, so a command on another thread finds fewer entries: a scan ends early, and a `GET`
  finds nothing. At the end of every command in an explicit transaction the session checks that the
  transaction is usable and the database is open. Both flags are set before the first entry is
  taken back. If the check fails, the session throws what a command gets that meets the end when it
  starts, instead of the result or of a failure of the command itself: `CK04006` while the rollback
  runs, `CK04005` after it, and `CV04101` when the session or the database closes. The replaced
  failure becomes the inner exception, except a storage or damage failure, which the layers above
  would find there and report instead. Damage that is real is reported by the next command that
  reads it. A cancellation, a timeout, an abort by the kernel and an offline storage keep their own
  errors, also when the close of the database has already ended the command's transaction. An autocommit command needs no check, because its commit fails once the close
  has begun. `KeyValueResultAfterEndTests` ends the transaction between two entries.
- **A commit waits for no command.** A commit that starts while a command of the transaction is
  still running is refused with a plain `DatabaseException` ("An operation of the transaction is
  still running; commit after it completes.") and leaves the transaction active,
  as Documents and Blob refuse a commit while an operation or stream is open: the command's
  bracket would otherwise race the commit record. A rollback is never refused this way.
- **Over the wire** the protocol has no transaction control, so a host opens the transaction on
  the engine session of one of `KeyValueDatabaseServer.Sessions` (`DatabaseServerSession.DatabaseSession`).
  A failed wire command reports `ParseFailure` or
  `ExecutionFailure`, keeps the session ready and keeps the transaction, exactly as in process
  (`KeyValueTransactionFailureWireTests`, `KeyValueTransactionFailureClientTests`). A connection
  that ends disposes its engine session and so rolls the transaction back; the host's rollback
  afterwards, or racing the teardown, raises nothing, and its commit afterwards fails with
  `CV04101`. A host rollback while a wire command waits for a key lock fails that command with
  `ExecutionFailure`, and nothing of it is written.

`KeyValueTransactionFailureTests` covers the in-process cases, and `KeyValueLifecycleTests` the
transaction ending under a running command.

## Read-committed command pins (#1363)

A command in a `ReadCommitted` explicit transaction reads through the snapshot
`KeyValueStatementContext` captures once when it starts. That snapshot's floor can sit below every
active sequence: a writer that began before the reader's transaction was still in flight at the
capture, so the command must keep seeing the versions that writer tombstones. The transaction
manager's prune bound counts a read-committed transaction only at its own sequence
([Transactions DESIGN.md](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md), the
prune bound), so once that writer committed, nothing held the bound at the command's floor, and
a purge pass reclaimed those versions while the command still had to read them:

- a `SCAN` skipped the keys behind them;
- a `PUT` or `DELETE` resolved its key through that snapshot after it waited for the key's lock,
  so it found no version of a key that exists: a `DELETE` reported nothing to delete, and a `PUT`
  conditional on an etag reported a miss. Since a write takes a newer snapshot after the wait
  ([Execution model](#execution-model)), only reads still depend on the pin for this.

`KeyValueDatabaseSession` therefore begins a snapshot transaction on the coordinator before it
builds the command context, and rolls it back when the command ends, on every path: completion,
a failed command, a conflict or deadlock, cancellation. Beginning the pin first makes its floor
at or below the command's. The Documents, Graph and Blob operations and the Sql statements pin
the same way; a snapshot transaction, and an auto-commit command (which runs at `Snapshot`),
needs no pin, because the manager tracks its fixed snapshot. On an offline database the pin is
left to the reopen's recovery. The pin only holds the bound: a read still runs under the
transaction's own context, not a `TransactionContext.PinStatementSnapshot` view, as a Sql
statement does (the Sql DESIGN.md's read-committed statement pins say why a view breaks a Sql
cascade's index deletes; a Key-Value write touches each key once, so its view has no such case).

The probe that found it ran one command per read-committed transaction from four readers (a full
scan of 400 keys, or eight point reads), two writers replacing and deleting keys in snapshot
transactions held open for up to two milliseconds, and a purge loop. Three 30-second runs lost
2,149, 2,240 and 1,536 keys in 630, 668 and 434 of 17,000 to 30,000 scans per run; point reads,
whose window between capture and read is far shorter, lost one key in about 516,000. With the
purge loop stopped it lost none; with the pin it lost none in two 30-second runs (about 41,000
scans and 331,000 point reads).
`KeyValueReadCommittedSnapshotPinTests` keeps the probe as a two-second guard
(`COHESION_DATABASE_RC_PROBE_SECONDS` lengthens it) and reproduces the race deterministically with
the `DELETE` above, held at the key's lock while the older writer commits and a purge pass runs.

The pin costs a kernel begin and an abort record per read-committed command: about 1.5 to 2 µs
on a `GET` of one key on the in-memory engine (Release, one process per run at high priority on
four pinned cores, four alternating pairs, median of seven rounds of 20,000 reads; base 1.4 to
3.2 µs, with the pin 3.2 to 5.3 µs). The first cut's pin also cost time in proportion to the
database's history, because its rollback scanned every committed tombstone the purge had not
reclaimed yet and the lock manager's release walked its whole table. With one earlier
transaction's 50,000 or 200,000 deleted keys still unreclaimed, a read-committed `GET` took 60
and 265 µs. A rollback now searches the tombstones only for a writer with a ledger, and a
release visits only the owner's own locks
([Transactions DESIGN.md](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md), the
version store and the lock manager), so the same `GET` takes 3.5 and 3.2 µs; an auto-commit
`GET`, which paid the lock-table walk before #1363 too (38 and 158 µs), takes 2.9 and 2.1 µs.
Each pin uses `TransactionCoordinator.BeginSnapshotPinAsync` (#1351), retaining the same
kernel context, snapshot horizon and release paths. It remains in the current-transactions
gauge but contributes no begin, commit or rollback rate and emits no Verbose kernel lifecycle
events, including during disposal. Read-only pins append no lifecycle records (#1280).
Statement-snapshot registration without kernel contexts remains a follow-up.

## Parse memory limit

Before splitting the command, the parser counts the same white-space-delimited words as
`String.Split`. Each word costs two strings for the word and a temporary parameter name,
plus two references for the split array and bound arguments. A one-character word costs
64 bytes. Longer words cost less per character, so the scan can be skipped when even
64 bytes per character fits. In a `WRITE` each `PUT` and `DELETE` costs 144 bytes more, for its
request, a slot in two lists and an entry in the set of keys. Exceeding 64 MiB gives `CV05005`.
Argument count has no separate limit. The decoder checks that the frame has room for both lengths
of every parameter before reserving its dictionary.

The decoded parameter values of a command have a separate allowance of the same size and give the
same code. They are measured before the command is decoded
([request memory](../../Assimalign.Cohesion.Database/docs/DESIGN.md#memory-of-request-values)).

## Typed execution and the wire command grammar

Keys and values are binary. Scalar functions accept `byte[]` and compatible
binary buffers. Other CLR arrays used as operands or function arguments
fail with `CV02017`. Unused CLR array entries in the in-process command map
are ignored. The server rejects a SQL array or vector scalar on the wire
with `CV02017` even under an unused name. Function declarations also reject
both types. The session stays ready for the next command.

`KeyValueDatabaseSession` derives from `DatabaseExecutionSession<KeyValueRequest>`.
It accepts typed commands only; the request root has no statement or parameter map.
The server's internal `ExecuteCommandTextAsync` entry parses the grammar in
[COMMANDS.md](COMMANDS.md). It checks closed session, blank text, cancellation, offline
database and refusing transaction before parsing, then calls the public typed NVI.
The server decodes parameter values before entering it.

The owner decision of 2026-10-16 (#1576) removes the public text seam because the grammar
is deliberately not a language and per-model servers already own the wire path. Execute
frames, command grammar, result framing and error codes are unchanged. Root statement
events name the parsed verb request type; parse failures use this model's event 10, and
pre-parse refusals produce no root statement event.

`Execute` accepts `GET`, `PUT`, `DELETE`, `WRITE`, `EXISTS`, `SCAN`, `KEYSPACES` and `CALL`.
`ListFunctions` and `Statistics` have their own request frames. The parser,
[command grammar](COMMANDS.md#grammar) and corpus tests change together.

## Key-space catalog introspection (C2)

The survey found one implicit key space and no named key-space registry. The
catalog holds its primary index registration and entry-space format version;
`GetAsync`, `ExistsAsync`, and `ScanAsync` already expose entry access, but none
describes that key space. `KEYSPACES` extends the existing command vocabulary
with discovery through the session and wire protocol. Its typed counterpart is
`KeyValueKeySpacesRequest`; no existing public interface changes.

The command returns one row describing the catalog-registered implicit space:
database name, key-space object id, entry format version, primary-index name,
index kind, and uniqueness. The exact column order and types are specified in
[COMMANDS.md](COMMANDS.md#key-space-discovery-c2). The key-space id is local to
the database and does not imply named-space support. Physical index pages remain
internal. This model has no compiled-schema ownership or ownership enforcement,
so there is no `OWNER` or `OWNING_SCHEMA` field to report. A smaller surface
faithfully describes its catalog without inventing relational or schema concepts.

The executor captures format and index registrations together under the
catalog's metadata lock when each command runs. Rows are computed in memory from
that capture and never persisted into entry storage or a second metadata cache.
The next command sees newly published catalog state, even inside a snapshot
transaction: catalog publications are self-committing, separate from entry MVCC.
An already returned result retains its capture. The executor receives only its
session's database catalog and name; no selector can address another database.

The executor obtains an internal `KeyValueCatalogSnapshot` from
`KeyValueCatalog.CaptureSnapshot()`. The snapshot owns no storage handle and
requires no disposal. The executor returns the ordinary wire result shape.

```mermaid
flowchart LR
    Wire["KeyValueDatabaseServerSession"] --> Entry["Internal ExecuteCommandTextAsync: validation and refusals"]
    Entry --> Parser["KeyValueCommandParser"]
    Parser --> Session["KeyValueDatabaseSession.ExecuteAsync: typed public NVI"]
    Session --> Executor["KeyValueOperationExecutor"]
    Executor --> Snapshot["KeyValueCatalogSnapshot"]
```

`KEYSPACES` is read-only. A put and a delete, on their own or in a `WRITE`, reject the
reserved target (`PUT KEYSPACES ...`, `DELETE KEYSPACES ...`) before execution with
`DatabaseParseException`, mapped to `ParseFailure` on the wire, and the stable
diagnostic `The KEYSPACES catalog surface is read-only.` Keys passed as byte
parameters remain data, including the bytes `KEYSPACES`. Scope, fresh captures,
unchanged user storage, and client discovery/refusal are covered by
`KeyValueIntrospectionTests` without replacing existing entry-access tests.
`KeyValueConnection.GetKeySpacesAsync` uses this existing command over Execute.

## Function catalog introspection

`KeyValueFunctionsRequest` executes through `KeyValueDatabaseSession.ExecuteAsync`.
The executor takes one row per overload from the engine's immutable
`KeyValueFunctionCatalog`, which supplies registrations to every database in the engine.
Registration order, parameter order, return type and the declared NULL behavior are
preserved. Listing reads registration metadata and requires no function invocation or
entry access. The builder rejects command names as registrations.

The server dispatches the `ListFunctions` request to the same typed session
entry and uses the existing query result frames. The catalog reflects the current
engine's registrations. Reopening a database under the same registrations produces
the same signatures.

## Database statistics

`KeyValueStatisticsRequest` uses the read-only `KeyValueOperation.KeySpaces`
category. The typed executor and the `Statistics` message return
the same [one-row result](COMMANDS.md#database-statistics). The request reads
a fresh committed snapshot plus the issuing transaction's net changes, including
under Snapshot isolation. Like key-space discovery, this observation refreshes
each time. Ordinary entry reads retain their transaction isolation. All totals
are per database.

**On disk.** The first Data page belongs to owner zero.
Bootstrap places a single fixed 32-byte record at page 1, slot 0 in the primary
root's durable bracket. The first 16 bytes are zero writer and deleter stamps.
They keep the record permanently outside version reclamation. The two remaining
little-endian Int64 fields hold the number of records without a deleter and their
combined key and value lengths before tuple encoding. User records belong to
owner 1. The statistics record has no primary posting. A registered tree with
a missing or malformed record fails the open as corruption.

**Writes and recovery.** The existing key lock and latest-version check supply the
old lengths. Inside the existing apply gate each successful statement adjusts
that one slot in the same physical transaction as its entry and index mutations.
Inserting adds one entry and its payload. Replacing adds only the difference in
value lengths. Deleting subtracts one entry and its payload. A conditional miss
or absent delete never enters the bracket. No TTL or expiration mechanism exists.
The measure excludes escaping, stamps, old versions, indexes, unused space,
catalog and journal bytes. A nonempty key makes every insert increase it.

The physical totals include in-flight versions. Statement failure restores the
page pre-image. During rollback, partial undo and crash recovery the record-space
adapter subtracts a removed version only if it has no deleter, and adds back a
version whose deleter is cleared. Each adjustment shares the undoing bracket.
This also handles an aborted writer that replaced its own value several times,
regardless of scrub order. Purging a tombstoned version contributes zero.
WAL replay, the checkpoint writer list and stamp checks make repeated recovery
idempotent. After the kernel's normal scrub a point read of the fixed slot seeds
the committed totals. The counter needs no entry or index traversal at open.

**Visibility.** A writer accumulates two signed deltas. Explicit transactions
record their previous deltas in the undo ledger, 16 bytes for each changed command, so
savepoint rollback restores the prior pair. The writer also keeps the last pair in memory,
so a failed statement restores it without reading the ledger. Whole rollback publishes nothing.
Commit registers the pair before it enters the coordinator. When the manager
removes the sequence from its active set a new snapshot can see the entries,
even if the committing caller has yet to resume. Until the pair transfers to
the committed totals, snapshot visibility determines whether it contributes.
When no commit is pending, a reader takes the two totals directly. During
overlap the reader checks only the in-memory set of committing writers against
a fresh manager snapshot. It never reads rows, indexes or version history.
Concurrent publishers use atomic additions. A generation check makes a reader
retry across a transfer, so it can never double count or split a pair.
The additional work per write is constant in the number of entries and
versions. The delta belongs to one writer. Its publication adds no shared
commit gate or durability wait.

## The key-value server runtime (`KeyValueDatabaseServer`)

The server batches ResultHeader and ResultRow with ResultComplete in writes of up to 64 KiB.
ResultComplete ends a successful answer. Key-Value sends Ready only in the handshake.
The server flushes before waiting for a pending row and sends diagnostics with Error.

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

TerminalDrainTimedOut warns when the outer terminal deadline aborts a session. Event 12 carries
sessionId, drainTimeoutMilliseconds and suppressedCount, at most once per second per source.
The total-terminal-drain-timeouts counter counts every expiry, including suppressed warnings.
Normal peer-close linger expiry and a server hard abort do not emit this event.

The model ships its own wire-protocol server — the **second model server**, the
one whose construction fired the area's recorded server-core extraction trigger
(2026-07-14) and thereby produced the evidence behind the settled placement.
`KeyValueDatabaseServer` is a sealed leaf of the area root's
`DatabaseServer` base fronting exactly one `KeyValueDatabaseEngine`
(`Create(engine, options)`, options in `KeyValueDatabaseServerOptions`), and
this package carries its **own copy of the session machinery** — session state
machine and frame pump (`Internal/`), auth/idle/session guardrails.
[The login](../../Assimalign.Cohesion.Database/docs/DESIGN.md#the-login-of-a-server-session),
[the accept loop and the two-phase drain](../../Assimalign.Cohesion.Database/docs/DESIGN.md#a-listener-that-fails-under-a-running-server-2316)
are shared source
of the root. **Per-model duplication is the owner's decision
(2026-07-14), made with this model's extraction evidence in hand:** the
extraction into a shared `Database.Server` was executed and then reversed on
review — model independence outweighs the duplication/drift cost, and
wire-behavior parity is held by the protocol contract plus each model's E2E
suite, not by shared code (the preserved prediction-vs-evidence table and the
full placement history live in the area `DESIGN.md` §3.10 and decision log).
The copy is textually near-identical to `Database.Sql`'s today; divergence over
time is sanctioned — that is the point. The pump passes the protocol's existing Execute
message to the internal command-text entry, and the model's result sets ride the
generic result framing (`ResultComplete` carries the set's real
`AffectedCount`, so the model's one-row outcome sets report 1/0 on the wire).
Model-specific wire surface (binary command frames, if measurement ever demands
them) grows here, in this copy, without touching any other model. The machinery
design record (composition seam, state machine, error taxonomy, two-phase stop)
is documented in `Database.Sql`'s DESIGN.md server section, whose decisions
this copy currently mirrors. In particular, `StartAsync` awaits the configured
listener's `BindAsync` before starting the accept loop or returning; bind
failure terminally disposes the listener. `StopAsync` cancels accept, drains
sessions, then terminally disposes the listener. Stop is terminal, so restart
symmetry composes a fresh server and listener rather than reusing the disposed
pair. When this copy diverges, this section records the divergence. Since the
concrete-types plan's phase 4 (#1260) that lifecycle, the one this server carried
itself, is the base's state machine: the server supplies the bind-and-accept start
core and the drain-and-release stop core, and its sessions are internal sealed
leaves of `DatabaseServerSession`, which owns their identity, negotiated version and
authenticated principal with its role. The role comes from the principals that the database stores,
and every request needs the owner's role
([Principals and roles](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-and-roles)).
A caller that no principal stands for is refused before the server creates an engine session.
`Sessions` and `Engine` are read on the server itself;
the hosting layer reads `Engine` too, since phase 6 of the concrete-types plan deleted the
server's `Context`. A connection's teardown ignores
the engine session's disposal failure, now one `AggregateException` ("The session
failed to close."), as it ignored the `DatabaseException` before.

## Engine-owned background workers

The worker resilience tests observe Storage event 8 (PendingCommitsFlushed) for each create
and reopen and require no event 9 (GroupCommitWindowMissed). This proves the worker served
construction without a wall-clock latency assertion. Reopen receives an unproven writer so its
recovery scrub must commit; an unchanged clean open may require no grouped flush.
The listener filters process-wide events by names reserved to the Key-Value worker resilience
suite, including its failing, healthy and provisional databases, to prevent cross-test matches.

The group-commit flusher serves both published databases and provisional file sets (#1275).
The storage snapshot lists the open databases' storages and one for each database under
construction, several when opens run side by side. The flusher captures it before the instance
snapshot, then flushes uncovered storages, because the commits of a construction wait on the
durability gate. Published instances retain per-database failure/backoff handling.
Provisional offline storages are skipped, disposed storages from failed construction are tolerated,
and other provisional flush errors reach the constructing commit without a worker failure record.
Only SQL and Key-Value use this provisional pass; Documents, Blob and Graph retain self-help
while opening.

The same five-worker inventory as the SQL engine, spawned at creation on
engine-owned threads, quiesced on dispose (engines are data machines; R10):
group-commit WAL flusher (signal-driven), paced page write-back, coordinated checkpointer
(so checkpoints carry in-flight writers),
version purge and index maintenance. The purge worker retries aborted undo and reclaims rows
below the minimum snapshot floor. It also runs the bounded B+Tree sweep under the apply gate
(#1195). The index worker visits leaves reported to the queue.
Cadence knobs live on `KeyValueDatabaseEngineOptions`.

The checkpointer and the purge worker follow the SQL engine's (#1254, #1226; Sql DESIGN.md,
"Engine-owned background workers"): a file set is checkpointed when its journal reaches
`CheckpointJournalSize` (its storage wakes the worker at once) or when `CheckpointInterval`
passed and its journal received records; the worker otherwise looks once a second. The purge
worker retries a deferred undo about 100 ms after the deferral and then at doubling delays up
to `MaintenanceInterval`, records a failure for its database with no backoff of its own (the
coordinator paces the retries, so one database's failing undo delays no other's), clears it once
a pass leaves that database no undo deferred, and keeps running. Both skip an offline database.

**A worker failure never ends a worker (#1268).** Every worker catches per database.
A failed checkpoint, page write-back or group flush of one database is reported
(`DatabaseEngineWorker.ReportFailure`, the worker's `Fault`), the pass goes on to the next
database, and later passes skip that database for `DatabaseEngineWorker.FailureBackoff` (one
second, PostgreSQL's error sleep, `src/backend/postmaster/checkpointer.c:286-346`,
`bgwriter.c:154-205`) while every other database keeps the worker's full pace (#1268 review); the
first pass that finishes that database's work clears its record; the engine reports `Faulted`
exactly while a worker holds a failure. A failure that took a database offline is not the
worker's: the engine lists the database in `OfflineDatabases`. The engine's pump runs a worker
again after the backoff if its loop ever ends early; since the engine derives from the root
`DatabaseEngine` (concrete-types plan, phase 4, #1260), whose pump this is, every worker it
runs is a `DatabaseEngineWorker`, whose loop lets nothing but cancellation escape, so a
registered worker whose pass throws is recorded and run again after the backoff instead. Before
#1268 one unexpected exception ended a worker for good. `KeyValueWorkerResilienceTests` covers a
checkpoint's and a write-back's page-write failures, a group flush's drain (#1252) or fsync
failure, a header slot write failure, a registered worker whose pass throws, a database whose
checkpoints keep failing (the other database keeps a pace a worker-wide backoff cannot reach: over
a shared six-second window more than twice the backoff's checkpoints, the floor that fails every
worker-wide backoff or stall of one backoff a pass, with the median second's share of the
no-fault checkpoints as a secondary signal; a smaller worker-wide slowdown can pass, and the
deterministic signal that would catch it is required follow-up work, the SQL engine's DESIGN.md,
"Engine-owned background workers"),
and a writer queued for a key lock when the database goes offline (by any of the three device
faults): it gets `CV06102` at once instead of waiting for the
reopen, because the coordinator ends every lock wait of an offline database
(`TransactionCoordinator.AbandonLockWaits`, wired to the data file set's offline hook), while
the writer that holds the lock keeps it, since an offline database undoes nothing.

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
the root `DESIGN.md`, "Why time, not a count"), the root worker base asks the engine to give
up on it, and `KeyValueDatabaseEngine.TakeDatabaseOfflineCore` takes the storage offline with the
`StorageOfflineCause` that names the worker (`CheckpointFailures` and its siblings). A second checkpoint in a row
that fails while the database's journal holds `JournalSizeLimit` bytes (an engine option, zero by
default, meaning four times `CheckpointJournalSize`, 1 GiB at its default) takes it offline with
`JournalSizeLimit`; one failure of a journal that reached the cap with no failure at all (#1283)
is retried like any other. Once offline, every operation is refused with
`CV06102`, its lock waits end, nothing more is written to it, and the engine lists it in
`OfflineDatabases` until `OpenDatabaseAsync` reopens it (a hosted engine's application reopens it
with backoff, owner decision 22). The engine takes it offline on a thread-pool thread, never the worker's,
so a give-up that waits for a hung fsync of that database holds back none of the others, and it
finds the database in its published snapshot, without its registry lock.
Once the database is offline, or whenever it closes, the engine ends every
worker's failure record of it, so the engine reports `Running` at once and a reopened database
starts a new streak; a
database already offline or closed is not counted. `KeyValueWorkerResilienceTests` pins it: a
checkpoint failure that persists takes only its database offline once it lasted the window across the minimum of
passes (on a clock the test
moves; the minimum of passes inside the window leaves it online), a journal past the cap does on its second
failed checkpoint in a row, one transient failure of a journal already past the cap does not,
and a transient failure under the window does not (the window starts again once a checkpoint
finishes). The suite's other engines set the minimum of passes and the journal cap out of
reach, since they keep a database failing on purpose.

GetDatabasesAsync combines open and stored names, removing duplicates and sorting in ordinal order
with case ignored. It calls OpenDatabaseAsync for each name, so every stored database goes through
recovery and reports its original spelling. It skips a name when the open throws
DatabaseNotFoundException. It also skips a database whose creation did not finish (`CV06106`): that
database holds no data, and one of them must not hide the others (#2277).
DatabaseEngine.FailedOpens names it, with the code and the time, until a declaration finishes it or
a drop removes it. Every other refusal ends the enumeration. Health uses the lock-free
OpenDatabases snapshot of open instances. Health never opens, reopens or waits for a database and
takes no engine lock. A stored database never attempted by this process is absent from health. A
failed stored open contributes an Unhealthy component from DatabaseEngine.FailedOpens. Successful
open/create/drop, absence or engine disposal clears that failure record (#1790). OpenDatabases
retains offline open instances and excludes closing ones.

**A database closed outside the engine is skipped, then forgotten** (owner decision 33 of
2026-10-06, #1289). A database its holder disposed (directly; `session.Database` is the same
instance) stays registered only until its close ends. The close then tells the engine
(`KeyValueDatabaseEngine.ForgetClosedDatabaseCore`), which stops tracking it, so a later
`OpenDatabaseAsync` opens it again
from its files as a new instance with every committed entry. In memory,
`InMemoryKeyValueStorageStrategy` retains the three streams in `DatabaseMemoryFiles`
until engine disposal. Reopening copies the closed streams and runs recovery over the copies.
While the close runs, `TryGetDatabase` omits the database. Both `OpenDatabaseAsync`
and `GetDatabasesAsync` wait for the close and reopen the database. A create of its name is refused
as existing, and a drop or the engine's disposal waits for the close, so nothing reuses the files
under it. The forget removes the instance under the lock of the registry, and only when the
registry still holds that same instance. A holder's close that stalls (a fsync that does not
answer) holds back the creates, opens and drops of this database and the engine's disposal, and no
other database (root `DESIGN.md`, "A stalled close holds back its own database").

For the window between the close and the forget the workers skip the database:
`KeyValueDatabase.IsClosed` reads the base's disposed flag, `KeyValueDatabaseEngine.IsOpen` is
false for it, and the version-purge worker skips it in its pass and in its trigger wait, as do
the flush and write-back workers. The checkpointer skips it through the model's `IsCheckpointDue`, which is false for a closed
database (the pass is the engines' shared one, and its `IsOpen` check covers only a checkpoint
that raced the close). A close that was not idle keeps the published redo point: when its
retry of a deferred undo still fails, the close keeps that writer in flight (#1226), so the closed
data set stays due for a checkpoint it refuses. Before the skips, the version-purge worker failed
on the closed database's disposed coordinator every pass (24 failed passes in half a second at
20 ms intervals); and when the checkpointer had a failure recorded for a database whose close was
not idle, every poll handed a lane the refused checkpoint, which kept the failure recorded.
Either way the engine reported `Faulted` for good and `Database.Hosting` reported it degraded
until the engine was recreated; the key-value server does not read the engine's state, so it
kept serving. The workers do what PostgreSQL's
background workers do with an object dropped under them: check that it still exists and skip it
quietly (autovacuum, `src/backend/postmaster/autovacuum.c:998-1000`, `:1859-1868`,
`:2510-2513`; the checkpointer's canceled fsync requests,
`src/backend/storage/sync/sync.c:400-411`, `:492-503`). A close here happens outside the
engine, which learns of it only when it ends, so until then the workers read the database's own
flag where PostgreSQL reads the cancellation.
`KeyValueWorkerResilienceTests.DisposeAsync_DatabaseClosedOutsideTheEngine_ShouldLeaveTheEngineRunningAndItsServerServing`
closes a database under 20 ms worker intervals and asserts that every pass succeeds, no worker
records a failure, the engine is `Running`, a server over the engine starts and serves a
handshake and a `PUT` to the other database, and the open returns a new instance holding the
closed database's 20 entries.
`OpenDatabaseAsync_DatabaseClosedOutsideTheEngine_ShouldReopenItWithItsEntries` closes it both
ways, in memory and on disk, with an entry of an uncommitted transaction: the reopened instance
is new, holds the committed entries and not the uncommitted one, takes writes, and a second
close and open keeps them.
`KeyValueWorkerResilienceTests.CheckpointWorker_FailingDatabaseClosedWithAWriterInFlight_ShouldEndItsFailureAndLeaveTheEngineRunning`
records a checkpoint failure for a database whose page writes fail, closes it with a rolled-back
transaction's undo deferred behind a bracket that holds every data page, and asserts that the
checkpointer's failure ends and the engine runs again (before the checkpointer's skip it stayed
`Faulted` for the test's 30 seconds).

## Storage operations (#1243, #1254, #1226)

**A failed fsync takes the database offline (#1243).** A failure to flush the journal or
data durably takes the storage offline. The `OnOffline` callback abandons lock waits.
The database accepts no further writes, following PostgreSQL's `PANIC` on a failed WAL fsync
(`issue_xlog_fsync`, `src/backend/access/transam/xlog.c:9877-9937`; the commit critical
section in `RecordTransactionCommit`, `src/backend/access/transam/xact.c:1470-1583`; and
`data_sync_retry` off, `src/backend/storage/file/fd.c:3966-3987`), without stopping the process.
The command whose commit flush failed gets `DatabaseTransactionCommitUnconfirmedException`, its
message leading with `CV06102` (owner decision 24); every later operation — a new session, a
typed or text command, `BeginTransactionAsync`, and the `CommitAsync` or `RollbackAsync` of a transaction open at the failure —
is refused with `DatabaseOfflineException`, code
`CV06102`, carrying the storage's `StorageOfflineException`. `KeyValueDatabaseServer` answers a
command on an existing session, and a handshake for the database, with `Unavailable` and the
coded message. The workers skip the database, and closing its sessions writes nothing. A
command whose storage bracket wrote a commit record before its flush failed is reported as
unconfirmed (`StorageOfflineException.CommitRecordWritten`). The engine stays
`Running`; `KeyValueDatabaseEngine.OfflineDatabases` names the database, and `Database.Hosting`
reports the application unhealthy while it is listed. A header slot write that fails takes the
database offline the same way (#1268): no header write may run again in that process, so no
checkpoint could recycle journal pieces, and a database that kept accepting commits would grow it
without bound; the refusal's message names "a write of the file header".
`KeyValueDatabaseEngine.OpenDatabaseAsync(name)` disposes the offline instance without writing
and reopens the database. Recovery keeps the unconfirmed commit if its record reached the
media and aborts every transaction still open. `KeyValueStorageOperationsTests` exercises
the worker passes and reopens with and without the unconfirmed record's bytes.

**Buffer pool and checkpoint options (#1254).** Each database has one pool.
`BufferPoolCapacity` defaults to 32 MiB in whole 8 KiB pages, with a 1 MiB minimum.
`CheckpointJournalSize` defaults to 256 MiB and `CheckpointInterval` to five minutes.
A zero size disables the ordinary size trigger. `PageWriteBackBatchSize` limits each
paced visit to 16 pages by default. These settings cover entries, statistics, catalog and
tree pages together. At a busy gate the holder appends BEGIN on release. The
database's lane completes WRITE and END while new writers run. During an
exclusive open the orphan sweep collects its own pending work between batches
because the database has no worker yet.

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
failed undo about 100 ms after the deferral, then at doubling delays up to `MaintenanceInterval`.
A retry that fails makes the engine report `Faulted`; the first pass with no failure and no undo
still deferred clears it. A full pass that fails keeps the database's failure until a later full
pass completes: the retries between full passes do not redo its work (owner decision 42 review;
Sql DESIGN.md, "Deferred undo is retried on its own backoff"). That later full pass is the
database's own retry, a `FailureBackoff` after the failure, not the next `MaintenanceInterval`
(owner decision 46), so a full pass that keeps failing gives up at about 101 s, like the other
workers.

## One storage per database

`KeyValueStorage` owns the database's data file, write-ahead journal and backup.
Every page shares one buffer pool, checkpoint and recovery boundary. The internal
`KeyValueStorageStrategy` supplies file-backed or in-memory streams.

### Names and files (#1392)

`DatabaseFileNames` maps all spellings of a name to one invariant lower-case directory
under `RootPath`. For example, creating `Sales` gives this file tree.

```
<RootPath>/
└── sales/
    ├── keyvalue.dat
    ├── keyvalue.log
    └── keyvalue.bak
```

Create, open, drop, declarations and existence checks use that same mapping.
`DatabaseFileNames.GetOpenedName` reports the spelling preserved in the storage header.
In memory, `DatabaseMemoryFiles` retains one stream triple under the storage name.
`KeyValueDatabaseNameTests` checks the exact directory and file names on disk.

### Page ownership

| Owner | Pages | Allocation |
|---|---|---|
| 0 | Data page 1, slot 0 only | Fixed statistics record with two zero stamps and two 64-bit totals |
| 1 | Data pages for key/value versions | Fixed implicit key space |
| `1UL << 63` | Data pages for the format marker and registrations | Reserved outside the signed storage sequence range |
| `ulong.MaxValue - 255` | Data pages for the [principals](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-stored-in-a-database) | Reserved in every engine |
| Positive signed sequence above 1 | Index pages | `ReserveTransactionSequence` at primary build |

### Bootstrap and publication

The following pipeline shows the steps before the database admits a session.
Synchronous and Grouped make each commit durable before the next step. None drains
writes without promising survival of a power loss.

```mermaid
flowchart TD
    Start["Empty page 1"] --> Header["Generation 1 header"]
    Header --> Tree["Statistics and primary tree in one durable apply"]
    Tree --> End["Logical commit"]
    End --> Marker["Entry-space marker commit"]
    Marker --> Registration["Primary registration commit"]
    Registration --> Checkpoint["Coordinated checkpoint"]
    Checkpoint --> Ready["Publish the database"]
```

Storage writes the empty page of owner 0 before the generation 1 header. The engine
makes the storage visible to the group flusher before the first durable apply. A statement
initializes statistics and creates the unique primary tree. Its durable apply and
logical commit precede two self-committing catalog writes, first the format marker
and then the registration. The coordinator checkpoints only after the tree, marker,
registration and statistics are present. A valid later header generation proves
completion. If one slot read fails, the failure reaches the caller unless the other
slot proves completion. Storage forces the checkpoint record and the pages
before publishing the new slot. A stop with only BEGIN leaves a creation prefix.
After the
checkpoint, the engine arms the size triggers and makes the database visible to
sessions and maintenance workers.

While the journal is empty, the
[shared restart rule](../../Assimalign.Cohesion.Database/docs/DESIGN.md#interrupted-create) applies:
an ordinary open or an undeclared create reports `CV06106`, and a declaration starts over with a new
storage id. Once the journal has bytes or the data file a third page, an ordinary open still
refuses, and a declaration revalidates the recovered generation-one image before continuing.
Resuming, like opening, relies on the file system enforcing file locks even where the
engine cannot prove they work, and only automatic deletion requires proof of exclusive access.
The first slot must still describe the initial two pages with zero sequence and LSN
floors. A checkpoint record requires the registration. A statistics record requires a commit,
the marker at least three commits and the registration at least four. A partially
written second slot also requires the registration. Page 1 may be empty before any
other page is allocated. Once statistics exist their totals must be zero. The only
other allocated pages allowed are index pages with a valid tree owner and catalog
pages. Entry pages rule out resumption.

Recovery frees unregistered trees before building a missing primary. It reuses a valid
registration, so retry cannot create a second live tree. For a completed header,
open refuses a missing registration or a page count beyond the physical data file with `CV06104`.

## Error model

Storage I/O failures, including denied access, raise `DatabaseException` with `CV06105`.
Corruption raises `DatabaseCorruptionException` with `CK06003`.
Aborted-transaction refusals keep their own structured diagnostic and the original coded cause.
The documented SQLSTATE mappings are 58030 for I/O and XX001 for corruption; no new carrier
member is introduced. These failures abort an explicit transaction, retain the coded cause,
and require rollback before further statements. In autocommit the next statement can run.
The wire returns ExecutionFailure and preserves the session. Offline/unconfirmed commit
classification retains its existing precedence and outcome.

This follows PostgreSQL's ERROR corruption report in src/backend/storage/buffer/bufmgr.c:8866-8868,
and its report/transaction-abort/session-loop path in src/backend/tcop/postgres.c:4612,4629.
The implementation uses static type checks and the existing transaction abort mechanism.

The [root corruption rules](../../Assimalign.Cohesion.Database/docs/DESIGN.md#storage-corruption-1160)
preserve the original cause and page context. A reclaimed slot reads as absent.

`DatabaseException` (area root) for misuse and model errors;
`DatabaseNotFoundException` for an open request whose storage does not exist;
`DatabaseParseException` for grammar violations (→ `ParseFailure` on the wire);
`DatabaseTransactionAbortedException`/`DatabaseTransactionDeadlockException`
(retryable) for MVCC conflicts — kernel exceptions are translated at the model
boundary, never leaked raw; `DatabaseTransactionCommitUnconfirmedException` (not
retryable) for a commit whose record was written but whose fsync failed, and
`DatabaseOfflineException` (`CV06102`, → `Unavailable` on the wire) for every operation
after it ("Storage operations").

An entry page the command cannot read fails the command. Storage reports
StorageCorruptionException (with the page id) for checksum or slot geometry damage,
StorageIOException for a cut-short page or a pool whose frames are all pinned, and
IOException for device failures. The engine translates corruption to DatabaseCorruptionException
(CK06003), and I/O to DatabaseException with CV06105. Every command resolves its key by a
primary-index seek, and the seek fetches the
entry record with `Storage.TryReadRecord` and the key space's owner id (#1342): an index
entry whose record was reclaimed beneath it (its slot deleted or reverted, its page freed
or reallocated) reads as absence, and anything else that stops the read fails the command.
That includes a record that passes its page checksum and does not decode: the read checked the
page's type and owner, so the record is a key-space entry record, and one that does not decode
is damaged, not reclaimed. It fails the command with `StorageCorruptionException` (carrying the
page id, with the slot and the defect in its message), as the Graph, Documents and Blob codecs
raise on a malformed record; before, the key read as missing. Get, Exists, Scan and the
resolution a Put or Delete starts with all fetch through the same read, so each fails this way
(#1362). `KeyValueRecordCodec.Decode` throws `DatabaseTypeException` for a record too short for its
stamps, a malformed or truncated key or value component, and bytes past the value; it has no
`false` result a caller could read as an absent key.
Storage now confirms the owned copy against every forward write and rollback restore using
the D1 frame seqlock (#1365, #1372). A malformed confirmed copy fails immediately, retaining
the original DatabaseTypeException and its page/slot context. The earlier same-byte comparison
and speculative extra reads are removed. A genuinely reclaimed slot is still absence at the
storage read, before decoding.
The latest-version check under the key lock makes the same split: a reclaimed version is the
retryable write-write conflict, and a page it cannot read, or a live slot whose record is too
short for its stamps (#1362), is the storage error. Unlike SQL's, the key-value short-record
branch is defensive only: a Put or Delete resolves its key under the key lock, through the read
above, immediately before the check, and that read already fails a record too short for its
stamps, so only damage landing between the two reads reaches it, and no test drives it. Until #1342
both caught `StorageException`: a corrupt entry page made its keys read as missing, and a
PUT over such a key resolved it as missing and then failed with a retryable conflict that no
retry could clear.

## Shared MVCC composition (#918 — area DESIGN §3.10)

`TransactionCoordinator` and `RecordSpaceVersionStore` now live in the existing
`Database.Transactions` child root. `KeyValueTransactionRecordSpace` supplies
entry reads, transactional updates/deletes, and the existing packed location
codec. `KeyValueRecordCodec` retains key/value payload encoding and delegates
stamp operations to `RecordVersionStamp`; the shared
[16-byte layout](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#record-stamp-prefix-the-16-byte-contract)
is the contract for subsequent models. The instance's thin
`TransactionSource` resolver (the index manager's delegate since #1258) retains the engine's `DatabaseException`
for a missing statement bracket; Indexing's `BTreeRecordVersionIndex` binds the
primary index to the shared undo ledger without a reverse dependency.

Open attaches the primary tree and analyzes the journal. If the aborted set is nonempty, it
scrubs all records and the attached tree purges the same writers. An earlier checkpoint could
discard evidence needed to classify those writers. If the set is empty, open reads no entry
record. A damaged data page then fails the reads of its entries with `CK06003`, not the open.

On an established database, the registration, root and statistics have already passed
validation. `CompleteRecovery` can checkpoint once both purges succeed. Open then enables
the size trigger and reclaims abandoned trees. A long sweep honors pending, size and
interval checkpoint requests between batches. During a declared bootstrap retry the
sweep must leave the initial header intact until the primary and both catalog records
are complete. In either case, journal admission, worker checkpoints and write-back
start only after the database is ready.

## Non-goals (current cut)

- **TTL/expiration** — entries have no expiration time. The etag identifies
  the writing transaction's sequence. Per-entry expiration is tracked by
  [#919](https://github.com/assimalign/cohesion/issues/919).
- Named key spaces (multiple ordered key spaces per database) — the catalog
  reserves the concept; the engine currently owns one implicit key space.
- `Serializable` isolation, secondary value indexes and index merges. Safe dead
  entries are pruned (#1195).

## Database scope conformance (A5)

Each session captures one database instance and its operation executor.
`KeyValueDatabase` validates that instance identity before entry
operations, including deferred scan enumeration. They take a `KeyValueDatabaseSession`,
so a session of another model cannot be passed at all. Typed requests carry no database
selector; key bytes are data even when they resemble qualified names. The text
grammar has no database selector or server administration verb. Database lifecycle
operations belong to the host-owned engine.

`KeyValueDatabaseScopeTests` mirrors the SQL/Blob guard: two databases contain
the same key with different values, attempts to pass a foreign session fail,
commands cannot select another database, and attempted server/database commands
leave the binding and engine inventory unchanged. The tests use public execution
behavior without reflection.

## AOT posture

No reflection, no runtime codegen: byte spans, the shared tuple codec, and
boxed scalars only at the result-row boundary (the Execution family's shape).

## Model-owned wire family (#1015)

KeyValuePair.Protocol owns the KeyValuePair request and tabular result codecs; the shared protocol
contains only mechanism. [Wire format](WIRE-PROTOCOL.md) specifies every message and
scalar component for independent clients. The server binds KeyValueProtocol.Family
once on accept and retains its existing model payloads. Result materialization belongs to
Database.KeyValuePair.Client. Transport listeners remain supplied through generic IDuplexConnectionListener.

Payload offsets are zero-based and exclude the shared five-byte frame header. `Execute` (64)
starts with a signed 32-bit big-endian statement byte length `S` at bytes 0–3, followed by
`S` UTF-8 statement bytes at byte 4 and a nonnegative signed 32-bit big-endian parameter
count at bytes `4 + S`–`7 + S`. Each parameter beginning at byte `Q` has a nonnegative
signed 32-bit big-endian name length `N` at bytes `Q`–`Q + 3`, `N` UTF-8 name bytes at
byte `Q + 4`, a nonnegative signed 32-bit big-endian encoded-value length `V` at bytes
`Q + 4 + N`–`Q + 7 + N`, and `V` self-describing scalar-component bytes at byte
`Q + 8 + N`. `ResultHeader` (65) starts with a nonnegative signed 32-bit big-endian column
count at bytes 0–3; each repeated column has the same four-byte name length and UTF-8 name,
followed immediately by one unsigned `DatabaseType` byte. `ResultRow` (66) concatenates one
self-describing scalar component per result field from byte 0 through the payload end, with
no count prefix. `ListFunctions` (68) and `Statistics` (69) have empty payloads. The command
grammar has no transaction verbs, so an explicit transaction exists only in process
(`KeyValueDatabaseSession.BeginTransactionAsync`); each wire command auto-commits.

`ResultComplete` (67) is the implemented family's one fixed-width payload. Its encoder emits
exactly eight bytes: bytes 0–7 (bits 0–63) are the signed 64-bit affected count in big-endian
order. Key-value query sets use `-1`; outcome sets preserve their affected count of `1` or
`0`. The packet view below shows that complete fixed-width payload.

```mermaid
packet-beta
0-63: "Affected count (i64, big-endian)"
```

## Phase 29 hosting composition

`AddKeyValueEngine(string name, Action<KeyValueDatabaseEngineBuilder>)`
replaces eager `AddKeyValueDatabase` and the sibling application `AddKeyValueServer`.
The verb registers a dependency-free factory and returns the application builder. The engine name
is its first argument (owner decision 52 of 2026-10-09): the verb reserves it through the root
seam's named `AddEngine(name, factory)`, so a duplicate fails at the call, and the builder created
for it reports it as `Name`. No options type carries the name (B3 of the engine extensibility
design).
Application Build executes its callback. The builder has the SQL builder's engine-level shape
(B3):

- `Options` is the engine's `KeyValueDatabaseEngineOptions`, values only, `FileSystemPath?
  RootPath` included. `Build` copies it before anything is created and checks the copy, so a
  change made after the build began never reaches the engine; the fourteen properties that
  mirrored the options on the builder are gone.
- `AddDatabase(name, configure)` declares a database the engine owns. The optional callback runs
  once, during the call, and declares the principals of the database on a
  `KeyValueDatabaseBuilder`. A callback that throws leaves the database undeclared. The build opens
  the database, or creates it when
  `OpenDatabaseAsync` throws the root's `DatabaseNotFoundException`, in declaration order, after
  the workers and servers are attached, and then stores its principals; a failure disposes the
  engine. A second declaration of the
  same name (ignoring case) is refused at the call, and the built engine refuses to drop a declared
  database with `DatabaseObjectLockedException` (owner decision 56 of 2026-10-09), through the
  wording the SQL engine uses (`DatabaseDeclarations`, compiled from the root's shared source).
  A name that breaks the area's one name rule (#1392: 1 to 128 ASCII letters, digits, `_`, `-`
  and `.`; no leading, trailing or doubled dot; no Windows device name before the first dot) is
  refused at the call too, before the engine exists, with the same verdict on every OS: `..`,
  `a/b` and `a:b` alike.
- The engine applies that name rule in its create, open and drop cores, after the root base's
  checks (`DatabaseFileNames`, shared with every model; the B3 review). A database's files live in
  a directory named for it under `RootPath`, so before the rule `CreateDatabaseAsync("../x")` wrote
  a file set beside the root.
- `PageWriteBackInterval` and `PageWriteBackBatchSize` must be positive, as on every other model
  since the B3 review: a zero interval spun the write-back worker's wait, and a zero batch failed
  every pass in the storage until the failure policy took the databases offline.
- `AddServer(Action<KeyValueDatabaseServerOptions>)` creates a `KeyValueDatabaseServer` over the
  engine from options the callback configures, and disposes the listener the options carry when
  the server cannot be created; `AddServer(Func<KeyValueDatabaseEngine, DatabaseServer> factory)`
  and `AddWorker(factory)` take any product.
- `Build()` bridges `BuildAsync(CancellationToken)` on the thread pool; the token is observed
  before the engine is created and before each declared database.

It constructs the engine before invoking nested `AddWorker` and `AddServer`
factories. No DI or configuration enters this model package. Direct
`KeyValueDatabaseEngine.Create(name, options)` stays available, keeps a copy of its options, and
its composition is complete when it returns: an engine created without its builder takes no
worker or server and declares no database. Every option refusal names the engine and the option
(`Key-value engine '{name}': CheckpointJournalSize must not be negative.`), so a host that builds
several engines says which one was misconfigured.

The engine's worker pumps are the root `DatabaseEngine`'s: every worker, built-in or
factory-supplied, is a `DatabaseEngineWorker`, which the engine pumps and quiesces
during disposal. `KeyValueDatabaseEngine.Servers` is read-only observation;
application Build flattens it for lifecycle, while the engine owns server disposal,
followed by worker quiescence and database closure. Cleanup attempts independent
children after a failure. Factory engines are application-owned; instance
registrations remain caller-owned. Database create/open/drop/lookup accept
`DatabaseName`.

**The sealed builder (concrete-types plan, D5, phase 4, #1260).**
`KeyValueDatabaseEngine.CreateBuilder(name)` returns the `public sealed`
`KeyValueDatabaseEngineBuilder`, which has an internal constructor, so the verb and
`CreateBuilder` are the only ways to get one. Its factories are typed over the
engine, `AddWorker(Func<KeyValueDatabaseEngine, DatabaseEngineWorker>)` and
`AddServer(Func<KeyValueDatabaseEngine, DatabaseServer>)`, so a server factory needs
no cast (`KeyValueDatabaseServer.Create(engine, options)`). This reverses the
phase-29 ruling that kept the factories on the root interfaces and had server
callbacks cast to the model engine once, to avoid ambiguous overloads: a sealed
builder has one factory overload of each, typed (B3 added `AddServer(Action<KeyValueDatabaseServerOptions>)`, which binds by delegate type, as the SQL builder's does). `Build()` returns the engine. The builder runs the shared `DatabaseEngineBuilderState`, which
hands the products to the engine's internal `Compose` method one factory at a time;
the engine attaches each through the root base, which refuses a product attached
twice, a server that fronts another engine, and a worker whose name another worker
of the engine has (ordinal, ignoring case), and then freezes the composition. The
state disposes what a failed build leaves unowned and then the engine.
`KeyValueEngineCompositionTests` pins every path. The storage strategy option is
internal on the builder as on the options (D9).

## Concrete types (concrete-types plan, phase 4, #1260)

The engine, database, session and transaction are sealed leaves of the root bases.

| Type | Base | Was |
|---|---|---|
| `KeyValueDatabaseEngine` | `DatabaseEngine` | a sealed `IDatabaseEngine` |
| `KeyValueDatabase` | `DatabaseInstance` | `IKeyValueDatabase` and the internal `KeyValueDatabaseInstance` |
| `KeyValueDatabaseSession` | `DatabaseExecutionSession<KeyValueRequest>` | an internal `IDatabaseSession` |
| `KeyValueDatabaseTransaction` | `DatabaseTransaction` | an internal `IDatabaseTransaction` |
| `KeyValueDatabaseServer` | `DatabaseServer` | a sealed `IDatabaseServer` |
| `KeyValueDatabaseServerSession` (internal) | `DatabaseServerSession` | an internal `IDatabaseServerSession` |
| `KeyValueDatabaseEngineBuilder` | none | `IKeyValueDatabaseEngineBuilder` and its internal implementation |
| `KeyValueStorageStrategy` (internal abstract) | none | `IKeyValueStorageStrategy` |

- **Typed surface without casts.** The engine re-exposes `CreateDatabaseAsync`,
  `OpenDatabaseAsync` and `GetDatabasesAsync` typed (`KeyValueDatabase`) with `new`
  members over the base's public members; a database re-exposes its `Engine` and
  `CreateSessionAsync` (`KeyValueDatabaseSession`); a session its `Database`,
  `CurrentTransaction` and both `BeginTransactionAsync` overloads
  (`KeyValueDatabaseTransaction`); the server its `Engine`. Each `new` member awaits
  or reads the base's public member and casts once, so the base's checks always run.
  `TryGetDatabase(DatabaseName, out KeyValueDatabase)` is a typed overload of the base's
  lookup, not a `new` member (the parameter types differ): it calls the base's public
  member and casts once, an `out var` or `out _` call on the engine binds it, and an
  explicitly typed `out DatabaseInstance` binds the base's. The typed operations
  (`GetAsync` and its siblings) take a `KeyValueDatabaseSession`.
- **What the bases own now.** The engine base owns the name, the model, the workers'
  pumps (the model no longer compiles `shared/DatabaseEngineWorkerPump.cs`), the state
  fold, composition and the disposal order (servers, the pumps and the workers, then
  the databases); the database base owns the disposed flag; the session base owns the
  session state, the session's transaction and the "already active" check; the
  transaction base owns the whole end state machine; the server base owns the
  lifecycle. The model supplies its vocabulary: `CV04101` and `CV06102`, the
  kernel calls and the translation of the kernel's exceptions. It keeps its
  per-command rule for ordinary errors (the owner's 2026-10-04 decision); storage corruption
  and I/O failures abort through the base's `AbortAsync` (#1364). Commands do
  not take the session's operation hold.
- **What changed for a caller** (#1260): BEGIN on an active session fails with
  "A transaction or operation is already active on this session." (was "A transaction
  is already active on this session."), and fails that way before the Serializable and
  offline refusals; BEGIN refuses a transaction the kernel ended under its caller
  (`CV04101`) before it checks the token, where a canceled token was reported first; a
  canceled token is refused by `CreateSessionAsync` and both execute seams before the
  offline (`CV06102`) and refusing-transaction (`CV04101`) refusals, which were
  reported first; a transaction whose session closed while its database was offline
  reports `Faulted` (was `Active`), and refuses everything either way; a closed session
  fails with "The session is closed." (was "Session is not open. Current state:
  Closed."); a rollback after a commit fails with "The
  transaction is Committed; a committed transaction cannot roll back." and a commit of
  an ended transaction with "The transaction is {state}." (both were "Cannot … in
  state …"); a commit while a command runs fails with "An operation of the transaction
  is still running; commit after it completes."; a command refused while the caller's
  commit or rollback runs or after it ended says "operation" where it said "command";
  the teardown cause a later commit names is "The session closed before the
  transaction ended."; a session that fails to close reports one `AggregateException`
  ("The session failed to close."), where the transaction's failure escaped
  unwrapped; and the engine's disposal aggregate is "One or more components of engine
  '{name}' failed to close." (was "Engine disposal encountered failures."). When two or
  more databases fail to close, the engine aggregate carries them inside one nested
  `AggregateException` ("One or more key-value databases failed to close."), where each
  was an inner exception of the engine's; one failure stays flat. The
  engine's guards check the name, then disposal, then the token (disposal used to
  come first, and `TryGetDatabase` did not check the name), `GetDatabasesAsync` checks
  disposal when it is called, and a blank engine name is refused by `Create` and
  `CreateBuilder` (`ArgumentException`, parameter `name`; it was the options'
  `EngineName` until B3). A worker's blank name is
  refused by its own constructor inside its factory ("A worker must have a diagnostic
  name." is gone), and the engine disposes every worker last attached first, factory
  workers before the built-in ones (it used to dispose the checkpointer first).

## Diagnostics

A refusal while loading the catalog, configuring the coordinator or attaching the
primary index leaves an opened storage unwritten. It emits neither `StorageOffline`
nor `ShutdownFlushSkipped`. A newly created storage must go offline even at this
stage because closing it online would checkpoint an unfinished database.

The constructor prepares the reason immediately before recovery or bootstrap. On
failure it takes the storage offline with cause `RecoveryInterrupted`. The reason
distinguishes an unfinished creation, including a resume, from a failure opening an
established database during recovery or the checks that follow. An existing storage
failure retains its own cause. If the first attempt to take storage offline fails
before the error is recorded, the engine uses the prepared reason to try again
before releasing the coordinator and storage. Once construction succeeds, a failure
configuring checkpoints or journal admission, or building the worker snapshots,
closes the completed database normally without publishing it. The engine builds both
snapshots before publishing either and can withdraw the provisional storage without
allocating another array.

The create core accepts the root's explicit `object? creationState` parameter (#1349 review).
This model's public create uses null/defaults; the root continues to own validation and
create telemetry, with no per-call options allocation or additional model event.

The model raises its own events through one internal event source, named for the assembly:
`Assimalign.Cohesion.Database.KeyValuePair`
(`src/Internal/EventSource/KeyValueDatabaseEventSource.cs`). It reports the wire server and its sessions. A command's outcome, the engine, its
databases and its workers are the root source's (`Assimalign.Cohesion.Database`); kernel
transactions, locks and storage are the Transactions and Storage sources'. The SQL, Graph and
Blob servers write events 1-9 with the same ids, names and payloads from their own sources
(plan, D2), so one provider list and one log query cover the four servers.
The conventions every Database source shares (the failure rule, the ending rule, peer hang-ups,
bounded peer-sent names) are in the area's
[`DESIGN.md`](../../../../docs/resources/Database/DESIGN.md#diagnostics-one-event-source-per-assembly).

| Id | Event | Level | Keyword | Payload |
| --- | --- | --- | --- | --- |
| 12 | TerminalDrainTimedOut | Warning | — | sessionId, drainTimeoutMilliseconds, suppressedCount |
| 13 | `IndexBuildBegan` | Informational | — | `database`, `objectId` |
| 14 | `IndexBuildEnded` | Informational | — | `database`, `objectId`, `succeeded` |
| 15 | `PagesReclaimed` | Informational | — | `database`, `objectId`, `pages` |
| 1 | `SessionAccepted` | Verbose | `Sessions` | `engineName`, `sessionId`, `activeSessions` (this one included, as the accept loop counted them) |
| 2 | `SessionRejected` | Warning | — | `engineName`, `reason` (`SessionLimit`), `activeSessions`, `maxSessions`, `suppressedCount` (int) |
| 3 | `HandshakeRefused` | Warning | — | `sessionId`, `database` and `principal` (as the startup named them, cut to 256 characters; empty before it was read), `code` (the `ProtocolErrorCode` name), `detail` (the server's reason with what the error frame leaves out, which is file details, what was wrong with a password, or the issuer, the subject and the number of groups of a caller without a principal; cut to 1024 characters), `suppressedCount` (int) |
| 4 | `HandshakeTimedOut` | Warning | — | `sessionId`, `timeoutMilliseconds` (the timeout lapsed anywhere in the handshake: at a read, or while a frame was written, the authenticator ran or the session was created), `suppressedCount` (int) |
| 5 | `SessionClosed` | Verbose | `Sessions` | `sessionId`, `reason`, `durationMilliseconds` (zero for a session accepted while the event was off) |
| 6 | `SessionProtocolViolation` | Warning | — | `sessionId`, `exceptionMessage` (cut to 1024 characters), `suppressedCount` (int) |
| 7 | `SessionFaulted` | Error | — | `sessionId`, `exceptionType` (full name), `exceptionMessage` |
| 8 | `SessionCleanupFailed` | Warning | — | `sessionId`, `exceptionType`, `exceptionMessage` |
| 9 | `SessionsAborted` | Warning | — | `engineName`, `sessions`, `drainTimeoutMilliseconds` |
| 10 | `StatementParseFailed` | Error | — | `sessionId`, `database`, `code`, `exceptionType`, `suppressedCount` (int) |
| 11 | `TransactionCleanupFailed` | Warning | — | `transactionId`, `exceptionType`, `exceptionMessage` (bounded to 1024 characters) |

The source reports `SessionRejected` (2), `HandshakeRefused` (3), `HandshakeTimedOut` (4),
`SessionProtocolViolation` (6) and `StatementParseFailed` (10)
at most once per second per event, with the suppressed count on the next report.
Each event has its own `DatabaseEventThrottle` across all sessions. The final
`suppressedCount` field saturates at `int.MaxValue`. The totals count every occurrence,
including suppressed reports and failures while nobody listens.

Event 10 reports a wire command that failed to parse before the typed execution member ran.
It writes only the exception type and code, never command text or the parse message.
A parse failure returns `ParseFailure` and leaves the connection ready. Offline and
transaction refusals happen before parsing and produce no parse-failure event or root
statement event.

`SessionClosed`'s `reason` is `PeerClosed`, `Terminated`, `IdleTimeout`, `Shutdown` (the
graceful drain closed it at a frame boundary), `HandshakeTimedOut`, `HandshakeRefused`,
`ProtocolViolation`, `Cancelled` (the server stopped or aborted the session mid-frame),
`ConnectionAborted`, `TransportFailed`, `DatabaseClosed` (the session's database was closed or
dropped beside it), `Faulted`, or `Unknown` (an out-of-memory failure, which the pump does not
catch). The handshake refuses with `ProtocolViolation` a first frame that is
not Startup, an answer that is not AuthenticateResponse and a malformed login message, with
`UnsupportedVersion`,
`DatabaseNotFound` and `AuthenticationFailed`, with `Unavailable` a database that cannot open, is
still being opened or is offline (#1243), and with `NotAuthorized` a caller that no principal of the
database stands for. `SessionFaulted` is the catch-all that used to leave only an
internal-error frame; the handshake timeout and the session-close failure were silent before.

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

**Counters.** `current-server-sessions` rises on registration and falls on removal.
`total-server-sessions` counts accepted sessions. Events 2, 3, 4 and 6 increment
`total-rejected-sessions`, `total-refused-handshakes`, `total-handshake-timeouts` and
`total-protocol-violations`, respectively. The source also publishes
`total-statement-parse-failures` and `total-terminal-drain-timeouts`.

Every write sits behind `IsEnabled(level, keywords)`, and a session reads its start timestamp
only while `SessionClosed` is on. No payload carries command text, keys, values or
authentication evidence; principal names are kept as identifiers. A string a peer sent can reach
a payload before authentication, and a frame may hold 16 MB, so the handshake's `database` and
`principal` are cut to 256 characters and a `detail` or violation message to 1024, marked with
`...` (event-source.md rule 11). `KeyValueDatabaseEventSourceTests` checks the name, the strict
manifest, the gauge's return, the counters, that no write allocates while nobody listens, and
events 1-7 and 9 once each with their payloads over real sessions on the in-memory driver: every
handshake refusal code, a timeout at a read and inside the authenticator, and the bound on an
oversized startup; a peer that resets its TCP connection while its session idles and while the
server writes (a transport reason, never `SessionFaulted`; the write case, reset once the peer's
unread pongs stop growing, accepts only `TransportFailed` or `ConnectionAborted`, so it fails if the
reset stops reaching a send); and a connection whose disposal throws
(`SessionClosed` once, the gauge restored). `SessionCleanupFailed` is covered only by the
allocation check: no test double makes the session's own close fail yet.

## Connection contracts

The server accepts `IDuplexConnection` values through `IDuplexConnectionListener`:
framed database traffic requires the byte-pipe contract. The transport listener's live
`Connections` collection is observational; the server owns every connection it accepts,
performs its I/O, and drains, aborts or disposes it during shutdown. Disposing the listener
alone does not close accepted connections. `ConnectionClosed` signals local close, abort,
peer close and, at the latest, completion of connection disposal.

ProtocolPayload string decoding uses strict UTF-8. The shared startup/error reader refuses invalid
sequences with ProtocolException; the server reports fatal ProtocolViolation and closes the session.
Model statement, parameter-name and result-header strings use that same shared strict reader.

## Shared startup negotiation (#1105)

The endpoint uses protocol 4.0. Startup and handshake Ready each carry a mandatory
counted capability list. The agreed list is empty. An incompatible
version receives UnsupportedVersion before authentication.
A coded command error arrives as Diagnostics followed by Error. The client exposes
the model code through KeyValueClientException.Diagnostics and the protocol category
through KeyValueClientException.Code. ListFunctions (68) and Statistics (69) are
available on every connection.

## Interrupted drop and missing sidecars (#1158)

An ordinary open never restarts or finishes creation. An unfinished creation
reports `CV06106`. Other leftovers without a primary report `CK06004`. Missing
sidecars beside potentially durable data, unexpected records in a bootstrap image
or a verified header in a file cut short require preservation (`CV06104`).
Restore a complete backup when data may be lost. For a known interrupted drop,
finish dropping the undeclared database before creating it again.

See [file ownership](../../Assimalign.Cohesion.Database/docs/DESIGN.md#file-ownership)
for open conflicts, unrelated entries and the behavior when exclusive locks are unavailable.


After startup version negotiation, a disposed engine or engine-wide failure gets
`Unavailable` first. The server then checks the shared `DatabaseFileNames` rule before
authentication. An invalid name gets `DatabaseNotFound` with the same reason as
`AddDatabase` and the SDK.

As with PostgreSQL's refusal of a missing database directory
(`src/backend/utils/init/postinit.c:1198-1212`), open reports the missing durable identity
instead of creating it.


## Catalog component

`KeyValueCatalog` and `KeyValueCatalogSnapshot` live in `src/Internal/Catalog/`.
The [model component boundaries](DESIGN.md#model-component-boundaries) govern their dependencies.

### Catalog: KeyValuePair catalog design

#### Catalog: Design intent

The catalog stores the primary index's physical registration and the entry-space
format version. Live entry totals belong to the data file's transaction boundary.
Key uniqueness is enforced by the primary tree. The catalog needs no schema,
table or column descriptions.

#### Catalog: Primary-tree identity (#1808)

The catalog persists the primary tree's physical owner in its registration. Key-space
introspection reports logical id 1. Before admitting sessions the database validates
the registered root and enumerates index owners from Storage. An index owner outside
the tree allocation range signals corruption. Reclamation skips the registered owner
and frees unregistered trees in durable batches of up to 64 pages. A crash repeats
discovery. Build events 13 and 14 identify the physical tree and event 15 counts
reclaimed pages.

#### Catalog: Record encoding

`KeyValueStorage.WriteCatalogRecord` owns every catalog mutation. It prepends the
16-byte version header with writer and deleter both zero to the tuple payload.
The payload limit is 8,076 bytes, `SlottedPage.MaxRecordSize` minus that 16-byte header.
Kind 1 stores registrations and kind 2 stores the format marker. Each raw bracket
commits independently and never adopts a logical sequence. Recovery sees neither
a writer to undo nor a tombstone to prune, even when it scrubs other owners on the
same pass. The adapter checks the owner before updating a saved location. If the
record no longer fits, it physically deletes and reinserts it in the same bracket.

`KeyValueCatalog.Load` reads only the reserved owner. It checks and strips the zero
prefix before decoding. A missing or nonzero stamp, duplicate or unknown kind, or
trailing bytes signal corruption. Presence of the marker is tracked separately
from its value, so a registered primary always requires an explicit marker.

#### Catalog: Query-time introspection captures (C2)

The engine's `KEYSPACES` command describes the single implicit key space from
this catalog. `KeyValueCatalog.CaptureSnapshot()` returns a
`KeyValueCatalogSnapshot` containing the entry-format marker and index
registrations copied together under the existing metadata lock. The engine alone
projects those values into client rows; the catalog stores no virtual objects or
materialized discovery records. An existing capture is unaffected by later
metadata publications. The internal sealed snapshot exposes a read-only
registration collection and owns no storage.

#### Catalog: One sealed type (concrete-types plan, phase 4, #1260)

`KeyValueCatalog` is an internal sealed class. Its `Open` factory
loads the catalog for one database. `CaptureSnapshot` returns that database's
metadata. The engine omits physical index page ids and exposes `KEYSPACES`
as read-only. Its two mutation verbs reject the `KEYSPACES`
target with `DatabaseParseException` and the stable message
`The KEYSPACES catalog surface is read-only.` Catalog mutation APIs continue to
serve internal persistence; they are not command operations. The model has no
schema ownership or named key-space records, so introspection invents neither.

#### Catalog: Error model

Malformed catalog records raise `KeyValueCatalogException` with `CV06105` and a
storage corruption cause identifying the page and slot. An attempt to register
an owner outside the tree allocator's range throws `ArgumentException` before
the write. An appended commit whose confirmation failed is unconfirmed
(`CV06102`). Reopen resolves it from the journal.

#### Catalog: Non-goals

- Key-space registries (multiple named key spaces per database) — deferred; the
  engine currently owns one implicit key space (object id 1).
- TTL/expiration metadata — deferred with the model feature.
- Constraint descriptions — key uniqueness is enforced physically by the unique
  primary index; there is nothing to describe.

#### Catalog: AOT posture

Tuple-codec encode/decode only; no reflection, no serialization frameworks.


## Storage component

The engine keeps storage internal in `src/Internal/Storage/`. The
[model component boundaries](DESIGN.md#model-component-boundaries) govern its dependencies.

### Storage: KeyValuePair storage design

#### Storage: Design intent

`KeyValueStorage` binds `StorageModel.KeyValue` to the shared kernel. It uses
the kernel's slotted pages, owner chains, journal and recovery. The engine
uses `InsertEntry`, `ReadEntry`, `UpdateEntry` and `DeleteEntry` to work with
the kernel's protected record operations.

- **Record boundaries.** The executor and version store own entry encoding.
  Storage checks the reserved catalog owner on entry insert, update and delete.
  Only the catalog adapter writes that chain. Statistics use the owner-zero insert
  overload. Key-space inserts always specify the entry owner.

#### Storage: Lifecycle

The strategy opens storage with `checkpointOnOpen: false`. A scrub batch can commit
while the primary still contains an unproven writer's entries. On a recovery failure
the database takes storage offline before disposal. Cleanup preserves the original
exception and cannot checkpoint away journal evidence needed to finish either purge.

On close the coordinator first aborts active logical transactions. After successful
coordinator disposal, an online database disposes storage. It has no registration to
save (#2277). A failed undo leaves its writer in flight,
preventing a truncating close checkpoint. Offline disposal writes nothing.

The coordinator uses `WriteAheadJournal` to share the storage's journal.
The storage owns the journal and disposes it. Paging, buffer management
and journal implementation belong to the shared kernel.

#### Storage: AOT posture

No reflection, no codegen — inherited span-based record operations only.

## Checkpoint progress observations (#1284)

The shared checkpointer records the closed flag and storage due flags used by this model's
predicate before deciding whether to attempt work. The linked pace helper asserts due attempts,
worker completions and bounded recorded trigger and lane waits. Progress requires END
even for a BEGIN run by a statement. The observation remains internal and opt-in; see the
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

## Shared B-tree pruning (#1195, #1239)

The full version purge pass sweeps up to 64 leaves through the current manager under the
apply gate. The index maintenance worker processes leaves reported by deletes, undo, recovery
and visits to neighboring leaves. Each run takes the gate at most 16 times for up to 16 leaves
each. A failure costs space and leaves the database online.

Both paths use the coordinator's safe `PruneBound`. An entry with a deleter at or above that
bound stays visible to snapshots that need it. A visit unlinks an empty leaf and returns its
page and any empty ancestors in one storage bracket. The root and the last leaf stay.
A unique insert prunes its key's history. A full leaf can reclaim safe entries to make room.
The [Indexing design](../../Assimalign.Cohesion.Database.Indexing/docs/DESIGN.md) describes
the queue, the sweep and the cursor fences.

## Confirmed record decoding (D1, #1372)

Entry decoding uses a storage-confirmed copy, preserving the original
DatabaseTypeException as its location-bearing corruption cause. Catalog Load reports both
invalid record kinds and key-reader failures with the physical page and slot, preserving
KeyValueCatalogException. Iterator I/O stays outside the decoding catch.

Invalid UTF-8 in a stored index registration name follows this path. The catalog
reports `CV06105`, with the page and slot on `CK06003` and the original `CK02016`
as its cause. User keys and values are binary and accept arbitrary bytes.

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

## KeyValuePair diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.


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

The file-system refusal for an existing database uses the generated `FileStorageAlreadyExists` resource and current-culture formatting. It preserves the previous text, exception type and diagnostics. Assembly-local Engine resource bindings live under `src/Internal/` while retaining the shared module's marked namespace exception. Private field and constant names change without changing their values or storage behavior.

## Direct catalog diagnostic carriers

`KeyValueCatalogException` retains its existing `DatabaseException` ancestry and inherited non-null
`Diagnostics` collection. Catalog producers attach `CV06105` for malformed catalog data.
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

Without a data file, an explicit create reports CV06106 for an empty directory or
only empty sidecars and CK06004 for journal or backup bytes or foreign entries.
A direct storage open reports CK06005 if the data file is absent. In-memory and file-backed
strategies share the same condition identities.

## Engine failure diagnostics

The engine attaches an Error diagnostic to each of the following failures. The code lives
in `Diagnostics`. These failures have no statement span, so `Start` and `End` are absent.
Argument, disposal and cancellation exceptions retain their identity. Transaction disposal
retains the original abort cause.

| Code | Failure |
| --- | --- |
| `CV06102` | Storage went offline during open or while the database was in use |
| `CV06105` | Storage or index failure, including access denial and storage going offline during creation, or malformed catalog data |
| `CV06107` | Unsupported entry-space format; opening refuses it with the existing recreate/restore remedy |
| `CV07001` | Session belongs to a different database |
| `CV05001` | A completed put returned no outcome row |
| `CV05002` | No executor exists for the request type |
| `CK04001` | Unsupported transaction isolation |
| `CK04003` | The transaction has no active applying statement bracket |
| `CK02001` | Result field does not support the requested byte accessor |
| `CK02002` | Required result field is NULL |

The normal successful paths add no diagnostic allocation, counter or process-wide atomic.
There is no storage-format or protocol-version change and no new SQLSTATE mapping.
The existing wire formatter prefers an engine diagnostic over the `CV04019` fallback and
emits its prefix once. The entry-space format remains unchanged; the refusal only gains its
own structured identity.
Handshake refusal descriptions resolve through resources with their existing text and numeric
protocol error categories. Authentication/version negotiation and refusal control flow are unchanged.

## Debugger inspection (#1470)

Key-value debugger views expose fixed operation kinds, stored request/result metadata and reviewed identities. Existing public memory values are returned without reading or copying their contents; private buffers, parameters, synchronized current-transaction getters and engine/session snapshots are omitted. Internal helpers with no safe public or protected data have empty views.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

## Engine-registered scalar functions

The builder owns a `KeyValueFunctionCollection`; build admission freezes mutation, validates
options and cancellation, then copies registrations to `KeyValueFunctionCatalog` before
creating storage or worker pumps. Direct `KeyValueDatabaseEngine.Create` has an empty catalog.
The immutable catalog retains the same function instances for every engine database/session;
a function must be stateless or thread-safe. Fixed signatures are primitive `DatabaseType`
sequences; names use the shared, generated, ordinal-ignore-case `KeyValueFunctionName`.
The exact primitive resolution/NULL policy and additive CALL grammar are specified in
[COMMANDS.md](COMMANDS.md). There is no implicit numeric conversion or persisted metadata.

`KeyValueFunction` is an abstract NVI extension seam: immutable metadata and nonvirtual
`Invoke(scoped in KeyValueArguments)` own validation, strict NULL handling, cancellation,
callback-fault coding and declared-result validation; `InvokeCore` supplies only the body.
`Create` wraps statically compiled delegates of arity 0–4 without reflection or dynamic code;
manual subclasses support arbitrary fixed arity. `KeyValueArguments` and context are readonly
ref structs. The context exposes database identity and cancellation only. Callbacks remain
trusted application code with potentially external effects; the engine cannot sandbox or
roll those effects back. Strict calls with a NULL argument skip the body; every other valid
CALL enters it once. There is no optimizer folding or repeated evaluation.

The strict-function dispatch principle follows PostgreSQL's
`C:/Source/repos/postgres/postgres/src/backend/executor/execExprInterp.c:944–1027`:
strict NULL input skips callback evaluation. No code was copied. KV deliberately uses exact
native primitive signatures. The command verbs are reserved as function names.
No built-in scalar functions or aggregate framework is invented for this model.

Requests snapshot argument lists and binary bytes. Manual access exposes binary as read-only
memory; a typed `byte[]` delegate argument is copied, and binary return values are copied
before materialization. A result has one nullable `value` column with the declared primitive
type, one row and affected count -1. All existing CRUD paths retain their executors and
transaction behavior. `Invoke` follows SQL IsFunctionFailure: DatabaseException, out-of-memory, insufficient stack
and actual statement cancellation keep their identity; all other callback failures, including
I/O, storage and timeout, retain their inner cause under CV05003. Function resolution, result
and callback codes are retained before storage classification, even with an I/O inner cause.
Only actual engine storage failures receive storage classification and transaction abort.
CV01018–21 own resolution and CV02016 owns declared-result violations; codes and grammar
are listed in COMMANDS. No public interface, project reference, event, format or wire version
changes. Generated names use the existing value-type generator and trimming-safe codecs;
client code continues to reference only the shared Protocol contract, never the engine.

Binary argument snapshots are deduplicated per request by original backing-buffer and range
identity, including repeated CALL references to one decoded parameter. Each unique input range
is copied once, and argument slots share that detached snapshot; equal bytes in independent
buffers and distinct slices remain separate. Thus owned payload bytes follow unique supplied
ranges plus the argument slots, rather than multiplying a payload by its alias count. Typed
`byte[]` delegate access still returns a defensive copy, and binary results remain detached.
No arity limit, message limit, public API, disk format or wire version is added by this ownership rule.

CALL holds its session through completion, excluding other commands and BEGIN during callback
execution. Ordinary data commands retain their existing admission behavior.
A callback capturing that session cannot run a nested PUT: CK07003 precedes nested execution,
so a failed CALL contributes no writes to a later COMMIT. Callbacks must not reenter an engine
on another session either: a nested command can wait indefinitely for a held lock, without a
lock-wait timeout or detected wait-for cycle. Typed delegates do not receive the statement token;
a derived implementation can observe its borrowed context.

Interleaved same-process Release comparisons preserve GET/EXISTS allocations. CALL admission
uses session state so ordinary reads avoid taking a session operation hold.

Every open checks registration shape and root ownership before attaching the primary
or reclaiming any orphan. A mismatch reports `PrimaryIndexRegistrationInvalid`
without changing files. `Storage.GetIndexOwners` avoids a second allocated-page
scan. Cleanup checks cancellation between batches and reports corruption if a batch
cannot free any of the remaining pages. On an established database,
`KeyValueDatabaseEventSourceTests` holds the checkpoint worker and verifies that the
sweep itself services elapsed intervals and pending requests. Reopening the image
from each commit twice must preserve the registered tree and free all orphan pages.
For a file with at least 1 GiB of valid allocated pages under an unrelated owner, the minimum of three Release opens on the same ARM64 host was 4.778 s at d33f62363 and 2.672 s with bounded owner-directory discovery. This measures removal of the second page scan, rather than a document/node/value workload.

IndexBuildBegan and IndexBuildEnded report build lifetimes without EventSource Start/Stop activity semantics. Every begun build emits one end event on success, failure or abandonment; end includes succeeded. PagesReclaimed reports only nonempty committed batches.

Constructor orphan cleanup observes cancellation only after an unknown owner supplies
reclamation work. A fresh create finishes bootstrap after initializing the storage.
Cleanup preserves an original constructor failure if disposal also fails.

## Service registration verb (2026-11-23)

`builder.Services.AddKeyValueEngine(string name, Action<KeyValueDatabaseEngineBuilder> configure)` is the same registration as
`builder.AddKeyValueEngine(name, configure)`, projected onto `IServiceProviderBuilder` as a component
integration (`src/Properties/ComponentIntegrations.cs`, `component-integration.md`), the way Web
feature packages register on `builder.Services`. The package takes no DI reference: it compiles
Core's `ComponentIntegration` shared-source module, and the generator emits the verb in every
compilation that references this package and `Assimalign.Cohesion.DependencyInjection`.

- **Static-factory template.** The engine name is a required argument, so the declaration uses the
  `Factory` template over the hidden `KeyValueComponents.CreateEngineRegistration(name, configure)`
  (`src/ComponentModel/`), the shape owner decision 39 of 2026-10-10 keeps for a required value. It
  returns a `DatabaseEngineRegistration` (area root), which the verb registers as a singleton
  instance. Creating it does no I/O; the engine is built once, during application Build.
- **One factory body.** The `extension(IDatabaseApplicationBuilder)` verb creates the same
  registration and hands its name and `CreateEngine` to the root seam's `AddEngine(name, factory)`,
  so both spellings build, abort and dispose the engine identically.
- **Name check.** The builder verb refuses a duplicate name when it is called. The services verb
  cannot read the container, so `Database.Hosting` refuses its duplicate when Build begins, still
  before any engine factory runs (owner decision 52 of 2026-10-09).
