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
one holding only interrupted file sets is also recognized: those five sets' .dat/.log/.bak files,
catalog.dat/catalog.log/catalog.bak and sql.create. The default .cohesion-temp directory is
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

The existing KeyValue event source reports each successful tightening exactly once:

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
a test. Transactions DESIGN records the lock order, events and exact counters. No format change.

Both catalog mutators refuse a pause immediately while retaining _sync, preserving their
validated metadata. The checkpointer performs no catalog metadata read or registration re-export. Bootstrap durably
persists the sole primary registration before database publication; BTreeIndex root IDs stay
fixed through splits (Indexing/src/BTreeIndex.cs:132 and BTreeIndexManager.cs:27). The existing
disposal-time registration backstop remains.

## Refused opens preserve every file (#1744)

The catalog preflight checks the entry-space marker before opening even a read-only data view,
then validates every primary-index registration against its recovered root. When preflight is
needed, both sets pass their storage header and journal-frame gates before either opens for writing.
A refusal preserves data, journals, backups, catalog files and sidecars byte for byte, including
committed and uncommitted crash records. Acceptance discards the probe, opens the original files
and runs the existing physical and logical recovery. A torn current-format page is rebuilt from
its journal before the gate reads it. No format version or diagnostic identity changes.
The journal-only pre-scan stops at the first full image of an existing page above zero and delegates to the recovered probe; only the no-image path runs full analysis. When that analysis finds no applicable page records (in both sets), the engine skips the full recovered
probe. The writable open defers checkpointing, physical recovery has no writes, and all format
gates precede logical scrub/checkpoint. Otherwise the recovered probe remains read-only, is
asserted read-only at the strategy boundary, and is disposed before writable handles open.
The probe reports no Storage lifecycle events, page-read counts or gauge changes. A corrupt page still emits PageChecksumFailed (Error): the probe refuses the open, so no writable replay can double-count that corruption. Its frame codec and analysis come from Storage's JournalFormat shared-source module. The Storage DESIGN records the
source-shared journal analysis, common replay rules, retained-byte bound and gate inventory.

## Checkpoint bracket attribution (#1283, EN-C1)

Catalog writes now enter their file set's TransactionCheckpointInterlock, shared with the catalog
checkpointer. The catalog monitor precedes that independent gate and storage/page latches;
checkpoint bodies never acquire the data apply gate. Deferred catalog checkpoints run at the
writer's lease disposal under the catalog monitor, so readers wait for its flush and fsync.
Releases pull the size-only due predicate too, so the catalog services the existing deferral
before the next admission without waiting for the checkpoint worker's first attempt. Statements retain
the data coordinator's interlock. The four-writer load asserts the exact journal high-water mark
and complete deferral attribution, with rates used only as diagnostics. Forced append barriers
cover both the format-record and index-registration writes: each attributes KeyValuePairCatalog,
services the request on scope exit, and leaves the independent data checkpoint available.

## Named savepoint integration (#1726, XT-4)

The explicit transaction binds its kernel coordinator/context to the root base, so incomplete
partial undo also fences typed reads and commit. This model gains no text grammar.
Existing streamed-write control refusals and statement failure rules are unchanged.

Incomplete undo is different: CK04009 fences every statement except ROLLBACK TO the same or an
outer retained scope and whole ROLLBACK; reads cannot observe partially undone own work. The
root reports Faulted while the kernel remains Active and retryable. Pre-canceled controls change
no scope; admitted undo ignores later cancellation. Root ends/disposal drain it. No disk or wire
format changes are needed (storage 4); rollback-on-pool-return discards every named scope.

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
the same shared reverse ledger, leaving pre-marker mappings and CAS stamps intact. Key-space
catalog DDL retains its existing independent transaction posture; no syntax is added here.

Markers remain memory-only. Storage stays at format 4; no model record, catalog, index or wire
format changes. Named controls and language/session admission are provided by XT-4. The engine tests
exercise real writes before/after a marker, undo, write-again and copied live crash images with
and without the root commit. The reader probe requires both pinned Snapshot and fresh READ COMMITTED
reads to start and finish inside physical undo after page latches are released.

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
and owed full purge passes on the pump. They allocate nothing and dispatch no lane. SQL/Key-Value
index stubs dispatch only through their internal test hook until a real maintenance body exists.
A detached write-back completion wakes collection without advancing other databases' interval;
the next regular write-back deadline remains absolute, including a stuck-detection timeout.
Work deferred by capacity remains owed and can use reclaimed slots on these early wakes. Runner parking and result publication
share one critical section. Provisional and published SQL/Key-Value data file sets keep the same
lane identity; a published database waits for an outstanding provisional catalog flush before
flushing that catalog itself. The provisional collection path also rechecks later registrations.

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
SQL/Key-Value index compaction remains a stub: the test hook performs counted page write-back
on its lane and pairs the result with collection. Grouped-commit resilience uses worker flush
and self-help events; hung-checkpoint progress uses a 30-second hang guard instead of a short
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

## Wrapped child failures and abort evidence (#1364)

Otherwise unclassified `StorageException` subclasses and ordinary I/O, including wrapped
and aggregate causes, use `CV06105`. Offline and format refusals retain their specific codes.
Attached-index damage leads with `CK06003` and retains `CK06102` and `CV06105`;
other index failures use `CV06105`. Begin, command, commit and rollback share classification.
Create and open also code child failures before publication. Known format refusals retain their
authored messages, source diagnostics and inner causes. A failed command aborts an explicit
transaction after releasing admission. If that abort also fails, the exact coded exception
remains primary, including its corruption type; the model EventSource records the cleanup
failure as `TransactionCleanupFailed`. Transaction refusals retain their own code. Real
device-read regressions cover slot, journal and storage-transaction failures through both
wrapper shapes. A failed deferred-undo notification proves an abort cannot replace the read
diagnosis or its exception type.


## Wire contract ownership

`Assimalign.Cohesion.Database.KeyValuePair.Protocol` owns this model's wire messages, codecs, family singleton and transferred value shapes (6 public top-level types). Both engine and remote client reference that one assembly. Its public namespace and RootNamespace equal its project name. Engine requests, planning, catalog, storage and server lifecycle stay in `Assimalign.Cohesion.Database.KeyValuePair`. This extraction preserves wire bytes and validation; moved public types intentionally change namespace and assembly identity with no forwarders.


## Model component boundaries

Catalog, Storage and the empty Security satellite projects are consolidated into Assimalign.Cohesion.Database.KeyValuePair. Public Catalog and Storage types keep their existing namespaces and live under src/Catalog and src/Storage; their assembly identity is now Assimalign.Cohesion.Database.KeyValuePair. Internal component types live under src/Internal/Catalog and src/Internal/Storage and declare Assimalign.Cohesion.Database.KeyValuePair.Internal.

Engine-owned storage strategies, row/entry codecs and catalog-aware persistence glue live in src/Internal/Engine/Storage; the architecture test enforces strategy placement there. TransactionRecordSpace implementations and physical location-packing helpers belong to the Storage layer (src/Internal/Storage, or nested within a public Storage type); adapter placement is also enforced. This refines the original fold folder map without changing namespaces, members or behavior.

