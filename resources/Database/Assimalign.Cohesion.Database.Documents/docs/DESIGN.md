# Documents engine design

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
recognized by name; this model has no configurable temp directory. It holds the undo of
[large transactions](#failed-statements-in-explicit-transactions-1225) and the sorted input of
[full-text index builds](#bulk-construction-and-recovery).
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

The existing Document event source reports each successful tightening exactly once:

| ID | Event | Level | Payload |
|---|---|---|---|
| 18 | EngineRootPermissionsTightened | Warning | path, oldMode (octal), newMode (0700) |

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

Documents holds a database-wide writer grant through admission, so only one writer can reach the
kernel pause at a time. After recording each wait, the blocked probe cancels that statement,
finishes its cleanup and holds that writer outside the engine until checkpoint recovery. All
four real writers therefore reach admission in each episode; this probe does not claim four
simultaneous kernel waiters. The disabled comparison uses the same load and never cancels
because it records no admission waits. Production cancellation and writer locking are unchanged.

## Refused opens preserve every file (#1744)

The strategy opens the three files once. Every open is
[checked](../../Assimalign.Cohesion.Database.Storage/docs/DESIGN.md#checked-open-2277): Storage
plans the recovery, shows the recovered pages, and calls `DocumentDatabase.EnsureFormats` before it
writes any of them. One storage serves the check and the database, so the journal is replayed once.
A torn page is rebuilt from the journal before the check reads it. An open that has started ignores
its cancellation token: a handshake that runs out of time must not send the next client back to the
start of a long recovery.

A refused open releases the three files and changes none of them, committed and uncommitted crash
records included. It reports a recovery that started and did not succeed, and counts no open. The
Storage DESIGN records the replay rules, the retained-byte bound and the inventory of the checks.

DocumentCatalog.EnsureIndexFormat reads metadata kind/version headers, physical registrations and
every registered B-tree root.

## Named savepoint integration (#1726, XT-4)

The OQL session dispatches SAVEPOINT name, RELEASE [SAVEPOINT] name and ROLLBACK TO
[SAVEPOINT] name through protected root controls before opening autocommit work. Names and
duplicate/descendant lifetime belong to the root transaction; row/index/lock undo remains in
the existing model adapters. The enclosing transaction stays open and can commit after undo.
Ordinary failed statements and invalid named controls preserve this model's full-abort rule.
Only whole ROLLBACK recovers those failures; ROLLBACK TO preserves CD04101. This is the recorded
2026-10-25 owner decision, differing from PostgreSQL's aborted-subtransaction recovery.

Incomplete undo is different: CK04009 fences every statement except ROLLBACK TO the same or an
outer retained scope and whole ROLLBACK; reads cannot observe partially undone own work. The
root reports Faulted while the kernel remains Active and retryable. Pre-canceled controls change
no scope; admitted undo ignores later cancellation. Root ends/disposal drain it. No disk or wire
format changes are needed (storage format 5). Rollback-on-pool-return discards every named scope.

Named controls dispatch before async frame creation; their translation locals never grow ordinary control frames. Every named control uses the ordinary statement failure translator before reporting CK04009 for an incomplete kernel undo. The translated failure is retained as its cause. Offline, disposed and corruption failures take precedence; corruption aborts the writer (#1364). The server handles a recoverable failure as a statement error followed by Ready E, so retry or whole rollback uses the same connection.

A direct transaction refusal or commit probes disposal/offline state outside root state before
reporting a live partial-undo fence. Memory-only create/release allocation faults retain the
model's ordinary statement policy.

| Code | Savepoint condition |
|---|---|
| CK04009 | Incomplete undo requires retry of its target/outer scope or whole rollback |
| CK04012 | A savepoint command requires an explicit bound transaction |
| CK04013 | The named savepoint does not exist |

The central advertised-clause execution matrix also proves each savepoint AST command and
its row visibility/effects through a live session; the unmapped-clause guard remains intact.

The shared eleven-stage schedule includes four late index/memory adapter failures after real
undo brackets have committed. Each requires a separate physical-progress observation before
adapter failure, followed by exact target, outer and root recovery. The Transactions design
records the covered cells and transport-specific exclusions.

## Savepoint conformance (#1726, XT-5)

SavepointMatrixTests applies the shared undo-failure schedule to real Documents mutations,
checks retry/outer/root recovery and exact committed contents, and reopens live crash images
captured during undo before source cleanup. The Transactions design records the complete
cross-model matrix and the existing reader, lock, cancellation and lifecycle suites.
Stream saturation also proves CK04011, CK04010 and complete registration drain.

## Anonymous savepoint adapters (#1726, XT-3)

Catalog publication retains earlier same-writer metadata while that writer has markers.
The record-space adapter tells the catalog each record that an undo changes. The catalog removes
exactly that version, or takes its deletion back; older collection, document and index generations
remain available.
IndexUndo equality/hash use the immutable catalog identity and physical index generation,
independent of the apply gate. Open chunk streams refuse marker controls with CK04010 and
refuse a 65,536th registration with CK04011 and release registration once on completion, failure or cancellation. Completed chains undo with
metadata and postings through ordinary physical operations; no whole-catalog reload occurs.
Full rollback changes the catalog in the same way as partial undo before writer untracking,
so retained own versions cannot hide a committed predecessor in the live catalog. A later save
tombstones that predecessor and its unique postings normally. The adapter reads a catalog record
once more to name it, and leaves the chunks out by their owner without copying them.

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

Idle visits check pending grouped commits, the constant-time dirty-page count, deferred undo,
owed purge work and waiting index leaves. They allocate nothing and dispatch no lane. The purge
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

## Row access contract (#1264)

DocumentQueryRow supplies protected typed cores behind DatabaseRow's non-virtual ordinal
guards. Valid-ordinal invariant conversions, MISSING, JSON text, bare/raw bytes and coded
NULL/type failures retain their existing results. Out-of-range access now throws
ArgumentOutOfRangeException from the base instead of array indexing; a raw first-column
shortcut cannot bypass the guard. Internal core calls reuse the validated ordinal.

## Result diagnostics (#1264)

Document command and query results return a non-null Diagnostics collection, empty when
there is nothing to report (#1264). Failure frames retain their existing diagnostic payload.

## Child-root failure boundaries (#1247, #1364)

During statement execution, attached-index damage becomes `DatabaseCorruptionException` / `CK06003`, retaining the
index cause, `CK06102`, and model diagnostic `CD06105`. Other index failures use
`CD06105`. I/O inside catalog or index-registration wrappers carries `CD06104`.
Explicit and automatic transaction begin use the same full translator.
Wire execution returns `ExecutionFailure` with diagnostics and preserves the session; a
regression damages an actual non-root B-tree leaf and proves both embedded and wire behavior.
Aborted-transaction refusals carry `CD04101` in Diagnostics; Error carries the plain message.
The internal begin fault seam exercises both begin callers without widening the coordinator.

## Create and open failures

Under the [shared failure rules](../../Assimalign.Cohesion.Database/docs/DESIGN.md#create-and-open-failures),
a failed file, storage or index operation raises `DatabaseException` with `CD06104`. The message
names the operation to retry once the condition is resolved. If storage goes offline, create
reports the same storage failure and open raises `DatabaseOfflineException` with `CD06102`.
This holds whether or not a commit record was written.

A malformed catalog carries `CD06105`. In particular, both the format check and catalog
load identify the page and slot of a second registration for the same index owner. An I/O
failure inside a catalog or index-registration wrapper carries `CD06104`.
Any failure during construction takes the acquired storage offline before disposal.
This preserves the journal without checkpointing an unfinished creation or partial recovery.
If taking the storage offline fails, the engine leaves it open.

## Storage corruption (#1160)

After ungraceful fixture termination, the verifier's actual open and the parent's raw-index
open use Blob's linked test-only `CrashReopen` source (#1713). Only native sharing/lock failures
(0x80070020/0x80070021, or EWOULDBLOCK/EAGAIN errno 11 on Linux and 35 on macOS), including
coded storage wrappers, retry. Open success decides readiness;
25 ms pacing avoids spinning and a 30-second hang guard names the file and last error.
The engine reports `CK06008` immediately for a sharing violation.

The [root corruption rules](../../Assimalign.Cohesion.Database/docs/DESIGN.md#storage-corruption-1160)
preserve the original cause and page context. A reclaimed slot reads as absent.
On create or open, a storage corruption report also carries `CD06103` for unrecoverable files.

## Wire contract ownership

`Assimalign.Cohesion.Database.Documents.Protocol` owns this model's wire messages, codecs, family singleton and transferred value shapes (14 public types). Both engine and remote client reference that one assembly. Its public namespace and RootNamespace equal its project name. Engine requests, planning, catalog, storage and server lifecycle stay in `Assimalign.Cohesion.Database.Documents`. This extraction preserves wire bytes and validation; moved public types intentionally change namespace and assembly identity with no forwarders.


## Model component boundaries

The engine's catalog and storage components are internal. Both `src/Internal/Catalog/`
and `src/Internal/Storage/` use the `Assimalign.Cohesion.Database.Documents.Internal` namespace.
The model namespace exposes `DocumentConstraintViolationException` for UNIQUE index violations.

The engine owns storage strategies, entry codecs and catalog-aware persistence in
`src/Internal/Engine/Storage/`. Record spaces and physical location packing belong to
the storage layer in `src/Internal/Storage/`.

The architecture test checks engine → catalog → storage → shared kernel by resolving symbols
against the compiler's actual sources and references, including partial and generated types.
It treats the public constraint exception as part of the catalog layer.
Storage can reference shared Storage, Transactions, Indexing and the platform reference pack.
The catalog can also reference the Database root and Types. Generated resources and assembly
metadata are shared infrastructure.

## Request parameters (#1102)

Use a `JsonElement` to pass a JSON array. Evaluating a CLR array or list
as a parameter value fails with `CD02008`. In process, an unused parameter
or a projection over an empty collection skips this check. The JSON client
encodes every entry before sending the request. Shared vectors and SQL
array or vector function declarations are refused with `CD02008`.

OQL numbers are decimals. A finite `float` or `double` parameter becomes the decimal with
the digits it prints, the number a JSON writer stores for the same value, so `$n = 0.1` finds
`{"n": 0.1}` in process and over the wire. The engine, its row writer and the client share
this conversion, and distances, search scores, `SQRT` and `POWER` use it for their results
([Doubles that become decimals](../../Assimalign.Cohesion.Database.Types/docs/DESIGN.md#doubles-that-become-decimals)).
NaN and the infinities are refused with `CD02008`, a value past Decimal's range with `CD02007`.

The session copies the caller map once per execution with Execution's stateless shared
source, inside the operation bracket so a failure retains the usual transaction-abort
behavior. It validates every parameter reference before planning/executing data access,
including projections, filters, grouping, HAVING and ordering over empty collections.
Missing names carry CD01005 and their reference span; normalized-key collisions carry
CD01009. The evaluator reads the ordinal bare-name snapshot. Unused keys are ignored.
Numeric names use ASCII digits only; Unicode numeric references fail parsing before a
matching map key can bind. `$0`, `$01` and names beyond Int64 remain exact string keys.
See the [shared parameter contract](../../Assimalign.Cohesion.Database.Language/docs/DESIGN.md#parameter-contract-1102).


## String comparison and collation (#1025)

Documents remains ordinal-only. OQL string predicates, ordering, grouping, and
distinct comparisons use case-sensitive .NET ordinal (UTF-16 code-unit) order.
String index keys encode that same order, including supplementary characters;
they do not inherit SQL's UTF-8 collation transforms. Collection names, document
IDs, JSON property names, and prefix listings are also ordinal and case-sensitive.
Administrative database lookup remains ordinal-ignore-case. SQL database defaults,
column collations, and expression `COLLATE` have no effect on this model.
Configurable document collation is deferred; stored text retains its original form.

## ORDER BY null placement (#1730)

Each term accepts `expr [ASC | DESC] [NULLS FIRST | LAST]`, including projection aliases,
multiple terms and LIMIT/OFFSET. ASC is the omitted direction. The omitted placement is FIRST
for ASC and LAST for DESC. FIRST/LAST moves the whole MISSING/NULL block; direction controls
its internal order: ASC keeps MISSING before NULL, DESC keeps NULL before MISSING. Thus the
older “MISSING before NULL” wording means the ascending base order, not every direction.
This follows the pinned [Couchbase table](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/orderby.adoc#L64-L99).
Values retain Boolean, number, ordinal string, array and object order (reversed for DESC).
Equal query keys retain ordinal document identity, independent of direction; later ORDER BY
terms precede that tie break. NULLS stays contextual, so existing fields named nulls remain valid.
Malformed NULLS options give located CD00013; an invalid direct-AST placement gives CD01032.
No new sorting bound or budget diagnostic is introduced; retained sorting still uses CD05018.

| Term | First to last |
|---|---|
| ASC / ASC NULLS FIRST | MISSING, NULL, values ascending |
| ASC NULLS LAST | values ascending, MISSING, NULL |
| DESC / DESC NULLS LAST | values descending, NULL, MISSING |
| DESC NULLS FIRST | NULL, MISSING, values descending |

The sort executor uses CompareOrdered; grouping and equality continue to use the base total
comparison. The omitted option preserves the previous comparison and allocation shape.

## Incremental index reads (#1542)

Catalog index scans and unique probes pass their statement token at cursor open and on every move. Shared B+Tree cursors copy bounded batches and release their read latch before document decoding or validation. Scans and unique checks finish before applying index changes, so transaction-stamped own writes cannot extend an active scan.

The unique probe uses an unpinned latest-state snapshot, so its view can move between batches.
The existing check-then-act gap between that probe and physical apply predates incremental
cursors: it is not a statement-wide uniqueness reservation. The database writer protocol remains
responsible for write serialization; this change adds neither a key reservation nor a pinned
unique-check horizon. Manager replacement after failed apply shares the physical tree's latch
with surviving cursors through the Indexing registry keyed by storage and fixed root page.

## Intent and composition

Documents combines the Blob engine's lifecycle, session transaction, worker, and
stamped chunk discipline with SQL's parse, logical planning, physical planning,
and execution split. Storage, journaling, paging, locks, MVCC, and B+Tree algorithms
belong to the shared kernel. No kernel contract was widened. The engine, its database
(`DocumentDatabase`), session, transaction, collection and builder are public sealed types, the
first four leaves of the area root's bases ([Concrete types](#concrete-types-concrete-types-plan-phase-4-1260)),
while the planner, executor, workers and storage strategy are internal.

SELECT and index-DDL statements flow through these stages; INSERT, UPSERT, UPDATE and DELETE use the same pipeline. Catalog metadata informs query access-path
selection and index-DDL planning; `SELECT`, `CREATE INDEX`, and `DROP INDEX` all reach the same
plan executor rather than an index-management side channel.

```mermaid
flowchart TD
    Text["OQL text"] --> Parse["OqlQueryParser and profile"]
    Text -->|"repeated text"| Kept["DatabaseStatementCache"]
    Kept --> Logical
    Parse --> Ast["OqlQueryStatement and diagnostics"]
    Ast --> Logical["Query semantics or index-DDL validation"]
    Logical --> Physical["DocumentPlanner access path or catalog operation"]
    Catalog["Collection and index catalog"] --> Physical
    Physical --> Execute["DocumentPlanExecutor"]
    Data["Snapshot-visible documents"] --> Execute
    Execute --> Result["Query rows or command result"]
```

| Component or assembly | Responsibility |
| --- | --- |
| `Database.Documents` | Engine, bound sessions, CRUD, OQL query/index-DDL plans and execution, document protocol family, builder extension |
| `Database.Documents.Language` | Profile, parser, AST, stable diagnostic locations |
| `Internal/Catalog/` in Database.Documents | Versioned collection/document/index metadata and transactional index maintenance |
| `Storage/` in Database.Documents | Explicit JSON validation, stamped metadata/chunk records, kernel record-space adapter |
| `Database` and child roots | Shared contracts, transaction coordinator, lock manager, WAL, pages, B+Tree |

The engine references the model language package and the Database root. Its Catalog component
uses Documents Storage and shared indexing/transactions, never engine types.
There are no Hosting references.

## Repeated statements (#1538)

Each open `DocumentDatabase` keeps the statements that its sessions ran, so a repeated text is
parsed once. An embedded session and a server session look the text up in the same place. The key
is the whole text by ordinal comparison, so an application gains by passing values as parameters.

| Part of an execution | Repeated statement |
| --- | --- |
| Syntax tree and diagnostics | Kept from the first execution |
| Logical plan of each SELECT: predicate, projections, grouping, ordering, window plan, and whether it [reads its documents](#selects-that-the-catalog-answers) | Kept from the first planning that succeeds |
| LIMIT and OFFSET | Computed again, because they can read a parameter |
| Parameter snapshot and the check for missing names | Runs again |
| Collection and index lookup, access path, estimates | Runs again on the snapshot of the operation |
| Writes, index DDL, MERGE branches, EXPLAIN | Planned again from the kept tree |

`DocumentStatement` therefore holds nothing that comes from the catalog, from a snapshot or from a
parameter value. DDL has nothing to invalidate: the next execution finds the new index, misses the
dropped collection, or reads the collection that took the name, and an older snapshot still finds
its own. The access is worth choosing again, because it depends on the values: an IN list, a range
and the estimates of competing indexes all read them. The functions of an engine and its parser
options are fixed when it is built, and a permission is checked by the session at each execution, so
neither is part of the key.

A SELECT that planning rewrites has no kept logical plan, because every planning builds a new node:
a nested SELECT that reads its FROM from a name of an outer query, and the source of a MERGE.

Several executions read one statement at the same time. The tree and the logical plans have no
state that an execution changes; evaluation caches belong to the execution. A caller that passes
a tree of its own (`DocumentQueryRequest`) takes no part, because the text of a tree does not
identify it. A text with an error is not kept, so its diagnostics come from the parser every time.

The store is `DatabaseStatementCache<TEntry>` in the root's
[shared source](../../Assimalign.Cohesion.Database/docs/DESIGN.md#shared-statement-store-1538), with
its limits: 128 statements and 16 MiB of estimated weight for each open database, no statement over
2 MiB of weight and no text over 40,960 characters. The weight of a statement is what the parser
allocated for it plus its text. That is an upper bound for the tree, and it leaves room for the
logical plans, which mostly point into the tree.

## Sessions and authority

Collection operations exist only on the session (owner decision 32 of 2026-10-06):
`DocumentDatabaseSession.CreateCollectionAsync`, `GetCollectionAsync`, `DropCollectionAsync` and
`GetCollectionsAsync` use that session's active transaction, as OQL statements do; without one,
each runs in an automatic statement transaction. Until decision 32 the database carried
session-less copies that always ran automatic transactions. The engine has one writer at a time,
so a write through one of them while the caller's own session held an explicit transaction's
writer lock waited for that transaction, and a caller that awaited it before ending the
transaction waited until the call's token was canceled. With the session as the one entry point
that self-wait cannot happen. `session.Database` is the unbound database. Disposing it
closes the database for every session, never the
session itself. Once that close ends the engine forgets the database, so a later
`OpenDatabaseAsync` opens it again from its files ("Lifecycle and durability", owner decision 33).

Collection CRUD always takes a `DocumentDatabaseSession`; a collection rejects sessions from
another database. A handle obtained through a session remains bound to that specific session and
fails once it closes. Collection names are database-local, case-sensitive names;
OQL sources are database-local, with no general database qualification or server commands.
The inherited `DatabaseInstance.Engine` lifecycle reference is the root API;
executing OQL or CRUD never interprets it as session authority over other databases.

Each statement uses one `TransactionContext`. Automatic operations commit on
success and roll back on failure. Explicit transaction operations leave commit
to the caller. Except for undo limit refusals, failure aborts the explicit transaction, which
then refuses ordinary statements until the caller ends it, as
[Failed statements in explicit transactions](#failed-statements-in-explicit-transactions-1225)
describes.
Snapshot isolation fixes the read horizon at transaction start. ReadCommitted
captures one statement snapshot and pins its retention horizon for the statement.
Serializable is rejected rather than silently weakened.
Statement pins use `TransactionCoordinator.BeginSnapshotPinAsync` (#1351), retaining their
manager registration, fixed snapshot and existing rollback/disposal release paths. Pins remain
in the current-transactions gauge but move none of the begin, commit or rollback rates and
emit no Verbose kernel lifecycle events. A real explicit rollback still counts. Read-only pins
append no lifecycle records (#1280); registered statement snapshots are outside this change.

The shared lock manager serializes writers per logical database. Before changing
a document, collection, or index, the operation compares its snapshot with the
latest state under that lock. Committed contexts are excluded from the in-flight set even
while the coordinator still tracks them: the manager marks them committed before releasing
the writer lock, and the coordinator untracks them afterward. A deterministic commit-event
gate pins that handoff for both UNIQUE arbitration and stale-document conflicts (#1135).
An intervening change is a
[write conflict](#write-conflicts-1470). A commit or rollback the transaction kernel
refuses or aborts crosses the model boundary the same way (see "Failed statements in
explicit transactions" below for the end contract). An operation that ends up granted
the writer lock after its transaction ended gives the grant back through the
coordinator's lock manager, which leaves that release to the transaction manager while
the manager still tracks the transaction: a rolled-back transaction whose undo the
kernel had to defer keeps the writer lock until the version-purge pass completes the
undo (#1226, `Database.Transactions` DESIGN.md, "Ending a transaction"). Reads stay
snapshot based. Catalog and
index writes use the same logical context as content chunks; rollback and crash
recovery cannot publish a partial document.

### OQL transaction control (#1725 T1)

In-process text and typed OQL requests dispatch `OqlTransactionExpression` directly on the
session before ordinary statement admission. BEGIN uses the root public transaction boundary;
COMMIT and ROLLBACK use the current transaction's public boundaries. Snapshot remains the
default, with explicit SNAPSHOT and READ COMMITTED spellings. A successful control returns a
zero-count command result. Parsing still precedes dispatch and error-recovery trees cannot
execute transaction control. Malformed text in an already faulted transaction retains CD04101.
Valid ROLLBACK recovers it; COMMIT reports CD04101, commits nothing and ends it.

Nested BEGIN reuses CK04004 and aborts existing work, following Graph's failed-control policy.
Only that nested-BEGIN refusal aborts existing work. An overlapping BEGIN refused with CK07003
leaves the successful BEGIN's transaction active, even if it registers before the refusal unwinds.
COMMIT/ROLLBACK without a current transaction reports CD04104. OQL collection and index DDL,
including conditional no-ops, reports CD04105 inside an explicit transaction and aborts it before
catalog mutation. C# collection operations keep their existing transactional API contract.
DDL refusal follows [SQL++ transaction restrictions](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/partials/n1ql-language-reference/transaction-restrictions.adoc#L1).
SAVEPOINT, RELEASE and ROLLBACK TO execute through the root; SET TRANSACTION remains deferred. The language's DIALECT records exact spellings.

The connection owns its transaction. Each Execute or Command ends with Ready after
Complete or Failure. Ready reports Idle (I), Active (T) or Failed (E) and zero retained state.

Semantic Command validation and wire response encoding also belong to the failed-statement
contract. A blank command collection, an oversized Put response preflight, or a query serialization
failure aborts active explicit work before Failure and Ready E are sent. Command admission checks
an already failed transaction before preflight, preserving CD04101. The server reuses the session's
internal failure cleanup; no public API or assembly boundary changes.

The single server pump owns session access. On the client, lock order is the typed wrapper's
operation lock then shared lease admission lock; pool locks and storage latches are never taken
there. The lease releases its lock before I/O, cancellation, joining and pool return. Return joins
the last exchange before reset, and reset performs no I/O under the pool lock. Disconnect cancels
the pump and session disposal undoes pending work before releasing storage locks. Counter-driven
non-parallel stress covers cancellation, disposal, abort, rejected overlap and repeated teardown.

Ready status follows PostgreSQL's end-of-cycle reporting (src/backend/tcop/dest.c:256–282 and
src/backend/access/transam/xact.c:5055–5095). Complete is the statement acknowledgement; bounded
status cleanup ignores subsequent caller cancellation. A disconnect before acknowledgement leaves
COMMIT outcome unknown; cleanup never retries COMMIT or promises to undo committed work.

| Code | Condition |
| --- | --- |
| CD04104 | COMMIT or ROLLBACK without an explicit transaction |
| CD04105 | OQL DDL inside an explicit transaction |

Transaction cleanup continues to follow PostgreSQL's interruption protection in
`src/backend/access/transam/xact.c:2854-2861`. RavenDB's
`src/Raven.Server/Documents/TransactionMerger/AbstractTransactionOperationsMerger.cs:368-374`
disposes failed merged work before retrying independent operations; it informs atomic failure,
not this interactive session protocol. No reference-engine code was copied.

### Failed statements in explicit transactions (#1225)

A failed statement aborts the whole explicit transaction. This includes a write whose undo
found no room in the [transaction undo ledger](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#transaction-undo-ledger).
A file engine moves undo past 64 MiB to `RootPath/.cohesion-temp/document`, so Documents reports
CD05018 when the temporary space is full or unavailable. The message has the reason and
the charged byte count and advises committing in smaller transactions. An
auto-commit failure leaves no writes. Document writes can span separate physical
brackets. The owner retained this failure rule with named
savepoints (#1726, 2026-10-25); a failed statement is recovered only by whole ROLLBACK. Until
#1225 the session then dropped the rolled-back transaction from view, so the next statement
silently ran in autocommit and the caller's `RollbackAsync` threw. The session now follows the
contract the Graph engine set in #1188 (Graph [DESIGN.md](../../Assimalign.Cohesion.Database.Graph/docs/DESIGN.md#failed-statements-in-explicit-transactions-1188)),
with its own code, `CD04101`:

1. The failure rolls the transaction's work back at once and releases its locks, so the aborted
   transaction blocks no other writer while it waits for the caller. (When the undo itself fails,
   the kernel keeps the writer lock until its version-purge pass completes the undo; see
   `Database.Transactions` DESIGN.md, "Ending a transaction".)
2. The transaction stays the session's `CurrentTransaction` and reports `TransactionState.Faulted`.
   Every later ordinary statement on the session fails with `CD04101`: OQL text or requests, collection
   `GetAsync`/`PutAsync`/`DeleteAsync`, and the session's own collection operations
   (`CreateCollectionAsync`, `GetCollectionAsync`, `DropCollectionAsync`,
   `GetCollectionsAsync`). `BeginTransactionAsync` fails with `CD04101` too. The error names the
   original failure in its message (`Cause: ...`) and carries it as `InnerException`. A refused
   ordinary statement does not change the transaction. Text is parsed to identify transaction
   control before admission; malformed text still receives CD04101 in an aborted transaction.
3. `RollbackAsync` succeeds, leaves none of the transaction's writes, and returns the session to
   autocommit. Disposing the transaction or the session ends it the same way. A rollback of any
   transaction that did not commit may be repeated and raises nothing; a rollback of a committed
   transaction is refused. This holds when the rollback, or the session's disposal, runs while a
   statement of the transaction is still running on another thread: the kernel admits no
   physical bracket of a transaction whose end has begun and waits for the one already applying
   before it undoes the transaction (Transactions [DESIGN.md](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#ending-a-transaction-under-a-running-statement)),
   so the running statement fails with `DatabaseTransactionAbortedException` and writes nothing
   that outlives the rollback. A statement still waiting for the writer lock fails at once.
   A statement that only reads needs a check of its own. The rollback, and the close of the
   database, take the documents back before the kernel transaction leaves `Active`, so the
   statement finds fewer documents, or a part of one. The operation checks when it completes that
   its transaction has not begun to end, and otherwise fails with `CK04002`, as it does when it
   notices the end earlier. A closed session gives `CK07004` and a closed database
   `ObjectDisposedException`. The same error replaces a failure of the statement itself, such as
   `CD06104`, which may only describe what was taken back. That failure becomes the inner
   exception of a coded error, except a storage or damage failure, which the layers above would
   find there and report instead. Damage that is real is reported by the next statement that reads
   it. A cancellation, a timeout, an abort by the kernel and an offline storage keep their own
   errors, also when the close of the database has already ended the statement's transaction. `EnsureActive`, which runs for every document, still only looks at the state
   of the kernel transaction and takes no lock.
   `DocumentResultAfterEndTests` ends the transaction between two documents.
4. `CommitAsync` fails with `CD04101`, commits nothing, and ends the transaction (`RolledBack`).
   It keeps that answer after the transaction has ended some other way (disposed, or rolled back
   by the caller), so a commit never reports anything but `CD04101` for a transaction a
   statement aborted. A commit after the session closed fails with `CD04101` too, naming the
   closure ("The session closed before the transaction ended.") when no statement failed first,
   or the statement the closure aborted ("The document session closed while the operation was
   running."). A commit while a statement of the transaction still runs is refused ("An operation
   of the transaction is still running; commit after it completes.") and leaves the transaction
   active. A commit the kernel aborts throws
   `DatabaseTransactionAbortedException` and leaves the transaction `Faulted` and ended.
5. Every failure of a statement that started counts: parse diagnostics of text the session parses
   or of a typed request, planning and execution errors (an unknown collection, a stale expected
   version, a document whose indexed value outgrows the 1,024-byte index key, or any OQL collection
   or index DDL inside the explicit transaction), ownership
   refusals, kernel aborts such as snapshot conflicts, and cancellation while the statement runs,
   including a wait for the writer lock. Failures that come before a statement starts leave the
   transaction unchanged: argument validation (a null, empty or whitespace id, collection name or
   statement text), the typed `CreateCollectionAsync` and `DropCollectionAsync` refusal of a
   `COHESION_SCHEMA` name, a session of another database, a request that carries no OQL
   statement, and the refusal of a second concurrent operation on the session.
6. Autocommit statements are unaffected: a failure ends only its own statement transaction.
7. A rollback or commit observes its cancellation token only before it starts: a token canceled by
   then throws `OperationCanceledException` and leaves the transaction as it was. One that has
   started runs to completion (PostgreSQL holds interrupts through `AbortTransaction`,
   `backend/access/transam/xact.c:2854-2861`), and it always ends the transaction (#1226): the
   transaction kernel completes a started rollback whatever fails (a lost abort record is ignored,
   and a failed undo is retried by the kernel with the writer lock held), and it aborts a commit it
   cannot complete. Until #1226 a journal or storage failure could leave the context active behind
   a failed rollback, and the session kept the transaction `Faulted`, refusing work with
   `CD04101`, until a later rollback completed; that end-failure state is gone, as it is in Graph.
   The kernel still refuses a rollback before it starts while the database closes
   (`ObjectDisposedException`: the manager's disposal flags itself before it claims any end, so
   every end refused during the close fails this way). The context then stays active only until
   disposal's own abort ends it: the session refuses statements in the ended transaction ("being
   committed or rolled back; start the operation after it ends."), another `RollbackAsync` fails the same way while the close runs
   and is accepted once the close's abort ended the context, and a `CommitAsync` commits nothing:
   it fails with `ObjectDisposedException` while the database closes, or reports the `Faulted`
   state once disposal's abort ended the context.

Kernel failures cross the engine boundary translated (the area error policy): a deadlock as
`DatabaseTransactionDeadlockException`, a kernel abort as `DatabaseTransactionAbortedException`,
and a commit whose record was written but could not be made durable as
`DatabaseTransactionCommitUnconfirmedException` (the transaction is `Committed`; only its
durability is unconfirmed, `Database.Transactions` DESIGN.md), never as the kernel's own
exception types, for statements and for every end of the explicit transaction alike: commit,
rollback, disposal, the session's closure, and the abort a statement failure starts. One translation (`DocumentDatabase.TranslateKernelFailure`) serves them
all. The unconfirmed commit's Diagnostics carry the model's code on every path, the explicit
commit and an automatic statement's own commit alike (owner decision 24 of 2026-10-06, #1272):
`Database '{name}' went offline while a transaction was committing: ...`, built by the
root's `DatabaseTransactionCommitUnconfirmedException.Create(code, database, cause)` with the
kernel's `TransactionCommitUnconfirmedException` as its inner exception. Storage failures still surface as the
storage child root's exceptions. Since phase 4 of the concrete-types plan the end state machine
this section describes is the root `DatabaseTransaction` base's, and the session state, the "already active" check and the
one-statement hold are the root `DatabaseSession` base's; the model supplies `CD04101`,
`CD06102`, the kernel calls and this translation ([Concrete types](#concrete-types-concrete-types-plan-phase-4-1260)).

The explicit-transaction lifecycle, where Faulted is the new state:

UndoPending is a recovery path also reported as TransactionState.Faulted; it does not
represent an ordinary statement-aborted transaction. Only its named rollback retry or whole
rollback recovers it, as described in the savepoint contract above.

```mermaid
stateDiagram-v2
    state "Faulted: incomplete undo" as UndoPending
    [*] --> Idle
    Idle --> Idle: autocommit statement succeeds or fails
    Idle --> Active: BeginTransactionAsync
    Active --> Active: statement succeeds, or fails before it starts
    Active --> Faulted: statement fails and its transaction's work is rolled back
    Faulted --> Faulted: statement or BEGIN refused with CD04101
    Active --> Idle: CommitAsync (committed, or aborted by the kernel), RollbackAsync, or DisposeAsync
    Faulted --> Idle: RollbackAsync, DisposeAsync, or CommitAsync failing with CD04101
    Active --> UndoPending: partial undo fails
    UndoPending --> Active: ROLLBACK TO retained or outer scope
    UndoPending --> UndoPending: other work refused with CK04009
    UndoPending --> Idle: ROLLBACK or DisposeAsync
```

The reference engines agree on the outcome. PostgreSQL aborts the whole block on any error
(`TBLOCK_ABORT`, "failed xact, awaiting ROLLBACK", `backend/access/transam/xact.c:171`) and rejects
every later command but COMMIT and ROLLBACK before parse analysis with SQLSTATE 25P02
(`backend/tcop/postgres.c:1150-1164`); Neo4j refuses work in a terminated transaction
(`community/kernel/.../coreapi/TransactionImpl.java:529-535`), accepts repeated rollbacks
(`community/kernel/.../KernelTransactionImplementation.java:1184-1194`) and fails a commit of a
transaction it rolled back (`KernelTransactionImplementation.java:1206-1210`, `1291-1303`). COMMIT
follows Neo4j, not PostgreSQL's silent ROLLBACK tag (`xact.c:4133-4139`): a caller awaiting
`CommitAsync` must not see success when nothing committed. RavenDB, the document-model reference,
has no interactive server transaction; its all-or-nothing unit is one client command or batch.
Its transaction merger groups independent requests into one write transaction and, when that
merged transaction fails, disposes it and reruns each request on its own
(`src/Raven.Server/Documents/TransactionMerger/AbstractTransactionOperationsMerger.cs:368-375`,
`391-394`); each rerun gets its own write transaction, disposed uncommitted when the command
throws (`AbstractTransactionOperationsMerger.cs:906-916`). A failed request therefore commits
nothing of its own, and the merge never makes one request's failure another's. Citations are to
PostgreSQL `85f55534e80`, Neo4j `54a7dcf7c25` and RavenDB `83399cb8bc8`.

Documents wire commands use the connection-owned explicit transaction when present, otherwise
an automatic statement transaction (`DocumentTransactionTextWireTests`).

Collections created by these APIs or OQL `CREATE COLLECTION` have `DatabaseObjectOwner.Adhoc`. A collection
directly marked `Schema` refuses `DROP COLLECTION`, `CREATE INDEX`, and `DROP INDEX`,
with `DatabaseObjectLockedException` naming the collection, owning schema, and requested
operation. Document contents remain mutable. There is no
compiled-schema provisioning authority in this engine.

## Documents engine diagnostic codes (#1103)

Child-root storage and catalog failures cross the engine boundary as DatabaseException with
Error entries in Diagnostics and the original InnerException (#1247). Offline and common
CK06003 corruption translations take precedence. A failed operation aborts an explicit
transaction; after rollback the in-process session remains usable. The Documents wire returns ExecutionFailure with the carrier and serves the next statement.


Planner failures are `DatabaseException` instances with structured `Diagnostics`, an Error
severity and the offending expression's Start/End/Line when its AST has a location. Their
Message contains no code prefix. The Documents family is `CD#####`; paging deliberately uses
CD00007 for the same count rule at parse and plan time:

| Code | Meaning |
| --- | --- |
| `CD06102` | Storage went offline during open or while the database was in use |
| `CD06103` | Unfinished creation, a missing sidecar or unrecoverable data. |
| `CD06104` | Storage operation failure, including denied access, an ordinary index failure during create or open, or storage going offline during creation |
| `CD06105` | Malformed or unsupported catalog/index metadata |
| `CD05001` | Invalid statement, index definition, expression or grouping context |
| `CD01002` | Collection does not exist |
| `CD01003` | Duplicate projection name; use unique aliases |
| `CD02008` | Invalid value or parameter, including invalid Unicode in a document string or property name and malformed PUT content |
| `CD03010` | Collection already exists (PostgreSQL SQLSTATE 42P07) |
| `CD03011` | Collection is owned by the declared schema and cannot be dropped through a session |
| `CD03012` | INSERT found an existing key, or INSERT/UPSERT repeated a key in one statement |
| `CD02013` | Invalid evaluated LIKE escape or a pattern ending in its escape character |
| `CD01014` | DISTINCT ORDER BY expression is absent from the projection |
| `CD05015` | A query/RETURNING constructor, SELECT projection or result formatter exceeds the 256-level serialized result limit, including the row wrapper |
| `CD05018` | The parameters or the stored document of one request, or retained sources, ordered candidate buckets, groups, compound state, pending mutations, the document that indexes read during a write, RETURNING results, window buffers or aggregate values exceed the statement memory budget |
| `CD05020` | Expression evaluation, nested queries, MERGE target lookups, key joins, compounds or window comparisons and frame visits exhaust the shared work budget |
| `CD05024` | Replaying registered aggregates or volatile aggregate arguments exceeds 1,000,000 frame-member visits in one statement |
| `CD05021` | Planning, EXPLAIN or evaluation needs more execution stack than the executing thread has left; the statement fails and the session stays open |
| `CD05023` | Two selected MERGE inserts have the same destination key |
| `CD01046` | Two selected MERGE updates or deletes bind the same target identity |
| `CD00011` | ALL/DISTINCT applied to a scalar or star call |
| `CD00013` | NULLS without FIRST or LAST |
| `CD00014` | IN subquery requires RAW/VALUE (direct SELECT or compound, including a parenthesized first operand) |
| `CD00015` | Derived FROM subquery requires an alias |
| `CD01033` | FROM expression has no explicit alias or implicit field name |
| `CD01034` | Unbound variable in a FROM expression without an input-row scope |
| `CD01035` | Invalid key-join binding scope or ambiguous/invalid joined META receiver |
| `CD01040` | An unavailable ON KEY target binding, unnamed MERGE AST root or invalid metadata receiver |
| `CD01036` | VALUES references its destination binding without a source row or local declaration |
| `CD01037` | ORDER BY over an all-RAW/VALUE compound has no named result members |
| `CD01038` | Compound ORDER BY references an unbound result member, metadata or star |
| `CD01029` | Direct call AST has an invalid aggregate quantifier or quantifier target |
| `CD01032` | Direct ordering AST has an invalid null placement |
| `CD05019` | Serialized RETURNING value exceeds 256 levels, including a named projection wrapper |
| `CD02016` | Invalid UPDATE target or an incompatible object/array shape or index |
| `CD01017` | UPDATE targets duplicate or prefix-overlap after alias normalization |
| `CD02018` | UPDATE exceeds storage's 128-level depth or produces another JSON format error after Unicode validation |
| `CD02019` | A scalar function argument is outside its domain (SQRT, POWER or a fractional ROUND/TRUNC scale) |
| `CD03020` | A UNIQUE index found a duplicate valued scalar key (23505) |
| `CD02021` | A UNIQUE key contains an array or object |
| `CD03022` | An index has fewer than one or more than 32 paths |
| `CD01023` | A direct SELECT or MERGE AST repeats a binding name, or a SELECT/DML AST supplies an empty binding name |
| `CD01039` | A direct MERGE AST has an invalid source, form or action shape |
| `CD03024` | Index already exists |
| `CD03025` | Multiple array keys, a UNIQUE array index, or IncludeMissing with a leading array key |
| `CD03026` | Encoded index definition exceeds the 8,092-byte catalog record limit; refused before building postings |
| `CD03027` | Array index expression is outside the restricted source, projection or WHEN grammar |
| `CD03028` | Array index WHEN exceeds 32 levels or 128 predicate nodes |
| `CD01028` | Array projection or WHEN path does not start with its element variable |
| `CD02027` | Array index WHEN constant is not a supported scalar literal |
| `CD02028` | Join/NEST key is neither a string, NULL nor MISSING |
| `CD01025` | Index does not exist |
| `CD01026` | A directly constructed RETURNING projection has an empty output name |
| `CD01027` | A directly constructed comprehension has an empty variable name |
| `CD02026` | Index key or tagged full-text term exceeds the shared 1,024-byte limit |
| `CD01058` | SEARCH requires a covering full-text index |
| `CD01059` | Invalid SEARCH receiver or filter context |
| `CD01060` | SEARCH_SCORE has no valid matching search in this query block |
| `CD02029` | Invalid search argument, index options or vector metric |
| `CD02030` | Malformed query text, query limit or prefix expansion limit |
| `CD02031` | Analyzed document exceeds the vector payload limit |
| `CD02032` | Point outside a planar index extent during build or write |
| `CD02033` | Malformed planar query shape |
| `CD02034` | Invalid GeoJSON query geometry or metre threshold |
| `CD03029` | Unsupported full-text, vector, planar or geospatial index key, option placement or clause |
| `CD03030` | Unknown full-text analyzer |

`DocumentQueryRequest.FromOql` and a directly constructed typed query with parse errors
throw `DatabaseParseException` carrying the complete, ordered parser diagnostics and the
existing first-error Message. No recovery AST reaches the planner. The Documents
server reads `DatabaseException.Diagnostics` for every database exception, including parse,
plan, evaluator and system-collection rejections. Failure carries the diagnostic list and plain message. Parser exceptions carry every parser diagnostic. Failed results likewise
carry their diagnostics through the exception used by the terminal Failure path.

## OQL query and DDL semantics

### Catalog introspection

Collections are discoverable through `GetCollectionsAsync`, `GetCollectionAsync`,
and these virtual OQL sources.

| Source | Document properties | Cardinality |
| --- | --- | --- |
| `COHESION_SCHEMA.INDEXES` | `COLLECTION_CATALOG`, `COLLECTION_NAME`, `INDEX_NAME`, `PATH`, `PATHS`, `IS_UNIQUE`, `INCLUDE_MISSING`, `INDEX_KIND`, `ANALYZER`, `DIMENSION`, `SIMILARITY`, `MIN`, `MAX`, `BITS` | INDEX_KIND is BTREE, FTS, VECTOR, PLANAR or GEO. ANALYZER is the FTS analyzer name. DIMENSION and SIMILARITY hold vector options. MIN, MAX and BITS hold planar options. Inapplicable options are NULL. One document per visible definition; PATHS is the rendered key array, PATH its leading element, and both flags are the actual values |
| `COHESION_SCHEMA.OBJECT_OWNERSHIP` | `COLLECTION_CATALOG`, `COLLECTION_NAME`, `OBJECT_TYPE`, `OBJECT_NAME`, `OWNER`, `OWNING_SCHEMA` | One document per visible collection; `OBJECT_TYPE` is `COLLECTION` |
| `COHESION_SCHEMA.COLLECTIONS` | `COLLECTION_CATALOG`, `COLLECTION_NAME`, `OWNER`, `OWNING_SCHEMA`, `INDEX_COUNT` | One document per visible collection. The count includes its visible index definitions |
| `COHESION_SCHEMA.FIELDS` | `COLLECTION_CATALOG`, `COLLECTION_NAME`, `FIELD_PATH`, `FIELD_DEPTH`, `DATA_TYPE`, `DOCUMENT_COUNT`, `SAMPLED_DOCUMENTS`, `IS_SAMPLE_COMPLETE`, `IS_PATH_LIST_COMPLETE` | One document per sampled collection, field path and JSON kind |

`COLLECTION_CATALOG` is the bound database name. `OWNER` preserves SQL's `Adhoc`
and `Schema` values; `OWNING_SCHEMA` is the schema name or JSON null. Documents
enforces ownership on the collection: index DDL checks that collection's owner.
The index metadata has no independent ownership, so the ownership source reports
collections and does not invent an index owner. Index paths retain the catalog's
canonical document-path spelling; physical generation IDs and B+Tree pages remain
internal. PATH/PATHS preserve document-relative keys, including leading fields named after the
collection, so replaying CREATE INDEX binds the same fields.
`FIELDS` infers a bounded field catalog when queried. Collections have no enforced
field schema, and writes record no inferred field metadata.

The `FIELDS` bounds are `SampleDocumentLimit` (1,000 documents per collection),
`SampleDepthLimit` (16 path steps) and `SampleRowLimit` (4,096 path-and-kind
pairs per collection). A thousand documents gives the sample a fixed read ceiling
per collection. The depth and row bounds cap traversal of nested values and retained
path state. The catalog selects the first visible identities in ordinal primary scan
order with a bounded heap. One pass over their content builds all rows for the
collection. The row cap admits pairs in scan and JSON encounter order. An unseen
pair beyond the cap clears `IS_PATH_LIST_COMPLETE`. Already recorded pairs continue
counting at most once per document. `IS_SAMPLE_COMPLETE` reports whether the scan
covered all visible documents. The
[OQL dialect](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#system-collections)
defines the path spelling and kind names.

Direct `COLLECTION_NAME` equality conjuncts in WHERE, and IN conjuncts with string
literals, restrict collection lookups before sampling. The ordinary predicate still
runs against each emitted row. The statement memory budget covers catalog sample
staging, each input's UTF-8 buffer, path scratch, retained counts and row construction.
Reservations precede those allocations and release as the corresponding state expires.
Each sampled document consumes statement work, shared with nested execution when
present. The sampler checks cancellation between documents. Memory and work
exhaustion fail with CD05018 and CD05020 respectively.

The sources are document shaped: `SELECT *` returns one JSON document per entry,
and ordinary projection, aliases, parameters, filtering, grouping, aggregates,
and ordering use the same evaluator as stored documents. For example:

```sql
SELECT INDEX_NAME, PATH FROM COHESION_SCHEMA.INDEXES
WHERE COLLECTION_NAME = 'items' ORDER BY INDEX_NAME

SELECT OBJECT_NAME, OWNER, OWNING_SCHEMA
FROM COHESION_SCHEMA.OBJECT_OWNERSHIP
```

This follows the existing choice to put document index DDL in OQL and keeps the
frozen database interface unchanged. The system-source names are case-insensitive;
their JSON property names are case-sensitive, as with all document paths. Only the
reserved `COHESION_SCHEMA` qualifier is accepted: it names a source in the session's
database, never another database. Ordinary `other.items` remains invalid. Quoting
the entire system-source name also identifies the same reserved source.

Every query computes documents directly from the same transaction catalog snapshot
used by the statement. Snapshot transactions retain their read horizon, while own
uncommitted catalog writes are visible. Subsequent statements observe committed
catalog changes according to their isolation level. No metadata copy, content record,
or synthetic collection is stored, and existing collection listing stays unchanged.

The sources are read-only. `INSERT`, `UPSERT`, `UPDATE`, `DELETE`, `MERGE`, `CREATE COLLECTION`,
`DROP COLLECTION`, `CREATE INDEX`, and `DROP INDEX` targeting a system source, and
`CreateCollectionAsync` or `DropCollectionAsync` using a reserved system name,
throw CD04004 with `System collection '<canonical source>' is read-only.`
before ordinary catalog lookup or mutation. Virtual sources do not provide mutable `DocumentCollection` handles.

### Nested SELECT execution context (#1731, OQ-Q1)

DocumentNestedPlan owns the root statement plan and an immutable-use, reference-keyed map of
OqlSubqueryExpression to DocumentNestedQueryPlan. Planning binds every nested SELECT once,
with its own grouping, metadata and lexical scope. The scoped visitor records free outer names, preserves inner shadowing and propagates transitive captures to deeper queries; only deterministic queries with no outer dependencies cache.
A repeated statement keeps its logical plans, and every execution chooses the access of the root
and of each nested query again ([Repeated statements](#repeated-statements-1538)), so
CREATE/DROP INDEX cannot retain stale access.
Captured outer paths are constant within one inner grouping invocation; grouping validation
permits them in projection, HAVING and ordering while preserving local grouping restrictions.
Scalar/array access constraints and ordered-index presence/domain proofs exclude resolved outer
bindings: a path of an outer document is never the path of a key of the inner one. Its value limits
what a run reads, see [Values of an outer document](#values-of-an-outer-document).
DocumentSourceName supplies one explicit or implicit alias to evaluation, captures, metadata,
DML targets/values, grouping, DISTINCT, ordered-index proofs, index bounds and EXPLAIN (#1767).
Own and captured paths normalize identically: items.g in FROM items reads g. A self-named field
is accessed through items.items.g or d.items.g with FROM items d. System sources use their final
segment as written, including synthetic-star and GROUP AS wrapper keys. The plan's existing
query copy retains the resolved name, so group members and expression
equivalence comparisons reuse it without allocating a system-name substring.
META validation and identity lookup use this same name; only a different receiver searches joined/captured frames.
An order by the document id needs no sort (#2323). It is recognized for the local source only, as
META().id or META(local_source).id. Captured metadata is constant and keeps ascending inner identity
ties. Metadata equivalence compares receiver bindings.
Captured expressions are also checked against every enclosing grouped scope, including captures
under inner aggregates and in FROM. Only group keys, group bindings and the enclosing aggregate's
row inputs remain visible; hidden source paths use the direct-reference CD05001 refusal. GROUP AS
captures in that aggregate's row input retain CD01031. The visitor matches complete group keys
before their components and preserves inner source, comprehension and projection-alias shadowing.
A path that goes on behind a key is visible too, because the value of the key determines it. The
grouping records the first such key and the first step behind it, and the evaluator applies the
other steps to the value that the group keeps, so no row is needed for it. Only a subquery reads the
part from the first row of the group, as it reads the key itself. An order key that is such a part
gets a buffer of its own, because the group and its key are released after their turn.
Repeated subquery group keys also compare their free receiver bindings across enclosing scopes;
identical text cannot prove a key after a captured UNNEST/comprehension binding is shadowed.
This follows the SQL++ rule that grouping hides original objects
([GROUP BY](https://docs.couchbase.com/server/7.6/n1ql/n1ql-language-reference/groupby.html#group-as-clause))
and PostgreSQL src/backend/parser/parse_agg.c:1427-1514's level-aware grouping check.
One planning visitor rule mirrors ORDER BY execution: a standalone projection alias substitutes
its projection expression, other direct expressions use the grouped row scope, and only nested
SELECTs receive projection aliases. Comprehension/quantifier frames inside the ordering expression
shadow those aliases. Captured names that are also this query's own source or UNNEST variable
remain subject to local grouping validation. Array-scope planning carries outer-name iterator
state only for correlated queries; ordinary ANY and UNNEST plans retain their original allocation bytes.
The Documents tests run without tiered compilation, like all tests of the area, so exact allocation
guards compare one optimized JIT shape in isolated and full-suite execution.
Captured source frames carry their existing row content and identity; path evaluation exposes only
the content, while META resolves stored id/version. Expression/derived rows and scalar bindings
carry no identity, preserving their NULL metadata behavior.
The wrapper exists only for statements containing subqueries; ordinary plan records stay unchanged.
The generated implicit-alias corpus compares 48 result-and-write digests per execution path over
SELECT, UPDATE SET/UNSET, DELETE, INSERT SELECT and UPSERT SELECT, including RETURNING, with
scan and indexed fixtures in process and over InMemory/TCP. Ordinary Release allocation budgets
and the unchanged OQ-Q3 correlation corpus guard the same source-binding contract.
Ordinary and nested evaluators share the resolved alias; no separate SourceName fallback remains.
An inner bare FROM items still names the collection under an implicit outer items; it correlates
only to an explicit outer alias, including JOIN/NEST declarations. Inferred UNNEST and FROM-expression
names also keep an inner bare FROM keyspace-only. OqlSelectExpression.IsAliasImplicit and
OqlUnnestExpression.Alias preserve provenance alongside the resolved name; OqlJoinExpression retains
its nullable explicit Alias beside its resolved Variable. Scope, grouping and nested-query equivalence
visitors preserve that keyspace-versus-variable distinction. This follows Couchbase algebra/from_keyspace.go:294-303
and algebra/from_expression.go:116-133 at 6d40d1dd. Standalone ORDER BY projection aliases retain
precedence.

DocumentNestedExecutionContext borrows the statement's DocumentOperation and database, parameter
snapshot, frozen function catalog and cancellation token. It never creates or completes an operation,
transaction or snapshot. EvaluateAsync receives the caller's lexical binding chain. Each evaluator keeps outer bindings separate from its local source and UNNEST frames, so stars contain only local rows. Every nested access uses ReadEntriesAsync, including
asynchronous index/intersection access; there is no sync-over-async bridge. Plain and nested SELECTs
share one executor (#2323). Without a nested context it calls the synchronous evaluator, so an
ordinary query allocates no state machine per expression.
Both evaluators call the same helpers for Boolean short circuits, binary operations, IN, BETWEEN,
CASE matching, LIKE compilation/cache/results, collection admission, quantified truth, lazy
conditional arguments and scalar invocation. One fold computes the aggregates of both ([Groups are
computed while the rows arrive](#groups-are-computed-while-the-rows-arrive-2323)).
DocumentJsonValue owns constructor serialization, MISSING handling, duplicate-key policy and
result-depth errors. Async array constructors and ARRAY comprehensions request and serialize one
value before evaluating the next; FIRST stops after its first admitted mapping. Async objects
admit each evaluated member directly into the same map helper as synchronous objects, without
pre-evaluating a list. Both retain the existing last-non-MISSING map stage before final object
serialization, including the failure order of replaced values; changing that order would change
ordinary queries. Only operand dispatch, await/iteration scheduling, lazy branch loops,
synchronous constant-constructor caching and scratch release brackets remain separate: ordinary
queries keep their original allocation path, while async release excludes statement-cache reservations.
The permanent generated parity corpus compares equivalent literal/subquery operands, including
NULL/MISSING, null/object/nested arrays, results and runtime kinds, diagnostic codes and
developer callback counts. Several-row clause pairs cover WHERE, ORDER BY, GROUP BY, HAVING,
star and UNNEST, compare normalized diagnostic spans/lines/location kinds, and assert exact
subquery-execution counts for cached, per-evaluation and skipped expressions.

Execution is lazy at the expression read. CASE, Boolean short circuits, FIRST and conditional
functions retain their original reachability, with no work, callbacks, retention or runtime errors
from an unreached subquery. Static validation remains eager. The context caches successful
uncorrelated results only when every call is a native nonvolatile function or a lazy grammar form;
NOW_STR/NOW_MILLIS and all developer callbacks disable caching transitively. Failures never cache.
LastQuerySubqueriesExecuted is an internal statement counter used by deterministic tests.

The operation owns the DocumentAggregateMemory counter. Cached deterministic arrays have statement
lifetime. Uncached subquery results have expression lifetime: filters release discarded arrays
immediately. A projection, group key, order key or expanded UNNEST row that keeps an item of such
an array copies and charges it. No list in the statement context retains uncached arrays. Each
nested query owns its temporary sources, results and conservative array serialization reservation.
Failure/cancellation unwind each reservation before operation cleanup.
Quantified predicates release each iteration's discarded scratch in finally, after the collection
has been evaluated and excluding statement-cache reservations. IN lists, CASE conditions and
skipped lazy conditional arguments release each discarded operand; ARRAY/FIRST filters already
use the same predicate bracket. Object members release expression scratch after charging their
live map value, retaining only the last non-MISSING value per key until serialization. Budget
ownership then transfers to the final object representation. Array constructors and ARRAY charge
their final JSON value; FIRST transfers the selected mapping's charge across iterator disposal.
Every returned construction stays charged until its consumer's iteration or row releases it,
including when a binary expression holds several constructed operands. Budget
regressions compare literal and correlated 8 KiB operands across 1,000 iterations under 256 KiB,
and separately preserve cached collection reservations and refuse oversized live object maps.
The deterministic 10,000-row filter test observes identical first/last evaluation peaks under a
16 MiB grant, replacing the former 8,488 retained bytes per row. Ordinary Release allocations stay
at the base budgets because outer-scope state exists only in the nested evaluator state variant.

DML predicates, SET/VALUES expressions and INSERT/UPSERT SELECT materialize all pending writes
before mutation. VALUES has no destination source row: an otherwise unbound destination name
inside a VALUES subquery is refused eagerly with CD01036, including in nested captures and META.
Local source, comprehension and quantifier bindings can shadow that name; a bare FROM may still
read the destination collection. A bare FROM naming an explicit destination alias is refused too,
including in nested subqueries, unless an enclosing local binding shadows it. Direct VALUES paths
retain CD05001 even beside an unrelated subquery; CD01036 applies only below a subquery.
The destination remains available to RETURNING.
RETURNING containing subqueries stages before writes too. UPDATE/INSERT/UPSERT
reserve each actual version from the existing durable allocator, evaluate the post-image with that
version, then pass the reserved version into the existing internal collection write path. DELETE
stages its pre-images. All nested reads therefore see statement-start data, including earlier
statements in the same transaction, and unreached RETURNING branches read nothing. Failed
statements can leave version gaps, as failed content writes already can. No version is invented,
reused or made visible before the normal transactional write. RETURNING callbacks may run before
a later storage/constraint failure; results remain private until every write succeeds. The version
array is charged with the pending buffer. This avoids retaining snapshots of whole collections.

StatementWorkBudget defaults to 10,000,000 reached expression evaluations for nested/expression-source
statements. All depths and cache hits share one context counter; unreached expressions consume no
work. CD05020 refuses before the next evaluation. Memory, cancellation, snapshot and operation
remain shared. There is no correlated memoization and no new interface, friend grant, project
reference, persisted format or wire shape. EXPLAIN records captured names beside cache policy.

Subqueries preserve zero/multiple-row SQL++ arrays, including RAW/VALUE null normalization and
object-star preservation (nonobject roots wrap under document). Star deliberately follows this
engine's top-level SELECT-star shape rather than Couchbase's alias-keyed shape. Non-RAW IN
subqueries retain the conservative CD00014 guard (owner sign-off, 2026-11-02): a direct SELECT or
compound query, including a parenthesized first operand, requires RAW/VALUE. Redundant wrappers alone keep the value-list interpretation.
This is a deliberate SQL++ deviation. Outer projection aliases are in ORDER BY's enclosing scope;
inner declarations shadow them. Qualified stars outside joined SELECT projections retain their
CK00001 refusal.
FROM references to explicit outer aliases use per-row expression scans. Unqualified fields
otherwise bind to the inner source, as in Couchbase. EXISTS
[ends its subquery with the first row](#exists-ends-with-the-first-row). It uses
Couchbase coll_exists.go:40-53; the array
contract follows subqueries.adoc:26-68 at the pinned versions linked in the language DIALECT.
PostgreSQL src/backend/optimizer/plan/subselect.c:392-410 informed the separate subplan ownership
boundary, but SQL scalar-cardinality semantics and unconditional init-plan hoisting are not adopted.
EXPLAIN shows SubqueryExpression owners, spans, child plans and cache policy without invoking
functions. Tests cover snapshot concurrency, own writes, lazy failures, caching counters, shared
budget/cancellation cleanup, reusing plans after index DDL, both transports and NativeAOT.
Before returning a SELECT projection, both evaluators validate the complete JSON depth at the
projection expression span (CD05015). The row writer owns the shared allowance rule: RAW/VALUE
and lone stars are bare (256 levels); named columns and stars beside other columns have an
object wrapper (255 value levels). This also covers JSON
returned through subqueries, functions, CASE, FIRST and aggregates without a local constructor.
Developer-function JSON receives the same projection check, even without a local constructor.
The formatter also translates its own depth refusal to located CD05015 as a last defence; the
server supplies the statement span and retains a reusable session after a terminal Failure.
Nested array/object materialization retains the same depth guard and located subquery failure.
Release measurements preserve the baseline allocations for ordinary plans, native queries and
selective scans; the statement wrapper adds no ordinary-plan fields.
Constant binding uses explicit child loops, avoiding a captured-scope allocation whose escape
behavior could otherwise change after mixed correlated workloads. Allocation guards keep their existing limits.

### Derived and expression sources (#1731, OQ-Q2)

DocumentFromPlan owns the outer logical plan and an optional derived input plan. Generic inputs
retain the expression in OqlSelectExpression.Source. PlanNested's lexical visitor validates the
source before introducing its row alias, binding outer captures and refusing otherwise unbound source variables with CD01034. Comprehension-local bindings remain valid. Planning
binds inner collections, parameters, grouping and metadata even when LIMIT 0 skips execution.
The ordinary AST and plan allocation path remains unchanged: the collection-name storage slot
also carries the optional source expression. CD00015 names a missing derived alias; CD01033
names an expression without an explicit alias or implicit field name.

SourceInputAsync, SourceMatchesAsync and StreamSourceRowsAsync form a pull pipeline. Simple
inner SELECTs lend one projected JSON row until the next MoveNext; no subquery array is created.
Each cursor owns its candidate and current-row reservations and is disposed by await using on
LIMIT, success, failure and cancellation. The outer match loop tests its window before advancing.
Filters and UNNEST remain lazy, and each nonblocking source projection is evaluated once. Dynamic
headers describe the selected page; paging precedes projection. Source stars use the existing
synthetic wrapper helper with the FROM alias, even without UNNEST. META yields NULL for rows
without stored identity. Stored collection stars and metadata keep their existing contracts.

GROUP AS and windows keep rows of the input, and so does a sorted page whose projections compute
something ([Reading in portions](#reading-in-portions-and-ranges-of-ids-2323)). A group without
GROUP AS keeps at most its first row. All of them charge the source content and the bindings that
they keep to the same CD05018 counter before the input
advances. Consecutive rows share the source content and the outer bindings that they have in common,
and those are copied and charged once. DISTINCT and every other sort keep projected rows. Temporary
projected rows, expression values and result rows have scoped owners.
The source UNNEST cursor also reserves independently generated arrays while re-reading their elements.
Only surviving final results transfer their reservation to DocumentQueryResult. Cached nested arrays keep statement ownership; uncached arrays use expression or consumer ownership. Candidate discovery uses the operation snapshot
and sees own writes. No new public execution seam, interface, reference or friend grant is needed.
EXPLAIN includes DerivedSource/ExpressionSource and the inner tree; outer ORDER BY always sorts.
After eager planning, a zero LIMIT returns an empty result with planned column metadata before
opening any stored, system, expression or derived source or running grouping, DISTINCT or sorting.
Derived input iterators enforce their own zero window before opening a cursor, even without an
outer LIMIT. This follows PostgreSQL src/backend/executor/nodeLimit.c:81-95 in the reference clone.
The deterministic LIMIT counters prove one inner content read and callback for LIMIT 1. Ordinary
Release plan, native-query and selective-scan allocation measurements retain their base budgets.

### Key joins and NEST (#1732)

DocumentJoinPlan wraps the initial stored, virtual, derived or expression source plan and resolves
each right-hand stored collection against the planning snapshot. Ordered source bindings share the
streaming expression-source pipeline, including left-to-right UNNEST cursors, correlation, grouped
captures and ORDER BY aliases. Collection and inferred UNNEST aliases are valid throughout joined
statements; explicit and implicit names share duplicate detection (CD00010/CD01023). Key expressions retain initial
FROM field fallback; a name matching a self or later binding requires an earlier-source qualifier.
The language [dialect](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#key-join-and-nest-1732-oq-j1)
records all defaults, including the NULL/MISSING lookup-NEST table, qualified stars, metadata
ambiguity and selected-window headers. Ordinary queries keep their existing execution path.
Metadata validation removes captured names shadowed by each local UNNEST, and introduces
JOIN/NEST receivers in binding order. A binding's
input/key expression sees only preceding declarations.

DocumentNestedExecutionContext owns a lazy cache keyed by collection Guid and ordinal document key.
It calls Catalog.FindDocument with the current operation snapshot and reads content inside that
operation; it never uses public GetAsync. Hits and misses are cached across aliases and subqueries.
The least-recently-used lookup cache owns at most one eighth of StatementMemoryBudget (8 MiB
by default), including NEST arrays, and makes room when the rows need the memory
([Memory that only saves reading](#reading-in-portions-and-ranges-of-ids-2323)). Eviction drops the
entire entry and its array; oversized entries bypass caching. Repeated evicted keys call
FindDocument in the same operation and snapshot.
Current cursor rows have separate conservative reservations, released when their binding frame
advances. Blocking rows charge content, stored identities and NEST arrays themselves, so cache
eviction never releases their ownership. NEST arrays are cached alongside document values.
Cache entries, keys, content and arrays reserve conservative retained bytes before allocation where
sizes are known. Evaluation/lookup/cache-hit work shares CD05020. Reservations release on success,
failure and cancellation. RavenDB uses the analogous statement loader cache in
src/Raven.Server/Documents/Queries/Results/QueryResultRetrieverBase.cs:921-931 (local reference).

Joined frames retain a DocumentEvaluationContext for stored values, so content paths, metadata,
GROUP AS wrappers and synthetic stars agree on source identity. A stage that keeps a row preserves
its id/version while owning cloned source content. A lazy MISSING source marker retains absent
stored identity in binding frames; path evaluation canonicalizes it to ordinary MISSING, preserving
existing non-join metadata behavior. LEFT JOIN's absent frame and its META are MISSING;
NEST arrays have no scalar identity. EXPLAIN inserts KeyJoin/LeftKeyJoin/KeyNest/LeftKeyNest between
projection and initial access, with collection, alias, snapshot and cache details, without lookups.
The generated nested-loop oracle and statement counters prove one lookup per distinct right-hand
identity while resident, and tiny-grant differential tests force eviction across all four forms.
Event-gated Snapshot/ReadCommitted tests pin both cached and first-time lookups during
an intervening writer commit. Both transports, the parity corpus and NativeAOT exercise the feature.
There is no new public engine interface, assembly reference, friend grant, disk or wire contract.
A condition on a joined document can limit what is read of the source that names it
([Ids of a joined document](#ids-of-a-joined-document)).

### Stored document queries

#### Array row bindings (#1136)

Each evaluation tuple carries its owned FROM value, identity/version/raw metadata and a
persistent chain of named UNNEST bindings. Quantifiers add an inner frame only while evaluating
SATISFIES; their collection expression sees the enclosing tuple. The nearest named variable
wins, then the explicit or implicit FROM alias, then document fields. Names use ordinal comparison.
FROM, JOIN, NEST and UNNEST form one binding list with unique explicit or implicit names.
The unaliased collection name is a full path binding, including duplicate checks (CD00010 in text, CD01023 for a
direct AST); quantifiers may shadow outer bindings. META on a quantified or UNNEST variable
is invalid, including a quantified name that shadows the FROM alias.

Stored and virtual sources share expansion and residual WHERE evaluation. An iterative
depth-first stage enumerates JsonElement arrays, preserving document-ID order then array
index at each binding. INNER drops non-arrays and empty arrays; LEFT emits one MISSING
binding for MISSING, NULL, scalar, object and empty-array inputs. A null element remains
NULL. Groups, HAVING, aggregate arguments and ordering evaluate these tuples; COUNT(*) is
an Int64 count of rows. LIMIT's early-stop window counts matching expanded rows and checks
before advancing to the next element, including multiple rows from the same document.
Projection aliases retain precedence in ORDER BY. Group-key and VALUE-order equivalence
distinguish a variable t from the document field d.t and preserve quantifier scope when
matching compound group keys. Persistent quantifier scope frames and UNNEST variable names
are computed once per plan; VALUE-order equivalence is also resolved before iterating rows.

With UNNEST, star constructs an object with the explicit or implicit FROM alias and each array
variable, omitting MISSING bindings. An unaliased system source uses its last segment as written
(for example, indexes in cohesion_schema.indexes). Synthetic stars use the existing whole-document
result mode and row writer, with empty RawContent, so the wire receives the constructed object.
A lone star without UNNEST still preserves stored bytes. An array variable colliding with the
implicit source name is a duplicate binding.

Quantified element results use Couchbase's true/not-true test, as recorded in the
[language contract](../../Assimalign.Cohesion.Database.Documents.Language/docs/DESIGN.md#array-bindings-and-quantified-predicates-1136).
MISSING collection operands propagate MISSING; NULL and non-array operands give NULL.
Array IN reuses #1127 structural equality, preserving the distinction from list IN and the
existing NULL-left rule even for an empty array. The Couchbase NULL IN [] difference remains
a follow-up. UPDATE and DELETE may use quantified predicates but cannot introduce UNNEST.

Scalar index collection uses top-level document conjuncts. Array index collection considers each
top-level ANY independently and eligible direct document-path UNNEST bindings; the full predicate
remains a residual after candidate deduplication and array expansion. See array access planning below.
EXPLAIN inserts Unnest/LeftUnnest nodes, naming each variable in Detail, between projection
and access while retaining the existing Select detail string.

WHERE, UNNEST and the inputs of aggregates read the borrowed root of a stored document. GROUP AS, a
window or a sorted page that keeps one of its rows copies the document once for all rows that come
from it. A group copies only the parts that are keys or that an aggregate keeps (#2323).
Without UNNEST no expansion iterator or stack is created. Path navigation keeps the root as a
JsonElement and consults variable frames only when bindings exist, avoiding a boxed root per path.
The selective-scan allocation regression allows 10% above an in-test control that reads the
same catalog/storage snapshot and filters borrowed JSON roots directly. A separate path
regression subtracts a NULL-expression control and allows Boolean leaf boxes plus 10%.
A page without ORDER BY, grouping and windows stops expansion and projection once it is complete,
whatever it projects. Constant array and object
constructors cache their owned JSON per evaluator and result-depth limit. Path navigation
does not revalidate JSON subtrees already validated by storage; parameter JSON normalizes
once per evaluator. UNNEST, quantifiers and array IN enumerate arrays without indexing them
repeatedly. Expansion checks cancellation and transaction activity for every row; predicate
and structural-equality loops also observe cancellation. The expansion method is internal for
the owning test assembly to cancel from borrowed JSON reads and verify per-element checks.
No reflection or runtime code generation is involved. No catalog, storage or wire layout
changes, format bump or upgrade path are needed for these expressions. Index records use v8
(v3 introduced array descriptors in #1530).

#### ARRAY and FIRST comprehensions (#1728)

The evaluator consumes OqlComprehensionExpression in every scalar context, including RETURNING
and registered function arguments. Collection evaluation uses the enclosing context; mapping and
WHEN receive a persistent inner binding. ARRAY streams qualifying non-MISSING mappings through
DocumentJsonValue.Array into owned JSON. FIRST stops at the first qualifying mapping, including
a MISSING mapping, and returns MISSING when none qualifies. Input propagation and WHEN Truth
match ANY. See the [dialect](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#array-and-first-comprehensions-1728).

Planner scope frames are keyed by expression and enclosing frame for both quantifiers and
comprehensions. Group-key equivalence compares the input in the outer scope and mapping/WHEN
in corresponding inner scopes, preventing a shadowed variable from matching an outer group key.
Metadata and input/function walkers traverse all children; comprehensions inherit aggregate
permission, as quantifiers do. Closed locally bound expressions qualify as VALUES constants;
functions keep their existing nonconstant rule. CD01027 refuses an empty direct-AST variable. No
interface, assembly reference, storage or wire contract is added.

Seek-bound evaluation is speculative for every constant expression, including closed comprehensions
and quantifiers. An OQL evaluation failure discards that bound; the full residual predicate retains
the error only for rows and branches that execute it. Cancellation and infrastructure failures
propagate. VALUES and constructor evaluation keep their ordinary short-circuit semantics.

Cancellation is checked before evaluation and per visited element. ARRAY uses the existing
constructor depth/decimal/encoding rules and does not cache variable-dependent mappings.
Surrounding retained-result charging includes comprehension JSON, notably RETURNING's CD05018
estimate and rollback boundary. Ordinary SELECT retains its existing memory policy.
DocumentQueryTests.Comprehensions, OqlExecutionConformanceTests and DocumentComprehensionWireTests
cover values, nested scopes, grouping, registered calls, cancellation and both transports.

#### Steps into a value (#1817)

OqlNavigationExpression reads a member, an element or a slice of the value of any expression;
the [dialect](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#steps-into-a-value-1817)
has the rules. DocumentExpressionEvaluator.Navigation.cs holds them once. The evaluator of a plain
statement and the one that runs subqueries both walk a chain of steps from its first operand and
share Member, Element and Slice. A slice copies the bytes of its elements, separators included,
without reading them.

**What a part keeps.** A part of a parsed buffer keeps the whole buffer. A row keeps the document
that a path reads, and the statement keeps its parameters, constants and cached subqueries, so a
part of those is not copied. A part of any other value, such as a call result, a slice or the
rows of a correlated subquery, is copied when it is an object or an array and leaves its chain. A
group key, a sort key or a DISTINCT value then holds the part and not what it was read from.

**Memory and work.** Beside a subquery, a chain is one bracket in the statement's memory: the
operand, the positions and the slices in between are charged while they are read, and the part
alone stays charged to its consumer. (SELECT RAW COUNT(*) FROM d.items i)[0] in a filter over a
collection therefore holds one result at a time. Each step takes one unit of the work budget
there, as every other node does.

**Planning.** A chain over constants is constant, so d.n = @list[0] and d.n IN [[1, 2], [3]][0]
seek an index. A chain that holds a subquery is a residual filter: it neither adds a bound nor
changes the access that the other conjuncts choose, and EXPLAIN lists its subquery as in any other
expression. Two chains are one group key when they take equal steps from equal operands. A column
without an alias is named after the last member.

#### Set-operation execution (#1803, OQ-S1 and OQ-S2)

Every supported compound operand retains standalone implicit-source alias and nested-subquery
correlation rules, including explicit-alias capture versus an independent collection read.
Index DDL still refuses element-rooted relative paths with CD03027, and VALUES subqueries still
refuse unbound destination capture with CD01036, including compounds (#1767).

DocumentSetOperationPlan binds two independent query plans and chooses the area's result shape
before document reads: all RAW/VALUE leaves give `value`; identical ordered named projections
give typed columns; otherwise the existing whole-document mode gives one `document` Json column.
Wildcard operands keep document mode and open result-member names. Compound ORDER BY addresses
members from either operand, independent of input collection bindings. Its evaluator captures no
outer bindings, even when a result member has the same name as an enclosing alias; async key
evaluation still uses the shared work/memory context. CD01037 rejects ordering
on all-RAW/VALUE compounds and CD01038 rejects an unbound member or source-only metadata/star.
The [dialect](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#set-operations-1803-oq-s1-and-oq-s2)
records precedence, equality, query positions and every default.

The executor reuses the source pull pipeline. UNION ALL streams each operand without an
operand-result buffer; local grouping, DISTINCT and ordering retain their own blocking semantics.
Unordered RAW/typed-column UNION ALL consumers pass cells directly, building a complete JSON row only
when a parent needs it for equality, ordering or whole-document output. Each left distinct insertion
uses one set probe before charging a new key; duplicates need no key reservation or size estimate.
A failed charge aborts the statement, so an uncharged inserted key cannot outlive the refusal.
INTERSECT/EXCEPT first build a right-side count dictionary with the same equality.
It reserves 128 bytes plus 192 bytes and the JSON ownership/token estimate per distinct key;
ALL increments an Int64 counter without retaining repeated frames. Keys are cloned before the
borrowed input advances. INTERSECT ALL decrements counts while yielding the earliest left
matches; EXCEPT ALL decrements counts while discarding matched left occurrences. Distinct forms
use right membership and the left distinct set to keep only the first qualifying representative.
The right dictionary retains keys until operator completion, even after counts reach zero.
Mutable count boxes let duplicates and ALL decrements use one lookup; only a new key
needs lookup followed by insertion. The existing per-key reservation covers the count box.
Right evaluation precedes left evaluation; LIMIT 0 returns before either source or dictionary opens.
UNION keeps first representatives in input order using the equality of grouping
([Equal values](#equal-values-are-found-by-their-hash)) on complete row values. Named MISSING
members are omitted before comparison; RAW MISSING is NULL.
Different arity or member order needs no special rejection. The equality set reserves 128 bytes,
then 160 bytes plus the existing JSON ownership/token estimate per independent retained key.
Compound sorting separately owns row values, cells, keys and stable ordinals. Result retention
owns independent cells; scoped reservations release on success, cancellation and every refusal.
All use the operation's StatementMemoryBudget and CD05018. Processing, comparisons and sorting
share the nested execution context's StatementWorkBudget and CD05020. Each top-level operand
follows standalone SELECT's expression accounting: its own subqueries, expression sources or
key joins enable it; plain collection scans remain uncharged even beside a charged operand. Sorter
wrapper exceptions are unwrapped so a coded budget refusal stays coded.

Static types widen across operand descriptors; heterogeneous columns retain the Null descriptor
through later operators, independently of genuinely all-null columns. A result column has the type
of the values that are returned, with Int64 beside Decimal promoted as in an ordinary SELECT, and
its static type when no returned row has a value (#2323). With ORDER BY and LIMIT only the first
OFFSET + LIMIT rows are kept. Without ORDER BY a complete page stops before another operand row is
pulled. LIMIT 0 preserves eager binding and parameter validation, then opens no operand, invokes no
callback and skips every blocking stage. Returned values are independently owned; no borrowed source
frame escapes.

EXPLAIN's Union/UnionAll, Intersect/IntersectAll and Except/ExceptAll parents have both complete
operand trees, a static shape, order-key count
and resolved limit/offset, without source evaluation. OqlQueryExpression is the public closed
SELECT/set family. Expression subqueries, derived FROM, INSERT/UPSERT SELECT and correlated
operands all accept that family. The mixed statement envelope stays
OqlExpression for queries, writes, DDL and transactions. No protocol or persisted format changes.

Nested planning walks each operand with independent local declarations, passes only its own free
outer names to access planning and unions those names for statement caching. A sibling's capture
cannot turn a local indexed path into an outer variable. Operand capture maps travel through
statement-local planning arguments, preserving ordinary planner allocation bytes.
Captured expression sources are normalized per operand; the executor
supplies the current outer bindings even to a plain-collection operand with correlated projections.
Grouping equivalence compares complete compound trees, operators, modifiers and tails while its
capture checks retain each operand's lexical identity. Derived sources pull complete set-row values;
expression arrays unwrap whole-document results directly. DML sources retain the area's static shape,
bind named members on heterogeneous row values and stage every write before publication. Their
omitted VALUE is the complete row value. Every retained equality/sort/output owner releases on
success, cancellation and refusal. Recursive planning, EXPLAIN and async expression/constructor paths
check execution stack before descending; the engine translates exhaustion to CD05021, aborting the
statement while keeping the session open. The parser's 128-operator path bound includes compounds
inside SELECT leaves. No wire frame or storage version changes.

DocumentSetOperationTests includes a deterministic 1,152-case generated concatenation/deduplication/multiset oracle
covering RAW values, whole documents with omitted MISSING members, and matching named projections
with typed columns. Canonical keys choose each first representative; Json cells preserve numeric
scale and member order, while generated numeric cells compare by value. A fixed typed-column trial
pins both left and right representatives through Json text and Decimal scale (3.00 and 4.50).
The same seed and generator run 288 cases over TCP. Release guards
enforce allocation ceilings for RAW/typed UNION ALL; Debug and Release enforce the same deterministic
work-counter ceiling for distinct insertion. Execution also covers exactly 128 operators and duplicate
admission at the measured memory ceiling, with a new-key refusal control and complete release.
Further cases cover NULL/MISSING/numeric/structural equality, independent operand scopes, streaming/empty windows,
static headers, cancellation and exact budget release. A controlled commit between operands
proves one statement view under Snapshot and ReadCommitted. Conformance cases and InMemory/TCP wire
probes exercise the same contract; the engine-linked NativeAOT consumer checks both transports.

#### Window stage (#1805)

Documents ports the SQL window contract over JSON without referencing Database.Sql (#1805).
Window-bearing queries use the existing statement-local async execution context even without
subqueries. After grouping/HAVING, the window path owns all rows, or all groups of a grouped select.
It shares equal-specification sorts through EquivalentPath-aware scoped expression equivalence,
computes ranks, navigation, value functions and framed aggregates, then projects, deduplicates, orders and pages.
Ordinary row methods and their closure/state-machine layouts remain unchanged. Window-only
children use separate iterators; shared NestedChildren and MERGE Children retain the base's
21 and 28 instance fields. Exact JOIN-plan and MERGE-parse guards pin window-free allocations
on ARM64 and x64; the parser differential pins base acceptance and rendered canonical text.

Window row/result bindings, dictionaries, indexes, key payloads, navigation values and output
reserve StatementMemoryBudget before retention (CD05018, no spill). Scratch unwinds at sort,
partition and expression boundaries; output alone remains charged through result disposal.
StatementWorkBudget covers expressions, partition/peer visits and sort comparisons (CD05020).
Adding OVER moves the whole statement to nested execution, so scan predicates and projections
also consume that budget. Window keys and arguments do not see projection aliases, even when
the window appears in final ORDER BY. Function kind, bucket count and navigation offset are
prepared once per function; key-free specifications skip sorting. Navigation values are retained once.
Cancellation and coded comparer failures retain their identities. LiveHeap.Read plus weak-value
checks prove completed statements release navigation objects at 256 and 2,048 rows.

Each function retains its own frame when it shares a sort. ROWS counts physical positions.
GROUPS indexes the starting position of each peer group. RANGE offset bounds each advance a
cursor through the already sorted keys. The comparison uses exact scale-28 integer coefficients
for finite OQL numbers. Offsets of Int64.MaxValue cannot wrap a physical or group position.
EXCLUDE cuts the base frame into at most three disjoint half-open intervals. Each interval's
bounds advance in window order. An empty frame from a nonnumeric current key publishes the
empty result and preserves the cursor positions for the next eligible row.

A whole-partition aggregate folds once. An unexcluded prefix can extend the ordinary built-in
accumulator. Moving COUNT and Boolean folds add and subtract counts. Decimal sums and averages
use inverse transitions only when the known absolute magnitudes guarantee that every ordinary
partial sum is exact and the ordinary result representation can be restored. Otherwise the
executor restarts the fold in window order. Statistical folds add and subtract exact moments.
MIN and MAX maintain one monotonic deque per interval. Each entry enters and leaves at most
once per interval. Equal values retain their first representation. ARRAY_AGG and DISTINCT
(except MIN/MAX) replay in window order. Each ARRAY_AGG snapshot costs the size of its output.
Subquery arguments use ordered replay on a moving frame. Registered aggregates and volatile
arguments replay changing frames, with a shared limit of 1,000,000 visited members per statement (CD05024). Boundary moves, admissions, inverse
transitions and queue comparisons consume statement work (CD05020).

FIRST_VALUE, LAST_VALUE and NTH_VALUE read a position directly under RESPECT NULLS.
Under IGNORE NULLS these functions and LAG/LEAD evaluate the argument once per partition row,
including volatile arguments. The partition reserves an array of cumulative valued-row counts
and an array of the corresponding values in window order. Two counts locate each interval's eligible
slice. Their lengths select the interval and one array lookup reads the value. Each evaluation
charges a frame visit, each output row charges one unit of shared work, and both arrays and their
payloads are released at partition exit. Zero-offset navigation reads the current row directly.
RATIO_TO_REPORT divides the current numeric value by its
frame sum and uses the whole partition when the frame is omitted, even with ORDER BY.

The partition reservation owns the GROUPS start index, RANGE cursors and numeric workspace,
and exclusion endpoints. A separate reservation owns optional moving state. COUNT(*) needs
only interval counts. COUNT(expr) and Boolean folds use two bits per partition position for
admission and truth. SUM, AVG, RATIO_TO_REPORT, STDDEV and VARIANCE also store one Decimal per
position. A deterministic expression is evaluated on its first admission and its scratch
is released once the fold records the contribution. MIN and MAX keep each interval's live
candidates in a growing circular deque. A candidate owns its position, value and payload
charge until it expires or a better value displaces it.

If a charge fails during moving-state construction, argument evaluation, queue growth or
result retention, the executor releases the moving reservation and row scratch. It replays
the current frame in order and finishes that partition by replay. Results already bound
remain valid. An unsafe decimal transition also releases moving state before replay.
Partition exit disposes all remaining reservations on success, failure and cancellation.

Work counters distinguish reads, boundary moves, admissions, withdrawals and queue comparisons.
Each RANGE cursor crosses each row at most once. Each interval admits and removes a position
at most once. An extremum can read the same position when it enters another exclusion interval.
A deque compares its tail once for each removal and at most once more per insertion. The
three interval heads supply the final extremum in window order. These operations take linear
work in the partition size after sorting.

Each partition reserves ordinary frame state and the argument array. Each fold reserves its accumulator,
DISTINCT entries, retained extremum or ARRAY_AGG members. Expression scratch covers live arguments
and the independent JSON snapshot produced by ARRAY_AGG. The fold releases transition state at
restart or completion. Scratch unwinds after each row and on failure or cancellation. The window
stage charges per-row results until projection completes. The returned result set owns its output
until disposal. These reservations share CD05018 with the rest of the statement.

DIALECT's Window stage records every default: ordinal names, MISSING/NULL partition separation,
ORDER BY null placement, unspecified peer order, Int64 rankings/buckets, Decimal distributions,
literal-only bucket counts/offsets, offset 1/fallback NULL, lazy per-row defaults and respected
NULL/MISSING values. The dialect also specifies RANGE offsets, GROUPS boundaries and exclusion.
WINDOW follows grouping/HAVING; LETTING remains unavailable. Named/copy failures are:

| Code | Condition |
| --- | --- |
| CD01041 | Empty or duplicate WINDOW name |
| CD01042 | Unknown, self or forward window reference |
| CD01043 | Invalid copied partition/order clause or direct OVER shape |
| CD01044 | Window in an invalid position or a window-only function missing OVER |
| CD01045 | Window nested in a window argument or key |
| CD01047 | The window frame start and end categories cannot form a frame |
| CD01048 | An explicit window frame has no ORDER BY after named windows are resolved |
| CD01049 | The invoked function does not accept an explicit window frame |
| CD01050 | FROM FIRST or FROM LAST is applied to a function other than NTH_VALUE |
| CD01051 | RESPECT NULLS or IGNORE NULLS is applied to a function other than FIRST_VALUE, LAST_VALUE, NTH_VALUE, LAG or LEAD |
| CD01052 | OVER is applied to a known scalar function |
| CD01053 | A parenthesized specification copies a named window that carries a frame |
| CD01054 | An offset RANGE frame resolves to more than one ORDER BY term |
| CD01055 | A RANGE offset is not a nonnegative numeric literal exactly representable as Decimal |
| CD01056 | A GROUPS offset is not a nonnegative Int64 integer literal |
| CD01057 | EXCLUDE appears without an explicit window frame |

Generated brute-force ranking/navigation cases, placement refusals, complete-partition paging,
EXPLAIN snapshots, InMemory/TCP wire and NativeAOT checks cover this stage. The MERGE source
renderer round trip draws reference/inline/empty/copied specifications, 0–2 partition/order
keys, directions, null placement, frame bounds, function modifiers and escaped names. EXPLAIN
names partition/order keys and sort-sharing groups. It includes the written or default frame
on each aggregate and value function. Ranking and navigation retain their existing detail.
Registration reserves all twelve window-only names.
No SQL internals, new references, disk or wire formats.

The dedicated window row pipeline intentionally duplicates grouping/HAVING, DISTINCT and final
ordering to protect ordinary allocation layouts. Consolidating it, including the inherited DISTINCT
node accounting, remains a follow-up; changes to shared semantics must reach both pipelines.

Window and set-operation sorting restore coded DatabaseException, ObjectDisposedException and
OperationCanceledException failures from the comparer wrapper. Session disposal at the final
retained sort key is covered directly; the set-operation wrapper gap predates the window stage.

#### Result paging (#1129)

Both stored and system collections resolve LIMIT/OFFSET in planning, before collection lookup
or document reads, including EXPLAIN and direct AST requests. Input validation visits count
parameters through the same normalization and lookup path; wire JsonElement numbers are accepted.
A bad node kind, NULL, negative, fractional, nonfinite, unsupported CLR value or out-of-Int64 count
has structured CD00007 at the operand and the same clause-specific message as bad literals.
Missing names retain CD01005. Integral finite CLR floating-point counts are accepted without
rounding; fractional inputs cannot normalize to zero or round into an integer. Counts accept signed Int64, matching SQL #1100 and superseding
the issue's original Int32 bound under the 2026-10-18 ruling. NULL and LIMIT ALL remain invalid,
diverging from PostgreSQL (src/backend/executor/nodeLimit.c:359-408).

Unless LIMIT is zero, paging runs after HAVING, DISTINCT and ORDER BY. The columns then get the
types of the values that are returned, with numeric promotion among these (#2323). Alias rewrites
retain both AST operands. Empty and zero-limit pages keep the header and the planned types,
including Int64 COUNT. OFFSET and LIMIT are added only where the sum fits, so Int64.MaxValue is
safe. The returned rows carry their original whole-document bytes. Query AffectedCount stays -1;
wire Complete's result count is the number of frames after paging. INSERT and UPSERT SELECT write
only that page.
No catalog, storage or wire layout changes are involved; no format bump or migration is needed.

Scan and seek pages follow ordinal document-ID order before filtering; groups use group-key
order. System sources enumerate by ordinal collection name. Within a collection,
`INDEXES` uses ordinal index name and `FIELDS` uses ordinal path, then data type.
ORDER BY ties preserve baseline ordinal order, so pages concatenate without gaps on unchanged
data. Writes between separate statements may shift pages; use a shared snapshot for repeatability.
EXPLAIN's select detail includes resolved limit (none when absent) and offset (zero when absent).
A query without ORDER BY, grouping and windows stops reading once its page is complete, whatever it
projects, also with DISTINCT. A completed page never evaluates the next predicate, following
PostgreSQL src/backend/executor/nodeLimit.c:153-159. LIMIT 0 skips all execution stages after static
validation and uses the planned column types without reading documents or invoking callbacks. What
the other statements read and keep is in [Reading in
portions](#reading-in-portions-and-ranges-of-ids-2323).

#### Aggregate quantifiers and native accumulators (#1729, OQ-G1)

The [dialect](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#aggregate-quantifiers-and-native-aggregates-1729-oq-g1)
defines ALL/DISTINCT and the eleven native aggregate names. A registered aggregate gets a fresh
DocumentAggregateAccumulator in each group, through #1711's NVI boundary. A native aggregate keeps a
DocumentAggregateState there, and the accumulator of a window frame wraps the same state. Native
ARRAY_AGG opts into unknown inputs, skips MISSING and retains NULL; Boolean/statistic cores skip
valued wrong kinds. Existing
SUM/AVG numeric refusal is preserved. Exact BigInteger moments at decimal scale 28 avoid
cancellation from large offsets and premature decimal overflow/underflow. The largest intermediate
is bounded by 604 bits even at Int64.MaxValue inputs, so state is independent of group size.
Sample statistics return singleton zero. VARIANCE rounds the final rational to decimal using
nearest-even rounding; STDDEV uses SQRT's decimal conversion and square-root convention, falling
back to the rational's double value when intermediate variance is not exactly representable.
The exact rational decides root overflow; if floating conversion crosses the decimal boundary, an exact midpoint comparison rounds the integral root to nearest-even. Only a final out-of-range result uses CD02007. No new public function seam,
interface, visibility grant or dependency is needed; local native configuration carries the
statement memory counter and constructor depth without exposing implementation state publicly.

The evaluator applies DISTINCT before Add, using the equality of grouping with cancellation inside
arrays and objects. It keeps one set per call and group, deduplicates 1 and 1.0 and
structurally equal objects regardless of member order. MIN and MAX need no set.
ARRAY_AGG returns independently owned JSON through the ordinary constructor writer; no input-order
promise is made. Equal native aggregates of a select share one state. Each appearance of a
registered aggregate in projection/HAVING/ORDER BY remains independent, as #1711 states. Quantified
predicates and comprehensions inherit aggregate permission and carry the enclosing group through
their evaluation; aggregate arguments still disable nested aggregates. A group folds its rows before
an element of the quantifier has a value, so an aggregate whose argument reads the variable of a
quantifier or comprehension around it is refused with CD05001. Without the check the name would
read the field of the document that has the same name.
EXPLAIN names aggregate kinds/quantifiers on Group without calling an accumulator or reading data.
PostgreSQL src/backend/executor/nodeAgg.c:888-906 also removes DISTINCT duplicates before the
transition function; src/backend/utils/adt/float.c:2937-2955 explains why stable online moments
avoid naive floating squared-sum subtraction. Cohesion uses its own equality of grouping and exact
integer squared-sum subtraction, where cancellation loses no digits; no reference-engine code was copied.

The operation-owned counter applies StatementMemoryBudget to compound equality/sort/output state, catalog identities and sort staging,
retained SELECT source rows (including JSON, IDs, raw star bytes and expanded bindings), group
keys, the rows of a GROUP AS, aggregate states, DISTINCT sets, array inputs, scratch expressions,
and projected output. It reuses CD05018 for retained statement memory exhaustion (#1753, #1097).
Source and group reservations release on every executor exit; a reservation can also own the
GROUP AS wrappers and arrays (#1729, OQ-G2). Fixed transition-state estimates include the bounded exact
statistic moments. Planning never creates this execution-only state.

A set reserves 128 bytes plus 64 bytes per entry and scalar ownership. An array input list
reserves 96 bytes plus entries/values; its independently owned JSON result is charged separately
while both representations coexist. JSON costs raw UTF-8 length plus 12 bytes per token and
128 bytes per owner, as RETURNING does. HAVING scratch releases after each predicate; projection
scratch transfers to independently charged result rows; ORDER BY values release after sorting.
Duplicate and paged-away results release their row charges. Statement completion releases remaining
charges. Budget refusal or cancellation publishes no partial result and uses ordinary rollback.
These lifetimes follow the separation of input, transition and output contexts described in the
local PostgreSQL src/backend/executor/nodeAgg.c:66-80; no reference-engine code was copied.
The limit remains a retained-storage estimate; DML pending buffers share it (#1755), while application
callback-owned state are outside these native estimates. Parser, execution-conformance and
InMemory/TCP corpora and the NativeAOT sample cover the contract.

A result row pays for each of its JSON values and keeps no more than it pays for. An object or
array from inside a document gets its own buffer, so a small projection cannot keep the rest of the
document alive. A whole source or joined document and an array or object that the statement built
fill their buffers, so rows share them: a document that is joined to many rows stays in memory
once. A lone star also keeps and pays for the original UTF-8 bytes.

A blocking stage holds its documents until the result is cut to its page, so only the rows of that
page copy their values. Order keys and window values can share the documents that their stage holds
and charges, and so can the keys and aggregates of a GROUP AS. Without GROUP AS a document is lent
to its group, which copies what it keeps, and a result row can share the copy of a key.
An UNNEST item of a temporary array gets its own
buffer, once for all rows that it matches, so it can release its siblings. An item of a parameter,
a constant array or a cached subquery shares that array, because the statement keeps it anyway.
Compound queries can share projected values because those values already own their buffers.

#### GROUP AS and group aliases (#1729, OQ-G2)

The language [dialect](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#group-as-and-group-term-aliases-1729-oq-g2)
is authoritative for wrapper shape, visibility and refusal codes. The logical plan carries optional
GroupAliases/GroupAs through the query key list. A lexical group frame distinguishes aliases
from input paths when checking grouped expressions, DISTINCT and projected ordering; inner
comprehensions and quantifiers retain their existing frames. Explicit group-term aliases bind
per-row computed keys before aggregate evaluation. The GROUP AS array binds only the group
representative, after input grouping, so aggregate row inputs cannot read it (CD01031).

Queries with group aliases track retained key/alias representations by reference identity (JSON
views use owner/element identity). A shared payload is charged once across members, terms and
groups; every key slot and alias frame keeps its overhead. A shared payload stays charged until the
statement ends, because no single group owns it. Tracking reserves 128 bytes plus 64
bytes per representation. Equal independently owned strings/JSON remain separately charged,
as do serialized wrappers and the final array. Queries without aliases create no tracking set.

Each array element wraps the FROM value, UNNEST bindings and explicit group-term aliases in an
object. MISSING members are omitted; NULL survives. Empty GROUP BY inputs produce zero groups.
Temporary wrapper owners reserve 128 bytes of list storage plus 64 bytes and the existing JSON
ownership/token estimate per wrapper. Before final array construction the group reservation
charges 128 bytes of JSON ownership, raw wrapper payloads/commas/array delimiters, 12 bytes per
token and 128 bytes of binding/slot storage. Temporary and final representations are both charged
while they coexist. The materializer transfers its successful final reservation to the group owner
without releasing the shared charge; the ordinary group reservation remains local, preserving its
base stack allocation. An array lives as long as its group: until the turn of the group is over, or
through ordering and windows when these read the group again. HAVING-rejected groups release their
array reservations immediately. Projection clones independently charge output and no group context
escapes in the returned result. Scoped reservations release on failure and cancellation before
operation cleanup. Exhaustion retains CD05018. No GROUP AS path runs for ordinary queries, whose
base allocation measurements are preserved.

EXPLAIN adds group_as and group_aliases to Group details (or system-source details), without
executing terms or reading data. CD00012 rejects GROUP AS without GROUP BY; CD01030 rejects
invalid or colliding declarations, including direct AST shape; CD01031 rejects a group array in
an aggregate row input. Existing CD05015 governs wrapper/array constructor depth and CD05018
governs retention. No new public interface, dependency, visibility grant or format is needed.
The wrapper precedent is Couchbase groupby.adoc:47-81 at c3bb1549af4887019b9983e371d9e8b4f569052c;
no reference-engine code was copied. Embedded, conformance, both transports and NativeAOT tests
exercise binding, output ownership, empty metadata, EXPLAIN and refusal/release behavior.

| Code | Grouping refusal |
| --- | --- |
| `CD00012` | GROUP AS lacks preceding GROUP BY terms; located at GROUP |
| `CD01030` | Invalid/duplicate group alias or collision with FROM/UNNEST; statement span |
| `CD01031` | Group array referenced in an aggregate's row input; path span |

#### SQL++ functions and transaction clock (#1137)

Documents.Language's public immutable OqlFunctions table declares the 46 standard executable
names (META, eleven aggregates and 34 scalars), arities, kind constraints and static result types.
Native registrations use that metadata; the frozen engine function catalog also contains application
registrations and supplies planning and execution binding. No visibility grant is added. Scalar validation
passes aggregate permission into its arguments, while aggregates forbid nested aggregates.
Grouping equivalence is checked before recursing through scalar arguments, so GROUP BY LOWER(x)
and UPPER(MIN(x)) bind correctly. Literal kinds, including JsonElement numbers and unary minus,
fail during planning; incompatible stored kinds yield NULL. Ordinary functions propagate MISSING
before NULL. TYPE and the four short-circuit conditional functions have the explicit rules in
the language table. Calls stay excluded from IsConstant and VALUES and cannot become seek bounds.

NOW_STR and NOW_MILLIS follow PostgreSQL's transaction-start rule. The engine captures one UTC
instant through EngineOptions.TimeProvider ?? TimeProvider.System before Coordinator.BeginAsync,
on explicit begin or an autocommit statement. The transaction and operation carry it independently
of Context, which ReadCommitted repins per statement. All five executing evaluator sites receive
it; clock-less validation/constant evaluators cannot evaluate calls. This aligns the internal seam
with SQL (#1120), adding no public option. Date conversion uses invariant TryParseExact with
AssumeUniversal; renderings use UTC Z and millisecond precision. Supported ISO inputs and the
T1 no-format-argument boundary are recorded in DIALECT. Out-of-range epoch dates return NULL.
The [Couchbase date reference](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/datefun.html)
supplies the string/epoch forms; the transaction clock is the recorded PostgreSQL default.

String positions and lengths count code points; predicates compare ordinally and case conversion
is invariant. SQL shares code-point LENGTH/POSITION, invariant case conversion, empty REPLACE and
half-away-from-zero ROUND. OQL's divergence is zero-based SUBSTR/POSITION and -1 for no match,
versus SQL's one-based positions and zero for no match. Results/work buffers are bounded to
1,048,576 UTF-16 units, with cancellation at least every 1024 loop iterations. Inputs have no
function-size cap: LENGTH, POSITION, CONTAINS, STARTS_WITH, ENDS_WITH and SUBSTR scan directly.
Ordinal searching uses PostgreSQL's fixed-size skip-table approach
(src/backend/utils/adt/varlena.c:1004-1070,1233-1271), with UTF-16 comparisons and cancellation
inside both pattern preparation and matching. TRIM's omitted character set is SQL++ whitespace
(space, tab, newline, form feed and carriage return), unlike SQL's space-only default; its input
scan is streamed and its distinct trim-character set is bounded. OQL rounds exact digits with
remainders. ROUND/TRUNC support negative scales and bound extreme scales before rounding
(PostgreSQL src/backend/utils/adt/numeric.c:1548-1577 also bounds scale). SQRT rejects
negative arguments with CD02019, following PostgreSQL src/backend/utils/adt/float.c:1492-1495;
POWER invalid domains use that code too. Overflow retains CD02007 and division by zero CD02006.
SQRT and fractional POWER convert the BCL double result by the digits it prints, as every
double that becomes a decimal does ([Request parameters](#request-parameters-1102)).
Nonfinite or overflowing results retain CD02007.
A function error inside an explicit transaction aborts it through the existing statement bracket.
REPLACE accepts a fourth integer count: the first n nonoverlapping occurrences, all occurrences
when omitted or negative, and none for zero (Couchbase stringfun.html#replace). A fractional
count is a CD02008 type error; a wrong-kind literal still fails planning. Unchanged results
returned directly from REPLACE's empty-pattern or zero-count path need no constructed-string buffer.
Negative-scale rounding uses the exact decimal remainder before testing the midpoint, avoiding
the double rounding that a division by the scale factor can introduce just below a midpoint.

COUNT, LENGTH, POSITION and ARRAY_LENGTH return Int64 columns holding long, as do epoch-millisecond
functions. Number, Kind, Truth, comparison, JSON constructors/writes and bare-value encoding accept
these numbers. DocumentProjection retains the static type before execution/paging (#1129), so a
zero-row grouped result keeps Int64 metadata. Documents.Client decodes Int64 header columns to long;
JSON digits are unchanged. No persisted layout or catalog-format change is involved.
Mixed Int64/Decimal projection columns promote to Decimal. In any heterogeneous column without
an Int64 header, long numeric cells normalize to decimal after grouping, DISTINCT and ordering;
this preserves embedded/client value equality without adding numeric tags to JSON. Uniform Int64
columns retain long values. JSON numeric equality and wire digits are unchanged by this promotion.

The supported clause matrix lives in the language package's
[DESIGN.md](../../Assimalign.Cohesion.Database.Documents.Language/docs/DESIGN.md).
SELECT (ALL/DISTINCT and VALUE/RAW), object/array constructors, expression/derived FROM, UNNEST, key JOIN/NEST, quantified predicates, WHERE, GROUP BY, HAVING, ORDER BY, LIMIT, OFFSET, CREATE COLLECTION, DROP COLLECTION,
CREATE INDEX, CREATE VECTOR INDEX, DROP INDEX, DROP VECTOR INDEX, INSERT, UPSERT, UPDATE, UNSET, DELETE, VALUES, UNION/INTERSECT/EXCEPT [ALL], IN, BETWEEN, LIKE and CASE are executed. OQL retains its name with a SQL++ basis.
Retired ODMG constructs are rejected positionally; general joins, deferred document mutations
and server statements are rejected with `CK00001`. Expression subqueries execute as described above.
The parser advertises only clauses this executor supports.
AST diagnostics are checked both for text requests and directly constructed requests.

Each result is one JSON value. A SELECT list desugars to a VALUE object: `e1 AS a, e2 AS b`
means `SELECT VALUE {"a": e1, "b": e2}`. In-process SELECT lists retain named columns in
projection order; VALUE/RAW exposes one `value` column. The internal DocumentRowWriter is
the sole row-to-Document-frame mapping: lists become objects in projection order, omitting
MISSING members and retaining NULL; VALUE emits the bare value. A star mixed with other
projections becomes a `document` member. A lone SELECT * deliberately deviates from Couchbase:
it returns the stored document byte for byte, including surrounding whitespace, rather than
wrapping it under the source name. Object, array and scalar roots (`42`, `"text"`, `true`, `null`)
are valid JSON. Raw bytes travel with rows through DISTINCT and ordering and are owned by the
result. No catalog format or wire version changes are required.

The owner ruling normalizes a top-level VALUE/RAW MISSING to NULL inside the engine during
projection, before DISTINCT, ORDER BY over that projection, and completion counting. In-process,
InMemory and TCP results therefore agree: IsMissing is false and a MISSING/NULL mix deduplicates
to one NULL row. This preserves Couchbase's observable bare-MISSING JSON null output
(query `execution/project_initial.go:128-167`, `value/missing.go:66-68` at 179bff61402a),
while embedded object members still omit MISSING and array elements still become NULL.

Evaluation proceeds through WHERE, GROUP BY/HAVING, projection, DISTINCT, ORDER BY, then
OFFSET/LIMIT. A projection that computes something runs only for the returned rows, except as
[Reading in portions](#reading-in-portions-and-ranges-of-ids-2323) lists.
Duplicate removal uses grouping's total-order equality and
retains the first occurrence. This differs from predicate equality: two objects containing NULL
deduplicate, and decimal values 2 and 2.0 are equal. Couchbase documents
[duplicate result removal](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/selectclause.html#all-distinct);
its [object collation](https://github.com/couchbase/query/blob/master/value/object.go#L781-L823)
compares member values through Collate rather than the NULL-propagating Equals function.
Under DISTINCT, ORDER BY must match a projected expression after alias rewriting, following
PostgreSQL `src/backend/parser/parse_clause.c:3018` in the reference clone; otherwise CD01014
reports `SELECT DISTINCT requires every ORDER BY expression to appear in the projection.`
Its span is the rejected ORDER BY expression, excluding ASC/DESC.
Constructors recurse through validation and grouping; array MISSING elements become NULL,
while object MISSING members are omitted. Duplicate object names retain #1131's keyed semantics.
SELECT constructors accept nested stored values and parameters up to the result writer's
256-level limit, including the outer object for named projections. An over-limit array or object
raises CD05015, naming the constructor at its expression span. INSERT retains the 128-level storage limit and CD02008 INSERT diagnostic.

GetBytes returns unquoted UTF-8 for named string columns and empty bytes for named NULL/MISSING
columns; named JSON objects/arrays return JSON bytes. A bare VALUE/RAW row returns JSON bytes
(including quotes for strings and null for NULL), and a lone SELECT * returns exact stored bytes.
The in-process row and Documents.Client share this contract and the same RFC 8259 encoder:
non-ASCII text, HTML-sensitive characters and U+2028/U+2029 retain their UTF-8 spelling;
quotes, backslashes and U+0000 through U+001F are escaped.

Projection supports whole documents, nested field paths, zero-based array element
paths, literals, parameters, arithmetic, and aggregates. `SELECT *` returns one
`document` column containing the entire JSON value. Objects and arrays remain
`JsonElement` values; scalars become null, Boolean, decimal, or string. Mixed-type
columns advertise `DatabaseType.Null` as unknown rather than guessing a schema.
An explicit alias resolves duplicate projected column names; otherwise they fail.
An ordinal HashSet checks projection-name uniqueness in linear time and the planner observes
statement cancellation while validating projections.
No POCO reflection, schema inference, or runtime code generation is involved.
Query JSON parsing uses the same 128-level nesting limit as storage validation
and index extraction, so every accepted document can be queried at its stored depth.

Absent fields, paths through an incompatible shape (including explicit null), and out-of-range
array indexes evaluate to a private MISSING sentinel, distinct from null. Reading an explicit
null itself yields NULL. The evaluator implements the owner-selected Couchbase four-valued
truth table and IS [NOT] MISSING / IS [NOT] VALUED predicates, recorded in the language
[dialect contract](../../Assimalign.Cohesion.Database.Documents.Language/docs/DESIGN.md#sql-missing-semantics-1126).
MISSING propagates before NULL through ordinary comparison and arithmetic; `MISSING IS NULL`
and `MISSING IS NOT NULL` produce MISSING. WHERE/HAVING retain values whose SQL++ Truth conversion is true.
Equality compares scalar values and structurally compares arrays/objects.
Range predicates compare only values of the same scalar kind. Arithmetic requires
decimal or Int64 operands; invalid numeric input and division by zero fail explicitly.

COUNT(*) counts input rows; COUNT(expression) skips both MISSING and NULL. SUM and AVG
require numeric valued inputs. SUM, AVG, MIN, and MAX skip MISSING and NULL; no valued inputs return
null; COUNT returns zero. Ungrouped aggregate queries yield a single group even
for an empty source. Outside aggregate calls, grouped projection, HAVING, and
ORDER BY expressions must be a group key or an expression built from group keys
and constants. Group-key binding compares expression structure, preserves literal
scalar types, and treats qualified and unqualified document paths as equivalent only when
neither resolves to an inner variable. Group values compare structurally.

Results are deterministic. A scan and an index seek both establish ordinal
document-ID order before filtering and projection. GROUP BY uses the total order
MISSING, NULL, FALSE, TRUE, decimal, ordinal string, array, object. NULL and MISSING form
separate groups; absent values do not mask a column's observed scalar type. Arrays compare element by
element; objects compare property names in ordinal order and their values.
ORDER BY accepts source expressions or a standalone explicit projection alias;
alias names take precedence over source fields for that standalone form.
It compares its expressions and preserves the established order for ties.
This baseline makes identical data and queries return identical sequences across
access paths. Query results are materialized and own their JSON values; they do
not retain a transaction or borrowed storage memory after execution.

Documents rows opt into Execution's optional MISSING capability. `SupportsMissing` is true;
an absent value has `IsMissing(ordinal) == true`, `IsNull(ordinal) == false`, and
`GetValue(ordinal) == null`. Explicit NULL has the reverse predicates. SELECT * keeps the
whole source value. SQL, Graph and KeyValuePair leaves keep the default unsupported capability.
The evaluator's sentinel remains internal to Documents; no catalog value or public sentinel
type is introduced. Index definitions and physical registrations use v8. Collections,
documents and content retain their current versions. A leading MISSING omits a sparse index entry
unless `IncludeMissing` is set. Trailing MISSING and NULL have distinct component tags.
Unary NULL/MISSING/VALUED tests never select an index seek.

### Predicate truth tables (#1127)

The new predicates preserve the SQL++ unknown values through projection and filtering.
T/F/N/M mean TRUE/FALSE/NULL/MISSING. NOT maps T/F/N/M to F/T/N/M.

| IN left operand and list | Result |
| --- | --- |
| MISSING, any nonempty list | M |
| NULL, any nonempty list (including MISSING) | N |
| Valued, matching structural item, with any NULL/MISSING items | T |
| Valued, no match, NULL item (with or without MISSING) | N |
| Valued, no match, MISSING item without NULL | M |
| Valued, no match, only valued items | F |

These priorities follow [couchbase/query expression/coll_in.go:58-159](https://github.com/couchbase/query/blob/master/expression/coll_in.go#L58-L159).
List expressions evaluate in source order before membership is selected, including when
the left operand is unknown, matching [array construction](https://github.com/couchbase/query/blob/master/expression/cons_array.go#L43-L59).
Equality follows [value/object.go:770-799](https://github.com/couchbase/query/blob/master/value/object.go#L770-L799)
and [value/array.go:751-779](https://github.com/couchbase/query/blob/master/value/array.go#L751-L779):
a definite structural mismatch is FALSE; otherwise a nested NULL yields NULL.
IN and simple CASE select only TRUE equality, so `{'a':NULL} IN ({'a':NULL})` is FALSE,
as is its array equivalent. Ordinary `=` and `!=` preserve that nested NULL.
Total ordering remains separate for grouping, ordering and index bounds.
No scalar coercion occurs: `1 IN ('1')` is FALSE. A single JsonElement array parameter in
`tags IN (@expected)` is one structural item. Empty value lists are syntax errors.

A list that no document changes is read once for the statement. Constants, parameters and arrays
of them are read before the first document, a subquery without outer references where the
statement first needs its result. The list becomes a hash set of its Booleans, numbers and
strings, with its arrays and objects beside it and one flag each for NULL and MISSING. A document
then costs one lookup. When its own value is an array or object, it is compared with the arrays
and objects of the list. The set counts in the statement's memory. A statement without room for
it walks the list for each document. The statement also walks a list that cannot be read, so that
its error is raised only where a document reaches it. Equality, the priorities above and NOT IN
are the same both ways.

| BETWEEN operands (input, lower, upper) | Result |
| --- | --- |
| Any MISSING, including alongside NULL or an excluding bound | M |
| No MISSING, any NULL, including an excluding bound | N |
| Valued, same scalar kind, inclusive ordered bounds contain input | T |
| Other valued combinations, including reversed bounds | F |

Unknown propagation follows [expression/comp_between.go:41-72](https://github.com/couchbase/query/blob/master/expression/comp_between.go#L41-L72).
It is deliberately evaluated before the Boolean comparisons, so `0 BETWEEN 1 AND MISSING`
is MISSING. The existing OQL same-scalar-kind range rule is retained for valued operands.

| LIKE operands (input, pattern, escape) | Result |
| --- | --- |
| Any MISSING, including alongside NULL/non-string | M |
| No MISSING, any non-string or NULL | N |
| All strings with a valid escape and pattern | T or F from ordinal Unicode-scalar matching |

This follows [expression/comp_like.go:90-116](https://github.com/couchbase/query/blob/master/expression/comp_like.go#L90-L116).
Backslash is the default escape; an empty escape disables escaping. A malformed evaluated
escape or trailing pattern escape raises CD02013 with a fixed message and source span.
The trailing-escape refusal also follows PostgreSQL `85f55534e80`,
`src/backend/utils/adt/like_match.c:353-356`; the matcher algorithm is independent.
Matching backtracks only to the latest `%`, with no Regex or recursive suffix exploration.
The statement token reaches every evaluator, including constant bound evaluation during planning,
system sources and INSERT. Pattern compilation, input scalar decoding and matching check it every
1,024 iterations; matching also checks before success. PostgreSQL checks interrupts inside its
matching loop at `src/backend/utils/adt/like_match.c:302` in the local reference clone.
When pattern and escape are constant (including statement parameters), the statement evaluator
lazily compiles and caches tokens once per LIKE node; row-dependent patterns/escapes are compiled
for each evaluation. Matching decodes Unicode scalars at UTF-16 offsets without allocating
a scalar array per input row; a terminal percent accepts the remaining suffix directly. Lazy compilation preserves skipped CASE branches and NULL/MISSING priorities.
Caches never outlive an execution, so another statement's parameter snapshot cannot reuse them.
Regression tests cancel the 50,000/25,000-character probe synchronously at the matcher's second
1,024-iteration checkpoint through an internal observer, assert the statement token and that no
later checkpoint runs, and verify session reuse. A long timeout is a hang guard only; no elapsed
time is asserted. Coverage includes planning, filtering, grouping, ordering and INSERT, plus
bounded allocations across rows with a long constant pattern.

All Boolean contexts share SQL++ Truth conversion: WHERE, HAVING, both operands of AND/OR,
NOT and searched WHEN. Nonzero numbers and nonempty strings, arrays and objects are true;
zero and empty strings/arrays/objects are false. NULL/MISSING retain their four-valued
operator behavior and do not pass filters or select WHEN. This corrects the earlier
Boolean-only WHERE/HAVING rule: `WHERE 1` and `HAVING COUNT(*)` now retain nonempty input.
Couchbase [case_searched.go:73-88](https://github.com/couchbase/query/blob/master/expression/case_searched.go#L73-L88)
calls Truth; [integer.go:171-172](https://github.com/couchbase/query/blob/master/value/integer.go#L171-L172),
[string.go:183-185](https://github.com/couchbase/query/blob/master/value/string.go#L183-L185),
[array.go:254-256](https://github.com/couchbase/query/blob/master/value/array.go#L254-L256) and
[object.go:440-442](https://github.com/couchbase/query/blob/master/value/object.go#L440-L442) define these conversions.

CASE takes the first matching WHEN and evaluates only its THEN. Unknown conditions do not
select a branch; simple CASE compares with structural `=` and therefore NULL/MISSING do
not match themselves. Without a match the result is ELSE or NULL, including for a MISSING
simple operand. A selected THEN/ELSE may itself yield MISSING. See
[expression/case_simple.go:77-108](https://github.com/couchbase/query/blob/master/expression/case_simple.go#L77-L108)
and [expression/case_searched.go:72-98](https://github.com/couchbase/query/blob/master/expression/case_searched.go#L72-L98).
This SQL++ fallthrough supersedes the older issue body's blanket MISSING propagation for
simple CASE. Grouping equivalence and recursive input, metadata and aggregate validation
include every new node and every branch, even when runtime evaluation skips it.

Positive BETWEEN on an indexed path with constant bounds supplies inclusive lower and
upper seeks; the full predicate remains a residual filter. A positive IN seeks an index or
names documents when no document changes its list
([Lists and document ids](#lists-and-document-ids-2321-2322)). A positive LIKE seeks the texts that
begin as its pattern does ([Ranges of ids](#reading-in-portions-and-ranges-of-ids-2323)). No catalog
format, persisted query encoding, public interface or wire shape changes.

### Collection DDL (#1130)

`CREATE COLLECTION [IF NOT EXISTS] name` and `DROP COLLECTION [IF EXISTS] name` use collection
plans in the ordinary OQL pipeline. The internal database cores accept the statement's existing
`DocumentOperation`; the session's unchanged C# collection members start one operation and
delegate to those same cores. No statement reserves a second operation on its session.

Both return Success with affected count zero. Conditional creation preserves an existing
collection, including its identity and Schema ownership. Conditional removal ignores an absent
collection; a Schema-owned collection still throws `DatabaseObjectLockedException` naming
`DROP COLLECTION`. System sources remain read-only even with either modifier. Names are local
to the session's database; `IF` is positional and remains usable as an unquoted name.

Planning rejects null, empty or whitespace-only names with `CD05001`, matching the session
API's name rule before either collection core runs. Parsed quoted names carry the name token's
span, found with the shared lexer on the refusal path; directly constructed nodes retain their
supplied location. Empty quoted identifiers are already syntax errors (`CD00002`). These failures
leave an autocommit session usable. Command 68 validates collection names inside the statement
failure boundary and returns the same unlocated `CD05001`, including empty names; malformed
payload encodings still terminate the session with a protocol error.

The shared collection cores attach `CD01002` to an unconditional missing DROP, `CD03010`
to an unconditional duplicate CREATE, and `CD03011` to any schema-owned DROP. OQL refusals
carry the statement span; session APIs carry no source location. Exception types and messages
are unchanged, including `DatabaseObjectLockedException` for ownership. `CD01009` is reserved
for #1102. PostgreSQL's duplicate-relation refusal supplies the 42P07 precedent
(`src/backend/catalog/heap.c:1194-1198`, `src/backend/utils/errcodes.txt:383`).

Under the database writer lock, snapshot conflicts are checked before either conditional no-op.
An autocommit statement captures its snapshot before waiting for that lock. If the preceding writer
created or replaced the collection, the statement begins again and judges IF [NOT] EXISTS on the new
state ([A statement begins again](#a-statement-begins-again)).
The C# collection APIs remain transactional: CREATE is visible to subsequent operations of its
transaction; rollback removes it. DROP removes documents and indexes together with the collection;
rollback restores all three, including physical index selection. OQL collection DDL inside any
explicit transaction raises CD04105 under the ordinary failed-statement rule above.

The existing wire Execute operation carries both clauses. CREATE followed by DocumentClient
Put/Get works on the new collection. A schema-owned DROP returns ExecutionFailure (6), naming
`DROP COLLECTION`; the next Execute on the same connection succeeds. No protocol layout changes.

### Partial updates and serialization (#1133)

UPDATE reads its candidates through DELETE's generalized scan/seek path and
reapplies the complete WHERE predicate against the statement snapshot. It evaluates every SET
value and builds every patched document before the first write. Thus all right-hand sides read
the pre-update content, even a swap such as `SET amount = details.score, details.score = amount`.
Moving an indexed value never revisits a candidate (Halloween safety). A missing collection
reports `Collection 'x' does not exist.`; Schema ownership permits content updates.

Targets are compared by ordinal property names and integer indexes after stripping the explicit or implicit
source alias. Repeated paths, prefix overlaps and SET/UNSET overlaps fail planning (CD01017).
A segment trie detects all three in time linear in the total number of target segments, checking
statement cancellation at each target and segment. This follows PostgreSQL's one-pass assignment
lookup principle (`src/backend/rewrite/rewriteHandler.c:840-870` in the reference clone); the
document-specific trie also detects prefix overlaps. Bounded regressions plan 200,000 distinct
UPDATE targets and SELECT projection names, and a deterministic enumeration cancels planning.
Root replacement (`SET d = ...`) and UNSET ending in an array index fail planning (CD02016).
An aliased array root can be updated through an index, for example `SET d[0].name = 'new'`.
At execution, name segments require objects; missing intermediate objects are created as `{}`
when a SET needs them. Index segments require an existing array and an in-range index, with
shape failures identifying the target path (CD02016). These index requirements apply equally
to UNSET and SET-to-MISSING, even beneath missing members; every invalid target fails the
statement before anything is written. UNSET of an absent object member is a no-op; an existing
incompatible intermediate value fails. No array is created or expanded implicitly.

SET-to-MISSING is removal for a named member, including leaving an absent member absent.
Missing intermediate objects are not created solely for removals, including SET-to-MISSING.
A MISSING assigned directly to an existing array element becomes JSON null. SET-to-NULL writes
JSON null in either shape. Sibling targets share one patch tree; object properties that survive
keep their original order, replacement keeps the property's position, and new properties append
in target order. Array order and length remain unchanged. Untouched values and property names
retain their original UTF-8 bytes, including escape and number spelling and whitespace within
untouched values. Whitespace between members or elements of rewritten containers, and around
their names and delimiters, may be normalized. Raw JsonElement/JsonProperty text supplies those
fragments; only target values and new names are serialized through Utf8JsonWriter and
JsonEncodedText. No JsonSerializer, reflection or mutable object-model serialization is used.
New names and values retain non-ASCII characters (including supplementary Unicode scalars) in
UTF-8. The internal JSON encoder escapes quotes, backslashes and controls as required by
[RFC 8259 section 7](https://www.rfc-editor.org/rfc/rfc8259#section-7); the BCL relaxed encoder
still escapes supplementary characters. Its pointer-based BCL override signatures require
AllowUnsafeBlocks locally, without changing public surface or NativeAOT compatibility.
The result passes DocumentStorage.ValidateContent, including its 128-level limit, before writing.
An unpaired surrogate in a SET value or new property name fails with CD02008 before encoding
can replace it with U+FFFD. The same encoder rejects an unpaired surrogate with CD02008
when writing a SELECT result, including a string parameter or a registered function result.
MERGE uses the same patcher for matched updates.
Only the patched document is constrained by storage depth: temporary SET and WHERE constructors
retain the ordinary 256-level query allowance, even inside CASE conditions. CD02018 uses the
failing target's span for a leaf-value write, and the statement span for whole-document validation.

Every matched document is passed through INSERT/CRUD's existing WriteAsync primitive, even if
the content is byte-identical or UNSET removes nothing. Each receives a strictly greater version;
unmatched documents retain theirs. AffectedCount is the number matched, including zero.
`WHERE META(d).version = $v` supplies the version precondition and a stale value matches zero.
WriteAsync takes the writer lock, runs EnsureCurrent and replaces old/new index keys in the
same logical transaction as content and metadata. An intervening committed writer is a
[write conflict](#write-conflicts-1470). Any failure rolls back the automatic
statement, or aborts the whole explicit transaction under #1225. Own writes remain visible to
later statements of that transaction and invisible to other sessions until commit.

Without RETURNING, the existing wire completion carries the matched count with no Document frames. Path failures
arrive as ExecutionFailure with their diagnostic and leave the session reusable. Tests exercise
scan/seek parity, swaps, versions, failures before and after the first write, cancellation,
concurrent committed writers, explicit commit/rollback and process termination. Recovery checks
read the raw B-tree to prove both committed old-key removal and abandoned new-key removal,
rather than relying on catalog filtering in a seek. No catalog layout or wire encoding changes;
no format version or upgrade reader is added.

## MERGE planning and execution (#1804)

The planner binds Couchbase lookup and key-equality ANSI MERGE against snapshot-visible catalog
metadata. DocumentMergePlan retains the source plan, source and target names, lookup key, reused
UPDATE patch targets and action scopes. ON KEY has no target binding; matched actions have both;
INSERT retains the target identity with TargetIsMissing=true. Nested queries capture the same
lexical identities. ANSI keys must be computable before lookup; target-dependent keys retain
CK00001. Unqualified value paths, omitted ANSI INSERT KEY/VALUE semantics and other unsettled
forms stay CK00001. RETURNING retains target-image scope; source references remain CK00001. UPDATE paths reuse CD02016/CD01017. Duplicate direct aliases reuse CD01023;
invalid direct form/action shape uses CD01039; unavailable ON KEY target bindings, unnamed AST roots and invalid metadata receivers use CD01040.
System targets retain CD04004. The language owns 128-level complete-tree and canonical-parse cost bounds in addition
to its recursive expression bound; runtime direct AST stack exhaustion retains CD05021.
Direct AST regressions cover all five recursive positions at the guarded input traversal's
measured boundary on a one-MiB thread, including action conjunctions; stack refusals retain CD05021.

EXPLAIN emits Merge with the complete source, KeyLookup/KeyJoin, ordered action nodes (including
filters and the MISSING insert target) and RETURNING without reading documents or evaluating
callbacks, keys or action expressions.

DocumentPlanExecutor streams stored, derived or expression rows using SourceInputAsync. Each
row lends the source value and any stored metadata until the next iteration. The ON key probes
DocumentNestedExecutionContext.Lookup in the operation's snapshot. Its statement-local cache
holds both hits and misses by collection identity and ordinal key. A cache hit still consumes
lookup work. NULL, MISSING and other non-string lookup values cannot identify a document.

For a hit, UPDATE and DELETE each test their WHERE against the same pre-image. Selecting
both for one row or selecting a second mutation for an earlier target fails with CD01046.
A filtered row claims no identity. On a miss the INSERT predicate sees a MISSING target.
A selected INSERT uses INSERT's nonblank string key and storage validation. Repeated insert
destinations give CD05023. An explicit ANSI insert key that collides with a selected matched
target gives INSERT's CD03012 in either source order. A staged insert never changes another
row's match status.

An ordinal, insertion-ordered dictionary in ExecuteMergeAsync owns one destination key and
action per selected row. UPDATE uses DocumentJsonPatcher on the pre-image. INSERT retains its
encoded value. DELETE retains the stored bytes and old version when RETURNING needs an image.
The operation's statement memory owner charges the active row, pending key slots and content,
cached lookup data and projected results. Each selected action reserves `256 + 2 x key length`
bytes for its slot and `32 + image bytes` for a retained image, with no image charge for a
count-only DELETE. The lookup cache is capped at one eighth of
`DocumentDatabaseEngineOptions.StatementMemoryBudget` and makes room for the actions. Scoped
reservations unwind when their row or statement ends, including on errors and cancellation.

After all decisions, ReturningRows preflights each requested row in source order. UPDATE and
INSERT reserve the document versions used by the subsequent writes. DELETE returns the original
version and image, including the stored UTF-8 for RETURNING *. Nested projections read the
statement snapshot. DocumentCollection.WriteAsync and DeleteAsync apply the staged actions
under the existing writer lock and transactional index maintenance. A conflict or cancellation
rolls back the statement, and a failure in an explicit transaction aborts its earlier writes too.
The result reports the number of selected updates, deletes and inserts.

MERGE stages every decision and preflights requested RETURNING rows before applying the first write.

```mermaid
flowchart TD
    Match["Read source rows and match snapshot targets"] --> Stage["Stage actions by destination key"]
    Stage --> Project["Preflight requested RETURNING rows"]
    Project --> Apply["Apply staged updates, deletes and inserts"]
    Apply --> Result["Return the affected count and requested images"]
```

ReadCommitted pins its horizon for the statement. A commit to a staged destination after the
statement snapshot, including a concurrent insert of a key staged for INSERT, is a write conflict:
MERGE aborts with CD04102 in a Snapshot transaction and otherwise begins again with new decisions.
CD03012 applies only when an explicit ANSI insert key names a document already present in the
statement snapshot. A second run opens a new lookup cache. Eviction within a run re-probes its snapshot.
Only a selected INSERT can create an absent document.

MERGE action WHERE predicates are residual filters after key matching. Reused UPDATE target
validation therefore uses a scan placeholder and skips target access-path selection and index-range
counting, under both EXPLAIN and execution admission. Unbound named value roots consistently use
CK00001 regardless of path length; unavailable ON KEY target bindings and invalid META receivers
retain CD01040. The profile continues to advertise only executable clauses.
Nested key, action and RETURNING subqueries are parented to the operator that owns them.

The parser, planner and canonical round-trip corpora cover both forms, source shapes, scopes,
refusals, action bounds and contextual names. InMemory/TCP and NativeAOT exercise EXPLAIN,
the affected count, RETURNING images and connection usability after a refusal.

## EXPLAIN operator vocabulary and wire shape (#1104)

EXPLAIN for SELECT, INSERT, UPSERT, UPDATE, DELETE and MERGE performs ordinary parameter validation and snapshot-visible planning, then
materialize a `DatabasePlanDescription` before reading document content or invoking the plan
executor. Its columns and nullable count fields follow
[Execution](../../Assimalign.Cohesion.Database.Execution/docs/DESIGN.md#plan-descriptions-1104).
It changes no documents or catalog entries, including when its explicit transaction commits.

| Operators | Meaning |
| --- | --- |
| `Select`, `Project`, `ProjectValue`, `Group` | The physical query and its logical projection or grouping stage; details include filters and ordering |
| `WindowAggregate` | Ranking, navigation, framed aggregates and value functions after grouping/HAVING and before projection, DISTINCT and paging. Detail lists shared partition/order keys and the effective frame of each frame-capable function |
| `Union`, `UnionAll` | Set-operation parent with both complete operand trees, result shape, order-key count and resolved paging |
| `Distinct` | A separate parent node above Project, ProjectValue or Group, preserving the underlying stage |
| `Unnest`, `LeftUnnest` | Array expansion between projection/grouping and access, with the variable name in Detail |
| `KeyJoin`, `LeftKeyJoin`, `KeyNest`, `LeftKeyNest` | Key-equality source lookup, including left and nested-image variants |
| `Merge` | MERGE statement. The ON KEY form reaches its target through KeyLookup, the ANSI form through KeyJoin |
| `KeyLookup` | Documents read by id: the target of a MERGE source key, or the documents that a condition on `META().id` names (`ids=n` in Detail) |
| `DeferredAccess` | An access that is chosen while the statement runs. Detail counts the IN lists that subqueries supply, and says whether the choice is made once (`chosen=when_lists_are_read`) or for each run of the subquery (`chosen=for_each_outer_document`). The child is the access chosen without these values |
| `MergeUpdate`, `MergeDelete`, `MergeInsert` | Ordered actions with residual filters and binding scopes; INSERT retains a MISSING target |
| `CollectionScan` | Candidate retrieval from the named collection. Detail ends with `content=not_read`, here and for KeyLookup and KeyRangeScan, when [the catalog alone answers the select](#selects-that-the-catalog-answers) |
| `KeyRangeScan` | The documents of the named collection whose ids lie in a range. Detail names the limits of the range |
| `IndexSeek` | Catalog index name, collection, inclusive/exclusive bounds, the number of values of an IN list and bounded index-entry estimate. `id_range=` names a range that the ids have to lie in as well, here and on the other index operators |
| `IndexOrderCandidate` | Per-index ordering eligibility, reason, direction and equal-key bucket contract; consumed=True and sort=elided when selected |
| `IndexIntersection` | Ordinal identity intersection before JSON reads; children are the selected IndexSeek inputs |
| `Delete` | Snapshot-filtered deletion; detail names its child, an access such as IndexSeek, KeyLookup or CollectionScan |
| `Update` | Snapshot-filtered partial update; detail names its child as for `Delete` |
| `Insert`, `InsertSelect` | Document creation from VALUES or a fully materialized query; SELECT children describe the source access |
| `Upsert`, `UpsertSelect` | Whole-document insert-or-replace from the same staged inputs; SELECT children describe the source access |
| `SystemCollection` | A virtual `COHESION_SCHEMA` collection. `FIELDS` samples visible documents and includes any pushed collection filter in its plan detail |
| `SystemCollectionScan` | Virtual-source input below UNNEST; ordinary system queries retain their compact SystemCollection description |
| `CreateCollection`, `DropCollection`, `CreateIndex`, `DropIndex` | Internal DDL mappings; EXPLAIN DDL is refused by the parser |

Nodes use depth-first pre-order. Test-only enumeration guards both logical and statement plan
records, including #1130's collection DDL records; shipped descriptions use closed switches.

Documents wire differs from SQL and Graph. The implemented default for #1104/#190 is one JSON
document per description row, with `node_id`, `parent_id`, `operator`, `target`, `index`, `detail`,
`estimated_rows` and `actual_rows` as members in shared column order. Absent optional values
are explicit JSON nulls. DocumentRowWriter performs the same row-to-frame mapping used for query
rows. Existing ResultHeader (one `document` Json column, whole-document mode),
Document and Complete frames carry it. No new frame kind or positional-row contract is added.
The typed client exposes these values in `Documents` and each row's document value. #190's
advertised-clause suite and the description parity cases cover InMemory and TCP. This default
is recorded for owner review; P8 (#1264) later absorbs the description into its per-row shape.

## Index planning and writes

### Geospatial indexes

A GEO definition belongs to its collection and owns one nonunique B-tree.
The existing private spatial options reference distinguishes GEO (no planar
extent) from PLANAR and ordinary definitions. Equality and hashing include
the method. The path list carries only paths. Scalar seek and ordering proofs
exclude both spatial methods. See the [OQL contract](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#geospatial-indexes-and-queries).

#### Reproducible postings

Catalog navigates the path and calls the engine for a set of keys. The engine
borrows the JSON element's original UTF-8 span, then calls
`DatabaseGeography.FromGeoJson` and `SphericalGeography.IsValid`. Each valid
nonempty value contributes its packed catalog reference under every distinct
unsigned big-endian cell ID returned by `Cover(shape)`. A missing path gets
one `0xC0` posting. Explicit NULL, wrong kinds, malformed or invalid GeoJSON
(including out-of-range coordinates) and empty geometries get one `0xC1`
posting.

The immutable geography grid uses SRID 4326 and `SphericalGeography.MongoDbRadius`
(6,378,100 metres). Documents pins `DocumentSpatialIndexOptions.GeoCoveringLimit`
at **6**, bounding writes and undo at six postings per version. No definition reads
a changing library default or stores a per-index limit. An update reconstructs
the old keys by covering the old value again. **Changing the limit or the
shared covering algorithm changes the stored postings and requires an index
record version bump and a rebuild.** A Documents test pins the physical IDs
for a point, a date-line crossing, a polar cap and a multipolygon.

Build extracts a key set per visible version and uses the ordinary bounded
64-entry chunks, original visibility stamps and publication protocol.
Maintenance reserves both sets and undo receipts, tombstones every old
posting and inserts the new version even for retained cells. Per-posting
undo, snapshot visibility, crash cleanup, DROP and generation retirement
therefore follow the same rules as the other B-trees.

#### GEO and PLANAR postings without a cell

Catalog index records **v8** replace GEO's absent postings and PLANAR's shared
zero key with two disjoint prefixes in the same tree. The high three bits of a
big-endian cell ID encode a cube face from 0 through 5 (only 0 for PLANAR).
Even the largest descendant range ends below `0xC0`. The MISSING range
`[0xC0, 0xC1)` and the other NULL-distance range `[0xC1, 0xC2)` therefore
follow every cell. All six spatial predicates and the expanding nearest
search use only the inclusive cell ranges. A direct catalog search with
no upper bound stops before `0xC0` on either spatial index.

`DocumentIndexKeys` uses the same path navigation for a build and for both
versions of a write. If there is no cell, `DocumentSpatialKeys` appends the
document ID in big-endian UTF-16 code units to the prefix. Unsigned byte order
then agrees with ordinal string order, including shorter IDs and surrogate
pairs. The B-tree limits a key to 1,024 bytes. For longer keys the reader
finishes the group sharing the truncated suffix at the page boundary and
ranks it by the full IDs in the visible catalog records. This requires no
document content to break ties.

The build and ordinary INSERT, UPDATE, UPSERT, put and DELETE paths use these
keys with the same version stamps and undo records as cells. Replacing a
document tombstones the old postings and writes the new ones, including
moves between cells, MISSING and NULL. Rollback and crash recovery restore the
whole change. DROP retires the single tree after older snapshots release it.
The pre-recovery format check refuses v7 and earlier index records with
`CD06105` because those trees cannot supply both prefixes.

#### Covering limit measurements

The minimum geography limit is **6**, one cell for each possible cube face.
`CreateGeography` rejects 4 with `InvalidCoveringLimit` before it can build
an index, so 4 has no posting or query counts.

Each limit used a fresh index on the same 2,048 valid, nonempty shapes
generated with `Random(1642)`. The table gives **mean / maximum postings per
shape** for 256 shapes in each class. Document IDs sorted by class during
the build. The sum of the per-document key counts matched the number of
postings inserted.

| Stored shape | 6 | 8 | 16 | 32 | 64 |
|---|---:|---:|---:|---:|---:|
| Points | 1.04 / 2 | 1.04 / 2 | 1.04 / 2 | 1.04 / 2 | 1.04 / 2 |
| Polygons, 100 m | 5.91 / 6 | 7.93 / 8 | 15.96 / 16 | 31.97 / 32 | 63.98 / 64 |
| Polygons, 10 km | 5.90 / 6 | 7.96 / 8 | 15.97 / 16 | 31.95 / 32 | 63.98 / 64 |
| Polygons, 1,000 km | 5.91 / 6 | 7.97 / 8 | 15.99 / 16 | 31.97 / 32 | 63.98 / 64 |
| Lines, 1 km | 5.92 / 6 | 7.96 / 8 | 15.97 / 16 | 31.94 / 32 | 63.98 / 64 |
| Lines, 2,000 km | 5.90 / 6 | 7.93 / 8 | 15.94 / 16 | 31.96 / 32 | 63.99 / 64 |
| Antimeridian polygons | 5.54 / 6 | 7.91 / 8 | 15.95 / 16 | 31.90 / 32 | 63.95 / 64 |
| Polar polygons | 4.00 / 4 | 7.52 / 8 | 16.00 / 16 | 31.58 / 32 | 63.89 / 64 |
| Overall | 5.01 / 6 | 7.03 / 8 | 14.10 / 16 | 28.04 / 32 | 56.10 / 64 |

The first six classes split evenly between widely distributed centers and
centers clustered around four query sites. Cluster distances ranged from
10 m to 1,000 km on a logarithmic scale. Squares and lines used random
bearings and sizes within 20% of the nominal side or length. The last two
classes used rotated squares 1–1,000 km across, centered on longitude 180°
or split evenly between the poles.

The eight query centers in longitude and latitude were (−122.42, 37.77),
(2.35, 48.86), (36.82, −1.29), (151.21, −33.87), (180, 15), (180, −45)
and both poles. Each center supplied three squares with sides of 100 m,
10 km and 1,000 km for GEO_WITHIN and GEO_INTERSECTS. GEO_WITHIN_DISTANCE
used the center point and half each side as the radius. Each nearest query
ordered by ascending GEO_DISTANCE to the center with LIMIT 10, projecting
only the document ID.

Each cell gives **candidate document reads / rows returned / index entries
read**, summed over 24 queries per predicate or eight per nearest ordering.
All limits returned the same ordered IDs for each query. The nearest columns
below record the original covering comparison with v7 postings.

| Limit | GEO_WITHIN | GEO_INTERSECTS | GEO_WITHIN_DISTANCE | Nearest | Nearest NULLS LAST |
|---:|---:|---:|---:|---:|---:|
| 6 | 2,962 / 1,192 / 10,603 | 2,962 / 2,639 / 10,603 | 3,019 / 2,619 / 11,140 | 18,167 / 80 / 1,953 | 1,783 / 80 / 1,953 |
| 8 | 2,957 / 1,192 / 13,857 | 2,957 / 2,639 / 13,857 | 3,016 / 2,619 / 14,868 | 18,207 / 80 / 2,019 | 1,823 / 80 / 2,019 |
| 16 | 2,910 / 1,192 / 24,380 | 2,910 / 2,639 / 24,380 | 2,975 / 2,619 / 26,890 | 18,374 / 80 / 2,300 | 1,990 / 80 / 2,300 |
| 32 | 2,882 / 1,192 / 44,043 | 2,882 / 2,639 / 44,043 | 2,954 / 2,619 / 49,865 | 18,688 / 80 / 2,838 | 2,304 / 80 / 2,838 |
| 64 | 2,857 / 1,192 / 82,125 | 2,857 / 2,639 / 82,125 | 2,932 / 2,619 / 95,382 | 19,371 / 80 / 3,969 | 2,987 / 80 / 3,969 |

Range scans count document reads after deduplication. Nearest counts repeated
candidate reads but excludes the final reread of each winner for projection
(80 reads per column). In that comparison the default placement added
8 × 2,048 reads to find NULL distances. With NULLS LAST the indexed
candidates filled every page.

Six cells minimized postings, index entries read and nearest candidate reads
on this workload. Compared with 16, six reduced postings from 28,880 to
10,269 and range entries read from 75,650 to 32,346. The tradeoff was 148
more range candidate reads across 72 queries (8,795 to 8,943). Raising the
limit from six to eight saved only 13 of those reads and added 4,123 postings.
Build and maintenance reserve 8,192 bytes plus 256 per possible cell for
key extraction (9,728 bytes at six cells). Maintenance also reserves 2,048
bytes per possible cell for both key sets and undo, or 12,288 bytes per
GEO definition at six cells. A key without a cell also reserves space for
the encoded ID and its undo copy.

#### Nearest candidate document reads

`DocumentSpatialNearestTests` measures eight ID-only queries at the centers
above with LIMIT 10. Each count excludes 80 winner reads for projection.
`SpatialNearestWorkload` reconstructs the distribution above with the same
seed and eight classes of 256 shapes. It generates a fresh sample because
the repository contains only the original measurements. PLANAR indexes the
same centers as points on [−181, 181) to include longitude 180. The final
two rows use 2,048 alternating explicit NULL and missing paths, inserted
in descending ID order.

| Input | Placement | v7 reads | v8 reads | v8 index entries |
|---|---|---:|---:|---:|
| GEO shapes | Default | 18,201 | 1,817 | 2,087 |
| GEO shapes | NULLS LAST | 1,817 | 1,817 | 2,087 |
| PLANAR points | Default | 600 | 600 | 600 |
| PLANAR points | NULLS LAST | 600 | 600 | 600 |
| GEO without cells | Default | 80 | 0 | 88 |
| PLANAR without cells | Default | 16,384 | 0 | 88 |

On the original six-cell figures, removing the same 16,384 reads gives
18,167 − 16,384 = 1,783. The reconstructed sample measures the same saving.
PLANAR already skipped the empty zero list on valid points. For the
all-NULL-distance inputs, GEO v7 built the full catalog directory and then
read ten documents per query to classify them. PLANAR v7 read every zero
posting to determine the ID order. The v8 readers need one entry of
lookahead per query on these inputs and no content for classification.

#### Exact queries and memory

Bind fixed literal and parameter geometries before opening the input, including
EXPLAIN and empty collections. Cache the validated shape by call identity
only for the statement. Serialize literal tokens directly to UTF-8 to preserve
repeated members and numeric precision for the shared reader. The engine uses
spherical minimum distance and its
inclusive threshold with the grid radius, shared intersection with its own
ten-micrometre tolerance and `Covers(query, stored)` for boundary-inclusive
containment. Empty operands retain the shared NULL distance and false relations.

`GeoRangeScan` covers the query with the requested distance buffer or zero,
then scans the merged inclusive ancestor and descendant ranges. One visible
reference can occur in several cells. Deduplicate references before loading
candidates and run the full WHERE in ordinal document order, including for
UPDATE and DELETE. This removes coarse-cell and envelope false positives.

`GeoNearest` shares the planar ordering and 4,096-row
window rules below. Only a nonempty Point can seed the shared expanding
search. Stored values may have any shape. If a closer shape were unseen, a
cell covering its closest point would still lie outside the visited rings,
whose lower bound already exceeds the cutoff. The callback checks the full
predicate and uses exact shape distance. A bounded set keeps a multi-cell
winner out of the OQL queue on subsequent encounters. An evicted identity
cannot beat the improving cutoff. The nearest operator reads the two
non-cell ranges at the statement snapshot for NULLS FIRST or an underfilled
NULLS LAST page. It resolves only references from the
index. A filled NULLS LAST page skips both cursors.
`ExactGeo` reports the reason for exact evaluation, including non-point
or empty query shapes.

The statement grant admits JSON construction, the parsed tree and topology
scratch before parsing, plus the covering, cell and prefix cursor buffers,
deduplication set, ranking queues and retained results. Build and maintenance
lease content, JSON metadata and extraction scratch per version and account
for the retained postings separately. Exhaustion raises CD05018, with two exceptions. A statement
without room for the workspace of a candidate range reads the collection, and a nearest search
[gives way](#nearest-pages) to the exact order. A malformed
query raises CD02034. Traversal and spatial operations poll cancellation.

### Planar indexes

A planar definition owns one nonunique B-tree and inherits its collection's
ad hoc or schema ownership. The [language contract](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#planar-indexes-and-queries)
specifies the four calls, boundaries and options. Index metadata holds a private
reference to the spatial options and compares them by value. The read-only
path list contains only paths.
Ordinary seek and ordering proofs ignore planar definitions. The engine supplies
the cell lookup to Catalog through a callback, keeping the spatial library
dependency in the engine alongside the text analysis binding.

#### Keys and maintenance

Every visible document version contributes its packed catalog reference once.
Two finite JSON numbers define a point. Both axes must be in [min, max).
After checking that constraint, use the same endpoints for the closed
`SpatialCellIndex.CreatePlanar` grid (SRID zero, key format 1, default cover
budget of 16). The level is the requested bits per axis. Store the unsigned
Hilbert cell ID in eight big-endian bytes. As in GEO, a missing path gets
prefix `0xC0` and explicit NULL, wrong kinds and malformed pairs get
`0xC1`, each followed by the ordinal ID. Both lie above the last cell
range and share the root, generation, undo binding and reclamation horizon.

CREATE checks all visible points at its snapshot before creating pages.
The bounded B-tree build then extracts one key per version, sorts the keys in
runs and applies chunks of at most 64 entries using the original version stamps.
It charges the identity list, extraction buffers, JSON metadata, path, grid
arithmetic and the run before use. Maintenance reserves both versions' key sets and
undo records from the remaining statement grant and leases content and DOM
scratch for one version at a time. Exhaustion raises CD05018. A well-formed
pair outside the index extent raises CD02032 before posting application.
The exact distance function has no index extent.

The ordinary writer tombstones the previous reference and inserts the new one
even for a move inside a cell. Each posting records its undo in the writing
transaction. Statement, savepoint and transaction rollback, old snapshots,
crash scrub and DROP therefore use the existing B-tree rules. A reader pinned
before DROP keeps the old generation until purge can reclaim it.

#### Exact execution

A fixed shape is validated and retained per statement, including parameter
shapes over empty inputs. The shared planar operations test closed boundaries
with `Intersects` or `WithinDistance` and compute Euclidean `Distance`.
The statement reserves the coordinate buffer and exact arithmetic workspace
before validation and reserves transient edges for each exact recheck.
Polygon rings close before validity checking. A malformed shape raises CD02033.
The envelope endpoints can be clipped to the grid for candidate selection,
including a buffered point for circles. The full shape remains unchanged.
`PlanarRangeScan` reads disjoint inclusive ancestor and descendant ranges
at one snapshot. The normal WHERE stage rechecks the original predicate in
document identity order. This applies to UPDATE and DELETE membership too,
and to every select of a statement.

`PlanarNearest` serves a single ascending distance key through 4,096 rows
including OFFSET. The range callback checks visibility and the entire WHERE
before yielding to `NearestAsync`. The shared search expands until no unseen
point can improve the window. Its stopping distance includes a guard for
the OQL decimal conversion so even decimal ties near zero are visited.
A second bounded queue ranks visited entries by the actual OQL decimal and
ordinal document ID, since physical references have a different tie order.

For both PLANAR and GEO, the exact distance of a missing path is NULL.
OQL orders the result of the distance call, so missing paths and explicit
NULLs tie by ascending ordinal ID even for DESC. DESC continues to use
exact evaluation. Nearest merges the two prefix cursors by ID before
ranking cells for default ASC or NULLS FIRST, or after ranking for NULLS
LAST. It stops once LIMIT plus OFFSET matching
rows are retained, subject to the long-ID tie rule.
The posting supplies the NULL distance. Only a residual predicate
needs the content during this scan.

The executor reloads only the winners for projection, ordering and
paging. The range buffers, both queues, identities, candidate DOM and retained
winners use the statement budget. Cursors and geometry operations poll cancellation.
Candidate counter exhaustion, or a statement without the memory or the work for the
search, reads the [access without the distance](#nearest-pages) at the same snapshot.
Larger windows and unsupported ordering use exact evaluation. EXPLAIN records
the access and fallback reason.

#### Nearest pages

`PlanarNearest`, `GeoNearest` and `HnswScan` serve a page of any select: the statement's own,
a derived table, a subquery, an operand of a set operation and the source of a write. The
distance has to name a path of the collection that the select reads. A path of an outer
document is not one, even where the collection has an index of that name. The predicate and
the projection may hold subqueries.

Each of the three keeps the access that the planner chose for the predicate alone, and it
decides twice about it:

- **Before the search.** A page reads documents by their distance until LIMIT plus OFFSET of
  them match, which takes `documents / matching` reads for a row on average. Where an index or
  the ids name fewer documents than that, the executor reads and sorts those. EXPLAIN gives the
  reason `few_documents`. A list from a subquery takes part once its values are known.
- **After the search.** The executor reads the documents through that access where the search
  ends before the page is full, and where it fails. The rows of the search are dropped, and its
  work does not count.

A search ends when it has read as many documents as the other access is expected to read, or
as the collection holds where that is not known. Matching documents can lie far from the point,
and a page then costs at most twice as much as without the search. A search fails when it needs
more memory or work than the statement has left, or when the predicate is an error for a
document that is near. The read without the distance decides about that error: it is raised only
where that read reaches the document too.

The number of documents in a spatial range is not known before they are read. In a predicate
that also has a list of ids or an indexed condition, these go first when they name at most the
square root of the number of documents, and EXPLAIN gives the reason `few_documents`. The range
goes first otherwise, and a range of ids limits it. A list from a subquery decides once its
values are known.

### Vector indexes

A vector definition selects one document-relative path, dimension and similarity.
See [Vector indexes and nearest neighbors](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#vector-indexes-and-nearest-neighbors)
for the OQL syntax, metric names, NULL semantics, diagnostics and limits. DDL on an
ad hoc collection creates one ad hoc definition. The same collection ownership check
protects schema-owned definitions on CREATE and DROP. `OBJECT_OWNERSHIP` continues to
report collections. No separate index owner, code declaration or deployment action is
introduced. The two physical owners count as one visible index in `COLLECTIONS` and
`INDEXES`.

#### Representation and maintenance

`DocumentVectorValue` reads numeric JSON arrays as OQL decimals and converts each coordinate
to float32 with the CLR decimal cast. It rejects nonfinite results. Both the graph and
the distance functions use this conversion. COSINE maps to cosine distance, DOT to
negative inner product and both Euclidean metrics to L2. The squared form squares the
measured distance before conversion to an OQL decimal. Its catalog tag stays distinct
for planning. A zero-norm operand has NULL cosine distance.

Every visible document version contributes its packed catalog page and slot exactly
once. An in-range array of the declared dimension goes into HNSW. A missing field,
NULL, wrong dimension, nonnumeric member or any other unusable vector goes under
one constant key in a nonunique B-tree. Its page owner is the positive Int64 graph
generation with bit 63 set. Bit 63 alone remains reserved for content. Both owners
resolve to the same definition versions and use the original generation at the
retirement horizon.

An update deletes the old reference and inserts the new one even when coordinates
agree. Deletes leave snapshot-visible versions until purge. Each graph or tree
mutation runs in the document statement bracket and records undo before the next
mutation. The issuing transaction sees its writes. Rollback and savepoint rollback
reverse these receipts. Graph registration joins the shared manager's recovery and
purge work, including neighbor repair. Both roots use the signed registration protocol
on build, recovery, index DROP and collection DROP. Old readers keep their generation
until their snapshots drain.

#### Build and memory

The builder reads one visible document at a time, in the order of the ids, from the
catalog's directory. It creates detached HNSW and companion roots with negative receipts,
uses the shared build loop with chunks of at most 64 references and values, then flips
both roots positive and publishes one definition in the same durable bracket. Failed
or cancelled builds leave reclaimable receipts. The graph uses the core defaults
of 16 upper-layer neighbors and construction breadth 64.

For dimension d, insertion reserves 96 KiB plus 136d bytes for the beam, visited
table, rank and neighbor selection scratch. Maintenance checks the remaining
statement grant, accounting for both versions and receipts across definitions and
the largest sequential workspace. The build additionally reserves 16 KiB for
initialization and charges chunk storage before filling it. Extraction charges
content bytes, JSON traversal, path and coordinate buffers before use. Cancellation
is checked between documents, coordinates, graph operations and scan batches.
Exceeding the statement budget gives CD05018.

#### Planning and filtered pages

Only a leading ascending approximate distance with a matching collection path,
literal similarity and query dimension can select `HnswScan`. The query vector must
be a literal array or an array parameter. The planner keeps grouped, distinct,
windowed and expanded input on the ordinary path. Exact calls, DESC, a preceding
key, no matching index or a missing or oversized LIMIT also use ordinary evaluation.
EXPLAIN records the reason in `ExactVectorDistance`. Other ordering and seek
selection skips vector definitions.

The demand is LIMIT plus OFFSET, up to 4,096. Unfiltered searches use the larger
of 200 and demand. WHERE uses breadth 4,096 to give sparse predicates more candidates
before the incremental scan advances its distance boundary. The executor reserves
64 bytes per visit for up to 20,000 lifetime visits, plus query and row workspace.
It checks the full predicate on each visible candidate before counting it toward
demand. If a visit limit, late discovery or natural exhaustion leaves a short page,
the executor releases the candidate workspace and evaluates the query exactly at the
same snapshot, through the [access without the graph](#nearest-pages). The same follows
where the statement has no room for the search. This also supplies any required NULLS LAST
tail.

Default ascending order scans the filtered companion entries first and retains the
whole NULL tie for secondary sort keys. The executor also reads the boundary ties
that the graph delivers. A tie that the graph finds after it has gone on to the next document
is left out, so among many equal distances the page can hold others than an exact read. Each
matching document goes to the ordinary projection, sort and paging
stages before the next one is read, and these put rows with equal keys in the order of
their ids. Distances are recomputed on the stored vectors.
Only membership among finite-distance candidates can be approximate.

### Full-text indexes

The engine supplies `DocumentTextAnalysis.Read` to the catalog, keeping the analyzer dependency
in the engine. The catalog supplies the document bytes, path descriptors, cancellation token
and optional build reservation. The same routine produces `PostingTerm` payloads and the
document length for incremental writes and bulk construction. Single-path indexes store
unmodified terms. With multiple paths, prepend one byte equal to the one-based field ordinal
to each UTF-8 term and to its query operands. This also scopes prefix expansion. A field
value is a string or one level of array elements that are strings. Merge their vectors in
descriptor and element order with one unused position between independently analyzed strings.
All other values contribute nothing. The vector has the core's limits on positions and
encoded bytes. See the [OQL limits](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#limits-and-diagnostics).

#### Writes, snapshots and retirement

A posting reference packs the page and slot of the document **version**. Every replacement
tombstones the old reference and inserts the new reference, including when all indexed text
is unchanged. Delete performs just the removal. A document with no terms still has a length
entry. Each side runs in the document's statement bracket and registers its posting undo
receipt with the coordinator's version store before proceeding. Statement failure, rollback
to a savepoint and transaction rollback reverse those receipts with the metadata and content.
Write conflict checks and the schema lock apply to these definitions too. Deployment
ownership follows the containing collection, including conditional session DDL.

One pinned statement snapshot controls definition lookup, posting cursors, ranking, metadata
visibility and content reads. The issuing transaction sees its own stamps. Other sessions
keep the versions selected by their snapshots. A pin older than the first usable definition
receives CD01058. A pin preceding a drop can continue to search the retired generation.
Posting registrations share the B-tree manager's maintenance directory, so logical recovery
scrubs aborted stamps and the prune horizon protects visible entries. Index and collection
drop use the existing signed-root retirement and exact page owner reclamation protocol.

#### Bulk construction and recovery

Under exclusive index DDL admission, reserve the generation and validate the encoded definition
before building. A detached posting manager creates the empty index. The same durable bracket
writes a negative-root registration for its owner. The owner stays pinned while construction
is active. Stage visible references and lengths in unsigned reference order and postings
in bytewise term, unsigned reference order. `DocumentPostingBuildInput` holds both inputs. It
charges 48 bytes for a document and 192 bytes for a posting plus the bytes of its term and
payload. Each document's extraction and 192 KiB of core workspace are charged beside it. The
core also keeps the documents' references in 4 KiB steps, about 16 bytes for each page of
documents, when the budget has them left after the input is complete. A refusal of these makes the
build slower and does not fail it.

The first refusal hands every entry to one `StorageTempSorter` in the engine's temporary space.
The sorter takes a quarter of the grant that the entries leave, at least 64 KiB, and the rest
stays for the extractions. When it is the extraction of a document that does not fit, the waiting
entries go to the sorter and the document is read once more. An engine without a root path has no
temporary space, and a sort can be refused by the space's quota or by the free space on the disk.
These builds fail with CD05018 and abandon the owner. The files are deleted when the build ends.

Advance `PostingIndex.BulkBuild` under checkpoint admission for each storage transaction
of at most 64 input records. Checkpointing can proceed between steps. The final advance
installs the trees. A durable bracket then flips the sign of the registration and inserts
the versioned definition. Its commit confirms the preceding build records, including
installation. Reattach the directory, publish the in-memory version
and commit the DDL transaction. A crash before publication leaves a retirement receipt.
A crash between publication and logical commit leaves an aborted definition for recovery
to discard and a registered orphan for retirement. After logical commit both trees and
the definition are durable. No reader can select a partly built generation.

#### Planning, execution and relevance

Bind SEARCH calls per query block before binding SEARCH_SCORE. Parse the clause restrictions
before choosing the first visible covering FTS definition in ordinal name order, honoring
the optional name. Compile clauses with its analyzer to positional `TextQuery` nodes. A
clause over all paths becomes a disjunction of path-local expressions. Conjoin positive
clauses within each alternative and subtract the union of its exclusions. Ordinary index
selection skips FTS, vector, planar and geospatial definitions. EXPLAIN emits `FullTextSearch` with the selected name.

An execution stores visible hit sets by call identity and resolves scores by source binding.
A positive mandatory conjunct on the driving collection can seed candidate reads. Choose the
smallest such set, then evaluate the original predicate. Without a mandatory conjunct,
evaluate membership over the documents that the other conditions leave, so OR, NOT, outer rows and
nonmatching documents remain correct. UPDATE and DELETE materialize the same snapshot's targets
before mutation.

`DocumentSearchPath.Input` is the access that the planner chose without the searches: an index, an
intersection, named documents, a range of ids, or the collection. It supplies the documents when no
search is mandatory, so `d.a = 5 AND (SEARCH(d, 'red') OR d.b = 1)` reads the documents of the index
on `a`. The hits are loaded first all the same, because the condition and SEARCH_SCORE look them up
by the id. A short page in the order of the ids reads the collection instead of a range with more
than 512 entries, by the rule for [LIKE](#reading-in-portions-and-ranges-of-ids-2323).

Beside a mandatory search the hits supply the documents, and Input only leaves some of them out.
Named ids always do. An index or an intersection does where the planner expects fewer entries than
there are hits, so it counts the entries of a single index too when a search is mandatory. The
executor stops to read such a list when it has more entries than hits, or when it needs more than
half of the memory that is left, and reads all hits then. A document without the words is never
read, so a condition that would fail on it does not. EXPLAIN shows `narrowed_by=ids` or
`narrowed_by=index_with_fewer_entries` on the search, with Input below it.

Query structures, posting workspaces, retained hits and result buffers use the statement
grant. A bound stop gives CD05018 instead of returning a partial answer. An overbroad
prefix gives CD02030.

For a single mandatory search ordered solely by descending score with LIMIT and no residual
predicate, grouping, window, binding or DISTINCT operation, request the best OFFSET + LIMIT
hits from `FindTopK`. This bounds the heap and subsequent document reads. A score-only
sort of that form retains the core's ascending unsigned reference tie break for both
unpaged and paged results on a snapshot. The core still
visits all matching postings. Without that bound, first count hits for the exact heap size.
Unranked searches use a streaming posting cursor. The executor evaluates any additional
filter and order requirements before applying a page.

The default shared rank uses weight 0.1 and no length normalization or corpus statistics.
Use distinct query spellings including field tags. For a conjunction or phrase root with
multiple spellings, consider position pairs across operands at positive distance `d`.
The contribution is `0.1 * sqrt(f(d))`, where `f(d) = 1 / (1.005 + 0.05 * exp(d / 1.5 - 2))`
through 100 and `1e-30` thereafter. Combine contributions as one minus the product of
their complements, with `1e-20` for no effective pair. For prefix matches, the last matching
lexeme in UTF-8 order represents that operand when pairing with later operands. Otherwise
sum `0.1 / n²` over the one-based occurrences of each matching lexeme for each operand,
then divide by `π² / 6` and by the distinct operand count, including absent terms. SEARCH_SCORE
exposes the resulting single-precision value as an OQL number. Differential tests independently
count positions and compare scores within absolute error `0.000002`.

### Scalar and array indexes

Index definition and physical registration records use catalog v8. Other record kinds
retain their current versions. Startup validates metadata and tree formats before the recovery
scrub. V1 through v7 index catalogs are refused with a recreate remedy. There is no legacy reader or upgrade.
The refusal names the database, comes before the open creates its coordinator, and leaves clean
or crashed file sets byte-identical, for both older definition and registration records.


`CREATE [UNIQUE] INDEX [IF NOT EXISTS] <index-name> ON <collection> (<path>, ...)` and
`DROP INDEX [IF EXISTS] <index-name> ON <collection>` are OQL statements. `DocumentPlanner` binds them to
catalog-operation plans and `DocumentPlanExecutor` executes those plans under an autocommit
statement's `TransactionContext`. The session refuses OQL DDL inside an explicit transaction
with CD04105 before planning.

The create path uses the same segment grammar as a WHERE path, including nested object fields,
array subscripts, and bracket-string property names. Planning converts those segments to the
catalog's lossless canonical path without changing their case or treating a property name's
punctuation as structure.

CREATE INDEX paths remain document-relative: the collection name is not an alias in index keys.
ON items(items.g) stores the path items.g.
Queries reach this index through WHERE items.items.g = 9; WHERE items.g = 9 means g and uses (g).
DISTINCT ARRAY source paths follow the same rule; projection and WHEN paths remain relative to
their element variable. Couchbase's algebra/index_create.go:93-95 uses the keyspace formalizer;
expression/formalizer.go:24, 181-182 and 478-479 maps the keyspace to SELF without registering its
name as an alias, and expression/identifier.go:71-87 reads the identifier as a document field.
Sarging preserves that distinction at expression/formalizer.go:361-363, 378 and 481 (6d40d1dd;
the language dialect links each source). Catalog paths, encoding and introspection retain the same
document-relative spelling, including self-named fields, with no persisted format change.

The executor takes the logical database's exclusive writer lock, enforces schema ownership using
the specific `CREATE INDEX` or `DROP INDEX` operation name, and delegates the transactional
catalog/tree work to `DocumentCatalog`. The catalog owns index definitions and maintains shared
B+Trees during every Put/Delete and collection drop. Index creation populates existing documents
in its transaction; queries never lazily build trees. Dropping an index removes its visible
definition in the same transaction, so subsequent physical plans stop selecting it while older
snapshots retain their defined visibility.

A failed statement can have made trees whose pages its rollback freed, and a full-text or vector
build publishes a tree that the set in memory does not have. The catalog marks its trees as
unread then, under the apply gate, so no other writer uses them before that. The next use of a
tree, by a query, a write, an undo or a purge, first reads every registration and root again. The
failed statement itself reads nothing and reports its own error.

That read can fail, for example when the page cache cannot write out a page to make room. The
trees then stay unread: each use repeats the read and fails with its error until it succeeds, for
healthy indexes too, and a rollback waits for the version purge to repeat its undo. Nothing saves
a registration from an unread set, because it would write every registration a second time and
the database would not open again.

Conditional creation preserves an existing same-named definition regardless of its paths or
UNIQUE flag. Conditional removal ignores an absent name. Under schema ownership, an existing
index still refuses removal, while an absent conditional DROP is a no-op. Snapshot conflicts
are checked before no-ops. After collection-identity checks, a present schema-owned index
retains its ownership refusal before document/index-set conflict checks; an absent conditional
DROP still checks those conflicts before returning its no-op. Index definitions and populated
entries share one autocommit transaction; OQL DDL is refused inside an explicit transaction.
INSERT, UPSERT, UPDATE, DELETE and CRUD share eager atomic maintenance of every index.
UNIQUE violations use `DocumentConstraintViolationException`, CD03020
(23505); non-scalar UNIQUE components use CD02021. NULL and MISSING components never conflict.
Checks are immediate per row, so a swap can fail; a failed explicit transaction requires caller
RollbackAsync before session reuse (#1225). The wire sends ExecutionFailure (6) and remains usable.
Randomized fixed-seed tests compare scans, one/two/three-path seeks and post-DROP scans over mixed
shapes, scales, parameters and contradictory bounds, including negative decimal bounds whose
prefix successors skip trailing FF bytes. The process fixture checks raw entries in
both trees after committed/abandoned UPDATE, UPSERT, DELETE and Put, then probes uniqueness twice.

Successful index DDL returns a command `DatabaseResult` with `Success` status and an affected count
of zero; index definition changes are not document-row mutations.

`ChooseAccess` takes a predicate and source alias independently of SELECT, so SELECT, UPDATE and DELETE
share the same physical access selection. The planner uses applicable equality/range predicates on indexed paths,
including parameters, reversed operands and conjunctive bounds. Bounded index-entry probes rank
candidate cost first; ties rank longest leading equality prefix, then a range on the next path,
then UNIQUE, then ordinal index name. Comparable complete inputs may intersect identities. A bound
only on a non-leading path scans. Equality-prefix and trailing-range seeks use prefix successors;
EXPLAIN names the index and prints all equality and range components. Single-path descriptions
retain their existing inclusive/exclusive scalar-bound spelling. The executor reapplies
the full predicate to candidates, preserving mixed-shape semantics. See the
[catalog design](DESIGN.md#catalog-component)
for composite key collation, NULL/MISSING rules, uniqueness arbitration, visibility and restart recovery. META expressions are
not document paths and never select a content index. An equality or an IN on META(alias).id names
the documents to read ([Lists and document ids](#lists-and-document-ids-2321-2322)). An inequality
or BETWEEN on it limits the ids that are read ([Ranges of
ids](#reading-in-portions-and-ranges-of-ids-2323)), and so does LIKE. Other metadata conditions stay
residual filters over the access that another conjunct chose, or over a scan.

## RETURNING results (#1727)

The [OQL dialect](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md#returning-1727)
defines the grammar, target binding, image rules and output order. DocumentPlanner validates the
optional projection with the engine's function catalog and SELECT's naming/type logic, while
forbidding aggregates. Input validation traverses RETURNING even for empty candidate sets.
DocumentPlanExecutor projects each successful write's returned Document for INSERT/UPSERT/UPDATE;
DELETE projects each matched pre-image while reading the statement snapshot, then stages only
identities and owned projection values before deleting. The statement owns every write
and projection, so its normal failure path rolls back all writes and indexes before returning.
Explicit transactions retain the existing abort-until-rollback contract. A result is returned only
after all projections, frame-size/depth serialization preflight and metadata normalization succeed; JSON cells are cloned before their
image JsonDocument is disposed, and no unprojected image is retained by the result context.
Constructor-depth CD05015 names RETURNING and carries the constructor expression span. Token
enumeration checks serialized depth explicitly, including a named projection's wrapper, for
CD05019; serialization preflight does not relabel unrelated InvalidOperationException failures.
DELETE reports its staged count and checks the actual deletion count against it inside the
transaction. Divergence is an InvalidOperationException invariant failure before commit, so
the normal rollback path restores every write and no inconsistent completion can escape.

DocumentQueryResult stores an affected count (default -1 for reads) with the owned result rows.
SELECT's result construction also supplies RETURNING's fixed names, empty-input static types,
Int64/Decimal promotion and bare MISSING-to-null normalization. Lone star retains original image
bytes. EXPLAIN emits Returning or ReturningValue child nodes without evaluating projections.

The parameters of one wire request, and the content of one Put, have an allowance of
`StatementMemoryBudget`, checked before the JSON is parsed and separate from the statement's own
([request memory](../../Assimalign.Cohesion.Database/docs/DESIGN.md#memory-of-request-values)).

Documents previously had no statement memory budget. The new positive StatementMemoryBudget
engine option defaults to SQL's existing 64 MiB convention and is snapshotted at construction.
It bounds retained RETURNING results: metadata, row/value arrays (including normalization/result
copies), scalar objects/strings, cloned JSON and whole-image bytes. Each JSON clone costs
128 bytes of ownership overhead plus its raw UTF-8 length plus 12 bytes per JSON token
(including property names and both container delimiters). JsonMarshal.GetRawUtf8Value and
struct enumerators measure this without allocating a UTF-16 text copy. This accounts for dense
arrays by token count while large strings pay for their bytes. A lone star retains one clone
and one original raw image; each representation is charged once. A 1,024-byte ASCII object
with one string property costs 2,448 bytes per row (224 row storage + 1,200 clone + 1,024 raw),
plus 208 bytes of statement metadata. Charges accumulate before rows enter the result list; CD05018 at the clause span rolls
back the statement on exhaustion. SELECT source/group staging, aggregate states and aggregate results share this limit and release reservations according to their lifetimes, as described above. OQL mutation pending buffers share this owner (#1755). UPDATE reserves 160 bytes plus twice the key length and the patched UTF-8 length per row; DELETE reserves 96 bytes plus twice the key length per identity. INSERT/UPSERT reserve 192 bytes plus twice the key length for the pending list and duplicate-key set, then 32 bytes plus the encoded content length. Repeated keys are checked before reserving another slot: a duplicate retains no additional key and keeps CD03012 even near the grant limit. SELECT source results remain charged while INSERT/UPSERT SELECT builds pending writes. Every buffer is completely staged before mutation, so a pending-buffer CD05018 occurs before the first write. Scoped reservations release on success, validation failure and cancellation, independently of operation cleanup. The public option is a model configuration
capability, not an assembly-visibility bridge. No new public interface or dependency is added.

The server serializes both counts into Complete. Documents.Client accepts an
Execute result header with affected count -1, or with a nonnegative affected count equal to the
received row count. Negative values below -1 and disagreeing counts remain protocol violations.
Both InMemory and TCP tests observe Failure before any result header
for a projection error, owned image metadata, explicit rollback, budget failure and connection
reuse. The NativeAOT sample exercises all four forms and projection rollback on both transports.
No disk or frame-layout change is made.

Image reference: RavenDB src/Raven.Server/Documents/Patch/PatchDocumentCommand.cs:354-356 returns
ModifiedDocument when requested. The SQL++ references and Cohesion's transactional divergence are
linked in the dialect contract.

## Data mutation and serialization semantics

OQL UPSERT uses the [SQL++ KEY/VALUE grammar](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/upsert.html)
and INSERT's staging and validation. It has Put semantics: an absent key is inserted and an
existing key receives the complete replacement value, with omitted properties gone. A fresh
durable version is allocated even for identical content; other documents retain their versions.
Both VALUES and SELECT forms validate all rows before writing, and a self-source reads the
statement snapshot. A repeated ordinal key fails the whole statement with DocumentDuplicateKeyException
(CD03012), without applying last-writer-wins. The failure rolls back autocommit or aborts the
whole explicit transaction under #1225; the caller rolls back that transaction before reuse.
No statement-level version precondition is supported in T1: OPTIONS remains CK00001 and
expiration is not implemented. Optimistic replacement uses PutAsync(expectedVersion) or
UPDATE WHERE META(d).version = $v. RETURNING follows the affected-image contract above.

UPSERT calls the same WriteAsync primitive as INSERT, UPDATE and PutAsync, with insert-only
checking disabled. It writes the new content first, tombstones the old content, then saves
the catalog entry with old/new index-key maintenance, all in one logical transaction. An intervening
committed writer is a [write conflict](#write-conflicts-1470). Schema ownership
permits content writes; virtual system collections are read-only and missing destinations
are never created. EXPLAIN describes Upsert/UpsertSelect without mutation. Completion reports
the written-document count and optional RETURNING frames. The process-exit fixture and its raw
B-tree assertions prove committed old-key removal and abandoned new-key removal after recovery.
The catalog layout is unchanged, so no format bump or upgrade path is introduced.

The shared INSERT/UPSERT JSON writer now uses the existing RFC 8259 encoder used by UPDATE.
Non-ASCII text (including é, CJK, < and supplementary Unicode scalars) remains UTF-8;
quotes, backslashes and controls are escaped. VALUES parameters and constructors share the
same serialization and storage validation. Other whitespace and original escape spelling may
be normalized, as in INSERT. No public boundary or wire layout is widened.


OQL DELETE FROM collection [AS? alias] [WHERE predicate] collects matching document ids from
the statement snapshot before its first write, in ordinal identity order. Candidate retrieval
uses the chosen access; the complete predicate is always reapplied, including metadata
and mixed-shape values. Each candidate and deletion checks cancellation. This materialization
prevents mutations of index entries from changing the candidate set (Halloween safety).

DELETE and the public collection DeleteAsync share one internal delete primitive beside
INSERT's write primitive: writer lock, collection/index snapshot checks, current-document
conflict check, content tombstone and catalog/index removal. All use the statement's single
TransactionContext. A later conflict takes back earlier deletions, and an automatic failure
deletes nothing. Failure inside an explicit transaction aborts all its work under #1225.
Rollback restores documents and index visibility; an older snapshot still sees committed
deleted documents. Re-inserting a deleted id receives a strictly higher version.

Without WHERE, DELETE removes every document while retaining the collection and its index
definitions. A zero-match delete succeeds with affected count zero. Schema ownership permits
content mutation; system sources remain read-only and missing collections give CD01002.
Without RETURNING, the existing Complete affected count reports deletions with no Document frames. USE KEYS and DELETE LIMIT remain deferred. No catalog-format or protocol change is needed.
The process-exit fixture checks document reads and index-seek query results after committed
and interrupted uncommitted deletions. Catalog restart tests inspect the recovered
`by_rank` B-tree directly under the latest snapshot: a committed-deleted key has no live entry,
and an abandoned deletion restores exactly one. The engine's journal fault-injection test also
checks document reads and indexed lookup after an uncommitted DELETE's abort record is lost.
These fault-injection cases defer background page write-back alongside other maintenance so
the test flow alone drains the buffered abort record.

OQL INSERT creates externally keyed documents using the [SQL++ KEY/VALUE forms](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/insert.html).
A collection declares no key field. Id-less AsterixDB/PartiQL forms are refused and ids are never
generated. SELECT output names supply KEY and optional VALUE; omitting VALUE stores the entire
row in projection order. All source rows and VALUES inputs are materialized and validated before
the first write. JSON uses only Utf8JsonWriter and JsonElement with the 128-level storage limit.

Numeric literals retain their JSON digits until evaluation. Before normalizing a numeric
JsonElement (including numbers nested in parameters), the evaluator delegates exact decimal
representability to `DocumentStorage.ValidateContent`. Rounding, underflow and overflow raise
CD02007 (SQLSTATE 22003), with the offending literal or parameter span. This also applies to
computed INSERT SELECT inputs. Final document validation precedes all writes; other invalid
INSERT JSON carries CD02008. INSERT, UPSERT, UPDATE and both MERGE write actions reject
invalid Unicode with CD02008. The evaluator and DocumentValue.FromJson check JSON literals,
referenced parameters and registered function results before decoding them. The encoder
checks .NET strings before conversion to UTF-8. This preserves the
distinction between an unpaired surrogate and an actual U+FFFD character.
The input walk validates numeric literals and referenced JsonElement parameters before planning,
so grouped-expression matching and empty sources retain the same located numeric refusal.
Unused parameter-map entries remain ignored.

INSERT, UPDATE and PutAsync share one internal write primitive inside the existing statement operation:
writer lock, collection/index snapshot checks, current-key check, content write/tombstone,
durable version allocation and catalog/index maintenance. A statement is atomic, including its
index changes. A failure in an explicit transaction rolls back all of that transaction's work
and leaves it Faulted until rollback, as described above. Schema ownership restricts DDL only:
INSERT accepts Schema-owned collections. Missing collections are never created implicitly.

An existing or repeated key raises DocumentDuplicateKeyException with CollectionName,
DocumentId and diagnostic CD03012. An existing INSERT key reports "Collection 'items' already
contains document key 'n'."; an INSERT/UPSERT key repeated within one statement reports
"Document key 'n' appears more than once in one statement." This follows PostgreSQL's separate
same-command cardinality refusal (src/backend/executor/nodeModifyTable.c:2828-2830 in the reference clone).
Shared KEY, VALUE, VALUES-context, output-binding and JSON-depth failures name the statement's
INSERT or UPSERT verb while retaining their existing codes. Input validation also runs for
EXPLAIN UPSERT and SELECT sources with zero rows, so unused execution paths cannot hide an
unbound parameter or a lossy JSON number.

Duplicate-key messages deliberately name the key because document
identity is an explicit caller-supplied address, matching the CRUD expected-version diagnostic;
this differs from SQL constraint diagnostics that omit key values. A same-key insert committed
after the snapshot is a write conflict first, because current-state conflict checks precede
duplicate detection. A statement that begins again then reports the duplicate. Successful inserts allocate strictly increasing versions;
rollback may leave sequence gaps. A successful command reports its inserted-document count.
Without RETURNING, the existing wire Complete carries that affected count with zero Document frames; duplicates
are ExecutionFailure and preserve the wire session. No protocol or catalog format changes occur.

A top-level MISSING KEY or VALUE fails the whole statement; KEY must be a nonblank string.
MISSING object members are omitted, while explicit NULL members are stored as JSON null, both
in object constructors and in INSERT SELECT without VALUE. This follows Couchbase INSERT's
NULL and MISSING object examples (examples 7 and 8 in the linked reference). For example,
{'score': MISSING, 'amount': NULL} stores only amount:null. NULL itself is also a valid VALUE.
Object constructors first build one ordinal keyed map: later non-MISSING members replace
earlier values of the same name, so SELECT and INSERT both produce `{"a":2}` for
`{'a':1, 'a':2}`. The language DESIGN records the Couchbase source and extension rule for #1128.

[META](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/metafun.html) reads
metadata attached to the source document, so missing content fields never erase its identity.
META([alias]).id returns that external key; .version exposes Cohesion's durable version rather
than Couchbase's cas property. These values travel with rows through filtering, grouping and
projection. Bare calls, unsupported members, mismatched aliases, VALUES use and system sources
are planning errors. Metadata is never resolved as a content path or a key-lookup access path.

The existing collection API provides deterministic mutation semantics: Put replaces the complete JSON value
by ordinal identity, Delete removes that identity, and each operation either
completes in its transaction or rolls back. Put captures caller memory before
awaiting and returns a new version. An optional expected version must match an
existing visible document; mismatch fails. Versions use the durable kernel
sequence allocator, are strictly increasing for successful writes, and may have
gaps. Delete/reinsert and restart never reuse an old version.

Nested objects, arrays, and scalar roots are accepted. JSON validation and exact
byte-preservation rules are specified in the
[storage format](DESIGN.md#storage-component).
Adding/removing fields and changing a scalar's type are supported complete-document
replacements. They need no compiled schema migration and update indexes in the
same transaction. The new shape can change predicate membership and projection
types by the explicit mixed-shape rules above.

## Lifecycle and durability

`DocumentDatabaseEngine.Create` starts five workers. They handle checkpoints,
write-ahead-log flush, dirty-page write-back, MVCC version purge and index maintenance. `Workers`
exposes them through the existing engine contract. The observable state is Running,
Faulted while a worker keeps failing, and Disposed after close.

A worker failure never ends a worker (#1268). Each worker catches per database: a failed
checkpoint, page write-back or group flush of one database is reported
(`DatabaseEngineWorker.ReportFailure`, the worker's `Fault`), the pass goes on to the next
database, and later passes skip that database for `DatabaseEngineWorker.FailureBackoff` (one
second, PostgreSQL's error sleep, `src/backend/postmaster/checkpointer.c:286-346`,
`bgwriter.c:154-205`) while every other database keeps the worker's full pace (#1268 review); the
first pass that finishes that database's work clears its record, so the engine is Faulted exactly while a worker
keeps failing. A failure that took a database offline (a failed durable flush, a failed drain of
the journal's append buffer, #1252, or a failed header slot write) is not the worker's: the
workers skip the database and the engine lists it in
`OfflineDatabases`. The root engine base's pump runs a worker again after the backoff if its loop
ever ends early, and the engine then reports Faulted until disposal; a `DatabaseEngineWorker`, the
only kind the engine attaches since phase 4 of the concrete-types plan, records a failed pass
instead and its loop lets nothing escape. Each pump thread is named for its worker
(`{engine}/wal-flush` and its siblings; it was `{engine}/{kind}` before phase 4). Before #1268
the pump caught outside the worker's loop, so one unexpected exception ended that worker for
good. `DocumentWorkerResilienceTests` fails a
checkpoint's and a write-back's page writes (the worker reports, backs off and recovers while
the other database's work goes on), a group flush's drain or fsync on the flush worker's own
thread (only its database goes offline, `StorageOfflineCause.JournalFlush` either way), and a
header slot write (the database goes offline with CD06102, naming "a write of the file
header", and its files stop changing). It also checks that a database whose checkpoints keep
failing leaves the other database a pace a worker-wide backoff cannot reach: over a shared
six-second window more than twice the backoff's checkpoints, the floor that fails every
worker-wide backoff or stall of one backoff a pass, with the median second's share of the no-fault
checkpoints as a secondary signal. A smaller worker-wide slowdown can pass; the deterministic
signal that would catch it is required follow-up work (the SQL engine's DESIGN.md, "Engine-owned
background workers"). It also checks that a writer
queued for the database writer lock when the database goes offline (a header slot write, a
journal fsync or a journal drain failing) gets CD06102 at once instead of waiting for the reopen: an offline
database undoes nothing, so the writer holding the lock keeps it, and the coordinator ends every
lock wait instead (`TransactionCoordinator.AbandonLockWaits`, wired to the storage's offline hook).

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
`DocumentDatabaseEngine.TakeDatabaseOfflineCore` takes the database's storage offline with the
`StorageOfflineCause` that names the worker (`CheckpointFailures` and its siblings). A second checkpoint in a row
that fails while the database's journal holds `JournalSizeLimit` bytes (an engine option; zero, the
default, means four times `CheckpointJournalSize`, 1 GiB at its default) takes it offline with
`JournalSizeLimit`; one failure of a journal that reached the cap with no failure at all (#1283)
is retried like any other. Either way the database goes offline through the #1243 machinery: every
operation is refused with `CD06102`, its lock waits end, nothing more is written to it, and the
engine lists it in `OfflineDatabases` until `OpenDatabaseAsync` reopens it (a hosted engine's
application reopens it with backoff, owner decision 22). The engine takes it offline on a thread-pool thread, never the worker's,
so a give-up that waits for a hung fsync of that database holds back none of the others, and it
finds the database in its published snapshot, without its registry lock.
Once the database is offline, or whenever it closes, the engine ends every
worker's failure record of it, so the engine reports `Running` at once and a reopened database
starts a new streak; a database already offline or closed is not counted.
`DocumentWorkerResilienceTests` pins it: a checkpoint failure that persists takes only its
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
Disposal is idempotent: stop/join workers, dispose coordinators (rolling back open
transactions), then durably flush and close each storage file set. Close errors
are aggregated after attempting every database.

**A database closed outside the engine is skipped, then forgotten** (owner decision 33 of
2026-10-06, #1289). A database its holder disposed, directly or through `session.Database`
(option B, "Sessions and authority"), stays registered only until its close ends. The close then
tells the engine (`DocumentDatabaseEngine.ForgetClosedDatabaseCore`), which stops tracking it, so a
later `OpenDatabaseAsync` opens it again
from its files: a new instance with every committed document. An in-memory database reopens with
its documents too, because the engine keeps each in-memory file set's streams until its own
disposal releases them (`DatabaseMemoryFiles`) and the open copies the closed streams' bytes and
runs the same recovery over them (#1272); before #1272 an in-memory reopen got empty storage.
While the close runs, an open waits for it (the root `DatabaseEngine.OpenDatabaseAsync`),
`TryGetDatabase` does not report
the database, a create of its name is refused as existing, and a drop or the engine's disposal
waits for the close, so nothing reuses the files under it. The forget removes the instance under
the lock of the registry, and only when the registry still holds that same instance. A holder's
close that stalls (a fsync that does not answer) holds back the creates, opens and drops of this
database and the engine's disposal, and no other database (root `DESIGN.md`, "A stalled close
holds back its own database").

For the window between the close and the forget the workers skip the database:
`DocumentDatabase.IsClosed` reads the base's disposed flag, `DocumentDatabaseEngine.IsOpen` is
false for the closed database, the version-purge worker skips it in its pass
and in its trigger wait, and the checkpointer skips it
through the model's `IsCheckpointDue`, which is false for a closed database (the pass is the
engines' shared one, and its `IsOpen` check covers only a checkpoint that raced the close). A
close that was not idle leaves the journal untruncated: when its retry of a deferred undo still
fails, the close keeps that writer in flight (#1226), so the closed storage stays due for a
checkpoint it refuses. The flush and write-back workers skip it too (`DocumentDatabase.IsClosed`),
and an `ObjectDisposedException` from a close that raced their visit is tolerated through
`IsOpen(DocumentDatabase)` rather than recorded. Until owner decision 25's review they visited the
engine's storages rather than its databases, and reported under the storage's name, which a
storage reads from its file header: a database opened from a copied file set carries the
original's, so its persistent failures would have taken the original offline. Before the skips, the version-purge worker failed
on the closed database's disposed coordinator every pass (21 failed passes in half a second at
20 ms intervals); and when the checkpointer had a failure recorded for a database whose close was
not idle, every poll handed a lane the refused checkpoint, which kept the failure recorded.
Either way the engine reported `Faulted` for good and `Database.Hosting` reported it degraded
until the engine was recreated. The workers do what PostgreSQL's background workers do with an
object dropped under them: check that it still exists and skip it quietly. Autovacuum leaves out
a dropped or partially dropped database (`src/backend/postmaster/autovacuum.c:998-1000`,
`:1859-1868`) and a relation dropped since it listed it (`:2510-2513`), and the checkpointer skips
the fsync request of a dropped relation, which the drop canceled before it unlinked the file
(`src/backend/storage/sync/sync.c:400-411`, `:492-503`). A close here happens outside the engine,
which learns of it only when it ends, so until then the workers read the database's own flag
where PostgreSQL reads the cancellation. `DocumentWorkerResilienceTests.DisposeAsync_DatabaseClosedOutsideTheEngine_ShouldLeaveTheEngineRunning`
closes a database both ways under 20 ms worker intervals and asserts that every pass succeeds,
no worker records a failure, the engine is `Running`, the other database takes writes, and the
open opens the database again with its 20 documents.
`OpenDatabaseAsync_DatabaseClosedOutsideTheEngine_ShouldReopenItWithItsDocuments` closes it both
ways, in memory and on disk, with a document of an uncommitted transaction: the reopened instance
is new, holds the committed documents and not the uncommitted one, takes writes, and a second
close and open keeps them.
`DocumentWorkerResilienceTests.CheckpointWorker_FailingDatabaseClosedWithAWriterInFlight_ShouldEndItsFailureAndLeaveTheEngineRunning`
records a checkpoint failure for a database whose page writes fail, closes it with a rolled-back
transaction's undo deferred behind a bracket that holds every page, and asserts that the
checkpointer's failure ends and the engine runs again (before the checkpointer's skip it stayed
`Faulted` for the test's 30 seconds).

File-backed databases have `document.dat`, `document.log`, and `document.bak` under
one directory, `<RootPath>/<storage name>`, where the storage name is the invariant lower case of
the database's name (#1392). Database names compare ignoring case, so every spelling reaches that
one directory on every OS: on Linux an open of `SALES` finds `sales`, a create of `SALES` after
`sales` is refused as existing, and a drop of `SALES` drops `sales`. The mapping
in `DatabaseFileNames` is shared with every model (see §3.3 of the area design). A name follows the area's one rule, with the same verdict on every OS: 1 to 128 ASCII
letters, digits, `_`, `-` and `.`; no leading, trailing or doubled dot; no Windows device name
before the first dot. Enumeration takes each directory that is a lower-case valid name holding
`document.dat`, so it skips a case-variant directory made outside the engine (outside the
contract: on Windows and macOS the file system resolves an open's lower-case path to it). An open
needs `document.dat` too. A directory without it receives a coded `DatabaseNotFoundException`.
Only a declared create can retry in an empty directory. An explicit drop removes the directory.
`TryGetDatabase` is a lookup, so a name that breaks the rule is not found rather than refused. A
database reports the spelling its storage header kept from its create, whatever spelling opened or
listed it. In memory the engine's `DatabaseMemoryFiles` keys the file set by the same storage name.
`DocumentDatabaseNameTests` pins each case in memory and on disk, asserting the exact directory
names it leaves with ordinal comparison. Open performs kernel WAL replay with its
checkpoint deferred, scrubs uncommitted record writers and index changes, and then
completes the recovery checkpoint. Before the scrub it checks every index tree's
B-tree page format 4 (`DocumentCatalog.EnsureIndexFormat`, #1194): a database whose
indexes use an earlier page format is refused with "Database 'x' cannot be
opened. CK06101: …". Clean and crashed databases are left byte-identical: the check reads the
recovered pages before all writes (#1744). A file set in another storage
format (#1251) is refused by the storage before its journal is read, and the engine names
the database: "Database 'x' cannot be opened. CK06001: …", the storage's
`StorageFormatException` as its inner exception, the files byte-identical
(`DocumentEngineTests`). Both synchronous and grouped durability
acknowledge commits only after the journal is durable. Memory-backed databases
use the identical storage/transaction implementation over in-memory streams.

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

A missing journal or backup beside an established data file gives `CD06103` in
`DatabaseException.Diagnostics`. A complete header proves the sidecars existed at creation.
Their absence can mean an interrupted drop or lost acknowledged commits. The engine never
silently recreates a sidecar, even beside an empty closed database. Preserve ambiguous
files and restore a complete backup. This follows Neo4j's
missing-log refusal (community/configuration/src/main/java/org/neo4j/configuration/GraphDatabaseSettings.java:697-698;
community/kernel/src/main/java/org/neo4j/kernel/recovery/Recovery.java:1146-1153).
Before any header slot verifies, only a declared create can start over, subject to
the [shared restart rule](../../Assimalign.Cohesion.Database/docs/DESIGN.md#interrupted-create).
An empty directory or only empty sidecars give `CD06103` on ordinary open or create.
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

## Storage operations (#1243, #1254, #1226)

**A failed fsync takes the database offline (#1243).** When a durable flush of the
database's journal or data file fails, the storage goes offline (`Database.Storage`
DESIGN.md, "A failed durable flush takes the storage offline") and nothing more is written to
the file set, closing included — PostgreSQL's `PANIC` on a failed WAL fsync (`issue_xlog_fsync`,
`src/backend/access/transam/xlog.c:9877-9937`; the commit critical section in
`RecordTransactionCommit`, `src/backend/access/transam/xact.c:1470-1583`; and `data_sync_retry`
off, `src/backend/storage/file/fd.c:3966-3987`), scoped to the database. The statement whose
commit flush failed gets `DatabaseTransactionCommitUnconfirmedException`, its message leading
with `CD06102` (owner decision 24). Every later operation —
a new session, an OQL statement or typed request, a collection call, BEGIN, and the COMMIT or
ROLLBACK of a transaction open at the failure — is refused with `DatabaseOfflineException`, code
`CD06102`, carrying the storage's `StorageOfflineException`. The wire server returns this refusal as an Unavailable failure with structured CD06102 diagnostics.
The workers skip the database. Closing its sessions and transactions writes nothing. A statement
whose storage bracket wrote a commit record before its flush failed is reported as
unconfirmed (`StorageOfflineException.CommitRecordWritten`). The engine stays `Running`;
`DocumentDatabaseEngine.OfflineDatabases` names the database, and `Database.Hosting` reports the
application unhealthy while it is listed. A header slot write that fails takes the database
offline the same way (#1268): no header write may run again in that process, so no checkpoint
could truncate the journal, and a database that kept accepting commits would grow it without
bound; the refusal's message names "a write of the file header".
`DocumentDatabaseEngine.OpenDatabaseAsync(name)` disposes the offline instance without writing
and reopens the file set, whose recovery keeps the unconfirmed commit if its record's bytes
reached the media and aborts every transaction that was open. `DocumentStorageOperationsTests`
fails the commit's journal fsync through a fault-injecting strategy over durable in-memory
handles, checks every refusal and that the file set did not change through the workers' passes
and the close, and reopens with and without the unconfirmed record's bytes. The test holds
its open transaction as a reader: the engine's single database writer lock would otherwise block
the failing commit.

**Buffer pool and checkpoint options (#1254).** `DocumentDatabaseEngineOptions` (and
`DocumentDatabaseEngineBuilder`) carry `BufferPoolCapacity` (32 MiB; whole 8 KiB pages, at least
1 MiB), `CheckpointJournalSize` (256 MiB; zero for time only; not negative) and
`CheckpointInterval` (5 minutes, was 30 seconds), all validated by `Create`. The checkpoint
worker checkpoints a database when its journal reaches the size (its storage wakes the worker
at once) or when the interval passed and its journal received records, looking at most once a
second otherwise; it checkpoints through the transaction coordinator, under the statement apply
gate, so a sustained load cannot keep it out, and it never waits for the gate: a statement that
holds it runs the checkpoint as it ends (`TransactionCoordinator.TryCheckpoint`), so a long
statement in one database cannot stop the other databases' checkpoints. An open database costs
up to about 33 MiB of pool memory once it touched that many pages; an in-memory one also holds
its data and its journal (up to the checkpoint size, briefly twice that while the buffer doubles
past it, released by the checkpoint). The reasoning is in `Database.Storage` DESIGN.md
("Capacity", "Checkpoint triggers").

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
`MaintenanceInterval`, so a transient failure releases the database writer lock within about a
second; a failure that persists is recorded as a worker fault and retried without stopping the
worker, and the first pass with no failure and no undo still deferred clears the fault
(`Database.Transactions` DESIGN.md). A full pass that fails keeps the database's failure until a
later full pass completes: the retries between full passes do not redo its work (owner decision
42 review; Sql DESIGN.md, "Deferred undo is retried on its own backoff"). That later full pass is
the database's own retry, a `FailureBackoff` after the failure, not the next
`MaintenanceInterval` (owner decision 46), so a full pass that keeps failing gives up at about
101 s, like the other workers.

## Limits and verification

The engine holds results, whole JSON values, groups, and the rows that GROUP AS, windows and sorting
need in managed memory. It reads the other documents of a statement one after the other ([Reading in
portions](#reading-in-portions-and-ranges-of-ids-2323)). UNNEST multiplies input rows and has no row
cap; scalar key JOIN/NEST can look up another stored collection in the same database. Chunk
persistence handles documents larger than a page but does not promise a bounded heap independent of
document/query size. Database-wide writer locking is conservative; there are no persisted query
statistics, general-predicate joins, external sort, replication, model-specific security or
compiled-schema provisioning.

Co-located tests cover nested/mixed JSON, expected-version writes, explicit commit
and rollback, both isolation levels, cross-database/session guards, direct-marked
schema ownership, indexed-versus-scanned queries, and file reopen. Storage/catalog
tests exercise crash images with committed and abandoned writes and index recovery.
The advertised-clause conformance loop gives each execution case its own 30-second cancellation
token as a hang guard, so time spent in earlier cases cannot exhaust a later case's budget.
All serialization and activation are static BCL calls compatible with trimming
and NativeAOT.

The frozen lock manager does not cancel queued requests on transaction rollback.
Documents rechecks the context after a writer grant and releases any grant to an
ended transaction. A caller cancellation token cancels a pending wait promptly;
without cancellation, an ended operation fails when the earlier writer releases.
Operation completion and abort are serialized to avoid duplicate logical rollback.

The engine's durability setting configures the storage's physical commit gate, and
the transaction coordinator's logical commit goes through it
(`Storage.EnsureCommitDurable`): under `Grouped` a commit waits for the WAL flush
worker's group flush, as `DocumentWorkerResilienceTests` shows (the failing fsync
of a grouped commit runs on the flush worker's thread). The WAL flush worker is the
engine-owned implementation of the shared storage flush duty.

## Document wire family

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

TerminalDrainTimedOut warns when the outer terminal deadline aborts a session. Event 14 carries
sessionId, drainTimeoutMilliseconds and suppressedCount, at most once per second per source.
The total-terminal-drain-timeouts counter counts every expiry, including suppressed warnings.
Normal peer-close linger expiry and a server hard abort do not emit this event.

`DocumentDatabaseServer.Create(engine, options)` binds its listener on Start and owns it through
Stop. An `AddServer(options => ...)` builder registration creates the same server; the factory
verb remains available. The server snapshots the listener, authenticator,
MaxSessions (100), AuthenticationTimeout (10 seconds), IdleTimeout (30 minutes), and
ShutdownDrainTimeout (30 seconds) and TerminalDrainLinger (two seconds). Authentication and idle
timers may be infinite; the drain budget and linger must be positive and finite in the runtime timer range. Stop cancels accepts and idle/handshake reads, drains active operations,
then aborts them when the drain budget expires. Rejected-peer cleanup is tracked through Stop.
An unset authenticator selects `DatabaseAuthenticator.AllowAll` on loopback or listeners without
a network address (in-memory, named pipe, Unix domain socket).
A non-loopback TCP listener requires an explicit authenticator, or `AcceptPasswords` and TLS, at
creation (`CK07103`, `CK07109`).
Readiness is the shared DatabaseServer state after a successful bind. The engine remains owned
by the composition root; an engine-built server is disposed by that engine.

Each connection binds one database at the shared handshake (A5/R1). Authentication precedes
opening its engine session. Only an authenticated peer gets `Unavailable` with the reason an
existing database cannot open, or hears at its deadline that the database is still being opened
([The open of a database at login](../../Assimalign.Cohesion.Database/docs/DESIGN.md#the-open-of-a-database-at-login)).
Unknown databases, refused authentication, callers that no principal of the database stands for,
incompatible shared versions and malformed requests receive coded shared Error frames and close.
Ping/Pong and Terminate use the shared protocol. Requests cannot select another database or model.
A caller's role comes from the principals that the database stores. Every request needs the
owner's role, an OQL statement and a command alike
([Principals and roles](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-and-roles)).

The server uses the session's internal `ExecuteStatementAsync` to parse and then invoke typed
execution, so the root traces each executed statement once. OQL's SELECT/WHERE/GROUP BY/HAVING/
ORDER BY, parameters, nested paths, aggregates, collection DDL and index DDL use the same executor
as embedded execution. `SELECT *` returns whole JSON values; projections return JSON objects
whose property names are the unique column names. MISSING members are omitted; explicit NULL
members emit JSON null (for example, `"x":null`). Both use Document (65) frames.
Document and collection commands use the existing session-bound operations and the connection's
explicit transaction, or automatic transactions when none is open. Text controls use Execute;
Ready status follows both Execute and Command, including complete failures. Pool
return rolls back active or failed work and requires Idle; no transaction-control frame is added.

### Envelope and payload layout

The shared envelope is unchanged: `u32be payloadLength`, `u8 messageType`, payload bytes. The length
excludes the five-byte header and is at most 16,777,216.
Documents sends each projection as a Document object (65). Omitted properties represent MISSING.

All integers below are big-endian. `str(x)` means `i32 byteLength` followed by that many UTF-8
bytes. `json(x)` means `i32 byteLength` followed by one complete UTF-8 JSON value. Negative lengths,
truncation, invalid enums/flags and trailing bytes are rejected. Offsets exclude the envelope.

| Byte | Name | Direction | Exact payload in byte order |
| --- | --- | --- | --- |
| 64 | Execute | Client to server | `str(statement), json(parameters)`; parameters must be an object |
| 65 | Document | Server to client | Raw JSON value occupying the whole payload, no inner length |
| 66 | Complete | Server to client | `i64 resultCount, i64 affectedCount` (exactly 16 bytes) |
| 67 | ResultHeader | Server to client | `u8 wholeDocuments, i32 columnCount`, then columnCount repetitions of `str(name), u8 DatabaseType` |
| 68 | Command | Client to server | `u8 operation`, then the operation-specific fields below |
| 69 | StoredDocument | Server to client | `str(id), u64 version, json(content)` |
| 70 | Collection | Server to client | `str(name)` |
| 71 | Failure | Server to client | `u16 ProtocolErrorCode, str(message), i32 diagnosticCount`, then diagnosticCount diagnostic records below |

For Execute, statement length S is at offset 0, its bytes at 4, parameter length P at 4+S,
and parameter bytes at 8+S. For Complete, resultCount occupies offsets 0..7 and affectedCount
8..15. ResultHeader's flag occupies offset 0 (0=rows, 1=documents), columnCount offsets 1..4,
and columns begin at 5. columnCount must be positive; wholeDocuments requires exactly one column.
StoredDocument's ID length I is at 0, its bytes at 4, version at 4+I..11+I, content length at
12+I..15+I, and content at 16+I. Collection's name length N is at 0, with N name bytes at 4.
Failure's code is at 0..1, message length M at 2..5, message bytes at 6, diagnostic count at
6+M..9+M, and records begin at 10+M. Document is raw JSON from offset 0 to the end.

Complete's fixed layout carries both result cardinality and write effect:

```mermaid
packet-beta
0-63: "Result count (nonnegative i64, big-endian)"
64-127: "Affected count (i64, -1 for queries)"
```

A Command's operation is at offset 0; its remaining bytes are exactly:

| Operation byte | Operation | Fields after operation | Result frames | Affected count |
| --- | --- | --- | --- | --- |
| 1 | Get | `str(collection), str(id)` | Zero or one StoredDocument | -1 |
| 2 | Put | `str(collection), str(id), expectedVersion, json(content)` | One StoredDocument | 1 |
| 3 | Delete | `str(collection), str(id), expectedVersion` | None | 0 or 1 |
| 4 | CreateCollection | `str(collection)` | One Collection | 0 |
| 5 | GetCollection | `str(collection)` | One Collection | -1 |
| 6 | DropCollection | `str(collection)` | None | 0 |
| 7 | ListCollections | No fields (one-byte payload) | Zero or more Collection, ordinal name order | -1 |

`expectedVersion` is `u8 present`: 0 means no following version; 1 means exactly eight following
bytes containing a u64 version. The complete UInt64 domain is retained. Collection and document
identities cannot be blank. Get of a missing document returns no StoredDocument. Put returns the
stored bytes and assigned version; conditional put/delete use the engine's optimistic-concurrency
rules. Collection DDL affects zero documents. ResultCount counts row/document/collection result
frames, excluding the header and completion; read-only AffectedCount is -1, index DDL zero.
RETURNING writes carry equal nonnegative result and affected counts, including two zeros for no matches.

Each diagnostic record is `str(code), str(message), i32 start, i32 end, i32 line, i32 severity,
i32 location`. For code length C and message length D, code length starts at 0, code bytes at 4,
message length at 4+C, message bytes at 8+C, and the five i32 fields start at 8+C+D, 12+C+D,
16+C+D, 20+C+D and 24+C+D; the record length is 28+C+D. Empty code/message represent null;
-1 represents nullable start/end/severity/location; line is one-based. Severity and location use
Database.Types enum values. Failure accepts only ParseFailure, ExecutionFailure and Unavailable.
The Failure diagnostics come from the exception carrier, preserving code, message, severity,
location kind and nullable Start/End/Line fields. Offline and unconfirmed-commit exceptions
carry CD06102. Failures outside the `DatabaseException` hierarchy can have an empty list.
The server limits failure/diagnostic messages to 4096 UTF-16 characters,
diagnostic codes to 256 characters and the list to 256 entries. Truncated text is marked and
omitted entries are announced in the failure message. Surrogate pairs are not split; all retained
locations and normal diagnostic codes remain intact. Even worst-case UTF-8 expansion fits the
frame. The client never infers codes from error-message prose.

### Exchange boundaries and JSON

After Ready, Execute returns ResultHeader followed by Document frames,
then Complete. Index DDL returns only Complete. Commands return their table's result frames and
Complete. A statement failure terminates the response with Failure, including after partial
rows or documents. The client discards accumulated results, throws the typed error and may reuse
the session. Failure has no following Complete.
ResultHeader's wholeDocuments flag means one bare JSON value per frame (a lone SELECT *, or
VALUE/RAW), including scalar and constructed values; false means named projection objects;
for projections a missing property maps to MISSING by header ordinal. ResultRow remains a
defined codec but is not emitted or accepted by OQL execution. The existing raw-JSON
Document payload carries a JSON object for each projected row. Shared Error terminates the
session. The client rejects wrong ordering, unknown projection members, identity,
collection ordering, count or affected-count semantics before accepting completion.

The server groups the header, documents or collection names, Complete and statement Ready
in batches of up to 64 KiB. It flushes before waiting for a slow source and on Failure.
It reuses one JSON writer and buffer for the result and resets them after the protocol writer
has copied or sent the frame. The buffer accepts at most 16 MiB of committed JSON
and bounds scratch capacity to six frame lengths plus 4096 bytes (the JSON writer may request
six bytes per UTF-16 character before escaping). The formatter's storage is independent of row
count; an end-to-end response-memory bound also requires transport backpressure. Default TCP
applies backpressure, so additional server response memory stays bounded beyond the engine's
materialized result. InMemory disables output-pipe backpressure
(`libraries/Connections/Assimalign.Cohesion.Connections.InMemory/src/Internal/InMemoryConnection.cs:63`).
With InMemory and a reader that stops reading, queued transport bytes grow with the result.
Providing bounded InMemory output is a Connections follow-up. Collection listings also stream
per name under the same transport constraint.
Put preflights its complete response size before mutation, preserving refusal before commit.
For a complete PUT command, the server returns ExecutionFailure with CD02008 followed by
Ready if the content contains invalid UTF-8 or malformed JSON, or if PutAsync rejects the
document format. A malformed command envelope, including invalid UTF-8 in the collection
name or document ID, still terminates the session.
Every individual value must fit one frame. Transport failure or cancellation after mutation
may leave its outcome unknown.

SQL writes header/rows directly (`SqlDatabaseServerSession.cs:431-449`); its serialization
failures currently reach the fatal pump catch. Graph writes header/rows directly and catches
streaming statement failures (`GraphDatabaseServerSession.cs:417-446,518-532`). Documents follows
Graph's terminal statement-error rule with its model Failure and explicit client reuse evidence.

JSON supports any root kind and nested values. Stored numbers must be exactly representable as
System.Decimal, as in embedded operations; a numeric-domain refusal is a reusable statement failure.
The wire permits depth at most 256, without comments, trailing
commas, malformed UTF-8 or multiple roots. Stored document codecs preserve exact bytes, including
whitespace and Unicode spelling. Projected numbers become decimals; objects/arrays remain owned
JsonElement values. Whole-document results retain JSON values in `DocumentResultSet.Documents`;
A lone SELECT * and Put/Get retain exact stored bytes; constructed and other projected values may change whitespace and escape spelling.
The [client design](../../Assimalign.Cohesion.Database.Documents.Client/docs/DESIGN.md) shows the
full exchange diagram, API ownership, pool evidence and telemetry. Real server/client tests run
all advertised clauses and commands on both InMemory and TCP; the NativeAOT consumer
independently exercises the transport surface.


## Phase 29: deferred hosting composition

The owner-approved [Database hosting composition](../../../../docs/programs/DATABASE_HOSTING_DESIGN.md)
is implemented as `AddDocumentsEngine(name, engine => ...)` on
`IDatabaseApplicationBuilder`. This replaces `AddDocumentDatabase`. The engine name is the
verb's first argument (owner decision 52 of 2026-10-09): the verb reserves it through the root
seam's named `AddEngine(name, factory)`, so a duplicate fails at the call, and the builder
created for it reports it as `Name`; no options type carries the name (B3 of the engine extensibility design). The model callback
runs during application Build and receives the sealed `DocumentDatabaseEngineBuilder`.
It sets the engine's settings on `Options`, a `DocumentDatabaseEngineOptions` with the complete
option set, including `FileSystemPath? RootPath`, durability and worker intervals; it neither
binds configuration nor accesses a service container. Since B3 the builder has the SQL builder's
engine-level shape:

- `Options` is values only. `Build` copies it before anything is created and checks the copy, so a
  change made after the build began never reaches the engine; the properties that mirrored the
  options on the builder are gone.
- `AddDatabase(name, configure)` declares a database the engine owns. The optional callback runs
  once, during the call, and declares the principals of the database on a `DocumentDatabaseBuilder`.
  A callback that throws leaves the database undeclared. The build opens the database, or creates it
  when
  `OpenDatabaseAsync` throws the root's `DatabaseNotFoundException`, in declaration order, after the
  workers and servers are attached, and then stores its principals; a failure disposes the engine.
  A second declaration of the same
  name (ignoring case) is refused at the call, and the built engine refuses to drop a declared
  database with `DatabaseObjectLockedException` (owner decision 56 of 2026-10-09), worded as the
  SQL engine words it.
- `AddServer(options => ...)` composes DocumentDatabaseServer; the factory overload also composes a `DatabaseServer` over this exact engine.
- `Build()` bridges `BuildAsync(CancellationToken)` on the thread pool; the token is observed
  before the engine is created and before each declared database. Factories and declarations
  reject mutation after the first build attempt.

`AddWorker` and `AddServer` take factories typed over the engine
(`Func<DocumentDatabaseEngine, DatabaseEngineWorker>`,
`Func<DocumentDatabaseEngine, DatabaseServer>`) whose engine argument exists before
the factory runs, so a model-specific factory needs no cast. A factory runs when
its product is attached, so it sees the products attached before it; every worker
is attached before any server. The engine schedules custom workers through the
root `DatabaseEngineWorker` base, and refuses a worker whose name another worker
of the engine has. The engine owns successful factory products and cleans them up
on subsequent construction failure. Nested servers must front that exact engine.
The application snapshots each engine's Servers for start/stop; disposing the
engine disposes its servers and custom workers.

`DocumentDatabaseEngine.Create(name, options)` remains the standalone entry point; it keeps a copy of
its options, and every option refusal names the engine and the option
(`Document engine '{name}': CheckpointJournalSize must not be negative.`).
Application factory registrations are application-owned; instance registrations
remain caller-owned, including their nested components. All four named database
operations now take `DatabaseName`, with the existing implicit string conversion
preserving ordinary literal call sites. Empty/default names are rejected.

The explicit requirement for StorageStrategy superseded the draft's statement
that this model lacks a storage injection parameter. The internal
`DocumentStorageStrategy` provides create/open/drop, existence and discovery using
the existing `DocumentStorage` product. It overrides RootPath without allocating
default files; returned storage is engine-owned and the strategy itself is
borrowed. Durability is supplied explicitly, and opening must defer
checkpointing until engine recovery. Default file/memory selection remains
unchanged. Since phase 4 of the concrete-types plan the strategy is
`internal abstract` (D9): no shipped code implemented the former public
`IDocumentStorageStrategy`, so the options and builder property are internal and
only this assembly's test doubles (fault-injecting and recording) supply one.

`DocumentDatabaseEngine.CreateBuilder(name)` exposes the model builder for the
concrete hosting builder's `AddEngine(name, build => ...)` overload. The consumer
assigns resolved configuration/service values, registers nested server/worker
factories, and returns `Build()`; the model package still never sees DI. The
builder implements no root interface: no Hosting code consumed
`IDatabaseEngineBuilder`.

## Concrete types (concrete-types plan, phase 4, #1260)

The engine, database, session and transaction are sealed leaves of the root bases.
`DocumentCatalog.Open` constructs the sealed catalog. `DocumentDatabaseServer` is a sealed
`DatabaseServer` leaf. Its internal sealed session calls the internal statement entry.

| Type | Base | Was |
|---|---|---|
| `DocumentDatabaseEngine` | `DatabaseEngine` | a sealed `IDatabaseEngine` |
| `DocumentDatabase` | `DatabaseInstance` | `IDocumentDatabase`, the internal `DocumentDatabaseInstance`, and the session-bound view `DocumentSessionDatabase` a session returned as its database |
| `DocumentDatabaseSession` | `DatabaseLanguageSession<DocumentQueryRequest>` | an internal `IDatabaseSession` |
| `DocumentDatabaseTransaction` | `DatabaseTransaction` | an internal `IDatabaseTransaction` |
| `DocumentCollection` | none | `IDocumentCollection` and its internal implementation |
| `DocumentDatabaseEngineBuilder` | none | `IDocumentDatabaseEngineBuilder` and its internal implementation |
| `DocumentStorageStrategy` (internal abstract) | none | `IDocumentStorageStrategy` |

- **The session's database.** The session-bound view gave `Dispose` two
  meanings: disposing a session's database closed the session, disposing the database itself
  closed the database. The session now runs its collection operations itself
  (`CreateCollectionAsync`, `GetCollectionAsync`, `DropCollectionAsync`, `GetCollectionsAsync`,
  in its transaction), and `session.Database` is the unbound `DocumentDatabase`, whose disposal
  closes the database. So `session.Database` creates sessions after the session closed (the view
  refused with "The document session is closed."), and disposing it closes the database for every
  session, not the session. Since owner decision 33 the engine forgets the closed database once
  its close ends and the next open opens it again; until then it refused the reopen with
  `ObjectDisposedException` until the database was dropped or the engine recreated, as a directly
  disposed database always was. Its workers skip a closed database ("Lifecycle and durability"),
  so the engine stays `Running`; until they did, option B made the version-purge worker's endless
  failure on a closed database, which a directly disposed database always caused, reachable from
  a session's own property.
- **Session-only collection operations** (owner decision 32 of 2026-10-06). Phase 4
  kept the database's own `CreateCollectionAsync`, `GetCollectionAsync`, `DropCollectionAsync` and
  `GetCollectionsAsync`, which ran in autocommit outside any session. A write through one of them
  while the caller's session held an explicit transaction's writer lock waited for that
  transaction, so a caller that awaited it before ending the transaction waited until its token
  was canceled. Decision 32 removed them: the session is the one entry point, a collection handle
  is always bound to the session that produced it, and the self-wait, its caveat and its test are
  gone.
- **Typed surface without casts.** The engine re-exposes `CreateDatabaseAsync`,
  `OpenDatabaseAsync` and `GetDatabasesAsync` typed (`DocumentDatabase`) with `new` members over
  the base's public members; a database re-exposes its `Engine` and `CreateSessionAsync`
  (`DocumentDatabaseSession`); a session its `Database`, `CurrentTransaction` and both
  `BeginTransactionAsync` overloads (`DocumentDatabaseTransaction`). Each `new` member awaits or
  reads the base's public member and casts once, so the base's checks always run.
  `TryGetDatabase(DatabaseName, out DocumentDatabase)` is a typed overload of the base's lookup,
  not a `new` member: an `out var` call binds it, and an explicitly typed `out DatabaseInstance`
  binds the base's. A collection's `GetAsync`, `PutAsync` and `DeleteAsync` take a
  `DocumentDatabaseSession`.
- **What the bases own now.** The engine base owns the name, the model, the workers' pumps (the
  model no longer compiles `shared/DatabaseEngineWorkerPump.cs`), the state fold, composition and
  the disposal order; the database base owns the disposed flag; the session base owns the session
  state, the session's transaction, the "already active" check and the statement hold (the
  model's former reservation flag and operation set, at most one statement at a time); the
  transaction base owns the whole end state machine, the admission of statements (the model's
  former operation counter) and the abort. The model supplies its vocabulary: `CD04101`,
  `CD06102`, the kernel calls and the translation of the kernel's exceptions. It keeps its
  per-statement rule (#1225) except for undo limit refusals. Other failures abort through the
  base's `AbortAsync`, and a statement holds the session from its start to its end.
- **What changed for a caller** (#1260): a closed session fails every operation with "The
  session is closed." (was "The document session is closed."); BEGIN refuses a closed session,
  then an active transaction or operation, then a canceled token, before the isolation-level and
  offline refusals, which came first; on an offline database BEGIN from the session that holds an
  open transaction fails "already active" (was `CD06102`), and a canceled token is refused by
  `CreateSessionAsync`, both execute seams and BEGIN before `CD06102`, and so are the seams'
  argument errors, a null request and a blank statement (the collection and document operations
  keep their order, the offline refusal first); BEGIN refuses a transaction the kernel ended under
  its caller with `CD04101`, where it reported the disposed database; BEGIN and both execute
  seams refuse a closed session as closed before they check its database, so a closed session of a
  dropped or closed database reports "The session is closed." where it reported
  `ObjectDisposedException` (the collection and document operations check the database first and
  still report it); a commit after the session closed an active transaction names "The session
  closed before the transaction ended." (was "The document session closed before the transaction
  ended."); a commit while a statement of the transaction runs fails with "An operation of the
  transaction is still running; commit after it completes." (was "Dispose every document
  operation before committing its transaction."); a statement refused while the caller's commit
  or rollback runs says "operation" where it said "statement", and one refused after the caller's
  own end says the transaction "ended before the operation started" where it reported `CD04101`
  without a cause; a session that fails to close reports "The session failed to close." (was "One
  or more document operations failed to close."); and the engine's disposal aggregate is "One or
  more components of engine '{name}' failed to close." (was "One or more document engine
  components failed to close."), with the databases that fail to close as one component, nested
  in "One or more document databases failed to close." when there are several. The engine's
  guards check an empty name, then disposal, then the token, and the model's
  single-file-name-component rule after them (it checked the whole name, then the token, then
  disposal); `GetDatabasesAsync` checks disposal when it is called; a blank engine name is refused by `Create` and
  `CreateBuilder` (`ArgumentException`, parameter `name`; it was the options' `EngineName` until B3); a worker whose
  name another worker of the engine has is refused (the model never checked names); and each
  worker's pump thread is named for the worker (it was `{engine}/{kind}`).
- **Unchanged for Documents**, though the bases now carry it: the "already active" message (the
  model's was the base's); a second commit of an aborted transaction and a commit after the
  teardown reporting `CD04101` with the cause (the model's teardown already closed the
  transaction with a cause); the `Faulted` state of a transaction whose session closed while its
  database was offline; the one-statement hold's refusal, "Dispose the active document operation
  before starting another operation on this session."; the worker disposal order (last attached
  first); and the collection's refusal of a session of another database or of another session
  than the one it is bound to.

## Diagnostics

After a successful automatic commit, snapshot cleanup failures preserve the committed result
and emit `StatementCleanupFailed` (13), following Graph's guard. `OutOfMemoryException` still
propagates; cleanup failures before a successful commit or in an explicit transaction still fail
the operation. The session hold is released in all cases. `DocumentOperationOutcomeTests`
injects failures at the internal cleanup boundary and checks warnings and reopen persistence.
The warning carries only the exception type because its message may echo document input.
The late-flush and explicit-transaction `DocumentCommitCancellationTests` are regression guards;
SQL and Key-Value execution-completion cases prove the session cancellation fix (#1246).

The create core accepts the root's explicit `object? creationState` parameter (#1349 review).
This model's public create uses null/defaults; the root continues to own validation and
create telemetry, with no per-call options allocation or additional model event.

The model raises its own events through one internal event source, named for the assembly:
`Assimalign.Cohesion.Database.Documents`
(`src/Internal/EventSource/DocumentDatabaseEventSource.cs`). Engine sessions, statements, transactions and storage remain reported by the root, Transactions and Storage sources. This source owns index recovery and the wire server lifecycle. Recovery IDs 1-2 are preserved; Graph uses 10-11 for those events.

| Id | Event | Level | Payload |
| --- | --- | --- | --- |
| 1 | `IndexRecoveryStart` | Informational | `database`, `abortedWriters` (the writers the journal's analysis found aborted) |
| 2 | `IndexRecoveryStop` | Informational | `database`, `status` (`Success`, or `Error` for a recovery that threw), `durationMilliseconds` (written when the recovery ends, whatever ended it) |
| 3 | `SessionAccepted` | Verbose, Sessions | engineName, sessionId, activeSessions |
| 4 | `SessionRejected` | Warning | engineName, reason, activeSessions, maxSessions, suppressedCount |
| 5 | `HandshakeRefused` | Warning | sessionId, database, principal, code, detail (the server's reason with what the error frame leaves out, which is file details, what was wrong with a password, or the issuer, the subject and the number of groups of a caller without a principal; cut to 1024 characters), suppressedCount |
| 6 | `HandshakeTimedOut` | Warning | sessionId, timeoutMilliseconds, suppressedCount |
| 7 | `SessionClosed` | Verbose, Sessions | sessionId, reason, durationMilliseconds |
| 8 | `SessionProtocolViolation` | Warning | sessionId, exceptionMessage, suppressedCount |
| 9 | `SessionFaulted` | Error | sessionId, exceptionType, exceptionMessage, suppressedCount |
| 10 | `SessionCleanupFailed` | Warning | sessionId, exceptionType, exceptionMessage, suppressedCount |
| 11 | `SessionsAborted` | Warning | engineName, sessions, drainTimeoutMilliseconds, suppressedCount |
| 12 | `StatementParseFailed` | Error | sessionId, database, code, exceptionType, suppressedCount |
| 13 | `StatementCleanupFailed` | Warning | database, exceptionType; snapshot cleanup failed after a successful automatic commit |
| 14 | `TerminalDrainTimedOut` | Warning | `sessionId`, `drainTimeoutMilliseconds`, `suppressedCount` |
| 15 | `IndexBuildBegan` | Informational | `database`, `objectId` |
| 16 | `IndexBuildEnded` | Informational | `database`, `objectId`, `succeeded` |
| 17 | `PagesReclaimed` | Informational | `database`, `objectId`, `pages` |
| 18 | `EngineRootPermissionsTightened` | Warning | `path`, `oldMode`, `newMode` |
| 19 | `IndexReclamationStarted` | Informational | `database`, `objectId` |
| 20 | `IndexReclamationCompleted` | Informational | `database`, `objectId`, `pages` |
| 21 | `IndexReclamationFailed` | Warning | `database`, `objectId`, `exceptionType`, `exceptionMessage` |

`IndexReclamationStarted` marks the first page batch for a tree in this process. A live or pinned
tree emits nothing. `PagesReclaimed` reports each nonempty committed batch. Once the registration is
gone, `IndexReclamationCompleted` reports the sum of those batches. The sum can be zero when
recovery leaves only a receipt. `IndexReclamationFailed` reports each failed attempt with the
exception type and message. Cancellation, shutdown, offline storage and memory exhaustion are
excluded. The worker retries a busy page and reports persistent contention separately. A vector
index and its companion tree have separate object ids and separate events.

The constructor for an existing database writes events 1 and 2 around
`DocumentCatalog.RecoverIndexesAsync`. A create writes neither. The stop is written from a
`finally`, so a recovery that throws still closes the activity its start opened on the opening
flow (event-source.md rule 8): without it, every later event on that flow, the root's failed open
among them, would be nested under a recovery that never ended. The root's failed open reports the
failure itself; the stop's `status` follows the area's ending convention
(`docs/resources/Database/DESIGN.md`, "Diagnostics"), so an operator reads a failed recovery from
the stop alone. The start reads its timestamp only while it is written.
`DocumentDatabaseEventSourceTests` checks the name, the strict manifest, a reopen with an aborted
writer, a create, and that neither write allocates while nobody listens; a recovery that throws
is not driven by a test yet (no fault-injection seam reaches `RecoverIndexesAsync`), so its
`Error` stop is checked by a direct write.

The server maintains current-server-sessions, total-server-sessions and total-rejected-sessions
polling counters even while events are disabled. Counter objects are created only when enabled.
The server throttles repeatable warnings and errors once per second per event id. The next event
reports the suppressed count. Names and diagnostic text from the peer are bounded. A parse failure
reports its code and exception type. OQL text and parameter values stay private. Documents.Client
DESIGN.md covers client and shared connection events. Tests check the manifests and lifecycles of
both sources.

## Session execution (#1576, 2026-10-16)

`DocumentDatabaseSession` derives from `DatabaseLanguageSession<DocumentQueryRequest>`. It offers typed
and text execution; a foreign-model request fails compilation. `DocumentQueryRequest` owns its typed
`Statement` and optional `Parameters` over the memberless `DatabaseRequest` root. Results
use the model-neutral `DatabaseResult` family. Lifecycle and explicit transactions remain
on `DatabaseSession`.

JSON result and parameter writers use `JsonElement.WriteTo` so the configured writer depth
of 256 applies, including values deeper than 64 levels. The other wire readers explicitly set
256. Embedded stored-document validation and query reads explicitly use 128; system-collection
JSON uses fixed, one-level objects and cannot carry arbitrary nested content.

Before writing a terminal shared Error, the server starts one ShutdownDrainTimeout deadline.
That same deadline covers the error write, its flush, transport output completion and the wait
for connection closure. Expiry aborts the connection to release blocked transport I/O; the pump
joins that I/O before releasing the session and its counter. The hard-abort registration stays
attached through the drain; hard abort can interrupt output completion and the closure wait.
Soft stop alone leaves the terminal notice its bounded delivery opportunity.
Some transports can finish a flush while bytes still wait in an output pipe.
The drain uses the existing connection contract. A deferred
send fixture deterministically verifies error delivery before disposal; TCP unknown-database
coverage verifies the real transport path.
Controlled-output regressions block the terminal frame write (ignoring or observing cancellation),
explicit flush and asynchronous completion separately, and assert session completion and
registry/counter release after the deadline signals abort, using only the 20 s safety token. A separate unwind gate verifies that an abort
does not release the session before pending output completion returns.

Streaming regressions count all 128 rows and 130 wire frames and verify a distinct marker in
each row. They limit allocations before the first header to 8 MiB, which detects pre-encoding
a 32 MiB result. Separate encoder tests measure peak backing-array capacity directly under
the same 8 MiB budget. Whole-process live-heap deltas are not used as a buffer metric because
they include the loopback client's frame arrays and the engine's storage and runtime pools.
These checks cover formatter storage and allocations before the header, not transport queue
growth when a reader stalls; they do not establish an end-to-end InMemory memory bound.

## Diagnostic completion (#1103 review)

Catalog-write helpers use CD04004 and accept an optional source location: OQL collection and index DDL
passes its location; direct collection APIs have none. Evaluator and executor rejections
carry CD05001 for unsupported contexts/operators, CD01005 for missing parameters,
CD02006 for division/remainder by zero (PostgreSQL SQLSTATE 22012), CD02007 for numbers
outside the decimal domain or arithmetic overflow (22003), and CD02008 for invalid
operand/parameter/value types. The innermost evaluator expression supplies its span before
a failure propagates; outer expressions preserve it. Numeric normalization also codes
conversion overflow outside expression evaluation. No message embeds its code.

## Shared startup negotiation (#1105)

The endpoint uses protocol 4.0. Startup and handshake Ready each carry a mandatory
counted capability list. The agreed list is empty. An incompatible
version receives UnsupportedVersion before authentication.
Execute (64) and Command (68) end in Complete (66) or Failure (71) followed by
Ready with transaction status and retained state. Failure carries structured
diagnostics with separate codes and message text.


## Catalog component

### Catalog: Document catalog design

#### Catalog: Family and responsibilities

`DocumentCatalog` depends on the Database root for ownership vocabulary, `DocumentStorage` for
record/content access, Database.Transactions for MVCC and statement brackets, Database.Indexing
for B+Trees, and Database.Types for scalar key encoding. The engine uses this component and
owns sessions, OQL planning/execution, lock acquisition, ownership enforcement, and
commit/rollback. There is no Hosting dependency or compiled-schema provisioning.

Catalog and Storage live within `Database.Documents`; the diagram shows their internal
dependency direction and references to shared packages.

```mermaid
flowchart LR
    Cat["Documents Catalog component"] --> Root["Database"]
    Cat --> Doc["Documents Storage component"]
    Cat --> Tx["Database.Transactions"]
    Cat --> Tree["Database.Indexing"]
    Cat --> Types["Database.Types"]
```

`DocumentCatalog.Open` rebuilds the version directory and attaches the physical indexes.
The catalog stores immutable definitions and content references.

#### Catalog: Snapshot directory and ownership

The catalog keeps every stored version of its records in memory (#1529). There is one
`RecordDirectory` each for the collections, the documents and the index definitions. The documents
and the index definitions of a collection lie under its id. Lookups and listings answer from there
and read no page. The type is shared source of `Database.Transactions` and is described in
[its design](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#version-directory-of-a-catalog):
the order of the versions of a name, the point at which each change enters, and what is locked.

A `DocumentContentVersion` says for a document its version number and the place, length and checksum
of its content. A mutation holds the database writer lock from its first change to its end, as the
directory requires. `DocumentTransactionRecordSpace` reports each record that an undo or the purge
is about to change, so no lookup and no worker has to search for versions that are gone.

**Memory.** The directory grows with the number of documents and not with their size. A document
with one version takes about 255 bytes, measured with a million documents whose ids have 17
characters.

**What readers still share.** Two readers of different documents write no common memory in the
catalog. They still meet at the pin of a content page, at the free-space map's check that the page
is allocated and, when each read has its own transaction, at the start and the end of that
transaction in the `TransactionManager`.

**Damage.** Opening decodes every metadata record, a change reads the record it replaces, and an
undo and the purge decode the record they change. A damaged one fails them and never makes a
document absent. A lookup does not read the record, and its answer stays right.

`SearchIndexAsync` reads the catalog record behind each visible index entry, because an entry
holds only the place of its record. `Storage.TryReadRecord` with owner zero skips an entry whose
record was reclaimed beneath it: a deleted or reverted slot, a metadata page the purge freed, or a
page that now belongs to a content chain or an index. The collection and stamp checks reject a slot
that now holds another record, and a page that fails its checksum or cannot be read fails the search
(#1342).

Collections carry `DatabaseObjectOwner` plus an optional owning schema. `Schema` requires a
nonempty schema name. The engine creates live-session collections as `Adhoc` and rejects
`DROP COLLECTION`, OQL `CREATE INDEX`, and OQL `DROP INDEX` against a schema-owned collection with
`DatabaseObjectLockedException`, naming the collection, schema, and requested operation. Catalog
metadata can be directly marked for enforcement tests; this is not a compiled-schema deployment
facility.

The caller holds appropriate shared-kernel locks and checks latest committed metadata before a
write. In particular, a transaction whose snapshot predates a changed index definition must be
rejected for mutation: maintaining its obsolete index set would miss newly committed indexes.
The engine performs this check. Catalog methods are lower-level composition seams, like Blob's
catalog, and do not acquire model locks themselves.

#### Catalog: Record format, per-kind versions

Every record starts with UInt64 writer at offset 0, UInt64 deleter at 8, byte kind at 16, byte
format version at 17. All integers are little-endian. Strings are Int32 UTF-8 byte length followed
by those bytes; length -1 means null where explicitly allowed. Strings use strict UTF-8. GUIDs
are the 16 bytes produced by `Guid.ToByteArray()` (the .NET mixed-endian layout). These choices
are explicit so a reader in another language can decode the format without .NET serialization.

Invalid UTF-8 in collection names, document identifiers or index names (including
physical registrations) raises `CD06105` at the catalog boundary. The underlying
`CK06003` identifies the page and slot of the malformed record.

The fields below appear consecutively beginning at offset 18. No trailing fields are accepted.

| Kind | Owner pages | Payload fields, in order |
| --- | --- | --- |
| 1 collection (v2) | 0 | GUID collection identity; string name; byte owner; nullable string owning schema |
| 2 document (v2) | 0 | GUID collection identity; string document identity; UInt64 version; UInt64 head; Int64 byte length; UInt32 CRC-32C |
| 4 index definition (v8) | 0 | GUID collection identity; string index name; Int32 key count (1..32); ordered key descriptors; byte flags (0–3 for B-trees with bit 0 UNIQUE and bit 1 INCLUDE MISSING, 4 for simple FTS, 8 for english FTS, 16 for a vector followed by UInt16 dimension and byte similarity, 32 for a planar path followed by binary64 minimum, binary64 maximum and byte bits, 64 for GEO with no option bytes), UInt64 physical generation identity |
| 5 physical registration (v8) | 1 | UInt64 physical generation identity; Int64 root page; string index name; byte kind (0 nonunique B-tree, 1 unique B-tree, 2 posting index, 3 HNSW) |

Collections and documents use v2. Every index uses v8, including scalar-only definitions
and physical registrations. Before recovery writes, `DocumentCatalog.EnsureIndexFormat`
checks each header through `DocumentCatalogCodec.EnsureVersion`. The engine refuses unsupported
versions, v1 through v7 for index records, with `CD06105`, reports the found and supported
versions and advises recreation. There is no upgrade path or legacy reader. Storage and
Indexing check their own page formats independently.

FTS uses only scalar path descriptors. Its flag fixes analyzer version 1 with accent folding disabled.
The posting registration names the shared posting root. Flag 16 requires a single scalar
path and a dimension from 1 through 2,000. Similarity tags are 1 COSINE, 2 DOT, 3 L2 and
4 L2_SQUARED. The companion registration has kind 0. Flag 32 requires one scalar path,
finite increasing bounds and 1 through 30 bits. Flag 64 requires one scalar path and
adds no field before the generation identity. Both spatial methods use a single kind 0
registration. Other flag combinations and unknown bits are corruption (CD06105).
The version also fixes the spatial posting layout, including the two non-cell prefixes.

Each key descriptor is a byte kind (0 scalar path, 1 DISTINCT array), then a string path.
For an array key the path is element-relative (empty means the element itself), followed by
a string document source path and a predicate. Predicate tags are 0 absent (root only),
1 comparison, 2 IS NULL, 3 IS MISSING, 4 AND, 5 OR and 6 NOT. Tags 1..3 carry a relative path;
tag 1 additionally carries a comparison byte (Equal=0 through GreaterThanOrEqual=5), then a
constant tag (1 NULL, 2 FALSE, 3 TRUE, 4 Decimal, 5 String) and its payload. Decimal is the
four little-endian Int32 words written by BinaryWriter.Write(Decimal); strings use the length
encoding above. AND/OR carry two predicate nodes in left/right order; NOT carries one.
Decode enforces at most 32 levels and 128 nodes before descending or allocating an unbounded
tree. Unknown tags, unknown flag bits, invalid paths/constants, multiple array keys, UNIQUE
array definitions and IncludeMissing with a leading array key are malformed current-format data,
with located CD06105 / CK06003.

`DocumentIndexMetadata.Keys` is an immutable snapshot with descriptor value equality, including
WHEN and IncludeMissing in conflict checks. For an array index, `Paths` is empty so the scalar
planner cannot infer completeness from the scalar prefix. Array-aware consumers use `Keys`.
`Path` returns an empty string for an array index or default metadata. The key factories
reject invalid paths with `ArgumentException`. The default metadata's formatting is safe.

Kind 3 content chunks use the format in
[document storage](DESIGN.md#storage-component).
Collection IDs cannot be empty, names cannot be blank, document versions start at 1, content
heads cannot be zero, and document lengths must be positive and fit in an Int32. Owner is the
underlying `DatabaseObjectOwner` byte (`Adhoc = 0`, `Schema = 1`). Unknown kinds, versions, invalid
references, duplicate physical generations, and malformed payloads fail closed.

Catalog metadata records fit one slotted-page record. Identity/name/path sizes are consequently
bounded by `SlottedPage.MaxRecordSize`. An index definition larger than 8,092 encoded bytes
raises catalog CD03026 immediately after encoding, before document extraction or physical tree
creation; this includes large WHEN constants and path lists. Other metadata retains the shared
storage limit. Document content has its separate multi-page chunk mechanism.

#### Catalog: Index definition and key semantics

The plan executor invokes the catalog under the DDL statement's `TransactionContext`
after lock acquisition and ownership checks. The index definition and the B+Tree
updates share that transaction.

Each index has 1..32 ordered keys and immutable UNIQUE and IncludeMissing flags. Scalar keys are case-sensitive paths. The cap
matches PostgreSQL `src/include/pg_config_manual.h:79` (INDEX_MAX_KEYS). Paths retain the
lossless dotted/bracket-string encoding: `customer.address.zip`, `items[0].price`, and
`['root.name']`. Wildcards and sort directions remain unsupported. One key can be a DISTINCT array projection (#1530).

A scalar-only document index emits one entry when the leading path is not MISSING, or when IncludeMissing is true. Absent members, incompatible
shapes, navigation through NULL and out-of-range subscripts yield MISSING; reading a NULL
member itself yields NULL, matching the evaluator. Trailing MISSING and explicit NULL are
distinct encoded components. No document-identity suffix is needed.

`DocumentIndexKey.DistinctArray(sourcePath, elementPath, when)` normalizes away the bound variable:
sourcePath is document-relative and elementPath/WHEN paths are relative to one element. An empty
element path means the element itself. WHEN supports path-to-constant scalar comparisons,
IS NULL, IS MISSING, AND, OR and NOT; constants normalize to null, Boolean, Decimal or String.
There are no functions, callbacks, parameters, subqueries, nested comprehensions, document-relative
WHEN operands or arbitrary engine ASTs. Catalog therefore never depends on the engine evaluator.
Only TRUE admits an element, with OQL scalar type comparisons, ordinal strings and unknown-value
propagation. `DocumentIndexPredicate.Compare` accepts null, Boolean, Byte, SByte, Int16, UInt16, Int32,
UInt32, Int64, UInt64, Decimal and String constants. Integral values normalize to Decimal.
Single and Double are refused with ArgumentException, even for finite exactly representable
values such as 1.0d. AND, OR and NOT throw ArgumentException if the resulting predicate exceeds
32 levels or 128 nodes, counting repeated subtrees at each occurrence. These remain uncoded
typed C# argument guards under the registry convention. OQ-I2's DDL translates unsupported
constants and predicates beyond those limits into coded refusals before catalog mutation.

Array keys are DISTINCT only, with at most one array key per index and no UNIQUE array index.
IncludeMissing is refused when the leading array key would control missing coverage (CD03025),
until #1632 defines empty and fully filtered array semantics. A document emits the set of distinct encoded scalar projections, combined with its
other scalar document keys. Numeric scales and repeated elements deduplicate by encoded key;
NULL is a scalar posting. MISSING projections are omitted as in ARRAY comprehension, and complex
array/object projections have no postings. Empty or fully filtered arrays emit nothing. A missing
source produces a MISSING component (omitted if leading and sparse); a present non-array source
produces NULL, following ARRAY/FIRST's source semantics. INCLUDE MISSING includes a missing leading
scalar path, including when a later key is an array projection; it does not invent an element
for an empty or filtered array.

Postings carry document-version references, not element identities. A single WHEN tree evaluates
all its conjuncts on the same element, so a price projection with stock > 0 excludes a price from
a different element. For arbitrary later ANY planning, the complete ANY must remain a residual:
intersecting document candidates for price and stock alone cannot prove same-element correlation.
Reevaluating ANY over the visible stored array proves correctness. It does not alone prove #1530's
2x fetch bound; array access planning selects restrictive spans/WHEN matches as described below.
Search deduplicates document identities before returning candidates; UNNEST must still read the
original array to preserve its element multiplicity.

#### Array index DDL and access planning (#1530, OQ-I2)

OQL accepts one `DISTINCT ARRAY v.p FOR v IN arr [WHEN cond] END` key among 1..32 ordered keys.
The source is a document path and the projection is the variable itself or a path rooted in it.
An element-relative path must begin with a property; a leading subscript such as v[0] is refused
at planning with located CD03027, including in WHEN, before any catalog mutation.
WHEN binds only element paths, scalar literal comparisons, IS NULL/MISSING, AND, OR and NOT;
negated tests normalize to NOT(test). Numeric text converts directly to Decimal, including scale
and exponent spellings within its domain. CLR Single/Double literals in a directly constructed
AST are refused (CD02027). Parameters, computed mappings and sources,
and other WHEN expressions are refused before catalog mutation with located CD01028/CD02027/
CD03027/CD03028 diagnostics. Catalog CD03025 still refuses multiple array keys and UNIQUE arrays.
ALL remains CK00001; INCLUDE MISSING is now a leading scalar-key suffix (#1632). No format changes beyond existing v3.
`OqlCreateIndexExpression.Keys` snapshots paths/comprehensions; each comprehension denotes DISTINCT.
Its scalar Paths view remains empty for array indexes, matching the catalog's coverage boundary.

The chooser retains #1527's bounded probes, ranking and identity intersection. Array scope
collection and captured array-key detection state are created only for eligible ANY/SOME or
UNNEST shapes. Scalar-only predicates use the scalar Paths view without enumerating array keys;
the Release regression retains the base chooser's measured allocation budget.
For an array index, each top-level conjunctive ANY/SOME supplies its own source, variable and
element bounds. An IN list on the element is such a bound and seeks each of its values. Separate
ANY witnesses never share bounds. INNER and LEFT UNNEST over direct document paths are eligible
when a mandatory scalar comparison on the projected element rejects LEFT's synthetic MISSING row.
Dependent expansion sources, EVERY, NOT ANY, OR-only predicates, complex projections and presence
tests alone do not establish a usable array span. A scalar prefix alone never proves coverage of
empty, missing or fully filtered arrays. Matching uses normalized paths and ignores variable names.
Every WHEN leaf (or complete OR/NOT subtree) must match a predicate conjunct after normalization;
conjunction order/association, reversed comparisons and negated tests normalize. There is no general
inequality implication solver. If implication cannot be established, that array index is excluded.

Candidates are deduplicated by document identity before content reads. The complete ANY remains
residual on each candidate, preserving same-element semantics even with price and stock on different
elements. UNNEST expands the stored array after deduplication, keeping `[1,1,2]` as three rows.
EXPLAIN prints canonical DISTINCT ARRAY keys and `distinct_documents=True; array_residual=True`;
estimates still count physical postings, which may exceed document counts. System PATH/PATHS render
the same normalized keys with a canonical `v` variable and quoted source root. Rendering parses
every catalog path segment, retaining integer subscripts and quoting punctuation, keywords,
Unicode and embedded quotes in source, projection and WHEN paths so typed definitions reparse.

Pages without grouping and windows stop after OFFSET + LIMIT residual survivors when there is no
ORDER BY or the sole ordering is document identity, ASC or DESC, whatever they project (#2323).
Projection aliases resolving to META().id have the same behavior. Candidates are visited in that
identity direction, and every visited document receives the full residual. Proven scalar index order
also supports early paging (#1632). The list of an index is complete before its first document is
read, and index probes are not limited by this content-read optimization.

For the benchmark-shaped `(category, DISTINCT ARRAY v.price FOR v IN variants END)` query with
category = X and any price <= Y, all candidates satisfy the residual: an identity-ordered page
fetches at most OFFSET + LIMIT documents. The 256-candidate probe reads 50 documents for LIMIT 50
and 70 for OFFSET 20 LIMIT 50, in either direction. With interleaved residual rejections it reads
99/139 ascending and 100/140 descending, within 2 * (OFFSET + LIMIT) because every other candidate
qualifies. This ratio is not guaranteed for arbitrary residuals. The correlated `price > 10 AND
stock > 0` probe reads one qualifying document with a matching WHEN stock > 0; without WHEN it
rejects 1,000 cross-element false positives after 1,001 reads. A matching WHEN narrows candidates
but does not itself guarantee a bounded fetch ratio for additional residuals or other orderings.
These probes do not claim execution of the external SF10 benchmark or its result digest harness.

The single-array-key and DISTINCT precedent is [Couchbase array indexing](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/indexing-arrays.html),
and [INCLUDE MISSING](https://docs.couchbase.com/server/current/n1ql/n1ql-language-reference/createindex.html)
informs the leading-missing metadata. The narrower scalar projection/WHEN grammar is Cohesion's
boundary. RavenDB's per-element conversion (`src/Raven.Server/Documents/Indexes/Persistence/Corax/CoraxDocumentConverterBase.cs:361-376`)
informs enumeration, but its list context/element identity is not copied.

Every component starts with one Documents-owned byte: 0 MISSING, 1 NULL, 2 FALSE, 3 TRUE,
4 number, 5 string, 6 array, 7 object. The first four and the last two have no payload.
Arrays and objects each use a lossy tag; the executor always reapplies the full predicate.
Number payloads use `DatabaseKeyWriter.AppendDecimal`, so 1 and 1.00 are equal. String
payloads use `AppendBinary` over UTF-16BE code units, including surrogates, preserving ordinal
OQL order. Each scalar payload includes the shared writer's type byte and terminator/escaping.
Concatenation preserves MISSING &lt; NULL &lt; FALSE &lt; TRUE &lt; number &lt; string &lt; array &lt; object.
The complete key must fit the shared 1024-byte limit; oversize fails before publication.

The latest-state uniqueness snapshot is created only when a changed UNIQUE key needs a probe.
UNIQUE checks are immediate, under the caller's database writer lock, before the physical
statement bracket. A latest-state snapshot includes the caller's own earlier writes and
excludes committed contexts from its in-flight set, including during the interval between
writer-lock release and coordinator untracking. A cursor
probes equal keys while excluding the document's own previous entry. A build checks adjacent
encoded keys in the completed tree before publishing its definition. Keys containing NULL or MISSING never
conflict (PostgreSQL's NULLS DISTINCT default, `doc/src/sgml/ref/create_index.sgml:340-347`),
including trailing NULL/MISSING. This differs from Cohesion SQL's equal-NULL index policy.
Arrays and objects in an indexed UNIQUE key fail with CD02021 naming the index and path.
Duplicate writes/builds raise CD03020 (SQLSTATE 23505, PostgreSQL
`src/backend/utils/errcodes.txt:239`). For example, `Unique index 'uq' on collection 'items' rejects key (a, b) = (1.00, true) held by document 'one' and duplicated by document 'two'.`
The paths appear in declaration order and are always complete. When two stored spellings
give the same key (`1` and `1.00`, an escaped and a literal character), the message uses
the duplicating document's stored JSON spelling even if the holder's text differs. It includes no other document content. The value list
includes quotes, escapes and comma-space separators in its 128 UTF-16 code unit limit.
Longer lists end with an ellipsis after the last complete character or JSON escape that
fits, keeping escaped surrogate pairs together.
On a build the earlier ID in ordinal scan order is the holder. On a write the holder is the
document found by the uniqueness probe and the incoming document supplies the values.
The build releases its cursor before using the two entry references to resolve the IDs.
Only the duplicate's content is read for display. Its byte buffer, JSON metadata and path
workspace use the same memory charges as index extraction.
Both raise `DocumentConstraintViolationException`, a `DatabaseException` in the model namespace.
The physical B+Trees stay nonunique because the catalog implements NULLS DISTINCT
and arbitration. Kind 4 and kind 5 retain the UNIQUE flag across restart.
An immediate multi-row key swap fails, and the engine's transaction boundary undoes the statement.

`SearchIndexAsync` accepts leading scalar equality values plus lower/upper bounds on the
next component. It uses SQL's prefix-successor ranges (`resources/Database/Assimalign.Cohesion.Database.Sql/src/Internal/Execution/SqlPlanExecutor.cs:1407-1490`):
equality is [P, successor(P)); an exclusive lower uses successor(P+v), and an inclusive
upper uses successor(P+v) exclusively. A successor increments the last non-FF byte and
truncates after it. Every component tag is below FF, so every nonempty prefix has a successor.
These bounds include trailing components, unlike an inclusive [P,P] range. The planner uses
one range component and retains all other conjuncts as residual filters, matching PostgreSQL
`doc/src/sgml/indices.sgml:461-466`. The ordinary search returns ordinal identities; proven ORDER BY uses the internal ordered cursor.

A list (`DocumentIndexList`, #2321) takes the place of the equality on one key. Equalities may
stand before and after it. The search seeks each distinct value once, in key order, so that
neighboring seeks visit neighboring leaves. It collects the documents by identity, and a document
that several values find appears once. A list of more than 64 values first counts the entries from
its first value to its last one. The count stops at as many entries as the list has values, or at
32 pages plus one for every 32 values. When the run ends within these limits, the search reads
all of it once, because it holds no more entries than the list has values. The complete predicate
removes the entries between the values.

Index leaf entry references are packed metadata page/slot locations. Leaf entries carry writer and
deleter stamps through the existing index API. A build walks the visible documents in the catalog's
directory, which it never locks across a document. It computes one document's postings at a time,
while the caller holds the database writer lock, and copies them into a run. A full run is sorted by
key and inserted, so consecutive entries go to the same leaf whatever order the keys have. A run
takes up to half of the statement memory budget, so build staging does not grow with the number of
documents or the total expanded posting count; persisted tree pages and the storage/WAL bracket have
their own memory costs. Each inserted posting preserves its source document's writer stamp. The new
index definition is invisible to snapshots predating its creation; those snapshots use scans.

#### Catalog: Retired trees and bounded builds (#1808)

Index definitions and registrations use version 8. Earlier versions are refused by the
recovered read-only fence before any write. The layout retains signed-root semantics. A
positive root attaches a tree. A negative root is a committed retirement receipt and is never opened.
A receipt with a recovered live definition, including an abandoned DROP deleter, is damage
(CD06105). The gate checks this liveness using read-only lifecycle analysis, then attachment
checks it again after logical scrub. A physical generation is its own page owner, disjoint
from metadata/registration owners 0 and 1. Root-owner disagreement is refused.

DROP's definition tombstone records the intent to retire an index. Maintenance waits until every
retained definition version and the owner id are below the coordinator's safe prune bound. The
registry monitor serializes reads of the trees and reclamation. The lock order is apply gate,
registry. The lookup of the retained definitions takes no lock. Detaching trees requires one rebuild
at the end of the batch, even on failure. Open records receipts for allocated owners without a
registration or retained definition after checking format and liveness.

Each full maintenance pass starts a round over the trees queued at that point. The first batch runs
during index pruning. A batch checks at most 64 trees and frees at most 64 pages in total. A live
tree leaves the queue. A tree pinned by a snapshot waits for the next full pass without waking the
worker. A tree with pages left goes to the back of the round.

The version purge worker requests another batch every 25 ms while the round has work. It takes
the apply gate for the release alone. A due checkpoint, a pending checkpoint signal or a pause in
admission leaves the round open. The worker tries again without waiting for admission. A failed
tree goes to the back of the queue. The worker retries a busy page on the short interval. Other
failures schedule a full pass after `FailureBackoff`.

The journal orders three steps. The first commit negates the registered root to detach the tree.
Each page batch commits separately. A final commit deletes the receipt only when the owner directory
has no pages left. The commits return without waiting for a flush. After a follow-up batch the
worker releases the gate before confirming pending commits at 16 MiB. A crash can lose the last
commits. Open queues every registered tree that is not live, and maintenance repeats any lost work.

Scalar and array builds use a durable root/registration bracket, chunks of at most 64 postings and
one final definition publication. The chunks do not wait for the disk one by one. The build waits
when 16 MiB of journal are open, and the commit of the transaction confirms the rest. The logical
transaction and writer reservation span all chunks. The documents come from the catalog's directory
in the order of their ids, and they are validated in that order. The build retains only one sorted
run (`IndexEntryRun`) and one document's extracted keys. A run is charged for its two arrays, the
keys by their encoded sizes. When a document does not fit beside the run, the build inserts the run,
returns its memory and reads the document again. UNIQUE validation walks adjacent built keys without
a collection-wide set. It retains the previous entry reference and resolves the two document IDs
only on a collision. Build state shares the configured statement memory budget; direct raw catalogs
default to 256 MiB.

A build that exceeds the retained-memory budget fails with CD05018. Events 15 and 16 identify the
database and physical object. Event 16 includes the outcome. Event 17 reports committed page counts
and events 19 to 21 describe the release. No indexed values appear in these events. Crash tests
cover the root commit, each chunk commit, definition publication, the negative receipt, page
retyping before commit, the committed page batch and both sides of receipt deletion.

#### Catalog: Mutation, rollback, and recovery

Saving a document prepares deduplicated old and new composite-key sets and checks unique constraints, then one shared physical statement bracket
tombstones prior metadata, inserts new metadata, tombstones every old index entry, inserts every new index
entries, and persists any changed root registration (a backstop: a tree's root page stays fixed
through splits since #1159, so registrations change only when a tree is created). Deletion
tombstones metadata and keys in one
bracket. The surrounding logical transaction also owns all chunk writes/tombstones. The catalog
enters the new version and the deleter of the old one in its directory when the physical bracket
has committed and before the transaction can end. The shared version ledger records record and
index mutations, so logical rollback erases the writer's keys and restores old tombstones. The
caller aborts the logical operation after failure.

Equal old/new values still receive distinct document-version references. Logical undo records each
posting; physical failure rolls the whole bracket back, and logical undo reads the roots again.
Cancellation is checked during element extraction, each cursor move and posting application,
including after the last posting before publication. Extraction errors publish no catalog change.
The caller continues to abort the logical operation so earlier content brackets are undone.
Lock/latch order is the database writer lock, coordinator apply gate, B-tree latch, then storage
page latch. The lock of the catalog's directory is a leaf: an undo and the purge take it under the
apply gate, and nothing is taken under it. Index cursors release the tree latch before
catalog/content reads. Non-parallel tests require counted progress through replacement, rollback,
pinned reads, canceled searches and purge, then more progress after unpinning; the duration is only
a minimum exercise period and a hang ceiling. Injected failures/cancellation after a counted posting
prove bracket rollback and subsequent reuse. The catalog test fixture supplies the coordinator's
real index-pruner callback. Raw-tree reads at a released old snapshot prove physical erasure after
purge, while registered pinned snapshots retain their postings; race counters require actual
index-pruner passes and reclaimed postings after unpinning.

Physical tree generations use reserved storage sequences and are never reused. Root registrations
carry writer/deleter zero because they describe current physical topology, including nodes holding
uncommitted versions. Root splits rewrite the root page in place, and a tree's creation and its
registration share one physical bracket. After a failure the next use attaches the manager from
physically restored registrations. Undo adapters resolve the current
tree instead of holding a stale manager object. Current B+Tree erase/purge removes leaf entries
without merging nodes or collapsing roots, so undo does not change the persisted root.

Dropping an index tombstones its definition and keeps the physical tree for readers with older
snapshots. Recreating the name allocates a new physical generation. Dropped and rolled-back generations retire through the bounded receipt path above; pinned snapshots retain their trees.

Recovery order is physical storage redo, coordinator `AnalyzeAndScrub` over stamped records,
catalog open (including physical registrations), `RecoverIndexesAsync` using the same abandoned
writer set, and finally coordinator `CompleteRecovery`. The first two passes read every record only
when a writer has to be undone. A data page that is damaged while the database is closed then stops
the open. Without such a writer the open succeeds and the reads of that page fail with `CK06003`.
Root registrations survive logical scrub
so every tree can be scrubbed before the journal's proof is checkpointed away. No query-time
repair or lazy index rebuild is used. Tests exercise split roots, committed and abandoned updates,
logical rollback, snapshot-pinned versions, mixed shapes, and a serialized restart image.
The DELETE restart cases open the recovered `by_rank` B-tree directly under the latest snapshot:
the committed-deleted key has no live entry, while an abandoned deletion restores exactly one.
They also retain a live control key, bypassing `SearchIndexAsync`'s catalog-record filtering.
The restart test uses an ordinary journal flush before cloning its memory streams;
it verifies recovery and index scrub without claiming physical durable-flush support.

#### Catalog: Compatibility and error model

Adding/removing fields, changing scalar type, or replacing an object with an array is supported
without schema migration. Each change creates a new version and updates every affected index.
On-disk record-layout changes require a new format version with no migration or legacy reader;
unknown versions are rejected.

`Database.Indexing` checks each root for B-tree page format 4 when the catalog attaches it.
Entries sort by key, entry location, writer and step. Each document version has its own
location and uses step zero. Opening the catalog happens after the coordinator's
recovery scrub, so `DocumentCatalog.EnsureIndexFormat(storage)` makes the same check first,
reading only metadata kind/version headers, the registration records (which carry no MVCC stamps,
so the scrub does not change them), and each root page. `Open` decodes metadata payloads once,
after recovery; the fence does not allocate decoded collections, documents or path lists.
The open of the storage calls it before recovery writes a page and refuses a database whose indexes
use an earlier page format with "Database 'x' cannot be opened. CK06101: …", the
`IndexFormatException` as its inner exception. Clean and crashed databases are left byte-identical:
the check reads the recovered pages before all writes (#1744). There is no upgrade path (owner
decision of 2026-10-02; #1152). The fence runs one way only: engines before #1194 check neither the
page format nor anything this catalog changed, so they cannot detect a database this engine wrote
and must not open one (owner review of #1194). Catalog format failures, including truncated
physical registrations at the pre-scrub fence, reach the caller as `DatabaseException` with
`CD06105`. The engine reports physical corruption separately. Invalid JSON/numeric-domain input is
rejected by the validated storage write helper before publication. Public package APIs require no
reflection, dynamic code generation, or Microsoft.Extensions dependencies.


## Storage component

The engine keeps storage internal in `src/Internal/Storage/`. The
[model component boundaries](DESIGN.md#model-component-boundaries) govern its dependencies.

### Storage: Document storage design

#### Storage: Composition and lifecycle

`DocumentStorage` depends on `Database.Storage` for pages, checksums, file headers, journaling,
write-back, and physical recovery, and on Database.Transactions for logical transactions and
record-version bookkeeping. It duplicates none of those mechanisms. The engine supplies one
coordinator for one storage instance. Catalog metadata and content occupy the same file set.

The dependency direction is shown below; both arrows mean references.

```mermaid
flowchart LR
    Doc["Documents Storage component"] --> Storage["Database.Storage"]
    Doc --> Tx["Database.Transactions"]
```

`Create` initializes a shared-kernel file set with model `Document`. The engine opens with
`checkpointOnOpen: false`, constructs the coordinator, calls `AnalyzeAndScrub`, opens the catalog
and scrubs its indexes, and only then calls `CompleteRecovery`. Checkpointing earlier would discard
the commit evidence needed to distinguish abandoned logical writes. Engine disposal aborts active
logical contexts before durably flushing storage. Storage owns the passed streams.

`WriteContentAsync` borrows its caller's context and never commits or rolls it back,
even after a chunk failure or cancellation (#1244). Earlier chunks remain tracked until
the caller aborts. The engine's failure handler orders the operation completion gate,
transaction end gate, then coordinator apply gate, serializing abort with rollback and
session disposal; storage must return the failure to that handler. This keeps
`CD04101` refusals until the caller rolls back. PostgreSQL likewise sends a command
error through its transaction end handler (`src/backend/tcop/postgres.c:4629`,
`AbortCurrentTransaction`); the existing engine end contract supplies the synchronization.

#### Storage: Serialization rules, version 1

Content is exactly one UTF-8 JSON value, without a BOM, comments, or trailing commas. Objects,
arrays, strings, booleans, JSON null, and numbers are accepted at the root or nested. Maximum
nesting depth is 128. Object field names are ordinal and case-sensitive; duplicate names in any
object are rejected, including names that become equal after JSON escape decoding. Object field
order, array order, whitespace, string escape spelling, and numeric spelling round-trip byte for
byte. Strings and property names must decode to Unicode scalar values. A high surrogate
escape must be followed immediately by a low surrogate escape. A low surrogate on its
own is invalid. A literal backslash followed by the text `uD800` is ordinary text.

Numbers must be exactly representable by `System.Decimal`. Validation first parses a decimal,
then compares normalized signed significands and base-10 exponents against the original token.
A number of up to 28 characters without an exponent is a decimal digit for digit and skips this.
Rounding and underflow are rejected: for example, `1e-100` and excess nonzero fractional precision
are unsupported. Numerically equal spellings such as `1`, `1.0`, and `1e0` remain byte-distinct
content but compare equally in OQL and indexes. Signed zero compares equal to zero. NaN and
infinity are not JSON and are rejected. Timestamps and binary content have no implicit type;
applications may encode them as ordinary strings or arrays.

`WriteContentAsync` takes a `DocumentImage`, whose content has passed the validation. A malformed
write creates no chunks. `ValidateContent` checks UTF-8 and scans escapes in the borrowed JSON
bytes before reading property names for duplicate detection. Every backslash in parsed JSON belongs to
a string or name, so this check needs no decoded string allocation. `OpenWrite` takes the
validated bytes and streams them to the chunk chain.
`ReadContent` verifies the length, chain topology and complete checksum. It relies on the
validation at write time for everything else and does not parse the content
([One parse for each document](#one-parse-for-each-document-1528)). The bytes it returns belong to
the caller; changing them cannot mutate storage. Content of up to 8,064 bytes lies in one chunk,
and then the copy that the storage makes of a record is what the caller gets. Longer content is
collected from its chunks. The implementation uses `JsonDocument` and explicit scalar handling; it
does not use reflection, runtime activation, `JsonSerializer` type discovery, or dynamic code
generation.

#### Storage: Physical record envelope

All integers in record envelopes are little-endian. Offsets below are relative to the start of a
slotted-page record, not the physical page. Shared page headers, CRCs, slot directories, journaling,
and allocation are specified by Database.Storage. The writer/deleter prefix follows
[Database.Transactions](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md).

| Offset | Bytes | Meaning |
| --- | --- | --- |
| 0 | 8 | Logical writer sequence, UInt64 |
| 8 | 8 | Logical deleter sequence, UInt64; zero means not tombstoned |
| 16 | 1 | Record kind: 1 collection, 2 document metadata, 3 content chunk, 4 index definition, 5 physical tree registration |
| 17 | 1 | Record-format version by kind, 2 for collections and documents, 1 for chunks, 7 for index definitions and registrations |

Collection, document, and index-definition metadata use owner-zero pages and the formats in
[the document catalog](DESIGN.md#catalog-component).
The database's [principals](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-stored-in-a-database)
have the owner that every engine reserves for them.
Physical tree registrations use owner-one pages, writer/deleter zero, and physical statement
atomicity; logical metadata controls whether a tree is queryable.

#### Storage: Chunk-chain format

Kind 3 contains this complete header followed by raw JSON bytes:

| Offset | Bytes | Meaning |
| --- | --- | --- |
| 0 | 18 | Common stamped envelope above; kind 3, version 1 |
| 18 | 2 | Payload length, UInt16 |
| 20 | 8 | Packed next chunk location, UInt64; zero marks the final chunk |
| 28 | payload length | Consecutive slice of the original UTF-8 content |

Payload capacity is `SlottedPage.MaxRecordSize - 28` (8,064 bytes with the current kernel page
layout). A packed location stores the page in its high 48 bits and slot in its low 16 bits:
`(pageId << 16) | slotIndex`. Zero cannot identify a content record.

Every chunk page carries one content owner, `1UL << 63` (`DocumentStorage.ContentOwner`), which
keeps streaming content out of the owner-zero catalog and owner-one tree-registration scans. All
transactions share it. The kernel fills only an owner's current write page, so the former owner
per writer, `writerSequence | (1UL << 63)`, gave every transaction a fresh page: a 180-byte
document took a whole 8 KiB page, 1.009 pages per auto-commit put, and one six-second pace test on
a fast CI runner grew an in-memory data file past 2 GiB. With the shared owner, about 38 such
documents fill a page. PostgreSQL keeps its insert target per relation for the same reason: it
tries the cached target block, then the free-space map, then the last page "to avoid
one-tuple-per-page syndrome" (`src/backend/access/heap/hio.c:571-596`,
`RelationGetBufferForTuple`). Visibility needs no page of its own: it is per record, through the
writer and deleter stamps, and every chunk bracket runs under the coordinator's apply gate. A page
holds chunks of many transactions, so it returns to the free-space map only when the last of them
is undone or purged. A full 8,064-byte chunk still takes a page alone, and the partly filled page it
passes over is not revisited until the kernel tracks partial free space (Database.Storage
DESIGN.md, "Per-owner record chains").

The catalog stores the first location, total byte length, and CRC-32C of the complete original
UTF-8 content. Both streams use the shared `Crc32C` implementation (Castagnoli, reflected
polynomial `0x82F63B78`, initial value `0xFFFFFFFF` and final XOR `0xFFFFFFFF`).
Index builds and field sampling verify the same checksum through the content reference.
Every chunk payload must fit the advertised remaining length. Only the chunk exhausting that
length may have a zero next pointer; a truncated chain, unexpected continuation, or checksum
disagreement is corruption. A valid JSON document is nonempty, so its reference always has a
nonzero head and positive length, at most `Int32.MaxValue`. Streaming primitives can represent an
empty byte chain, but catalog publication rejects it as a document.

On x64 Linux with SSE4.2, inserting and reading 20,000 2 KiB JSON documents in memory took
1,128.20 ms with IEEE CRC-32 and 925.73 ms with CRC-32C (process CPU 1,143.48 and 934.59 ms
respectively, medians of 15 [Release measurements](../../Assimalign.Cohesion.Database.Storage/docs/DESIGN.md#content-checksum-measurements)).

A write buffers one chunk, inserts it in a shared physical statement bracket, and links the
previous tail in that same bracket. All chunks and the later metadata version carry the same
logical writer. They remain invisible until the transaction commits. Replacing/deleting content
tombstones every old chunk through `TransactionContext`; snapshot readers retain the old chain
until the shared purge bound allows reclamation. The shared version ledger removes all created
chunks and clears old tombstones on rollback. A crash uses the shared recovery scrub instead of
an in-memory undo ledger. Tests flush the journal ordinarily and clone serialized memory-stream
bytes before disposal to prove committed chunks survive and abandoned chunks disappear,
including chains larger than 128 pages. These recovery images test replay and scrub;
MemoryStream supplies no durable-flush contract or physical-persistence guarantee.

#### Storage: Compatibility and limits

Adding, removing, or reordering object fields is supported without provisioning or migration.
Changing a field between scalar types, object, array, and null is supported and produces a new
document version. Documents within one collection may have unrelated shapes. Index maintenance
removes the old scalar key and inserts the new scalar key in the same transaction. There is no
implicit scalar conversion: a number becoming a string changes its query/index type.

Changing the on-disk envelope, field ordering, scalar domain, or checksum requires a new format
version and an explicit reader/writer compatibility design. Unknown versions fail closed; there
is no automatic format migration.

Compiled-schema provisioning, compression, binary-JSON field-offset tables, encryption,
replication, and a wire streaming protocol are outside this component's scope.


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

## Shared B-tree pruning (#1195, #1239)

The full version purge pass sweeps up to 64 leaves through the current manager under the
apply gate. The index maintenance worker processes leaves reported by deletes, undo, recovery
and visits to neighboring leaves. Each run takes the gate at most 16 times for up to 16 leaves
each. A failure costs space and leaves the database online.

A full-text or vector index with a tenth of dead entries waits for the worker as a whole, and it
walks the index in turns with the leaves.

Both paths use the coordinator's safe `PruneBound`. An entry with a deleter at or above that
bound stays visible to snapshots that need it. A visit unlinks an empty leaf and returns its
page and any empty ancestors in one storage bracket. The root and the last leaf stay.
A unique insert prunes its key's history. A full leaf can reclaim safe entries to make room.
The [Indexing design](../../Assimalign.Cohesion.Database.Indexing/docs/DESIGN.md) describes
the queue, the sweep and the cursor fences.

## Confirmed record decoding (D1, #1372)

Catalog open, cached metadata reads and indexed metadata fetches use
confirmed record copies and retain DocumentCatalogException and its existing code while
attaching page/slot corruption context. Chunk downloads and tombstoning pass the chunk location
into decoding. ReadCommitted operations keep a statement snapshot pin. Writes acquire the
database writer lock and compare the addressed collection/document/index set with LatestSnapshot;
this audit does not relax their conflict checks (DocumentCollection.cs, DocumentDatabase.cs,
DocumentPlanExecutor.cs and DocumentIndexConcurrencyTests).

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

Physical B+Tree registrations follow this contract on open and during the pre-recovery format
fence. Their header/format/name/flags/root and truncated-payload errors retain
DocumentCatalogException and the decoding cause, with page and slot. Iterator I/O is outside
the decoder catch. Regression tests repair each damaged committed registration and reopen it.

Recognized unsupported catalog versions retain the existing model format refusal rather than
acquiring a corruption classification. An internal IsFormatRefusal marker survives contextual
wrapping; its original message is followed by page/slot details, and the engine keeps CD06105.
Malformed current-format bytes still carry located CK06003. The existing v1 index-format
engine tests retain their original message prefix, coordinator-disposal and byte-identical-file
assertions. Registration truncation retains its exact EndOfStreamException beneath the located
corruption and catalog wrappers. No format reader, upgrader or public exception member is added.

### INCLUDE MISSING and ordered index execution (#1632)

`CREATE INDEX ix ON items (score INCLUDE MISSING, category)` includes leading-MISSING
records using the existing v3 flag; INCLUDE is contextual. The suffix belongs inside the key
list on the first scalar key, following [Couchbase](https://github.com/couchbaselabs/docs-devex/blob/c3bb1549af4887019b9983e371d9e8b4f569052c/modules/n1ql/pages/n1ql-language-reference/createindex.adoc#L317-L330).
It is invalid on later keys or after the closing parenthesis. Direct AST leading-array definitions
still receive CD03025. COHESION_SCHEMA.INDEXES exposes INCLUDE_MISSING and renders the suffix
in PATH and PATHS[0], making the key list reusable as DDL. No format or wire bump is needed.

EXPLAIN reports order_eligible and order_reason on the selected access and one
IndexOrderCandidate per visible index, including ORDER BY-only candidates. Eligible candidates
report forward/reverse direction, equality prefix, complete equal-key buckets and the document
identity tie break. Ordinary sparse indexes need a mandatory predicate proving that leading
MISSING cannot qualify. AND needs either proof, OR needs both; direct presence tests and direct
comparisons are recognized. Calls and computed paths establish no proof. ORDER BY must match
consecutive leading keys after optional equality-fixed keys, with one direction for varying keys.
Nondefault null placement requires proof that both unknowns are excluded. Arrays, grouping,
DISTINCT, UNNEST, nonindex expressions and intersections retain their stated fallback reasons.

Lossy array/object values never establish ordering. UNIQUE enforces scalar keys; direct scalar
comparisons or NULL/MISSING tests can also prove a domain. Otherwise a snapshot-visible,
one-entry/32-page existence probe checks complex tags on the first varying component, without
fetching documents. A visible match stops immediately; an invisible first entry leaves the domain
unproven. Incomplete probes and later varying components without a scalar proof report
scalar_domain_unproven. This deliberately conservative fallback needs no new diagnostic.
Ordering reuses the ordinary access analysis; every structural and predicate proof runs before
probing. Rejected ordinary plans allocate no EXPLAIN candidate graph.
A shorter ORDER BY than the physical key still requires a complete equal-ORDER-BY-prefix bucket,
including all trailing physical components, before identity sorting and LIMIT termination.
Execution consumes a proven scalar index in forward or reverse order and elides the result
sort. The existing predicate chooser's eligible index wins; otherwise the first eligible index
in ordinal name order wins, unless the predicate names few documents (below). Intersections
retain their identity merge and fallback sort.
The catalog cursor uses the statement snapshot and releases every page/latch before returning
metadata. It materializes one complete equal-ORDER-BY-prefix bucket, including trailing physical
components, then emits that bucket in ascending document identity order in either scan direction.
The full WHERE predicate filters this stream without changing its order. Bucket metadata, keys and
identities charge the existing statement memory budget; cancellation and failure release the cursor
and reservations. A bucket that needs more than half of the memory that is left gives the index up:
the statement then reads the access that its predicate chose, and sorts (#2323).

An index that only supplies the order is read until the page is full. With `total` entries of
which `documents` match, a row of the page costs `total / documents` entries on average. The
documents of the predicate's own access are read and sorted instead when that costs less: when
`documents * documents <= (OFFSET + LIMIT) * total`. Without LIMIT this access always wins. It needs
a known count of at most 512 documents. The count
comes from the document ids or from the bounded probe. `total` is the number of entries between
the equalities of the ordered index. Without equalities, or when the probe finds no end, it is the
number of documents in the database. A range on the ordered key does not change how often a
document matches, so `total` leaves it out. An index that serves both the predicate and the order
keeps both. The values of a list are separate runs of an index, so an ordered read of it keeps
only the equalities before the list. EXPLAIN reports few_documents, on the statement as
order_reason and on the eligible candidates as consumption_reason.

LIMIT/OFFSET stop after OFFSET + LIMIT residual survivors. LIMIT 0 opens no cursor. One next-bucket
entry establishes completeness, and the B-tree may already have read ahead in its bounded batch.
EXPLAIN reports consumed=True; sort=elided on the selected access and candidate.
VALUE/RAW ordering by its projected expression retains sorting unless MISSING is rejected,
because projection promotes MISSING to NULL and changes equal-key ties (value_missing_becomes_null).
Other candidates retain consumed=False and their eligibility/selection reason; the root describes
sort retention and its reason. EXPLAIN remains nonexecuting and actual_rows remains NULL.

Conformance compares 504 generated index/predicate/order combinations across eight paging
windows (4,032 exact comparisons), with complete duplicate buckets, residual rejections,
scalar extremes, MISSING/NULL, escaped strings and trailing coarse tags. Controlled concurrent
insert/update/delete/index replacement tests cover autocommit, Snapshot and ReadCommitted,
plus own writes, rollback and cancellation. InMemory/TCP and the NativeAOT consumer exercise
consumption and paging without new API, wire or disk formats. Star paging regressions cover
both directions and the 256 KiB statement budget; rejected-shape allocation guards cover complex
values, mixed directions, unproven MISSING, later scalar domains and array indexes.

Equality-fixed leading keys can be skipped, following PostgreSQL's constant-pathkey principle
(src/backend/optimizer/path/pathkeys.c:129-137,164-166 in the local reference clone);
Cohesion deliberately uses only its direct scalar equality bounds, with no equivalence-class solver.
DocumentOrderingPath carries the original access, eligibility candidates and the selected ordered
candidate. Queries without ORDER BY and known shaped-row/intersection fallbacks skip execution
analysis. Predicate/type proofs and bounded absence probes remain conservative; ProbeComplexOrderKeys uses
existing tagged v3 keys and the shared bounded CountRange, never content reads or a new public seam.

Ordered execution follows PostgreSQL's scan-direction, statement-snapshot and residual recheck
separation (C:/Source/repos/postgres/postgres/src/backend/executor/nodeIndexscan.c:96-100,
112-120, 142-156). OQL additionally repairs equal-key identity ties; PostgreSQL's physical tie
order is not adopted. The internal LastQueryIndexEntriesRead counter counts visible cursor
advances, including stale references and boundary lookahead, and excludes bounded read-ahead;
LastQueryDocumentsRead counts JSON fetches and LastQueryDocumentsParsed their parses. None is a
public diagnostic or EventSource.

## Probe costing and identity intersection (D3, #1527)

Planning binds the existing scalar equality prefixes and next-component ranges, then probes
competing inputs with BTreeIndex.CountRange at the statement snapshot. Each probe examines at
most 512 physical entries and 32 pages, including descent and invisible entries. A complete
count measures visible physical index entries; stale catalog references or duplicate identities
can make it exceed the JSON candidate count. An incomplete count is a lower bound. Cost is
the complete count, or max(1024, twice the observed count) for an incomplete probe. Equal costs
retain the prefix/range/UNIQUE/name tie rules. There are no persisted statistics, ANALYZE command,
format changes or upgrade readers. Counts cannot distinguish every range beyond the probe cap;
those ties remain heuristic rather than claiming precise selectivity.

An uncontested execution path skips probing because no access choice remains. Document ids, the
list of a subquery or an index that supplies the order make it a choice again. EXPLAIN also
probes that sole input to describe its estimate, while still reading no document content and
executing no mutation. estimated_rows on IndexSeek is the visible-entry count. Detail labels
exact_index_entries versus lower_bound, with physical probe_entries and probe_pages. actual_rows
remains NULL. The existing eight-column description and JSON Document wire frames are unchanged.

Intersection requires a complete cheapest input of at least 16 entries. Additional complete
inputs must cost at most twice that input, contribute a constrained path not already covered,
and fit the maximum of four inputs. Input order is ascending count then ordinal index name,
with the cheapest tie-selected path first. This bounds additional metadata work and avoids
scanning a broad index merely to filter a tiny selective driver. Incomplete inputs keep one
driver; no unmeasured independence assumption supplies a combined cardinality.

Catalog searches return deduplicated, snapshot-visible metadata in ordinal identity order.
The executor merges those ordered identities before reading document content or parsing JSON,
stopping when the intersection becomes empty. The full predicate, including unused conjuncts,
is reapplied after the merge. Select, UPDATE, DELETE and INSERT/UPSERT SELECT share this path.
Mutations still stage all selected identities before writes, preserving Halloween safety and
rollback. Snapshot pins, own writes, old index generations, NULL/MISSING rules, cancellation,
corruption and I/O identities retain their existing contracts. Results remain materialized.
IndexIntersection's estimated_rows is the minimum input count, explicitly an upper bound;
its actual_rows remains NULL. A session-local internal LastQueryDocumentsRead counter records
JSON read attempts before residual filtering and resets for each admitted OQL statement. It adds
no per-query metrics object or process-wide atomic and is not a public event-source counter.

Reference consultation under C:/Source/repos, with no copied code:
RavenDB ravendb/ravendb/src/Corax/Querying/Matches/BinaryMatch.Boolean.cs:129-191 intersects
candidate sets, exposes count/confidence and chooses a representation from bounded memory facts.
Neo4j neo4j/neo4j/community/cypher/runtime-util/src/main/java/org/neo4j/internal/kernel/api/helpers/IntersectionNodeLabelIndexCursor.java:108-143
advances ordered identity cursors to common nodes. Cohesion uses its already materialized ordinal
metadata lists instead of adding cursor or bitmap APIs.
PostgreSQL postgres/postgres/src/backend/optimizer/path/costsize.c:1159-1195 separates bitmap
intersection work from heap fetches and estimates independent selectivity. That independence
estimate was rejected here: bounded probes do not establish a joint distribution, so EXPLAIN
reports the conservative minimum-input upper bound.

Before/after evidence uses the frozen integration-head model assemblies and the final #1527
assemblies, with copied-DLL hash checks, on Windows ARM64 .NET 10.0.13. One warmup precedes twelve
sequential batches of fifty pre-parsed queries in one explicit Snapshot transaction, with tiering
and background GC disabled. Stopwatch/current-thread allocation surround synchronous ExecuteAsync;
row enumeration, exact identity verification, digesting and disposal are outside the interval.
The first two fixtures include a 1024-character ASCII JSON payload. These shared-host observations
locate work changes; they are not the controlled SF10 RavenDB comparison required by F04.T01.

| Shape | Median ns/query before -> after | Median B/query before -> after | After samples <= before median |
| --- | --- | --- | --- |
| 600 documents, common status and four rare dates | 4108040 -> 55676 | 2774352 -> 48296 | 12/12 |
| 200 documents, two 100-entry inputs with one common identity | 728120 -> 100485 | 517496 -> 215976 | 12/12 |
| Uncontested index point lookup | 12761 -> 12976 | 17696 -> 17856 | 0/12 |

The uncontested path skips counting but pays 160 B/query for added planning state and candidate
metadata; this tradeoff is retained explicitly. No SQL allocation budget is changed. Output digests
remain CA964C821139DC21, 0000000000086D51 and 00000000000860D6 respectively. Raw harness, frozen
assemblies, hashes and twelve-sample JSONL are retained outside the repository at
Temp/Wave11DocumentCostProbe. Regression work counters reduce the rare-predicate JSON reads from
550 to four and intersect two 100-entry inputs down to one JSON read. Five-input coverage keeps
four index inputs and sixteen JSON reads, then the fifth residual returns eight identities.

### Lists and document ids (#2321, #2322)

An IN condition on an indexed path seeks the index once for each distinct value of its list.
`META().id = value` and `META().id IN (...)` read the named documents from the catalog and need no
index. Both take a list that no document changes: values, parameters, arrays of them, or a
subquery without outer references. SELECT, UPDATE, DELETE and the stored source of a MERGE, INSERT
or UPSERT choose them. The complete predicate filters what they find, as after every other access.
An error in another condition is therefore raised only where one of these documents reaches it.

| Access | Estimate | Cost |
| --- | --- | --- |
| A list of up to 16 values | The entries of each value are counted | Entries plus values |
| A longer list | The entries of 16 values, spread evenly over the list, are counted and scaled to all values (`estimate_kind=sampled`) | Entries plus values |
| Document ids | The number of ids | The number of ids |

The probe of a list examines 512 entries. Each value of a short list may use what the ones before it
left, a sample divides them evenly, and each value has at least eight pages. A sampled count proves
nothing, so a longer list never joins an intersection.
One id, or none, is used without a probe, because no index reads less. Several ids are used when
they are not more than the cost of the best index. AND takes the shorter of two lists of ids. A
value that is no string names no document. A list without a value that can match reads no document
at all. The catalog looks up one id after the other and takes no lock for it, and a complete page
looks up no further ids. The statement snapshot keeps all of them in one state.

The values of a subquery are known only while the statement runs. When they could name documents or
seek an index, the plan leaves the choice open, unless the access chosen without them is known to
read fewer than 16 documents. The executor runs these subqueries first, reads their lists and
chooses the access again by the same rules, now with the real values. EXPLAIN runs no subquery. It
shows DeferredAccess above the access chosen without them. An error of a subquery that runs ahead
is dropped, and the predicate raises it where a document reaches the condition. A list that was
read ahead counts in the memory and work of the statement, also when no document reaches the
condition.

These conditions choose neither access:

- a list with an array or object on an indexed path, because these have no complete index key
- a list that depends on the document that the condition tests
- NOT IN, and a condition below OR or NOT
- a list, value or id that calls a function

### Ids of a joined document

```sql
SELECT RAW META(o).id FROM orders AS o LEFT JOIN customers AS c ON META(c).id = o.customerId
WHERE c.name = 'x'
```

An order is in this result only when it names a customer that the WHERE accepts. An index on the
name finds these few customers, and an index on `orders (customerId)` finds their orders. So the
planner adds a condition that the statement could have had:
`o.customerId IN (SELECT RAW META(c).id FROM customers AS c WHERE c.name = 'x')`. It is a list as in
the section before. The executor reads the ids first and chooses the access with them. The list
decides what is read and nothing else. The join and the complete WHERE decide the rows, so any other
access gives the same result.

A joined document supplies such a list when all of these hold:

- It is bound by INNER or LEFT JOIN. A NEST binds an array.
- An AND term of the WHERE compares one of its values with constants, by `=`, `<`, `<=`, `>`, `>=`,
  BETWEEN, IN or LIKE. A missing document passes none of these, so a LEFT JOIN has the same rows as
  an INNER JOIN.
- An index finds these documents, or the condition names their ids or a range of them.
- The key of the join is `META(source).id`, or a path of `source` that is in one of its indexes. The
  source is the first one, which is a stored collection, or the document of an earlier JOIN.
- The first source is expected to read at least 16 documents without the list.

The last JOIN comes first. With `JOIN regions AS r ON META(r).id = c.regionId WHERE r.name = 'y'`
the ids of the regions limit the customers, and the ids of these customers limit the orders.

**How many ids are worth it.** Every id costs its document, a seek and its share of the source, and
the join reads the document again. The planner computes the largest number of ids that costs less
than the documents that are read without them. It is never more than 512:

| List | Ids up to |
| --- | --- |
| Every list | `read / (2 + source / joined)`. `read` is the number of documents that are read without the list, `source` and `joined` are the sizes of the two collections |
| A page without ORDER BY, which ends when it is full | Also the square root of `page * joined / (2 + source / joined)` |
| A list that limits a joined document, for the ids of the next list | Also `ids * joined / read`, with `ids` for the most that the next list takes |

An estimate above this number leaves the list out. An estimate from a sample can be too low, so the
executor counts again. It gives the ids up when an index finds more documents than this number, and
when only the whole collection is left to find them. The statement then goes on as if the list were
not there.

**What the ids lead to.** One id can belong to most of the source, such as a customer with half of
all orders. A list of more than 16 values is only sampled, so the executor counts the documents of
all ids before it uses them. It reads without the ids when they lead to more than a third of the
source, or to at least as many documents as the conditions of the statement itself.

**Subqueries.** A subquery that depends on the document of an outer query runs for each one of them.
The ids are the same for every run, so they are read and counted once. A run looks for an access
with the values of its outer document and takes it when it finds no more documents than the ids.

**Work and memory.** The statement did not ask for the list, so it must not fail because of it. The
work for the ids is given back, and the ids, at most 512, are not counted in its memory. No run
reads more documents of the source than it would without the ids.

**Errors.** An order that names no customer of the list is not read, so it raises no error. The key
of a JOIN has to be a string, NULL or MISSING, and any other value is CD02028, but only in a
document that is read.

EXPLAIN shows the ids below DeferredAccess as SubqueryExpression with the detail `JOIN`. The number
of documents above which they are given up is `most_rows`.

**Cost.** 20,000 customers have three orders each, in memory, with an index on the name and one on
the reference:

| Condition | Rows | Documents read | Time | Without the list |
| --- | --- | --- | --- | --- |
| One customer | 3 | 5 | 0.05 ms | 80,000 documents, 155 ms |
| 1 customer in 100 | 597 | 995 | 3 ms | The same |
| 1 customer in 40 | 1,494 | 2,490 | 6 ms | The same |
| 1 customer in 100, `LIMIT 20` | 20 | 226 | 1.2 ms | 3,031 documents, 3.4 ms |
| 1 customer in 100, `ORDER BY o.total LIMIT 20` | 20 | 995 | 2.6 ms | 80,000 documents, 140 ms |
| Every second customer | 29,928 | 80,000 | 200 ms | The list is left out |

These parts are not there:

- a reference without an index. All orders are read then, whatever the condition finds
- a key that belongs to an item of UNNEST or to a document of an outer query
- a condition with a function, below OR or NOT, or between two documents of the statement
- a page in the order of a joined document, which could begin with that document

### Reading in portions and ranges of ids (#2323)

A SELECT reads its input while it builds its result. The catalog hands out the ids of a collection
256 at a time and resolves each of them against the statement snapshot. A document is lent to the
statement until the next one is read, and it counts against StatementMemoryBudget for that time
only. A condition gives back the memory of the values that it built. How much memory a statement
needs is therefore decided by what it keeps besides its result:

| Statement | Keeps |
| --- | --- |
| No ORDER BY | Nothing. Reading ends when the page is complete |
| ORDER BY the document id, or in the order of an index | The same |
| ORDER BY with LIMIT | The first OFFSET + LIMIT rows so far. When a projection computes something, also their documents |
| ORDER BY without LIMIT | The sort keys of all rows |
| DISTINCT | Also the rows before OFFSET |
| GROUP BY, an aggregate without GROUP BY | The keys and the aggregates of each group ([next section](#groups-are-computed-while-the-rows-arrive-2323)) |
| GROUP AS | All matching documents |
| A window | All matching documents, or all groups of a grouped select |
| UPDATE, DELETE, INSERT, UPSERT, MERGE | The ids and contents of all changes, before the first write |

**Projections.** A projection that computes something runs only for the rows that are returned. An
error, a function or a subquery in it has no effect for any other row. Every row that is read gets
its projections when DISTINCT compares them, when VALUE is sorted by its own projection, and when a
subquery in ORDER BY uses the name of a projection.

**Column types.** A column has the type of the values that are returned. Int64 beside Decimal is
Decimal, and any other mix has no type. A column without a value keeps its planned type. Two pages
of one query can therefore have different types. To know the type that all rows together have, the
statement would have to read all of them.

**Lists of an index.** A search in an index finds the ids of its documents before the first document
is read. Each one takes 224 bytes and its id during the search, and 80 bytes and its id in the
finished list, until its document is read. A list that needs more than half of the memory the
statement has left is given up, and the collection is read instead, by UPDATE and DELETE as well. An
intersection leaves out an input that is too long. A spatial index needs a workspace of 64 KiB, and
it is given up without one. A full-text search is the exception: it keeps all of its hits.

**Memory that only saves reading.** The list of an index and the documents that a join has looked up
are kept only to read less. They count against the budget, and they make room when the rows of the
statement need it. The looked-up documents go first, one after the other, beginning with the one
that was not used for the longest time. The newest list goes after them, as a whole, and the
documents behind the last one that it named are read from the collection. So a statement that has
enough memory without an index also has enough with it. `DocumentAggregateMemory` counts this memory
apart from `Bytes`, because its callers measure what they release by the difference of two readings.

**Ranges of ids.** `META(alias).id` compared with a text by `<`, `<=`, `>`, `>=` or BETWEEN limits
the ids that are read. The text is a value that no document changes, as for a list of ids. AND
combines several limits. SELECT, UPDATE, DELETE and the stored source of a MERGE, INSERT or UPSERT
use the range. It removes the ids outside it from a list of ids. An index is used in place of the
range when it costs less than the range has ids, and it is given up when it turns out to have more
entries than that. It keeps only the ids of the range, as full-text, nearest and vector searches do.
EXPLAIN shows KeyRangeScan with the limits, or `id_range=` on the index. The number of ids is exact
for up to 16 blocks of the directory (`estimate_kind=exact_ids`). For more it is estimated from the
average length of a block (`approximate_ids`). The complete predicate filters the documents of the
range, so an error in another condition is raised only where one of them reaches it.

**LIKE as a range.** Every text that matches `'ab%c'` begins with `ab`. `DocumentPlanner.LikeRange`
reads the pattern up to its first `%` or `_` and makes a range of this text: from `ab` on, and
before `ac`. A pattern without a wildcard names one text, and the condition is an equality. The
range is used wherever a comparison with a text is: for `META(alias).id`, for a path that is the key
of an index, behind the equal keys of an index with several paths, and for the elements of an array
index. The condition itself filters the documents of the range, because `'ab%c'` does not match all
of them.

A beginning says little about how many texts have it, and `'a%'` can match the whole collection. A
probe counts up to 512 entries. Beyond them a range that only LIKE limits is the last choice:

- Any other index and any range of ids go first.
- A page in the order of the ids, for `LIKE 'a%' LIMIT 10`, reads the collection until the page is
  full. That takes `documents / entries` reads for a row on average. The index is used when its
  entries are fewer than all these reads.

The pattern and the escape are values that no document changes. An invalid one makes no range, so
the error is raised only where a document reaches the condition. NOT LIKE, a pattern that begins
with a wildcard and a pattern from the document stay filters.

An index and the ids are in the order of UTF-16 units. The range ends before the first text that
follows every text with this beginning, which is the beginning with its last scalar replaced by the
next one in that order. The last scalar of two units is followed by U+E000, and U+D7FF by the first
scalar of two units. U+FFFF has no next scalar. It is left out, and the one before it is replaced.
Without one the range has no end. The replacement character U+FFFD ends the text, because it matches
a broken surrogate as well, which stands elsewhere in the order.

**Cost.** Documents are read in the order of their ids. A small one takes about 3 microseconds while
its page is in the page cache. With random ids, neighbors in this order lie on different pages, so a
collection larger than BufferPoolCapacity can need a page read for every document. A scan of
1,000,000 small documents with random ids took 18 s with the default of 32 MiB and 3.2 s with a
cache that holds the collection. With ids that grow with time it took 2.4 s with the default.

These parts are not there:

- a range from a condition below OR or NOT, or with a limit that calls a function or a subquery
- a sort or a grouping that moves rows to temporary files

### Values of an outer document

`(SELECT RAW o.total FROM orders AS o WHERE o.user = META(u).id)` runs once for each user `u`.
During one run every value of `u` is as fixed as a parameter. The access is therefore chosen for
each run, by the rules above and with the values of the documents around the subquery. The value
can come from a source, UNNEST or GROUP BY of any enclosing select and from the variable of an
enclosing comprehension or quantifier. It limits ids, ranges of ids, keys of an index and elements
of an array index, by the same conditions as a constant.

Planning knows the shape of such a condition and no value. `DocumentPlanner.HasOuterValues` looks
for an id, or for a key that an index can seek, that is compared with an outer value. All keys of
the index before it need an equality or a list. The plan then holds DeferredAccess above the access
chosen without the value, unless that one is known to read fewer than 16 documents. The plan never
holds a value of a run. When a run begins, `DocumentNestedExecutionContext.ChooseAccessAsync` gives
the evaluator of this run to a planner of its own, and this planner treats an outer value as a
constant (`IsKnown`). The access that it chooses serves this run only. Lists that subqueries supply
are read once for the statement, and each run uses them again.

An access with the value replaces the one without it only where it reads less. A document that an
index or an id names costs two to three times as much as the next one of the collection. The value
is therefore of no use when it finds more than a third of the documents. A page in the order of the
ids is full after `documents / entries` documents for a row on average, and the value has to find
fewer than that takes. A run counts the entries of an index only up to this number. An index whose
order gives the page is used in any case.

| Outer value | What the run reads |
| --- | --- |
| NULL or MISSING, no array for IN, no text for LIKE | Nothing. The comparison is TRUE for no document |
| A value other than a text, compared with an id | Nothing for `=` and IN. The access without the value for a range |
| An array or object, compared with an indexed path | The access without the value, as for a constant |
| A value that many documents have | The access without the value |
| Two different values for one path | Nothing. No document has both |
| A list with more values than there are documents, or without room for its table | The access without the list |
| An expression that ends with an error | The access without the value |

The complete predicate filters what a run finds. An error in it is raised only where a document
that the run reads reaches it. An index or an id that keeps a document out also keeps out its
error, as for a constant. Which documents a run reads depends on the indexes and on the value, so an
error can appear or disappear with them, and a query must not count on it. The name of a source,
UNNEST or quantifier of the subquery hides an outer name, and the value of the hidden one limits
nothing.

The choice costs 5 to 10 microseconds for each run. The documents that a run reads count against
StatementWorkBudget through the evaluation of its predicate. The entries of an index do not, read
or counted, as in every other statement. The table of a list is there for the choice only. The
values that the run looks for stay charged until its end.

These conditions stay filters:

- a condition below OR or NOT, and NOT IN
- a value that calls a function or a subquery, also by `||`
- a point or a vector of an outer document in a spatial condition or in the order of a page
- every condition of a subquery with SEARCH, whose text comes from the full-text index

### EXISTS ends with the first row

`EXISTS (SELECT ...)` asks only whether the array of the subquery has an element. The plan of the
select below EXISTS therefore has a LIMIT of 1 (`DocumentPlanner.PlanLogical`), and the subquery
ends with its first row. A LIMIT 0 and an OFFSET of its own keep their meaning. With an OFFSET
the first match in the table below is the first one after it. A row counts also
when its projection is MISSING, because the array has null for it. The plan is that of this one
expression. The same subquery elsewhere in the statement returns all of its rows.

Any row will do, unless the select groups its input or has a window
(`DocumentLogicalPlan.AsksForAnyRow`). Planning checks its ORDER BY and then leaves it out. A sort
key with an error or a function call has no effect, and no index is chosen for its order. A group, a
window and a set operation compute their rows completely, sort keys included.

| Subquery | What EXISTS reads |
| --- | --- |
| No condition | One document |
| A condition that no index serves | The collection up to the first match |
| An index | One entry after the other, each with its document, up to the first match |
| An index with an IN list, a second index, a range of ids, an OFFSET, UNNEST or a join | All entries, then documents up to the first match |
| An index over a range of array elements, or a spatial index | The same |
| SEARCH | All hits of the text, then documents up to the first match |
| A source in FROM that is a subquery itself | The inner rows up to the first match, if the inner select passes its rows on as it reads them |
| GROUP BY, an aggregate or a window | All matching documents. One row of the result is built |
| UNION, INTERSECT, EXCEPT | Both operands completely |

An index without a list is read through the cursor that also supplies an order. A document can stand
several times in a range over an array index, once for each element in it. Its ids are listed first
there, so that no document is tested twice, and for an OFFSET, which counts each document once. With
a range of ids the list is given up when the range has fewer documents than the index has entries.

When many documents match, the first entry of the index is usually the answer. The order of the ids
says nothing about the first match, so the rule for a page in this order is left out. The bad case
is an index range with most of the documents while another condition rejects all of them. An entry
with its document costs more than a document of a plain read, and such a run takes up to twice as
long as reading the collection.

With a value of an outer document each run ends by itself. It reads one key and one document, or the
collection up to its first match when no index serves the comparison. An outer document without a
match costs a complete read in the second case.

An error is raised only where a row that was read reaches it. A document behind the first match, a
projection of a later row and the sort key of a select where any row will do raise none. EXPLAIN
shows `limit=1` and `row=any` for the select, and no order.

`EXISTS` over an array, a path or a parameter tests its value and has no plan of its own.

### One parse for each document (#1528)

A document is checked completely before its first chunk is written: its syntax, its names, its
numbers and its text. A read compares the checksum and does not check this again. `GetAsync` of a
collection returns the bytes and parses nothing.

A statement parses each document that it reads once (`DocumentOperation.ReadDocument`). The
condition, the projections and the sort keys of a row read the same `JsonDocument`. It goes back to
its pool before the next document is read, so whoever keeps a value longer owns it: a part of a
document is copied out of its buffer (`DocumentJsonValue.Own`), and only when its row can still be
returned. `SELECT *` returns the bytes as they were read. These still copy whole documents:

| Statement | What is copied |
| --- | --- |
| A window, GROUP AS, or a page whose projections compute something | The documents of the rows it keeps. With an UNNEST every document, before the condition sees its items |
| JOIN, NEST and MERGE | A joined document or a target, for the rows that look it up again |

DELETE and MERGE give RETURNING the document that they have read. UPDATE, INSERT, UPSERT and MERGE
parse a new image for it.

Three access paths of a SELECT can read a document a second time. A nearest search in a spatial
index reads the documents of its page again. A vector page that finds too few vectors, and an
ordered index range that finds too many equal keys, give up, and the statement starts again
without them.

**All indexes of a collection share one parse of each image.** An image is the content of one
version of a document (`DocumentImage`). The write takes the entries of all indexes from the same
`JsonDocument` (`DocumentCatalog.PrepareIndexChanges`):

| Image | Where it comes from |
| --- | --- |
| The new one | The write holds its bytes. `PutAsync` parses them to validate them, and the indexes use that parse. A statement validates all its documents before its first write, so it parses each once more for the indexes |
| The one that is replaced or deleted | It is read from the storage and parsed once. A statement has read it before for its condition. Without an index nobody reads it again |

The write reads one image after the other, and each goes back to its pool before the first index
changes. So a write holds one parsed document at a time. The memory of its statement pays for its
bytes and its JSON (CD05018), in addition to the contents that the statement holds. The tokens are
counted for that only when a document of this length could be too large (`DocumentImage.MayExceed`).
A document costs the same as the new and as the old image, so what fits into a write also fits when
it is replaced or deleted. `PutAsync`, `DeleteAsync` and DROP COLLECTION have no such limit, unless
the collection has a vector or a spatial index.

The new image comes first. An index that refuses it reports that, even when the old image is
damaged or does not fit in the memory. When a value of a UNIQUE index exists already, the message
shows it, and the write reads the new document back for that.

**Damage.** The checksum finds content that has changed since it was written. Content with the right
checksum is wrong only when the engine wrote it wrong. A statement that needs the JSON reports
CK06003 when it is not JSON, and where it reads a number outside `System.Decimal`. No read looks for
the other rules of a write. A repeated name or a number with too many digits is read as it stands,
and an UPDATE of such a document is refused as if the statement had written it. A read of the
document returns the bytes as they are.

**Cost.** A read of a document of 1 KB allocates 1.7 KB. A query allocates the bytes of each
document that it reads, about 0.3 KB for its record, and what its expressions create.

### Selects that the catalog answers

The catalog holds the id, the version and the place of every document. A select that needs no more
than these reads no document:

- `COUNT(*)`, `META(d).id` and `META(d).version`, and every expression that is built from them
- a condition, a sort, a group, DISTINCT and a window over these
- a subquery that meets the document of an outer query by its id or version only

Planning decides it (`DocumentPlanner.ReadsContent`). A path reads the document unless its first
name is known to be something else: the name of a group, the variable of ARRAY, ANY or EVERY, or a
source of an outer query. In ORDER BY, the name of a projection stands for its expression. A nested
query that gives a source of its own the name of the outer one counts as a path of the outer one.
These always read: `*` as a projection, UNNEST, JOIN, NEST, GROUP AS, and a full-text search.

The source hands out the same entries as for any other select, so the snapshot of the statement and
the pending writes of its transaction count. A row has the id and the version, and its content is an
undefined element. The evaluator refuses to read such an element, so a mistake in the plan ends the
statement with an error and does not look like a document without fields.

**Memory.** Such a row counts 128 bytes while it is lent, whatever the size of its document.

**Damage.** A statement does not notice a damaged document that it does not read. `COUNT(*)` counts
it.

These parts are not there:

- a number of documents that is kept. COUNT(*) passes over every entry, because each one must be
  visible to the snapshot
- UPDATE, DELETE and MERGE, which read a document to take it out of the indexes
- a condition or a projection that the keys of an index answer

### Groups are computed while the rows arrive (#2323)

A grouped select puts each row into its group when the row arrives, and the aggregates of the group
take their values from it at once. The document of the row is lent until the next one is read. The
number of documents therefore costs no memory. The groups do, and the values that ARRAY_AGG and
DISTINCT collect:

| Part of a group | Bytes |
| --- | --- |
| The group | 192, and 16 for each key |
| A key | 64 and its value. A part of a document is copied |
| The name of a key | 64, and 64 for each new value |
| An aggregate | 64. STDDEV, VARIANCE and a registered function take 256 more, DISTINCT 128 more |
| What an aggregate keeps | MIN and MAX their value. ARRAY_AGG 96, and 64 and the value for each element. DISTINCT 64 and the value for each distinct value |
| The first row | The same as any row that is kept, when an expression reads it |

**The order of the groups.** A row finds its group by the hash of its keys. The groups are sorted by
their keys once, after the last row and before the first of them has its turn. Rows arrive in the
order of their ids, so keys that grow with the ids are in order already, and one pass over the
groups finds that out. The order is the one that ORDER BY gives the keys, and a group shows the keys
of its first row.

**Which expressions read a group.** Planning gives a slot to every expression that is a key or an
aggregate (`DocumentGrouping`). HAVING, the projections and ORDER BY ask the group for these values
and do not evaluate them again. A function or a subquery in a key therefore runs once for each row.
Equal native aggregates share a state, which planning looks for among the first 64. An aggregate
whose input calls a registered function or NOW_STR or NOW_MILLIS shares nothing. Three expressions
need the first row of the group as well: a subquery that names a key, SEARCH_SCORE, and a key that
is written with other digits, such as `d.n * 1.0` beside the key `d.n * 1`.

**Memory.** A group is charged when it begins and when an aggregate takes a value, never while an
expression is evaluated. An evaluator gives back what the expression has charged when it ends, so a
charge for the group in between would be given back twice. The array of an ARRAY_AGG is built for
the expression that reads it and belongs to that expression. The groups get their turn in the order
of their keys. After it a group gives its memory back, before the next one is read. Windows, and a
sorted page whose projections compute something, read the groups again and keep them.

**ARRAY_AGG.** Each ARRAY_AGG has its own copies of its values. A select with several of them over
groups of a few rows can therefore need more memory than the rows themselves.

**GROUP AS.** GROUP AS shows every row, so it keeps all of them, as a window does. A group computes
its aggregates from its rows when its turn comes.

**Which rows an aggregate takes.** An aggregate takes every row of its group, also when HAVING
rejects the group, a LIMIT leaves it out or a CASE does not reach the aggregate. A registered
function therefore gets every row. Its accumulator is finished when an expression reads the value
for the first time, and not at all when none does. JSON is copied for it, because it may keep what
it is given.

**Errors.** An aggregate that fails takes no more rows. Its error is raised where an expression
reads the value, so HAVING, CASE and COALESCE can leave it out. The budgets of the statement are the
exception (CD05018, CD05020 and CD05024): the statement ends when an aggregate uses one up, also
when nothing would read the value. The error points to that aggregate. An error in a key ends the
statement when the row arrives, before the next document is read.

### Equal values are found by their hash

GROUP BY, DISTINCT, DISTINCT in an aggregate, UNION, INTERSECT and EXCEPT have one question in
common: was there an equal value before? `DocumentValueEquality` answers it for hash tables. Two
values are equal when the order of all values gives them the same place, so the order of a sort and
the equality of a group cannot disagree:

| Value | Equal | Hash |
| --- | --- | --- |
| A number | Whatever its digits, exponent or type: `1`, `1.0` and `1e0` | Its digits without the zeros at the end |
| A text | The same characters, escaped or not | Its characters |
| An array | Equal items in one order | Its items |
| An object | Equal members in any order | The sum over its members |
| NULL, MISSING, TRUE, FALSE | Only itself | One number for each |

Digits and characters go through the keyed hash of the runtime. Its key is new for each process, so
a client cannot store documents whose values all have one hash and make a statement slow that way.
A text inside an array or an object is hashed as it is written and decoded only when it has an
escape. A number there is hashed by its digits and converted only when it has an exponent. Two parts
of documents that are written in the same way are equal without a comparison of their values.

The memory that a statement is charged for a group, a distinct value or a row includes its slot in
the hash table. The work limit of the set operations counts comparisons and no hashes, so a new
value is free and a repeated one counts once.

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

## Documents diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.


## Write conflicts (#1470)

A write that finds a change another transaction committed after the write's own snapshot is a write
conflict. A statement outside an explicit transaction, or in one at READ COMMITTED, begins again
(below). In a transaction at SNAPSHOT it is refused with `DatabaseTransactionAbortedException` and
`CD04102`. The message names what changed, so a caller that retries knows what it competes for:

| Changed after the snapshot | Refused with `CD04102` |
| --- | --- |
| A document | Every write of that document, by an API call or a statement |
| The collection: created, dropped or given another owner | Every write into it, CREATE and DROP COLLECTION, CREATE and DROP INDEX |
| An index of the collection: created or dropped | Every write into the collection, DROP COLLECTION, CREATE and DROP INDEX |
| Any document of the collection | DROP COLLECTION, CREATE and DROP INDEX |
| A document that had a UNIQUE value: deleted, or given another value | Every write of another document with that value |

The last row is there because the snapshot still shows the old document: the transaction would read
two documents with one unique value. A UNIQUE value that a document has in the latest state is a
duplicate (`CD03020`), whatever the snapshot shows.

The four throws are internal static extension members of the exception, whose defining assembly is
Database. Documents owns the messages and the failure conditions; a separate public
exception/helper is unnecessary. The database, the collection and the plan executor share the
members. Local validation predicates remain with the objects whose validity they check.

### A statement begins again

One transaction writes at a time in a database, so a statement often waits for the writer lock with
a snapshot that is older than what the writer before it commits. It used to be refused then, and
its caller had to send it again. The engine does that itself now, and the caller sees what the
statement would have done a moment later.

```mermaid
sequenceDiagram
    participant S as Statement
    participant L as Writer lock
    S->>S: Take a snapshot, read, choose the documents
    S->>L: Wait
    L-->>S: Granted
    S->>S: The snapshot misses the last writer: mark the start
    S->>S: Write, find a changed document
    S->>S: Take the writes back to the mark
    S->>S: Take a new snapshot and run again under the lock
```

- **Once is enough.** The statement keeps the lock, so nothing it reads the second time can
  change. The lock is older than the mark, and a rollback to a savepoint only returns locks taken
  after it.
- **Which statements.** An autocommit statement or API call, `CREATE` and `DROP` of a collection or
  an index included, and a statement at READ COMMITTED, where each statement reads a new state
  anyway. A transaction at SNAPSHOT has shown its caller the old state, so there the conflict stays
  an error.
- **Nothing has left the statement.** `DocumentOperation.CompleteAsync` runs before a result reaches
  the session, and no row or count goes out before that. Every other failure ends the statement as
  before, an abort by the kernel (`CD04101`) included.
- **What it costs.** `DocumentDatabase` remembers the last writer. A statement whose snapshot sees it
  sees every writer before it too, and pays one comparison. Only one that misses it makes the mark,
  a savepoint of the kernel in memory, before its first write.
- **Limits.** One cancellation and one timeout cover both runs. The memory budget starts again. A
  function of the application can run twice for a document. Versions can have gaps, because the first
  run took one for each document that it wrote.
- **Other errors can take the place of the conflict**, because the second run judges the new state: a key
  that another transaction inserted is a duplicate (`CD03012`), an expected version no longer matches
  (`CD04103`), a collection exists (`CD03010`), and a handle of a replaced collection is stale
  (`CD09001`).
- **A UNIQUE value that became free** is taken by the second run, because its snapshot no longer
  shows the document that had it.

`DocumentBeginAgainTests` commits the change of another session from a function that the statement
calls before it writes, and lets 8 clients add 1 to one counter without a lost update.


## Shared validation message completion (#1470)

Engine option requirements and portable database-name refusal reasons, including their rule
text, resolve through each consuming model's generated internal resources. Valid name checks
still avoid resource lookup; the engine-description template is cached for construction.
Existing message text, parameter names, refused values and pre-I/O validation order remain
unchanged. No public API, error identity, SQLSTATE, storage or wire format, event or counter changes.
Local predicate guards remain with the policies they validate; reusable unconditional catalog
throws use exception-type extension members. Private cold comparison and location-attachment
paths retain their allocation and exception-identity behavior.

## Direct catalog diagnostic carriers

The internal `DocumentCatalogException` carries a diagnostic for malformed or unsupported
metadata (`CD06105`), an absent collection (`CD01002`) or an absent index (`CD01025`).
The engine reports a `DatabaseException` and retains the cause. Storage failures and
corruption follow the create, open and statement error rules.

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
| `CD01002` | Absent collection, including direct GetCollectionAsync |
| `CD01009` | Duplicate wire parameter names; the existing normalized-key collision identity |
| `CD04102` | Write conflict in a transaction at SNAPSHOT: the message names the document, the collection, its indexes or its documents ([Write conflicts](#write-conflicts-1470)); DatabaseTransactionAbortedException |
| `CD04103` | Expected document version does not match |
| `CD05016` | Document result exceeds the committed frame or bounded JSON scratch limit |
| `CD07001` | Collection and session are not bound to the same database and session |
| `CD09001` | Collection handle no longer identifies the snapshot-visible collection |
| `CK04001` | Unsupported transaction isolation |
| `CK04002` | The transaction of the statement or operation has ended, or its rollback has begun |
| `CK07003` | Another statement/operation already holds the session |
| `CK02001` | Result field does not support the requested byte accessor |
| `CK02002` | Required result field is NULL |

The normal successful paths add no diagnostic allocation, counter or process-wide atomic.
There is no storage-format or protocol-version change and no new SQLSTATE mapping.
The structured Failure frame carries the new producer diagnostics, and its message formats
the first Error code once. Duplicate wire parameter keys reuse `CD01009` before parsing.

## Debugger inspection (#1470)

Documents debugger views expose stored collection identities, request/result metadata and reviewed owned-stream flags/lengths. They omit query parameters, content, synchronized current-transaction getters and engine/session snapshots. Internal helpers with no safe public or protected data have empty views.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

## Engine-registered document functions

`DocumentDatabaseEngineBuilder.Functions.Add(DocumentFunction)` registers functions for every
database of that engine. Build freezes an immutable `DocumentFunctionCatalog` before filesystem
work or worker startup; later registration is refused, including after a failed build attempt.
`DocumentDatabaseEngine.Functions` exposes that catalog, and direct `Create` uses the standard
catalog. Registrations are configuration, never persisted schema or dynamically loaded code.

The public family is `DocumentFunction`, `DocumentScalarFunction`,
`DocumentAggregateFunction` and `DocumentAggregateAccumulator`, with
`DocumentValue`, borrowed `DocumentArguments`, and `DocumentFunctionContext`.
Scalar `Invoke`, aggregate `CreateAccumulator`, accumulator `Add` and `Finish` are
nonvirtual validation boundaries over protected abstract cores. Native functions use those
same boundaries. The standard catalog contains 30 scalar registrations and twelve aggregate
registrations: COUNT has separate value and star signatures; each of the other ten aggregate names has one. META and the four lazy conditional forms remain grammar forms, like SQL CASE, rather
than eager callbacks.

`DocumentFunctionName` is a generated identifier value with implicit string conversion and
ordinal case-insensitive equality. Its validity rule follows the shared lexer's letter/underscore,
then letter/digit/underscore grammar (`TokenLexer.ScanIdentifier` in `Database.Language`).
Function constructors and catalog name boundaries refuse default. Collection registration
refuses all native names, grammar forms, keywords and reserved nonexecuting function names.
Application overloads require disjoint arity ranges and one scalar/aggregate kind per name.
The function metadata owns copies of accepted valued-kind masks. DocumentFunctionArgumentKind
supports Boolean, Number, String, Array and Object, their unions, Json (Array | Object), and Any.
None and unknown bits are refused in signatures; an empty mask list means Any. NULL/MISSING
policy is independent of these masks. Typed JsonElement parameters require the Json union, so
wrong-kind literals fail binding and primitive stored values do not reach JSON callbacks.
Adapter-owned fractional or out-of-range integer input conversions retain CD02008 or CD02007
before the application delegate runs; an overflow thrown by the actual callback remains CD05017. All result collections are
non-null and read-only.

Typed scalar factories support one through four inputs. The aggregate factory accepts a
per-group seed, step and finish. Supported CLR values are Boolean, Int32, Int64, Decimal,
String, nullable Boolean/Int32/Int64/Decimal, DocumentValue, and JSON arrays/objects as JsonElement.
Int64 results retain Int64 metadata; Int32 and Decimal results use Decimal. A typed callback
that receives unknown inputs must accept nullable/reference values or DocumentValue.
An application function instance is shared across sessions and must be stateless or thread-safe;
each aggregate call creates a fresh accumulator for each group. Reusing an accumulator fails.

Default scalar policy propagates MISSING before NULL without invoking a core. The default
aggregate policy skips both. Incompatible valued stored inputs give scalar NULL or are skipped
by typed aggregates; known incompatible literals fail planning before reads. Native SUM and AVG
retain their established CD02008 numeric-input refusal rather than silently skipping valued
nonnumbers. TYPE opts into receiving unknown values. Full-control application implementations
can use DocumentValue to distinguish NULL and MISSING. JSON passed to DocumentValue.FromJson
is normalized and copied; borrowed arguments and contexts must not be retained beyond a call.

The context carries the database name, statement cancellation token and transaction-start
timestamp. Native date functions and application functions receive the same transaction clock.
DatabaseException, out-of-memory, insufficient stack and statement-cancellation exceptions retain
their identity at the function boundary, following SQL IsFunctionFailure. Application storage,
I/O, timeout, unrelated cancellation and other external faults fail with
CD05017, an unprefixed resource-backed message and the original inner exception. Invalid return
types, null accumulators and reused accumulators use that external-function failure contract.
Native scalar/aggregate overflow is translated to existing CD02007 before crossing the common
boundary; other existing native domain/type codes and located spans remain unchanged.
The existing statement bracket preserves rollback and explicit-transaction failure behavior.
No Documents SQLSTATE mapping is added.

Ordinary FromOql, session text execution and wire Execute admit named-call ASTs and bind them
against the executing engine. No caller supplies a catalog argument. The standalone OqlQueryParser
default still reports CD00008 for unknown calls; its opt-in allowUnregisteredFunctions mode
defers that binding. Known native arity checks retain CD00006. A request can be reused with
another engine: the second engine independently validates its own registrations.

Planning resolves kinds, arities, grouping and output metadata from the catalog before reading
rows. Executing evaluators create their reference-keyed function cache only for the first
executed call, then reuse resolved function objects per statement to avoid per-row name lookup.
Metadata overload lookup uses indexed reads without allocating an interface enumerator. Validation,
paging and index-constant evaluators that execute no calls allocate no function cache. Calls remain nonconstant, including immutable-looking application callbacks: they do
not become VALUES expressions or index seek bounds. Existing equality/range probes and identity
intersections still select candidates, and complete predicates remain residual filters.
EXPLAIN binds metadata without invoking callbacks. Empty and paged results retain declared
types; no catalog format, storage format, protocol version or frame layout changes.

The call preparation and strict invocation split follows PostgreSQL
`src/backend/executor/execExpr.c:2696-2730` and
`src/backend/executor/execExprInterp.c:944-965`; strict aggregate input skipping follows
`src/backend/executor/nodeAgg.c:717-730`. These local reference-engine behaviors informed the
design; no code was copied. RavenDB's case-insensitive declaration dictionary
(`src/Raven.Server/Documents/Queries/AST/Query.cs:39-44`) is a naming comparison, while its
JavaScript runner (`CollectionQueryEnumerable.cs:88-98`) is deliberately not adopted for
this statically compiled NativeAOT seam.

DocumentRegisteredFunctionTests covers registration, overloads, context, values, grouping,
empty inputs, indexed residuals, DML atomicity, callback errors and native-call contracts.
DocumentRegisteredFunctionWireTests repeats scalar, aggregate, unknown-value and failure
behavior over InMemory and TCP. The existing recovery fixture registers typed and derived
functions and executes them after reopening, including NativeAOT publication.
DocumentFunctionDispatchMeasurementTests retains its existing-API twelve-sample Release
measurement, with exact values checked and descriptive allocation/time distributions.

Callbacks must not reenter an engine: another session can wait indefinitely for a lock held
by the invoking statement, without a lock-wait timeout or detected wait-for cycle. Same-session
reentry is refused before a nested operation executes. Typed delegates do not receive the
statement cancellation token; derived implementations can observe the borrowed context.
An application aggregate is evaluated once per appearance in projection, HAVING and ORDER BY,
including its arguments; identical-looking appearances are independent. It takes the rows of every
group while the statement reads them, also of a group that HAVING rejects.
Unknown names keep CD00008 but
ordinary engine requests report ExecutionFailure at binding, without StatementParseFailed.

Callback timeouts and I/O leave a completed execution failure on a reusable session.
Protocol layout and version stay unchanged.

Interleaved same-process Release comparisons did not reproduce the reported native-call
slowdown; dispatch retains bounded per-statement allocation overhead.

## Ready retained-state contract (#1717)

Every statement Ready now carries transaction I/T/E followed by a zero retained-state
byte. This model retains no state requiring a family reset and declares no reset statement. Pool
return therefore sends only a needed ROLLBACK. The exact two-byte public record/payload replaces
the former form without a compatibility reader; see Database.Protocol DESIGN.

Open discovers orphan owners through bounded Storage.GetIndexOwners batches rather than reading
every allocated page again. Its detach brackets and orphan-receipt inserts are durable crash
boundaries, before operations are admitted. DROP schedules its owner for retirement; a confirmed
live candidate leaves the queue and is scheduled again only by a later DROP. A retired definition
whose receipt was already deleted releases its owner-directory reference on the next pass. The
durable apply helper handles root creation and publication. Per-checkpoint journal peaks include
final publication metadata and must fit the configured trigger plus the largest measured chunk
delta. A short snapshot fence advances the coordinator's idle horizon beyond each reserved build
owner before allocation. The older logical creator pins that owner for the entire build; after a
failed creator ends, committed chunks can retire without waiting for another user transaction.
Open-time detach commits and orphan-receipt inserts are explicit crash boundaries.

Forced-GC marginal retained-state checks use LiveHeap.Read at two populations for extracted-key
sets. The Release fixture on .NET 11 x64 measures PUT/DELETE minima of 16,016/6,992 bytes without an
index and 22,000/12,936 bytes with one. Guards allow 128 bytes of runtime headroom and reject an
injected 129-byte allocation.

For a file with at least 1 GiB of valid allocated pages under an unrelated owner, the minimum of three Release opens on the same ARM64 host was 4.871 s at d33f62363 and 2.732 s with bounded owner-directory discovery. This measures removal of the second page scan, rather than a document/node/value workload.

JSON extraction reserves the pooled metadata and stack capacities used by .NET 10, including growth buffers retained by the pool and trimming overlap. Cold-pool LiveHeap measurements include those retained buffers. A large unindexed string does not imply one metadata row per byte or a growth buffer that parsing never allocates; 4 MiB and 20 MiB padding cases fit the default grant.

`IndexBuildBegan` and `IndexBuildEnded` report build lifetimes without EventSource Start/Stop
activity semantics. Every begun build emits one end event on success, failure or abandonment, and
the end includes `succeeded`. Reclamation events identify the same physical object as
`PagesReclaimed`. The completion total covers the pages this process freed across all batches and
retries.

Before direct open records a receipt for an unknown index owner, it loads every page of that owner through checksum verification. Ordinary registered owners incur no extra reads. The reserved owner enters the retirement queue before the root bracket. Its active creator pins the retirement horizon, so early purge passes only requeue it. A failed root bracket with no registration records its receipt during live retirement after the creator ends, so its allocated page does not wait for reopen.

Index builds read stored content as statements do and parse it once. Extraction reserves its own
DOM; measured wide-object cases include 100,000 and 700,000 distinct property names. UNIQUE
validation reserves the 64 largest built key lengths plus one leaf, capped at 40 KiB and
the bytes actually built. It also covers the reusable descriptors, array headers, bounds and
one more leaf for the previous key. Ordered reads copy the prefix they charge to a tie group.
The build skips non-scalar (CD02021) and oversized (CD02026) UNIQUE keys while remembering
the first such error in scan order. A duplicate among valid keys takes precedence (CD03020).
Otherwise the build raises the saved error before publishing the definition. Cancellation,
storage failures and memory refusals still stop the build immediately.

During a build, extraction bounds scalar and composite encodings from borrowed JSON bytes before decoding strings or allocating key buffers. An oversized scalar encoding is recorded without allocating its key bytes; CD02026 is raised only when a key is formed, so an empty or filtered array can produce no postings. Scalar validation still reaches a later non-scalar UNIQUE component first (CD02021). Permitted component and composite workspace is reserved before allocation. Bounded scalar string decoding uses stack UTF-8 and UTF-16 buffers, so escaped keys do not rent an uncharged unescaping buffer. WHEN string equality and inequality compare borrowed JSON bytes with ValueEquals, including escapes; ordered comparisons reserve an upper bound for the decoded UTF-16 string and any pooled unescaping buffer before GetString. Transient WHEN scratch is charged through a per-document high-water mark: constant transcoding, pooled unescaping and the ordered comparison's decoded string contribute only the largest single comparison, rather than accumulating per array element. Predicate paths are charged once per document. Every accessed key or WHEN string that the stored extractor decodes is validated without heap decoding, including oversized components and components after an oversized one; invalid UTF-8 or unpaired surrogate escapes retain the stored extractor's InvalidOperationException refusal. Ordinary writes use the existing stored-content extractor and early-stopping TryGetProperty walk to retain their allocation floors. Raw OpenWrite content receives CK06003 for malformed JSON, a duplicate of an accessed property, or an accessed number that fails the exact decimal round-trip rule of ValidateContent. Number validation uses borrowed UTF-8 and fixed stack space. Duplicates and numbers off the accessed path are no longer refused at build time. Duplicate detection walks only the accessed object and uses no property-name set. The cumulative DOM growth charge intentionally refuses a document with about 1.4 million small tokens under the default 64 MiB grant; the former peak-only estimate admitted that case.

## Service registration verb (2026-11-23)

`builder.Services.AddDocumentsEngine(string name, Action<DocumentDatabaseEngineBuilder> configure)` is the same registration as
`builder.AddDocumentsEngine(name, configure)`, projected onto `IServiceProviderBuilder` as a component
integration (`src/Properties/ComponentIntegrations.cs`, `component-integration.md`), the way Web
feature packages register on `builder.Services`. The package takes no DI reference: it compiles
Core's `ComponentIntegration` shared-source module, and the generator emits the verb in every
compilation that references this package and `Assimalign.Cohesion.DependencyInjection`.

- **Static-factory template.** The engine name is a required argument, so the declaration uses the
  `Factory` template over the hidden `DocumentComponents.CreateEngineRegistration(name, configure)`
  (`src/ComponentModel/`), the shape owner decision 39 of 2026-10-10 keeps for a required value. It
  returns a `DatabaseEngineRegistration` (area root), which the verb registers as a singleton
  instance. Creating it does no I/O; the engine is built once, during application Build.
- **One factory body.** The `extension(IDatabaseApplicationBuilder)` verb creates the same
  registration and hands its name and `CreateEngine` to the root seam's `AddEngine(name, factory)`,
  so both spellings build, abort and dispose the engine identically.
- **Name check.** The builder verb refuses a duplicate name when it is called. The services verb
  cannot read the container, so `Database.Hosting` refuses its duplicate when Build begins, still
  before any engine factory runs (owner decision 52 of 2026-10-09).