The dependency direction remains engine → Catalog → Storage → shared kernel. Storage-folder types must reference neither Catalog-folder nor engine types; Catalog-folder types must reference no engine types. The build exports the actual compiler inputs, and this model's architecture test recompiles them with Roslyn and checks resolved type/member symbols by their declaring source folders, including partial and generated types. Referenced types also pass a per-layer containing-assembly allowlist seeded from the retired satellite csprojs at a64426436: Storage permits shared Storage, Transactions, Indexing and the actual BCL reference pack; Catalog additionally permits the area root and Types. Engine code is unrestricted. See the area README for the common placement and assembly rules. Build-generated resource accessors and assembly metadata are shared infrastructure, outside the three layers. No new shipped-assembly visibility grant, wire or disk format, diagnostic code, or behavior is introduced.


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
| Statement surface | the SQL dialect | data commands plus `KEYSPACES` discovery (docs/COMMANDS.md) |
| Catalog | schemas/tables/columns/indexes | registrations + format marker only |

Both engines share, unchanged: the storage substrate (slotted pages, per-owner
chains, WAL v2, recovery), the MVCC discipline (16-byte writer/deleter stamp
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
  integrity checks are self-describing. The entry-space format version is
  catalog-persisted and gated at open (below); there is no upgrade machinery.
- **Entry-space format 4, gated in both directions.** The catalog marker covers
  entry records, the primary index and the [statistics record](#database-statistics).
  The engine writes the marker before registering the primary tree and checks it
  before opening the data set for writes. A registered primary index requires
  exactly format 4. Refusal carries `CV06107` and the existing export, drop and
  recreate remedy for an older file or the newer-engine remedy for a higher
  marker. Earlier engines also reject format 4, so they cannot change entries
  without updating the totals. An absent or earlier marker without a registered
  tree indicates an interrupted creation. Since no user writes were possible,
  open can finish bootstrap and stamp 4. There is no upgrade path.
  **Behind the marker, the index manager checks the tree itself.** It reads
  the root page's B-tree page format when the instance attaches the
  registration, and a tree the marker does not describe is refused with
  `DatabaseException` "Database 'x' cannot be opened. CK06101: Index … uses
  B-tree page format 2, but this engine supports only format 3 …", the index
  manager's `IndexFormatException` as its inner exception. Clean and crashed
  databases are left byte-identical by either refusal: catalog and tree checks precede all writes,
  using Storage's recovered read-only views when replay is needed (#1744). There is no upgrade path (owner decision of 2026-10-02; #1152).
  **Below both, each file set has its own storage format (#1251):** the storage refuses
  a data or catalog file set in another storage format with `StorageFormatException`
  (`CK06001`) before its journal is read, and the engine names the database and the
  file set: `DatabaseException` "Database 'x' cannot be opened: its catalog file set
  'x/catalog' was refused. CK06001: …" (or its data file set 'x'), the files left
  byte-identical (`KeyValueEngineLifecycleTests`).
  With entries ordered by location, a PUT's tombstone of the key's previous
  version descends to it instead of walking the key's dead versions; the unique
  insert prunes safely dead entries during its single cached descent (#1195, #1239).
- **Writes are two-phase, key-grain.** Phase one: acquire the key's Exclusive
  lock (`LockResource.Entry(keySpace, IndexKey.Hash())` — the same identity the
  B+Tree's unique enforcement locks internally, so its in-gate re-acquisition is
  a same-owner re-grant), resolve the visible version by index seek, re-validate
  its **current** stamps under the lock (a foreign committed deleter =
  first-updater-wins conflict, retryable), and decide conditional writes. Phase
  two: the coordinator's gated apply bracket — tombstone the old version in
  place (same-length stamp write), insert the new version into the chain, mirror
  both in the primary index, ledger every effect. A unique violation on the
  insert is a concurrently committed invisible writer → translated to the same
  retryable conflict.
  - **Why no row/location locks (a deliberate divergence from SQL):** every
    key-value mutation is keyed by exactly one key, and every version of a key
    is only ever mutated by that key's writer — so the key lock subsumes
    per-location locks entirely. Key-grain locks are the model's whole
    user-visible conflict surface; deadlocks (multi-key transactions) surface
    through the shared lock manager's requester-closes-cycle detection.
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
    Contention (a concurrently *committed* change racing the command) instead
    aborts with the root's retryable `DatabaseTransactionAbortedException` —
    same taxonomy as SQL. Rejected alternative: throwing on CAS misses (an
    exception storm on a hot upsert path) or folding conflicts into
    `applied=false` (hides real contention and breaks retry semantics).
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
  `PUT` a one-row outcome set (`applied`, `etag`); `EXISTS` a one-row boolean
  set; `DELETE` a plain result with its affected count. These shapes ride the
  wire's generic ResultHeader/Row/Complete framing untouched — a deliberate
  constraint so the model needs no protocol surface of its own.

## Failed commands in explicit transactions (#1225)

The #1225 audit asked whether this engine shares the Documents and Blob defect, where a failed
statement rolled the explicit transaction back underneath its caller so that later statements
silently autocommitted and `RollbackAsync` threw. For failed commands it does not, and it keeps
a different contract from Graph, Documents and Blob, deliberately:

- **A command is statement-atomic.** Its writes (the old version's tombstone, the new record,
  both primary-index entries) share one physical bracket that the coordinator rolls back
  physically when the command fails (`TransactionCoordinator.ApplyStatementAsync`), and the
  ledger entries the failed bracket recorded are stamp-verified no-ops at undo and prune. Lock
  waits, latest-version checks and conditional decisions run before the bracket. So a failed
  command writes nothing, and the explicit transaction stays `Active` with every earlier command's
  work intact: later commands run inside it, and `RollbackAsync` undoes all of them. This is the
  SQL session's contract (a failed statement writes nothing and the transaction stays open),
  which the Graph design names as the one it would keep if its storage could undo one statement.
  It holds for every failure: a grammar violation, a first-updater-wins conflict, a unique-index
  conflict found inside the bracket, a deadlock victim, a canceled lock wait. A conflict still
  surfaces as the retryable `DatabaseTransactionAbortedException`; under Snapshot isolation a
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
  command, as the Graph, Documents and Blob engines do for their writer lock; while the kernel
  still tracks the transaction (its undo deferred), the coordinator's lock manager leaves that
  release to the transaction manager, which makes it once the undo completes. A grant to a
  transaction that is still active is kept when the command then fails, because releasing all of
  the transaction's locks would expose the keys its earlier commands wrote.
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
- a `PUT` or `DELETE` resolves its key through that snapshot after it waited for the key's lock,
  so it found no version of a key that exists: a `DELETE` reported nothing to delete instead of
  the older writer's change as a conflict (first-updater-wins), and a `PUT` conditional on an
  etag reported a miss.

`KeyValueDatabaseSession` therefore begins a snapshot transaction on the coordinator before it
builds the command context, and rolls it back when the command ends, on every path: completion,
a failed command, a conflict or deadlock, cancellation. Beginning the pin first makes its floor
at or below the command's. The Documents, Graph and Blob operations and the Sql statements pin
the same way; a snapshot transaction, and an auto-commit command (which runs at `Snapshot`),
needs no pin, because the manager tracks its fixed snapshot. On an offline database the pin is
left to the reopen's recovery. The pin only holds the bound: the command still runs under the
transaction's own context, not a `TransactionContext.PinStatementSnapshot` view, as a Sql
statement does (the Sql DESIGN.md's read-committed statement pins say why a view breaks a Sql
cascade's index deletes).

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

The 2026-07-14 choice of a minimal grammar reused Execute frames without adding binary
command frames. That remains the wire contract: parser, COMMANDS.md and corpus tests change
together. Model-specific binary frames remain a measured-need optimization.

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

The catalog snapshot belongs to the catalog package. The executor obtains a
`KeyValueCatalogSnapshot` from the sealed catalog's instance method
`KeyValueCatalog.CaptureSnapshot()` (until phase 4 of the concrete-types plan, a
`public static` bridge over the catalog interface). The snapshot is a sealed class
with an internal constructor; it owns no storage handle and requires no disposal.
The command executor returns the ordinary wire result shape:

```mermaid
flowchart LR
    Wire["KeyValueDatabaseServerSession"] --> Entry["Internal ExecuteCommandTextAsync: validation and refusals"]
    Entry --> Parser["KeyValueCommandParser"]
    Parser --> Session["KeyValueDatabaseSession.ExecuteAsync: typed public NVI"]
    Session --> Executor["KeyValueOperationExecutor"]
    Executor --> Snapshot["KeyValuePair.Catalog snapshot"]
```

`KEYSPACES` is read-only. Both supported mutation verbs reject the reserved
target (`PUT KEYSPACES ...`, `DELETE KEYSPACES ...`) before execution with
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

The server dispatches the negotiated `ListFunctions` request to the same typed session
entry and uses the existing query result frames. The catalog reflects the current
engine's registrations. Reopening a database under the same registrations produces
the same signatures.

## Database statistics

`KeyValueStatisticsRequest` uses the read-only `KeyValueOperation.KeySpaces`
category. The typed executor and the negotiated `Statistics` message return
the same [one-row result](COMMANDS.md#database-statistics). The request reads
a fresh committed snapshot plus the issuing transaction's net changes, including
under Snapshot isolation. Like key-space discovery, this observation refreshes
each time. Ordinary entry reads retain their transaction isolation. All totals
are per database.

**On disk.** The first data page of the data file set belongs to owner zero.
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
Existing WAL replay, checkpoint anchors and stamp checks make repeated recovery
idempotent. After the kernel's normal scrub a point read of the fixed slot seeds
the committed totals. The counter needs no entry or index traversal at open.

**Visibility.** A writer accumulates two signed deltas. Explicit transactions
record their previous deltas in the undo ledger, so failed statements and
savepoint rollback restore the prior pair. Whole rollback publishes nothing.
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

Terminal shared Errors (#1087) use one ShutdownDrainTimeout deadline starting before the
write. The pump flushes the complete frame, completes connection Output, consumes remaining
peer input until close, TerminalDrainLinger or deadline, then disposes. Deadline and hard-abort callbacks abort the
transport to release tokenless output completion; teardown joins that I/O and detaches callbacks
before disposing their token sources. Abort is claimed atomically before lifetime cancellation;
no lock is held across callbacks or transport I/O. Soft stop permits the graceful notice to drain. A stop racing the final Ready flush
retains that notice after authentication, even before the ready loop begins.
Capacity refusals follow the same rule without creating a session. They enter the rejection
registry before I/O, and Stop joins them after joining the accept loop. Every resource release is
attempted even when an earlier disposal fails. This Database-side close rule unblocks #1087;
Connections.Tcp's transport disposal contract remains #1086.

TerminalDrainLinger defaults to two seconds and begins after output completion, including for
capacity refusals. It bounds only the peer-close wait; ShutdownDrainTimeout remains the outer
bound starting before any terminal write. An unread idle pooled client therefore cannot occupy
a MaxSessions slot or hold soft stop until the outer budget. Both options are positive, finite,
and at most 4,294,967,294 ms, checked at construction in every model. Rejection setup, including
linked-token creation and CancelAfter, is inside its cleanup boundary: setup failure still
disposes the transport and completes/removes the registry entry. ObjectDisposedException while
draining input means the transport closed, including a TLS reader closed by output completion;
it is not SessionCleanupFailed.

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
this package carries its **own full copy of the server machinery** — accept
loop, session state machine and frame pump (`Internal/`), auth/idle/session
guardrails, two-phase drain. **Per-model duplication is the owner's decision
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
authenticated principal. `Sessions` and `Engine` are read on the server itself;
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
It captures the storage snapshot before the instance snapshot, then flushes uncovered storages
without taking the engine lock: create/open holds that lock while its construction commits wait
on the durability gate. Published instances retain per-database failure/backoff handling.
Provisional offline storages are skipped, disposed storages from failed construction are tolerated,
and other provisional flush errors reach the constructing commit without a worker failure record.
Only SQL and Key-Value use this provisional pass; Documents, Blob and Graph retain self-help
while opening.

The same five-worker inventory as the SQL engine, spawned at creation on
engine-owned threads, quiesced on dispose (engines are data machines; R10):
group-commit WAL flusher (signal-driven), paced page write-back, checkpointer
(both file sets; data set through the coordinator so truncating checkpoint
records carry in-flight sequences; re-exports index registrations when they
changed — a backstop, since the B+Tree keeps its root page fixed through splits,
#1159),
**version purge — live** (the KV MVCC binding is real from the first cut, so the
purge duty is real: aborted-undo retries + reclamation below the minimum
snapshot floor, followed by bounded B-tree dead-entry pruning under the apply
gate since #1195), and the separate index-maintenance inventory/test-hook seam
for future empty-page reclamation. It does not repeat the coordinator's prune.
Cadence knobs live on `KeyValueDatabaseEngineOptions`.

The checkpointer and the purge worker follow the SQL engine's (#1254, #1226; Sql DESIGN.md,
"Engine-owned background workers"): a file set is checkpointed when its journal reaches
`CheckpointJournalSize` (its storage wakes the worker at once) or when `CheckpointInterval`
passed and its journal received records; the worker otherwise looks once a second. The purge
worker retries a deferred undo about 100 ms after the deferral and then at doubling delays up
to `MaintenanceInterval`, records a failure for its database with no backoff of its own (the
coordinator paces the retries, so one database's failing undo delays no other's), clears it once
a pass leaves that database no undo deferred, and keeps running. Both skip an offline database.

**A worker failure never ends a worker (#1268).** Every worker catches per database and per
file set: a failed checkpoint, page write-back or group flush of one database is reported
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
the root `DESIGN.md`, "Why time, not a count";
a pass that fails both file sets counts once), the root worker base asks the engine to give up on
it, and `KeyValueDatabaseEngine.TakeDatabaseOfflineCore` takes the data file set offline with the
`StorageOfflineCause` that names the worker (`CheckpointFailures` and its siblings). A second checkpoint in a row
that fails while one of the database's journals holds `JournalSizeLimit` bytes (an engine option; zero, the
default, means four times `CheckpointJournalSize`, 1 GiB at its default) takes it offline with
`JournalSizeLimit`; one failure of a journal that reached the cap with no failure at all (#1283)
is retried like any other. Either way the database goes offline through the #1243 machinery:
the catalog file set follows through the data set's hook, every operation is refused with
`CV06102`, its lock waits end, nothing more is written to it, and the engine lists it in
`OfflineDatabases` until `OpenDatabaseAsync` reopens it (a hosted engine's application reopens it
with backoff, owner decision 22). The engine takes it offline on a thread-pool thread, never the worker's,
so a give-up that waits for a hung fsync of that database holds back none of the others, and it
finds the database in its published snapshot, without its registry lock, so it never waits for
another's open. Once the database is offline, or whenever it closes, the engine ends every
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

GetDatabasesAsync enumerates open instances; health uses the lock-free OpenDatabases snapshot instead.
Health never opens, reopens or waits for a database and takes no engine lock. A stored database
never attempted by this process is absent from health. A failed stored open contributes an
Unhealthy component from DatabaseEngine.FailedOpens. Successful open/create/drop, absence or
engine disposal clears that failure record (#1790).
OpenDatabases retains offline open instances and excludes closing ones.

**A database closed outside the engine is skipped, then forgotten** (owner decision 33 of
2026-10-06, #1289). A database its holder disposed (directly; `session.Database` is the same
instance) stays registered only until its close ends. The close then tells the engine
(`KeyValueDatabaseEngine.ForgetClosedDatabaseCore`, through the root's shared
`DatabaseRegistry.Forget`), which stops tracking it, so a later `OpenDatabaseAsync` opens it again
from its file sets: a new instance with every committed entry. An in-memory database reopens with
its entries too: `InMemoryKeyValueStorageStrategy` keeps both file sets' streams until the
engine's disposal releases them (`DatabaseMemoryFiles`, `InMemoryKeyValueStorageStrategy.Release`),
and the open copies the closed streams' bytes and runs the same
recovery over them without the open's checkpoint (#1272); before #1272 an in-memory reopen got
empty storage. While the close runs, an open waits for it (the root
`DatabaseEngine.OpenDatabaseAsync`), `TryGetDatabase` and `GetDatabasesAsync` do not report the
database, a create of its name is refused as existing, and a drop or the engine's disposal waits
for the close, so nothing reuses the files under it. Before decision 33 `OpenDatabaseAsync`,
`TryGetDatabase` and `GetDatabasesAsync` returned the closed instance, which refused a new session
with `ObjectDisposedException`, until the database was dropped or the engine recreated. The
forget reads the engine's lock-free instance snapshot and takes the engine's lock only through a
bounded `Monitor.TryEnter` loop: a drop, an offline reopen and the engine's disposal dispose a
database while holding that lock, and that disposal waits for a close a holder started, so a
forget that blocked on the lock would deadlock with them. The engine's create, open and drop now
also check its disposal under the lock, so none of them registers or drops a database after the
engine's disposal has taken its snapshot. Because a drop and an offline reopen wait for a holder's
close under that lock, a close that stalls (a fsync that does not answer) stalls the engine's
other registry operations until it ends, and a drop's token is not observed meanwhile (root
`DESIGN.md`, "A stalled close stalls the engine's registry").

For the window between the close and the forget the workers skip the database:
`KeyValueDatabase.IsClosed` reads the base's disposed flag, `KeyValueDatabaseEngine.IsOpen` is
false for it, and the version-purge worker skips it in its pass and in its trigger wait, as do
the flush and write-back workers, which visit databases here (both file sets each). The
checkpointer skips it through the model's `IsCheckpointDue`, which is false for a closed
database (the pass is the engines' shared one, and its `IsOpen` check covers only a checkpoint
that raced the close). A close that was not idle leaves the data journal untruncated: when its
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

**A failed fsync takes the database offline (#1243).** When a durable flush of either file
set fails, the storage goes offline (`Database.Storage` DESIGN.md, "A failed durable flush
takes the storage offline") and the other file set goes offline in the same moment: each
storage's `OnOffline` hook calls the other's `TakeOffline` before the failing call returns (until
the #1243 review it followed only when something next read the database's offline state, and
the workers could write the other set in between), so no file of the database changes after the
failure — PostgreSQL's `PANIC` on a failed WAL fsync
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
storage bracket whose commit record was written before its flush failed is reported as
unconfirmed, never refused (`StorageOfflineException.CommitRecordWritten`). The engine stays
`Running`; `KeyValueDatabaseEngine.OfflineDatabases` names the database, and `Database.Hosting`
reports the application unhealthy while it is listed. A header slot write that fails takes the
database offline the same way (#1268): no header write may run again in that process, so no
checkpoint could truncate the journal, and a database that kept accepting commits would grow it
without bound; the refusal's message names "a write of the file header".
`KeyValueDatabaseEngine.OpenDatabaseAsync(name)` disposes the offline instance without writing
and reopens the file sets; recovery keeps the unconfirmed commit if its record's bytes reached
the media, and aborts every transaction that was open. `KeyValueStorageOperationsTests` covers
it with a fault-injecting strategy over durable in-memory handles, running every worker's pass
before any session operation and reopening with and without the unconfirmed record's bytes; the
test strategy can now reopen a database it created, which the old one could not. Two more tests
fail one file set's journal fsync — the data set's on a commit, the catalog set's at its
checkpoint — and check, with no engine call in between, that the other set is already offline
and that a pass of every worker leaves its files unchanged.

**Buffer pool and checkpoint options (#1254).** `BufferPoolCapacity` (32 MiB per data file set;
whole 8 KiB pages, at least 1 MiB), `CheckpointJournalSize` (256 MiB; zero for time only; not
negative) and `CheckpointInterval` (5 minutes, was 30 seconds); `Create` validates all three and
`KeyValueDatabaseEngineBuilder` carries them. The catalog file set keeps a 128-page (1 MiB) pool
(`KeyValueDatabaseEngine.CatalogBufferPoolPages`), so an open database costs up to about 34 MiB of
pool memory once it has touched that many pages, plus, in memory, its data and its journal (up to
the checkpoint size, briefly twice that while the buffer doubles past it). The reasoning is in
`Database.Storage` DESIGN.md ("Capacity", "Checkpoint triggers"). The checkpoint worker never
waits for a statement: one holding a database's apply gate runs that database's checkpoint as it
ends (`TransactionCoordinator.TryCheckpoint`), so a long command in one database cannot stop the
other databases' checkpoints.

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

## Two file sets per database

The data set (entries + primary index pages — index pages ride the data storage's
transactional page surface, no separate index file) and the catalog set
(registrations + format marker), both via the internal `KeyValueStorageStrategy`
base — file-backed under `RootPath`, in-memory otherwise, the SQL strategy pattern.
The strategy is `internal abstract` since the concrete-types plan's phase 4 (D9):
no shipped code outside this assembly supplied one, so the public interface and the
public option property went, and this assembly's durability and fault-injecting
test strategies derive through its test-only grant.

### Names and files (#1392)

Every strategy maps a database's name through the area's one shared function,
`DatabaseFileNames` (root design, "A database's name maps to its files through one
shared function"). On disk a database is one directory under `RootPath`, named for
the invariant lower case of its name:

```
<RootPath>/
└── sales/             database created as "Sales", "sales" or "SALES"
    ├── keyvalue.dat   data file set
    ├── keyvalue.log
    ├── keyvalue.bak
    ├── catalog.dat    catalog file set
    ├── catalog.log
    └── catalog.bak
```

- **Every spelling is one database.** Before #1392 `FileSystemKeyValueStorageStrategy`
  built `<RootPath>/<name>/<name>.dat` from the spelling it was given, so on Linux the
  declaration of `SALES` did not find a database an earlier build created as `sales`
  and created a second, empty one: Ubuntu CI failed
  `KeyValueEngineDeclarationTests.BuildAsync_DeclaredDatabaseExists_ShouldOpenItWithItsData`
  exactly so. Create, open, drop, declarations and existence checks now all reach the
  same directory, and a create of `SALES` after `sales` is refused as existing whether
  `sales` is open or not.
- **The catalog is a file set, not a name.** A strategy member takes the database
  name and a `catalog` flag. The catalog used to be the storage named
  `<name>.catalog`, so a database named `sales.catalog` was the catalog of `sales`;
  now it is `catalog.*` inside the database's own directory, and a drop deletes the
  directory, both sets at once. An open whose data set exists without a catalog set
  is refused with `CV06106` before either set is opened (#1238). Following Documents,
  file-system data of at most one page means creation stopped before both initial
  pages were flushed: the remedy is `DropDatabaseAsync`, then `CreateDatabaseAsync`.
  Longer data with no catalog requires preserving storage and restoring the complete
  backup. Messages name the data set and catalog without file-system-specific names,
  including for in-memory storage. Surviving files remain byte-identical and no
  replacement catalog is created. An existing catalog is decoded once, validated
  before data recovery, and passed into the internal database constructor.
  Create still creates both sets. A directory without the data set, which an
  interrupted create or drop leaves, is no database: an open does not find it, a
  create refuses it with a message that names the remedy (a stale catalog set must
  never meet a new data set), and a drop deletes it.
- **The reported name.** A created database reports the name its create used; an
  opened one reports the spelling its data set's storage header kept from the create
  (`DatabaseFileNames.GetOpenedName`), whatever spelling opened or declared it. The
  catalog set's header is labeled `<name>/catalog`.
- **In memory** the engine's `DatabaseMemoryFiles` keys each set by the database's
  storage name and the set, with the same rules.

`KeyValueDatabaseNameTests` pins each case in memory and on disk, asserting the exact
directory and file names it leaves with ordinal comparison, so the tests prove the
mapping on Windows, whose file system folds case, as on Linux.
The primary index bootstraps at database creation inside a durably-committed
bracket (the self-committing DDL posture), then persists the format marker and
then its registration as catalog self-commits — in that order, so a registered
primary index always carries the marker of the engine that built it; a crash
between tree build and registration leaves only an orphaned root page (safe
leak), repaired by re-bootstrapping on the next open.

## Error model

Storage I/O failures (StorageIOException or IOException) are DatabaseException with an Error
diagnostic CV06105 (#1364); corruption keeps DatabaseCorruptionException / CK06003.
Aborted-transaction refusals keep their own structured diagnostic and the original coded cause.
The documented SQLSTATE mappings are 58030 for I/O and XX001 for corruption; no new carrier
member is introduced. These failures abort an explicit transaction, retain the coded cause,
and require rollback before further statements. In autocommit the next statement can run.
The wire returns ExecutionFailure and preserves the session. Offline/unconfirmed commit
classification retains its existing precedence and outcome. Open failures in either the data
or catalog file set carry the I/O code, release opened resources and permit a later retry.

This follows PostgreSQL's ERROR corruption report in src/backend/storage/buffer/bufmgr.c:8866-8868,
and its report/transaction-abort/session-loop path in src/backend/tcop/postgres.c:4612,4629.
The implementation uses static type checks and the existing transaction abort mechanism.


Storage corruption is `CK06003` (#1160). The engine translates a
`StorageCorruptionException` into `DatabaseCorruptionException`, retaining the storage
cause and page id, naming the database and page, and advising restoration from a verified
backup. Its structured diagnostic crosses the existing wire execution-failure path; a
failed read never becomes an absent row, document, node, key or blob. Legitimate slot
reclamation still reads as absence. Create/open failures receive the same translation
from the root lifecycle after the model has released its resources. Storage format 4
reserves zero headers for entirely zero pages and identifies reclaimed pages separately.

Corruption translation searches coded inner exceptions and every aggregate branch with
`StorageCorruptionException.Find`; an existing `DatabaseCorruptionException` is retained.
This applies to read/statement and transaction failures as well as synchronous and deferred
create/open failures. A refused open retains any existing model diagnostics in addition to the
outer `CK06003`; Graph, Documents and Blob also carry their unrecoverable-files diagnostic
(`CG06018`, `CD06103` and `CB06004` respectively). The original storage exception remains
the inner cause, preserving its page context. Graph abort messages prefix a cause's code only
when the message does not already contain that prefix.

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

Recovery ordering is unchanged: re-attach the primary index, analyze and scrub
records, scrub the index with the same classification, then complete the
deferred checkpoint before ensuring the primary index exists. The coordinator
retains the same journal append/checkpoint gate, statement apply gate, and
snapshot-based safe prune bound as the extracted copies.

## Non-goals (current cut)

- **TTL/expiration** — the area model table lists TTL for this model; it is
  deferred (#919), and the surface was deliberately shipped without
  `ExpiresAt` so etag semantics landed clean first.
- Named key spaces (multiple ordered key spaces per database) — the catalog
  reserves the concept; the engine currently owns one implicit key space.
- Multi-key atomic batches, `Serializable` isolation, secondary value indexes,
  empty-leaf reclamation and index merges. Safe dead entries are pruned (#1195).

## Database scope conformance (A5)

Each session captures one database instance and its operation executor.
`KeyValueDatabase` validates that instance identity before all five typed
operations, including deferred scan enumeration; they take a `KeyValueDatabaseSession`,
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
once on accept and retains its existing model payloads. The shared startup version advances
to 2.1 for #1105 negotiation, retaining #1126's major-2 Documents projection contract, and rejects incompatible majors before
authentication. Result materialization belongs to
Database.KeyValuePair.Client. Transport listeners remain supplied through generic IDuplexConnectionListener.

Payload offsets are zero-based and exclude the shared five-byte frame header. `Execute` (5)
starts with a signed 32-bit big-endian statement byte length `S` at bytes 0–3, followed by
`S` UTF-8 statement bytes at byte 4 and a nonnegative signed 32-bit big-endian parameter
count at bytes `4 + S`–`7 + S`. Each parameter beginning at byte `Q` has a nonnegative
signed 32-bit big-endian name length `N` at bytes `Q`–`Q + 3`, `N` UTF-8 name bytes at
byte `Q + 4`, a nonnegative signed 32-bit big-endian encoded-value length `V` at bytes
`Q + 4 + N`–`Q + 7 + N`, and `V` self-describing scalar-component bytes at byte
`Q + 8 + N`. `ResultHeader` (6) starts with a nonnegative signed 32-bit big-endian column
count at bytes 0–3; each repeated column has the same four-byte name length and UTF-8 name,
followed immediately by one unsigned `DatabaseType` byte. `ResultRow` (7) concatenates one
self-describing scalar component per result field from byte 0 through the payload end, with
no count prefix. `ListFunctions` (64) has an empty payload and requires
`keyvaluepair.function-list`. `Transaction` (9) is reserved and has no implemented payload; the command
grammar has no transaction verbs, so an explicit transaction exists only in process
(`KeyValueDatabaseSession.BeginTransactionAsync`); each wire command auto-commits.

`ResultComplete` (8) is the implemented family's one fixed-width payload. Its encoder emits
exactly eight bytes: bytes 0–7 (bits 0–63) are the signed 64-bit affected count in big-endian
order. Key-value query sets use `-1`; outcome sets preserve their affected count of `1` or
`0`. The packet view below shows that complete fixed-width payload.

```mermaid
packet-beta
0-63: "Affected count (i64, big-endian)"
```

## Phase 29 hosting composition

`AddKeyValue(string name, Action<KeyValueDatabaseEngineBuilder>)`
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
- `AddDatabase(name)` declares a database the engine owns. The build opens it, or creates it when
  `OpenDatabaseAsync` throws the root's `DatabaseNotFoundException`, in declaration order, after
  the workers and servers are attached; a failure disposes the engine. A second declaration of the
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
| 2 | `SessionRejected` | Warning | — | `engineName`, `reason` (`SessionLimit`), `activeSessions`, `maxSessions` |
| 3 | `HandshakeRefused` | Warning | — | `sessionId`, `database` and `principal` (as the startup named them, cut to 256 characters; empty before it was read), `code` (the `ProtocolErrorCode` name), `detail` (the error frame's message, cut to 1024 characters) |
| 4 | `HandshakeTimedOut` | Warning | — | `sessionId`, `timeoutMilliseconds` (the timeout lapsed anywhere in the handshake: at a read, or while the database opened, a frame was written, the authenticator ran or the session was created) |
| 5 | `SessionClosed` | Verbose | `Sessions` | `sessionId`, `reason`, `durationMilliseconds` (zero for a session accepted while the event was off) |
| 6 | `SessionProtocolViolation` | Warning | — | `sessionId`, `exceptionMessage` (cut to 1024 characters) |
| 7 | `SessionFaulted` | Error | — | `sessionId`, `exceptionType` (full name), `exceptionMessage` |
| 8 | `SessionCleanupFailed` | Warning | — | `sessionId`, `exceptionType`, `exceptionMessage` |
| 9 | `SessionsAborted` | Warning | — | `engineName`, `sessions`, `drainTimeoutMilliseconds` |
| 10 | `StatementParseFailed` | Error | — | `sessionId`, `database`, `code`, `exceptionType`, `suppressedCount` (int) |
| 11 | `TransactionCleanupFailed` | Warning | — | `transactionId`, `exceptionType`, `exceptionMessage` (bounded to 1024 characters) |

Event 10 reports a wire command that failed to parse before the typed execution member ran.
It writes only the exception type and code, never command text or the parse message. It is
throttled across all sessions to at most one event per second, with the count suppressed since
the preceding report (saturated at `int.MaxValue`, as Tcp's `AcceptBackoff` payload is).
The `total-statement-parse-failures` counter is exact: every occurrence increments it, including
suppressed reports and failures while nobody listens. A parse failure returns `ParseFailure`
and leaves the connection ready. Offline and transaction refusals happen before parsing and
produce no parse-failure event or root statement event.

`SessionClosed`'s `reason` is `PeerClosed`, `Terminated`, `IdleTimeout`, `Shutdown` (the
graceful drain closed it at a frame boundary), `HandshakeTimedOut`, `HandshakeRefused`,
`ProtocolViolation`, `Cancelled` (the server stopped or aborted the session mid-frame),
`ConnectionAborted`, `TransportFailed`, `Faulted`, or `Unknown` (an out-of-memory failure, which
the pump does not catch). The handshake refuses with `ProtocolViolation` a first frame that is
not Startup and an answer that is not AuthenticateResponse, with `UnsupportedVersion`,
`DatabaseNotFound` and `AuthenticationFailed`, and with `Unavailable` an offline database
(#1243). `SessionFaulted` is the catch-all that used to leave only an internal-error frame; the
handshake timeout and the session-close failure were silent before.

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

Counters are maintained whether or not anyone listens, on accept, rejection, close and command
parse failure, never per row: `current-server-sessions` (gauge: up when the accept loop
registers a session, down when the session's completion removes it), `total-server-sessions`,
`total-rejected-sessions`, and `total-statement-parse-failures`.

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

### Breaking changes from 10.0.0-preview.1 (#1459)

`KeyValueDatabaseServerOptions.Listener` changes from `IConnectionListener?` to
`IDuplexConnectionListener?`. Changing the property's getter and setter signatures breaks
preview.1 binaries and source that supplies a listener typed only as `IConnectionListener`.
This preview break is accepted under owner decisions 15 and 58. Rebuild consumers and use
`IDuplexConnectionListener` for listener variables and custom implementations. Custom listeners
can derive from `DuplexConnectionListener`, supply `Id`, and implement `AcceptCoreAsync`
returning `ValueTask<IDuplexConnection>`; the base handles shared accept dispatch and live
connection tracking. Custom byte-pipe connections derive from `DuplexConnection` or implement
`IDuplexConnection`. Built-in duplex listeners already satisfy the new contract. Database wire
framing, handshake and model messages are unchanged.

ProtocolPayload string decoding uses strict UTF-8. The shared startup/error reader refuses invalid
sequences with ProtocolException; the server reports fatal ProtocolViolation and closes the session.
Model statement, parameter-name and result-header strings use that same shared strict reader.

## Shared startup negotiation (#1105)

The endpoint participates in protocol 2.1. Startup may offer `keyvaluepair.function-list`,
which Ready includes when agreed. A negotiated 2.0 session sends empty Ready. The channel
rejects `ListFunctions` without the agreement and rejects the core Diagnostics frame in
both directions. Different majors are refused. ParseFailure and ExecutionFailure keep the
existing Error layout, with CODE: message text. Parser codes CV00001–019 and fallback
CV04019 are published in COMMANDS.md.

## Interrupted drop and missing sidecars (#1158)

Drop explicitly deletes keyvalue.dat, then the remaining *.dat files, before recursively
removing the directory. Open requires each existing file set's original journal and backup;
missing sidecars receive structured CV06104 and no replacement files are created. Preserve
all files and restore the complete backup, since a lost journal may hold acknowledged commits.
An entirely missing catalog receives `CV06106` at the engine's earlier existence gate (#1238).
Before either storage opens, file-system data of at most one page also receives `CV06106`,
with `DropDatabaseAsync` then `CreateDatabaseAsync` as the interrupted-creation remedy
(Documents' `DocumentDatabaseEngine` creation check). Longer data with a missing catalog
retains the restore-from-backup remedy; a missing journal or backup on longer data retains
`CV06104`. The messages are storage-neutral, including on in-memory engines.
As with PostgreSQL's refusal of a missing database directory
(`src/backend/utils/init/postinit.c:1198-1212`), open reports the missing durable identity
instead of creating it. The model-specific two-file-set gate follows SQL's catalog-first open.


## Catalog component

The Catalog component is part of `Assimalign.Cohesion.Database.KeyValuePair`, with public types in `src/Catalog/` and helpers in `src/Internal/Catalog/`. Its namespaces are unchanged; it is not a separate project or assembly. The [model component boundaries](DESIGN.md#model-component-boundaries) govern its dependencies.

### Catalog: KeyValuePair catalog design

#### Catalog: Design intent

The catalog stores the primary index's physical registration and the entry-space
format version. Live entry totals belong to the data file's transaction boundary.
Key uniqueness is enforced by the primary tree. The catalog needs no schema,
table or column descriptions.

#### Catalog: Primary-tree identity (#1808)

Entry-space format 3 separated the primary tree's physical owner from entry/key-space owner 1.
The tree gets a reserved monotonic storage sequence and the catalog persists that identity in
its registration. Key-space introspection continues to expose logical key-space id 1. Earlier
entry-space markers are refused through the recovered read-only gate before any write. There
is no upgrade reader. Before admitting sessions, open reclaims unregistered index owners in
64-page durable batches, yielding to size-due checkpoints and admission; a crash repeats owner
discovery. A registered tree is excluded. KeyValuePair has one empty-tree bootstrap and no DROP
INDEX or populated backfill surface. Build start/stop (13/14) and pages reclaimed (15) use this
model's EventSource with database, physical objectId and succeeded/pages as appropriate.
No wire or diagnostic identity changes. The bootstrap boundaries remain root commit, logical
commit, format-marker commit and registration commit; orphan cleanup adds page-batch commits.
Crash images at each orphan-batch commit flush, including a tree spanning multiple batches,
converge on two reopens to the exact registered primary owner and its readable entries.

#### Catalog: Why-this-not-that

- **A dedicated catalog file set, not records mixed into the data file.** The SQL
  family precedent (a data set and a `catalog` set in the database's directory) holds: catalog writes are
  self-committing storage transactions with no MVCC layer above them, and mixing
  self-committing records into a data file whose journal carries logical
  transaction lifecycles would entangle recovery classification with metadata
  writes. Symmetry also keeps the engine's storage strategy identical to SQL's.
- **The `SqlCatalog` persistence pattern, reduced** (the former `DefaultSqlCatalog`,
  collapsed into `SqlCatalog` at phase 4 of the concrete-types plan). One tuple-codec record
  per concern (kind 1 = registrations, kind 2 = format version), rewritten in
  place when it fits and relocated when it grows. The registration codec remains model-owned; SQL format 40 also persists an explicit index-to-table/owner map; a
  shared registration-codec helper is deliberately not extracted yet (two
  instances, both trivial — the extraction threshold is the third model).
- **Format version named `EntrySpaceFormatVersion`, not `RecordSpaceFormatVersion`.**
  The key-value model was born on format 1 (MVCC-stamped entries in the key
  space's page chain, indexed by a tree of B-tree page format 1); the name scopes
  the marker to the model's own vocabulary. The marker describes the whole data
  file set, entry records and the primary index tree that rides it, so #1194's
  B-tree page format 2 (entries ordered by key, entry location and writer) made
  it 2 although the records did not change. Format 3 gave the primary tree its
  own page owner (#1808). Format 4 adds the owner-zero statistics record.
  Format 3 has room on that page but no maintained totals. Neither the file
  header's page counts nor the B-tree's versioned postings determine which
  entries are live. Reconstructing the totals would require inspecting every
  version. A writer that ignored the record would also leave stale totals.
  The engine writes the marker before it registers the primary index at
  creation. It refuses a database that
  registers one on any other version, older or newer; there is no upgrade
  machinery (owner decision of 2026-10-02; #1152). An absent marker reads as 1.
  Bumping the marker, rather than relying only on `Database.Indexing`'s own page
  stamp (which it checks on the tree's root when the engine attaches the
  registration this catalog persists), is what fences engines from before #1194:
  they reject a marker newer than 1 but cannot read the page stamp. The catalog
  itself is unchanged: the marker is an opaque integer here.

#### Catalog: Query-time introspection captures (C2)

The engine's `KEYSPACES` command describes the single implicit key space from
this catalog. `KeyValueCatalog.CaptureSnapshot()` returns a
`KeyValueCatalogSnapshot` containing the entry-format marker and index
registrations copied together under the existing metadata lock. The engine alone
projects those values into client rows; the catalog stores no virtual objects or
materialized discovery records. An existing capture is unaffected by later
metadata publications. `KeyValueCatalogSnapshot` is public because it is that
method's return type; it is a sealed class with an internal constructor, not a
record, so no caller can build or clone one. The capture owns no storage and
requires no disposal, and registrations are exposed through a read-only collection,
matching their existing catalog vocabulary rather than adding command-result types
here.

#### Catalog: One sealed type (concrete-types plan, phase 4, #1260)

`KeyValueCatalog` is one `public sealed` class. Until phase 4 the catalog was a
public `IKeyValueCatalog` interface, an internal `DefaultKeyValueCatalog` and a
`public static class KeyValueCatalog` whose `Open` returned the interface and whose
static `CaptureSnapshot(IKeyValueCatalog)` downcast to the internal type; the capture
was kept off the interface so a second catalog implementation would not owe it.
There is no second implementation: a key-value database has exactly one catalog,
over its own file set. So the three collapsed into the sealed class
(`.claude/rules/database-area.md`, rule 1), `Open` is its static factory over a
private constructor, and `CaptureSnapshot` is an instance method. The SQL catalog
gets the same shape in the SQL model's phase-4 PR.

The capture contains one database's metadata because this catalog is opened on
that database's dedicated file set. The engine omits physical index page ids and
exposes the command as read-only. Its two mutation verbs reject the `KEYSPACES`
target with `DatabaseParseException` and the stable message
`The KEYSPACES catalog surface is read-only.` Catalog mutation APIs continue to
serve internal persistence; they are not command operations. The model has no
schema ownership or named key-space records, so introspection invents neither.

#### Catalog: Error model

`KeyValueCatalogException : DatabaseException` — a malformed persisted record or
invalid metadata write. Catalog failures are database failures to callers.

#### Catalog: Non-goals

- Key-space registries (multiple named key spaces per database) — deferred; the
  engine currently owns one implicit key space (object id 1).
- TTL/expiration metadata — deferred with the model feature.
- Constraint descriptions — key uniqueness is enforced physically by the unique
  primary index; there is nothing to describe.

#### Catalog: AOT posture

Tuple-codec encode/decode only; no reflection, no serialization frameworks.


## Storage component

The Storage component is part of `Assimalign.Cohesion.Database.KeyValuePair`, with public types in `src/Storage/` and helpers in `src/Internal/Storage/`. Its namespaces are unchanged; it is not a separate project or assembly. The [model component boundaries](DESIGN.md#model-component-boundaries) govern its dependencies.

### Storage: KeyValuePair storage design

#### Storage: Design intent

A thin model-storage component: it types a storage file set as
`StorageModel.KeyValue` and exposes the kernel's protected record surface under
entry-flavored names (`InsertEntry`/`ReadEntry`/`UpdateEntry`/`DeleteEntry`). The
key-value model deliberately brings **no model-specific physical layout** — the
generality bet of the second model is that the shared substrate (slotted pages,
per-owner record chains, WAL v2, recovery) serves an ordered key-value store
as-is, and this component is where that bet is visibly small.

#### Storage: Why-this-not-that

- **A `Storage` subclass, not a wrapper.** `SqlStorage` set the family shape: the
  kernel's record operations are `protected`, and the model component is the
  sanctioned way to expose the subset a model composes. A wrapper would duplicate
  the surface; a public kernel record API would invite models to bypass their
  engines.
- **No entry codec here.** The record byte layout (16-byte version-stamp header +
  key/value tuple) is engine policy, tied to the engine's MVCC composition — it
  lives with the version store and executor in `Database.KeyValuePair`, exactly
  where `SqlRowCodec` lives in `Database.Sql`. This component stays byte-agnostic.
- **Owner-chain inserts are the primary insert path.** The engine keys every entry
  record by its key-space object id so the key space owns its pages (the #911
  per-object chain design). The shared-space overload exists for the catalog file
  set, whose records are few and unowned.

#### Storage: Lifecycle

Instances are created/opened by the engine's storage strategy and disposed by the
engine's database instance. `Open(..., checkpointOnOpen: false)` is the reopen
contract: the engine runs `TransactionRecovery.Analyze` over the recovered journal
before any truncation (classification reads lifecycle records a checkpoint would
destroy) and checkpoints through its coordinator once analysis completes.

`WriteAheadJournal` publicly returns the storage's `StorageJournal` so a
transaction coordinator can share the storage's actual WAL. This is the same
composition seam exposed by Documents, Graph, and Blob storage and replaces the
shipped-to-shipped friend grant. Storage retains ownership of the journal; callers
coordinate writes and checkpoints through the transaction coordinator and do not
dispose the journal separately.

#### Storage: Non-goals

- Model-specific page layouts (adjacency pages, blob streams) — the key-value
  model needs none.
- Public access to the kernel's full record surface — only what the engine
  composes is exposed, including the journal contract required for transaction
  coordination. Paging, buffer management, and WAL implementation remain private.

#### Storage: AOT posture

No reflection, no codegen — inherited span-based record operations only.


## Public assembly identity changes

The following public types move from their Catalog or Storage assembly into Assimalign.Cohesion.Database.KeyValuePair. Their namespaces, members, diagnostic codes and serialized representations are unchanged. Public members whose signatures expose these types also reference their new assembly identity. Consumers must replace satellite project/package/assembly references with the model reference and recompile; assembly-qualified type names change. No type forwarding or compatibility assembly is supplied. Empty Security (and Cache Catalog/Storage) projects had no public types.

- From `Assimalign.Cohesion.Database.KeyValuePair.Catalog`: `Assimalign.Cohesion.Database.KeyValuePair.Catalog.KeyValueCatalog`, `Assimalign.Cohesion.Database.KeyValuePair.Catalog.KeyValueCatalogException`, `Assimalign.Cohesion.Database.KeyValuePair.Catalog.KeyValueCatalogSnapshot`.
- From `Assimalign.Cohesion.Database.KeyValuePair.Storage`: `Assimalign.Cohesion.Database.KeyValuePair.Storage.KeyValueStorage`.

## Checkpoint progress observations (#1284)

The shared checkpointer records the closed flag and storage due flags used by this model's
predicate before deciding whether to attempt work. The linked pace helper asserts due attempts,
worker completions and bounded recorded trigger/lane waits; statement-completed checkpoints do
not supply its progress count. The observation remains internal and opt-in; see the
[root worker design](../../Assimalign.Cohesion.Database/docs/DESIGN.md#why-this-not-that-decisions)
for publication scope, callback isolation and the limits of the wait budgets.

## Structured failure codes (#1350)

The root statement-failure event reads `DatabaseException.Diagnostics`, preferring the first
Error diagnostic and then the first entry. Offline refusals and unconfirmed commits carry the
model's existing code there, with unprefixed Message detail and the original cause. The wire
writer supplies the legacy error prefix once; negotiated peers also receive the existing
structured diagnostics. No public signature, on-disk format, protocol version, event schema
or counter changes. See the root DESIGN, structured failure-event codes, for selection and
its PostgreSQL `src/backend/utils/error/elog.c:875-884` precedent; no reference code is copied.

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

Reference consulted: RavenDB test/StressTests/Voron/InvalidReleasesOfScratchPages.cs:39–68 and :71–103 use LongRunning stress drivers. No code was copied.

## Shared B-tree pruning (#1195, #1239)

This model supplies the coordinator's safe `PruneBound` to its B-tree manager and binds
the current manager to the coordinator's version-purge pass. Record reclamation and a bounded
index batch therefore share the existing worker schedule; index pruning runs under the apply
gate, at most 64 leaf pages per pass, with one leaf's tree write latch held at a time.
Catalog/store manager replacement is observed by the callback. Unique insertion prunes safely
dead versions during its single cached descent, while pinned snapshots retain their visible
history. Exact horizon equality retains the entry. Cancellation rolls back the unfinished page
and retries it on a later pass. Empty leaves and their separator fences remain allocated.

The independent index-maintenance worker inventory remains stable; it does not schedule this
prune a second time. No language syntax, diagnostic code, wire bytes, model/storage/index format
or transaction semantics change. The shared Indexing DESIGN records PostgreSQL references,
split-path invariants, deterministic mutants and before/after measurements. Root integration
tests exercise this model's real coordinator and current index manager, including catalog/store
reattachment for Documents and Graph.

## Confirmed record decoding (D1, #1372)

Entry decoding uses a storage-confirmed copy, preserving the original
DatabaseTypeException as its location-bearing corruption cause. Catalog Load reports both
invalid record kinds and key-reader failures with the physical page and slot, preserving
KeyValueCatalogException. Iterator I/O stays outside the decoding catch.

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
Listener, Authenticator, MaxSessions, AuthenticationTimeout, IdleTimeout and ShutdownDrainTimeout.
Defaults stay 100 sessions, ten seconds for authentication, thirty minutes idle and thirty seconds
for shutdown. TerminalDrainLinger remains on the model leaves, default two seconds. Each model
still snapshots every value before validation and owns the transferred listener through stop.
Server creation validates timer and session limits before checking for a configured listener.
No public Database interface is added; the count remains five.

Database.Tcp replaces Database.Sql.Tcp. Its root-namespace extension
Listen<TOptions>(this TOptions options, Uri endpoint) where TOptions : DatabaseServerOptions
returns that same concrete options instance. AddServer(configure) and AddServer(factory) retain
their existing ownership rules. Engines still reference generic Connections, never the TCP
integration. App.Database publicly carries Database.Tcp; Connections.Tcp stays runtime-private.
Consumer source migrates its package reference and imports Assimalign.Cohesion.Database.

Binding preserves the previous SQL helper: Uri.IdnHost, literal IPv4/IPv6, localhost -> IPv4
loopback, wildcard -> Any; DNS names are refused synchronously with CK07101. Endpoint URIs
must be absolute, have a host and explicit positive port, and have no user information, query or
fragment. Port zero remains invalid for a resolved endpoint URI; transport-level ephemeral binds
remain available through the generic listener option. The old Sql.Tcp design's port-zero claim
was inconsistent with Uri.ThrowIfNotEndpoint and is not carried forward.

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

An orphan directory without its data file refuses creation with CK06004 and the unchanged remedy.
A directly opened missing physical data/catalog set carries CK06005. In-memory and file-backed
strategies share the same condition identities. The orphan-directory format text is resourced
through this assembly's existing Engine binding; no new public helper or reference is required.

## Model failure producer completion

Previously uncoded engine refusals now attach an Error diagnostic at their producer. Exception
types and message detail are preserved; the code stays in Diagnostics. These refusals have no
statement span, so Start and End remain absent. Existing argument, disposal and cancellation
exceptions retain their identity, and transaction disposal retains its original abort cause.

| Code | Failure |
| --- | --- |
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
native primitive signatures rather than SQL overload casts; its six commands are not functions.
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

Every open validates primary registration shape and root ownership before attaching the primary tree or reclaiming any orphan, including clean opens that need no recovery probe. A mismatched catalog refuses with PrimaryIndexRegistrationInvalid and leaves both file sets unchanged. Orphan owners come from Storage.GetIndexOwners in bounded batches; no second allocated-page scan runs through the buffer pool. Open-time cleanup checks cancellation and size/interval checkpoint admission between batches and refuses corruption if allocated pages remain without reclamation progress.
For a file with at least 1 GiB of valid allocated pages under an unrelated owner, the minimum of three Release opens on the same ARM64 host was 4.778 s at d33f62363 and 2.672 s with bounded owner-directory discovery. This measures removal of the second page scan, rather than a document/node/value workload.

IndexBuildBegan and IndexBuildEnded report build lifetimes without EventSource Start/Stop activity semantics. Every begun build emits one end event on success, failure or abandonment; end includes succeeded. PagesReclaimed reports only nonempty committed batches.

Constructor orphan cleanup observes cancellation only after an unknown owner supplies reclamation work. Cancellation after both new file sets exist therefore completes primary bootstrap, leaving a reopenable database. Cleanup disposal preserves an original constructor failure if disposal also fails.

## Service registration verb (2026-11-23)

`builder.Services.AddKeyValue(string name, Action<KeyValueDatabaseEngineBuilder> configure)` is the same registration as
`builder.AddKeyValue(name, configure)`, projected onto `IServiceProviderBuilder` as a component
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
