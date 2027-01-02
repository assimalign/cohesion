# Assimalign.Cohesion.Database.Transactions — Design

## Owned savepoint controls (#1726, XT-4)

TransactionCoordinator exposes non-virtual controls over a new sealed TransactionSavepoint token.
The token owns its coordinator, exact current context and internal marker; foreign, stale,
released or ended tokens retain CK04008. The wrapper is allocated before kernel admission, so
an allocation failure cannot orphan a marker. Kernel creation also unwinds its marker if lock
or model registration fails. This is the common kernel consumer surface for all models. Existing internal marker identities remain internal. GetUndoFailureCode supplies their
structured CK04 identity without message parsing, and IsPartialUndoPending reads the shared
lifecycle's existing flag without taking another monitor. The root transaction supplies names
and the session read fence. Markers remain in memory. Storage uses format 7.

Linked model probes now call this surface instead of UnsafeAccessor for create/release/undo and
failure classification. Only physical-batch fault/reader observation remains a test-only accessor.
Named SQL/OQL/GQL tests cover duplicate lookup, descendant lifetime, retry, root-end/disposal
races, lock waiter wakeup and cancellation. The copied-live crash-image/reader-progress scenarios
now execute named controls. Root end releases every marker through the existing lifecycle.

The optional rollback scope-discard notification updates attempt-owned state exactly once after
kernel revalidation; refused attempts do not notify. No exception metadata is used. Consumers
must keep this notification nonthrowing and nonreentrant. TransactionContext.Current resolves
the latest kernel-issued replacement so consumers can compare reference identity. Its reference shares the existing
drain slot; an in-flight drain retains it in Task.AsyncState and restores it before notification.
No unmarked context gains a field, lock or allocation.

ApplyMemoryChange admits reversible memory changes without writer-log enrollment or a storage
bracket. It records an existing RecordVersionIndex before-image before mutation and restores its
memory hook in reverse ledger order. Memory entries split physical undo batches so callbacks run
outside brackets. A memory-only suffix requires neither the apply gate nor any physical undo
bracket, while lifecycle admission still makes ends drain it. The source establishes admission,
ledger and model-monitor order. This kernel seam is shared by scope-aware memory consumers;
Graph uses it for MERGE bookkeeping. Physical statements retain their existing allocation shape.

## Cross-model conformance (#1726, XT-5)

The shared test-only SavepointUndoFault schedule runs through real model mutations. Its eleven
stages cover index erase/clear, memory restoration before/after mutation, failure in the first three
physical undo brackets, and four index/memory adapter failures after real undo brackets have
committed. Late-adapter cases record the adapter before additional real mutations; a distinct batch
counter must prove physical progress before that adapter fails. Target, outer and whole rollback
recovery each permit an exact subsequent commit. In-process exceptions retain their identity;
SQL/OQL/GQL wire exchanges assert the exact expected Ready letter (I, T or E), session state,
root state and kernel state. Every command family is refused while CK04009 is pending except the
permitted target/outer/root recovery controls. Pool reset uses a before-restoration memory fault
and requires its second callback to restore the retained value.

| Contract | In-process | InMemory and TCP |
|---|---|---|
| Nested names, duplicates, release/rollback scope, repeated rollback | Covered: NamedSavepointTests | Covered: NamedSavepointWireTests |
| Ordinary statement and failed-control policies | Covered: NamedSavepointTests, SavepointMatrixTests | Covered: NamedSavepointWireTests, SavepointFailureWireTests |
| Eleven undo stages, target/outer/root recovery, exact subsequent commit | Covered: SavepointMatrixTests in all five models | Covered: SavepointFailureWireTests (SQL/OQL/GQL), SavepointAdapterWireTests (Blob/key/value host controls) |
| Every command family fenced by CK04009 | Covered: SavepointUndoFailureTests (SQL) and its Documents and Graph counterparts, SavepointMatrixTests | Covered: SavepointFailureWireTests (SQL/OQL/GQL) |
| Pre-admission cancellation, admitted completion, root ends, session/database close | Covered: NamedSavepointTests, SavepointUndoFailureTests (SQL) and its Documents and Graph counterparts, SavepointMatrixTests | Covered: SavepointFailureWireTests |
| Disposed/offline precedence with an existing undo fence | Covered: SavepointUndoFailureTests (SQL) and its Documents and Graph counterparts | Covered: SavepointFailureWireTests; OQL's existing disposed preflight is terminal, SQL/GQL return coded error and Ready E |
| Corruption during undo aborts instead of retaining CK04009 | Covered: SavepointUndoFailureTests (SQL) and its Documents and Graph counterparts | Covered: SavepointFailureWireTests (SQL/OQL/GQL) |
| Crash after rollback-to, within undo, after root commit | Covered: SavepointAdapterTests, SavepointMatrixTests | Covered: SavepointMatrixTests drives SQL/OQL/GQL on both transports before copying live bytes |
| Snapshot/fresh READ COMMITTED readers and released lock waiters | Covered: SavepointAdapterTests, NamedSavepointTests | Covered: SavepointMatrixTests on both transports |
| SQL/OQL/GQL connection drop and pooling/reset | Not applicable: no connection or pool | Covered: SavepointFailureWireTests; reset certifies the same server session |
| Documents stream refusal/saturation | Covered at kernel level: SavepointMatrixTests | Excluded: the wire serializes its one active stream; kernel registration/saturation is the applicable limit proof |
| Blob upload failure, stream-control refusal and borrowed download version/hold lifetime | Covered: SavepointAdapterTests, SavepointMatrixTests | Covered: SavepointAdapterWireTests, BorrowedTransferWireTests, BlobTransactionFailureWireTests |
| Blob write-stream counter saturation | Covered at kernel level: SavepointMatrixTests | Excluded: one serialized wire transfer cannot saturate the kernel counter |
| Matched Graph MERGE memory-only tracking, unchanged journal and no durability wait | Covered: SavepointMergeLockTests | Covered: SavepointMergeLockTests on both transports |

Connection-return/drop stress runs in a non-parallel collection for at least 250 ms and eight
rounds, continuing until at least eight overlaps have been recorded, with a 45-second ceiling and
60-second cancellation guard. Admission counts physical callbacks; the independent overlap counter
records server lifetime cancellation while undo is still blocked. Each round asserts that observation
before releasing undo. Completion counts exact restored contents and a successful new lease after
teardown. Blob's transfer stress similarly records server cancellation or session close while its
sender remains blocked after an acknowledged chunk. Durations decide neither overlap nor success.

Crash images are copied from live storage before source cleanup, including a committed first
undo bracket and an uncommitted second bracket. Reopen scrubs the uncommitted root writer;
root commit retains only the prefix. The root lock order remains session operation flag, transaction
end gate, root reservation, kernel admission, then ledger/model/storage work. Ends and teardown
drain admitted undo. No public testing API, persisted marker, wire frame or diagnostic identity is
added; transactions without savepoints retain their ordinary allocation path with storage format 7.

## Isolation configuration (#1012)

Isolation replacement refuses a context with live savepoint tokens, even at the same level, with ArgumentException. Releasing the final scope permits replacement again. Registration precedes the context latch. Marker completion updates a live-scope bit in the existing admission byte under that latch before dropping its apply count, so replacement sees either the running control or its live scopes. Ledger and lock-table monitors are released before taking the latch. A refused replacement leaves every token usable (#1726).

ReplaceIsolationLevel returns an immutable replacement context with the same id, sequence and
begin snapshot. Earlier handles and statement views share one end/apply lifecycle. Registration
changes under the manager lock, which also guards the list of open transactions. The context
end latch follows manager lock, as in ClaimEnd. Stale and untracked handles, running statement
applies and ending transactions each have a distinct TransactionAbortedException message.
Statement views and pins are ArgumentException caller errors. The manager refuses READ COMMITTED
to fixed visibility unless an active pin registered before the transaction still retains its begin
floor; a late or released pin cannot restore pruned data. Registration, pin removal and prune-bound
evaluation share the manager lock. Callers exclude data statements and transaction ends, retain a
begin snapshot pin while READ COMMITTED may still change to Snapshot, and release it when
configuration closes. This takes no new engine locks, writes no log records and changes no
lifecycle rates or formats. Statement-view and snapshot-pin kind share one byte so replacement
support preserves the context's existing aligned size, including auto-commit contexts and
per-statement pins. Successful changes emit event 20 TransactionIsolationChanged with the effective
level; idempotent replacements emit no change event. Snapshot pins stay registered for pruning but
move neither the transaction gauge nor the rates.

## Intent

One transaction substrate for five engines. ACID is the platform's defining requirement (area `DESIGN.md` R1), so the machinery that provides it — MVCC snapshots, commit ordering, locking, WAL binding — lives in a kernel project no model owns. Engines *use* the manager; sessions *expose* the resulting `DatabaseTransaction` from the contract root.

## Transaction undo ledger

A writer records the undo of every change across all its statements. A statement
grant still covers its own working set. A ledger keeps at most 64 MiB in memory.
Past that its oldest bytes move to temporary files, so the undo of a transaction is
bounded by the disk that the engine lets temporary files use, not by memory.

```mermaid
flowchart LR
    oldest["Oldest chunks, in sealed temporary files"] --- newest["Newest chunks, in memory"] --- append(["Next record"])
    adapters["Adapter table and side objects, in memory"] -.-> oldest
    adapters -.-> newest
```

When a next entry finds no room, the ledger throws `TransactionUndoLimitException`.
Its `Limit` and `ChargedBytes` properties give the limit and the amount charged at
refusal. The model translates the exception, including when wrapped, into its own
diagnostic. Graph, Documents and Blob abort an explicit transaction on a failed
operation. SQL and key-value undo the failed statement and keep earlier statements
active. An auto-commit failure leaves no changes.

### Record stream

The in-memory stream concatenates records without padding. Every integer is
little-endian. A marker holds the exclusive byte offset after the last kept record.
Each record starts with a kind byte. For index and memory entries a positive
32-bit total length follows the kind and repeats at the end. Its final bit
(the high bit of the last byte) is always clear. A row has a fixed length, so
the same space holds its physical owner without increasing the undo charge.
Rows set that final bit to allow reverse traversal, moving the owner's original
high bit into the high bit of the kind byte. Both identifiers retain all 64 bits.

| Kind | Payload | Bytes including framing |
|---|---|---:|
| Created or Tombstoned | Opaque 64-bit packed row location, 64-bit owner | 17 |
| IndexEntryCreated or IndexEntryTombstoned | 64-bit entry reference, one-byte adapter id, owned key bytes | 18 + key |
| Index with a side slot | 64-bit entry reference, id 255, 32-bit side slot, owned key bytes | 22 + key |
| Memory | 32-bit side slot | 13 |

Each transaction has a small table of logical adapters. Ids 0 through 254
identify adapters by reference or equality. Comparing a handful of stable
identities avoids hashing inside statement apply. A binding for a posting or
HNSW index decodes its particular receipt from the key at undo. Graph B-tree
postings use ordinary encoded keys. Keys can cross chunk boundaries.

For a B-tree record location, the reference names one record version. For a row number,
the reference stays the same across versions. Its adapter appends the creating writer
(eight bytes) and step (four bytes) to the key, both little-endian. These bytes name the
exact version to erase or whose deleter to clear. The ledger copies them at registration
and treats them as opaque. A replacement records the old version's tombstone followed by
the new version's creation.

The side list holds state that requires an object. This includes Graph merge locks,
SQL constraint modes and function replacement, and coordinator memory undo.
Empty-key, zero-reference callbacks use side slots unless the adapter recurs.
Additional identities beyond the table also use side slots. The adapter table and
the side objects stay in memory, because no file can hold an object of a model.

Model memory that changes with every row writes its before-image into the stream
instead. Key-value statistics, SQL row links and the Graph directories do. Each has
one adapter, or one for each writer, and its record holds only the values that undo
needs. A record of this kind moves to a file like any other.

A model can also keep a list in the stream. The deferred foreign key checks of SQL are one. Its
adapter owns no index and undoes nothing. An entry takes 18 bytes plus its key. It moves
to a file with the stream and leaves when the statement fails or a savepoint takes it
back. `ReadIndexEntriesCreated` reads entries of one adapter type, oldest first, in
bounded groups. An optional parallel buffer receives the keys in the same order.
A nonempty key is copied out of the ledger and stays valid across reads and spills.
An empty key allocates nothing. The adapter table bounds the search by the first
and last record of each adapter. The reader walks only the stretch between them.
`GetLedgerPosition` tells the model how far it has read.

Another thread can roll the transaction back while a statement of it runs. A model therefore reads
its list, and the row versions the entries name, inside `TransactionCoordinator.ReadOwnWrites`. The
read counts as an apply, so a rollback, a savepoint rollback and the close of the database wait for
it. It must not wait for a lock, and one call of `ReadIndexEntriesCreated` passes at most 4 MiB of
other records, so the wait is short. After the end `ReadOwnWrites` refuses.

### Admission and release

`UndoLedger.Append` reserves pooled 16 KiB chunks, charging each array's
actual capacity plus 256 bytes per side slot. The fixed estimate includes the
reference and captured state. The count is a budget for retained undo, not a
measurement of all live objects or storage pages. A refusal publishes no partial
record and returns any new rentals. Successful statement completion and releasing
a marker leave the charge unchanged.

Physical statement failure restores its bracket and runs the suffix callbacks.
Savepoint rollback truncates each successfully undone suffix in reverse order.
Truncation drops side objects and adapter identities introduced in that suffix,
returns whole unused chunks and retains the full charge for a shared last chunk.
Writer commit appends tombstones to the prune queue, then clears and returns every ledger chunk.
Full rollback returns them after successful undo. Failed undo retains its stream
for retry. Coordinator disposal releases any remaining rentals. Crash recovery
scans stamped records and indexes independently of this stream. There
is no change to storage, journal or checkpoint formats.

### Temporary files

The model passes its engine's `StorageTempSpace` to the coordinator. When memory
reaches its limit, `UndoSpill` writes the oldest full chunks, half of the limit, to one new file and
seals it. The bytes on disk are the bytes in memory. A chunk leaves memory only after
the seal, so a failed write loses no undo. The files of a transaction hold 32 MiB each,
which is 32 open files for each GiB of undo. A transaction below the limit opens none,
however many of them run.

A position counts bytes from the start of the stream and does not say where they are. A
marker, a walk in either direction and a truncation work the same on both sides. A
truncation deletes every file past the new end. A file that the end falls into keeps its
size until the transaction ends. When the end falls inside a chunk of a file, the next
record brings that chunk back into memory and continues in it. Reading keeps two chunks,
the most that a walk touches at once.

| Limit | Value | Refusal |
|---|---|---|
| Memory of one ledger | 64 MiB | Side objects that leave less than 8 MiB of chunks to move |
| Disk | The quota of the temporary space, by default the smaller of 10 GiB and a quarter of the free bytes, less its free-space floor | The next file, with the reason that Storage gives |
| No temporary space | A quarter of the memory available to the process, from 64 MiB to 10 GiB | The next chunk |

An in-memory engine has no temporary space, unless SQL's `TempDirectory` names one, and keeps the
whole ledger in memory, as it does the data. A space that is unavailable, for example because a
second engine of the model on the same root owns it, leaves the 64 MiB limit. Each limit of memory
holds for one ledger, so the ledgers of several large transactions add up.

Other memory still grows with a transaction. After the commit every deleted row version waits in the
prune queue with 24 bytes until no snapshot can see it. The lock table keeps an entry for each key
that SQL and key-value lock, and SQL keeps the link of each replaced row version.

The file is written and read under the database's apply gate, because the statement that
needs the room holds it. No storage page latch and no lock of the version store is held.
SQL row links and the Graph directories record before they take their own lock, so a reader
of them never waits for a file. Other writers of the database wait for one file at a time,
which takes tens of milliseconds.

| Failure | Effect |
|---|---|
| Write of a file | The statement fails with the model's undo limit code and its changes roll back. The transaction keeps its earlier work in SQL and key-value |
| Read of the chunk that the next record continues in | The same |
| Read in a rollback to a marker | The transaction stays fenced with CK04009 until the rollback runs again or the whole transaction rolls back |
| Read of model before-images after a failed statement | The same. Only an adapter created with `restoresEntries` needs this read, and it records only while a marker is live |
| Read in a whole rollback | The undo is deferred. The writer stays in flight, nobody sees its work, and the maintenance worker tries again. An engine that closes first reports the failure, and the next open finishes the undo from the record stamps |
| Read after the commit record, or the engine closes during it | The commit stands. The versions whose tombstones were not read stay until the next open reclaims them |

The cause of a refused spill is in the exception's `Data`, under the name of
`StorageTempException`, and its message is in the refusal. It is not an inner exception,
because an engine treats an inner I/O failure as damage to its data files.

A crash leaves its files behind. Recovery does not read them. The next open of the engine
deletes them. The files hold index keys, so they hold values of the rows, and they are not
encrypted. See [the temporary space of Storage](../../Assimalign.Cohesion.Database.Storage/docs/DESIGN.md)
for their permissions.

### Repeated deletions around a marker

One writer can delete a version twice, once before a marker and once after it. The undo
to the marker must keep the first deletion. The version store therefore looks for
deletions before the marker that the undo of the suffix would clear. The entries of the
suffix set bits in a filter with 16 bits for each entry, from 8 KiB to 64 MiB. Only an
earlier deletion that hits the filter is kept, in a set. A chance hit keeps an entry that
no later one equals, which changes nothing. With more than 32 million deletions after the
marker the chance hits, and with them the set, grow.

### Measurements

Each row is one explicit transaction of 1,000 statements that insert 100 rows each (Key-Value: 100
single puts) into a file engine, with one index over a word of 100 letters. The vector rows keep
the word and index two coordinates instead. The undo is what `UndoLedger.Bytes` reports. The heap
is what the whole process gained since the transaction started, after two forced, blocking,
compacting collections.

| Model and index | Undo at 1,000 (B) | Heap gained at 1,000 (B) |
|---|---:|---:|
| SQL exact | 13,910,016 | 50,534,672 |
| SQL full-text | 19,496,960 | 57,195,104 |
| Key-Value | 16,908,288 | 145,288,240 |
| Documents exact | 35,602,432 | 96,728,856 |
| Documents full-text | 21,200,896 | 82,442,536 |
| Documents vector | 6,815,744 | 67,748,016 |
| Graph exact | 38,813,696 | 88,255,440 |
| Graph full-text | 23,707,648 | 73,279,280 |
| Graph vector | 9,306,112 | 58,608,256 |

A Graph text index stores 98 trigrams for such a word. Its transaction passes the memory limit
after 19,200 nodes. At 25,000 nodes it holds 53,444,608 bytes of undo in memory and 33,701,888 in
one file, and the heap gained 91,734,128 bytes.

One file of 32 MiB takes 15 to 50 ms to write and as long to read back, on a virtual machine with
four cores. An SQL transaction of 20 updates of 2,000 rows with three indexes over 958 letters
records more than 192 MiB. It ran for 8.7 s, committed in 0.15 s and rolled back in 2.5 s, and the
heap gained 93 MiB. Below the limit a transaction opens no file and runs as fast as with a ledger
that stays in memory.

## In-memory undo markers (#1726, XT-2)

The coordinator's internal `CreateUndoMarkerAsync`, `ReleaseUndoMarkerAsync` and
`RollbackToUndoMarkerAsync` are the substrate for later named scopes. Named language/session admission is provided by XT-4; the kernel itself owns no names. An opaque marker records a position in the combined ordered ledger of
row creates, row tombstones, index creates and index tombstones. Maintenance implemented through
those index undo adapters participates in the same ordering; model-owned maintenance now
participates through XT-3 adapters. Distinct markers at the same position remain distinct
scopes. Release discards
the target and its descendants while retaining their effects. Rollback discards descendants,
undoes the suffix in reverse order and retains the target for reuse. Earlier same-writer
tombstones survive repeated deletion records ("Repeated deletions around a marker" above). Undo
allocates no lookup and visits no prefix entry for an empty or tombstone-free suffix. All
prefix work runs outside both the version-store monitor and the database apply gate, so
other writers can apply statements and commit during duplicate lookup construction.
Index keys compare by bytes. Every `RecordVersionIndex` recorded under markers must compare
equal and hash equal by logical index across adapter instances. `BTreeRecordVersionIndex`
and `BTreeEntryUndo` each supply that equality within their own binding type, as do the
Graph and Documents IndexUndo adapters. The two B-tree key encodings are distinct.
This follows PostgreSQL's
release-to-target and rollback/restart semantics (`src/backend/access/transam/xact.c:4595-4607,
4707-4733`, rechecked locally); name resolution belongs to XT-4.

Rollback-to takes transaction admission through the manager registration lock and context
end latch before building its duplicate lookup or acquiring the coordinator apply gate.
Create and release only acquire transaction admission through those two
monitors: they never queue on the apply gate or run a deferred checkpoint. Admission excludes
that transaction's current apply and end; a packed control bit excludes later applies, and
the existing apply count makes a root end drain an admitted control. The monitors are released
before storage or index work. Marker validation before admission is optimistic: release can
invalidate that token without taking the gate. The store revalidates before installing its
pending target; a refusal there clears only a retry fence newly set by this attempt. An
existing incomplete undo keeps its fence. Create/release and admitted rollback-to exclude
every second control through the same end latch. The version-store monitor follows admission and never spans
storage/page/index latches or prefix scans. Model monitors acquired by undo adapters must
never span transaction admission or an apply-gate wait; callbacks run after store/page latches
are released. An admitted undo increments the existing apply count,
so root rollback and disposal drain it before undoing the prefix or releasing locks. Commit
cannot claim the end while partial undo is pending. Other transactions continue to exclude the
root writer throughout every physical batch: its creates are invisible and its tombstones do
not hide older committed records. Its registration and snapshot horizons remain in place,
including across checkpoints and concurrent purge. Same-transaction operations are serialized
by the session; they must not read or mutate concurrently with a control.

Undo uses at most 64 ledger effects per physical bracket. A completed bracket is removed from
the ledger only after commit; a failed bracket restores its own pages and leaves that suffix
available for retry. The root stays Active but refuses writes, marker creation/release,
isolation replacement and commit after incomplete undo. It admits only retry of that same
target, any earlier marker (including one at the same position), or whole-transaction
rollback/disposal. A successful deeper undo clears the pending state. PostgreSQL likewise
searches parent savepoints from a failed subtransaction and restarts the selected target
(`src/backend/access/transam/xact.c:4663-4733`). A fenced statement receives
`TransactionUndoException` CK04009 while the transaction remains Active and retryable.
Statement admission decides its refusal inside the existing end latch: ending/ended takes
precedence over pending undo and reports `TransactionAbortedException`. Statements wait on
that latch for a memory-only create/release, counting their wait in admission so later controls
cannot starve them. The contention path polls cancellation while the control remains in flight.
An empty rollback suffix completes without the apply gate. Root ends drain admitted rollback-to
lookup and gate waits, which can wait behind another writer. The ordinary apply path adds no cancellation check, lock or allocation.
The root end claim clears the pending retry bit under its existing latch, including when
physical whole undo will be deferred; the ending bit remains authoritative. Storage faults retain the existing offline
rule. Cancellation is checked before admission; once admitted, lookup construction and the
physical gate wait cannot interrupt undo. After physical undo, the lock journal restores each
pre-marker holding and wakes newly grantable queues; failed undo retains every lock.

Markers allocate only on use. Each statement registers a writer and an unset position in
the store while holding the existing apply gate; its first ledger record captures the position
under Record's existing monitor. No extra monitor is taken at statement entry, even before
the first marker. Commit checks pending undo inside TryClaimEnd's existing end-latch hold,
under the manager registration lock, instead of acquiring that latch a second time. Thus
never-marked transactions take no additional statement/commit lock relative to c3dc498bf.
After physical statement rollback its failed suffix is discarded, including before the first
marker, so stale same-writer slot references cannot affect a later scope. Root completion
removes marker state. Marker controls alone neither enroll a read-only writer nor append any
lifecycle record. The context's pending and ending bits share the former end boolean's byte, preserving its
aligned size. A separate pending boolean added eight bytes per statement pin and tripped the
SQL Release allocation guards; packing the flags keeps the existing budgets. No per-context
object, delegate or collection is added to transactions that never set a marker.

If a statement's memory compensation fails after bracket rollback, the complete suffix stays
in the ledger and CK04009 fences writes and commit until rollback-to or whole rollback repairs
it. The statement reports CK04009 with an AggregateException containing the original statement
failure followed by the compensation failure, preserving both exception objects. A commit already
draining that statement rechecks the fence without another ordinary-path
latch acquisition and returns its end claim to the still-active writer.
Returning the claim is serialized with manager disposal; if disposal has already begun, the
draining commit owns whole rollback instead, so disposal cannot lose an active writer. That commit
reports TransactionAbortedException after the writer becomes Faulted; CK04009 is reserved for the
still-active writer whose end claim was returned.

Markers have no durable identities. Partial undo uses the existing physical WAL operations and
root-writer stamps. A later root commit makes the remaining prefix and preceding undo durable
in journal order; without a root commit, recovery scrubs every remaining effect of that writer,
including after a crash mid-undo or retirement of earlier journal pieces. Markers and ledger
positions exist only in memory. They need no fields in storage format 7.

The internal structured `TransactionUndoException.Code` carries these substrate conditions
separately from its resource-backed message:

| Code | Condition |
|---|---|
| CK04008 | Foreign, released, discarded or ended marker; foreign/stale context, statement view or snapshot pin |
| CK04009 | Partial undo is running/incomplete, or a statement/control/end prevents control admission |
| CK04010 | An open write stream prevents marker control |
| CK04011 | The transaction already has 65,535 open write streams |

Tests use real slotted pages/WAL and a record-backed index undo adapter under all five storage
model tags. They cover nested scopes, statement failure and slot reuse, cancellation, retry,
root rollback/disposal drain, retained locks, read-only markers, crash after undo with/without
commit, every whole/torn physical write during multi-batch undo, and reader/purge overlap driven
by progress counters. XT-3's model suites also exercise real adapters, pinned readers,
write-after-undo reuse and copied live crash images.

### Lock scopes and model maintenance (#1726, XT-3)

Lock markers use a lazy per-writer grant journal under the lock-table monitor. Each changed
mode mask remembers its preceding mask and first-grant stamp. Same-mode regrants do no journal
lookup or append, so journal size follows distinct resources and mode changes.
Reverse undo restores the exact pre-marker mask, releasing newly acquired resources and key
locks and reverting upgrades while preserving earlier holdings. A lock that `ReleaseSince` gave
up after the marker stays free, because another owner can hold it by then. Release retains the
journal when an enclosing marker remains, transferring the child grants to that scope; last release
transfers all grants to the root. End drops the journal; the last marked owner's release or end
resets the journal directory to null and restores the lookup-free grant path. The waits-for graph continues to be
read from the current table and queue; undo schedules every affected queue before notifying
waiters outside the monitor. Unused owner-directory entries are removed during suffix undo.
This follows PostgreSQL resource-owner count removal and reassignment in
src/backend/storage/lmgr/lock.c:2633-2723,2727-2805, and savepoint restart in
src/backend/access/transam/xact.c:4620-4733 (rechecked locally).

The code beside LockManager.CreateUndoMarker establishes the admission, apply, ledger,
lock-table and page-latch order, including failed undo, concurrent release, root end and disposal.
Untracking and model end cleanup verify the context's manager before using its sequence,
so rejected foreign/null lifecycle arguments cannot affect a local marked writer.
Owner operations and lock requests are serialized with controls by the model session. Other
owners can grant, queue, cancel, time out or end while undo runs. No lock-table monitor spans
storage, manager admission, an await or notification. No version-store monitor spans model
maintenance callbacks. Memory before-images run through the existing RecordVersionIndex
maintenance seam and restore idempotently; failed physical statements compensate them in
reverse before discarding their ledger suffix. Whole-writer undo now uses the same reverse
order so these adapters also compose with root abort and retry.

Anonymous controls on TransactionRecordSpace remain internal. XT-4 exposes the owned
TransactionSavepoint controls on the coordinator and protected non-virtual named controls on
root sessions. Linked model probes use that surface; batch observation stays test-only.
Shipped code adds no reflection or friend assembly. Models
retain their before-images only for marked writers and repair only affected identities. This
keeps a small undo independent of the database's full catalog or graph population.

An open Documents or Blob write stream refuses create, release and rollback-to with CK04010.
No marker can bisect an in-place chunk next-pointer update or a stream's buffered memory. Stream
registration uses the high word of the existing apply counter; its low word continues to drain
statement/control admission. Atomic counter updates and a full control-side store/load fence
make stream registration and marker admission mutually exclusive without a new context field,
allocation or monitor acquisition on ordinary stream registration. Completion, cancellation and
failure release the registration exactly once. Ending/ended contexts report aborted even when
the stream count is saturated. Stream end validates its owner and uses a checked CAS decrement:
an unpaired end throws InvalidOperationException without underflowing the packed count.
Same-owner stream/control operations remain
session-serialized. The existing lifecycle callback restores no stream state.

XT-4 supplies named scopes, the owned token and structured classification, language/session
integration and the aborted-block read fence described above. The substrate refuses writes and
commit after incomplete undo; the root session also refuses reads until successful retry or
whole rollback. XT-5 supplies the cross-model failure, recovery, cancellation and pool matrix above.

Reader probes pause after a physical undo batch releases its page latches and require a read
to start and finish within that same interval. Every model completes both pinned Snapshot and
fresh READ COMMITTED reads there; a mutex serializing readers against undo fails the probe.

## Why MVCC (and not lock-based isolation)

Readers never block writers and writers never block readers — the OLTP profile all five models share. Locking is retained only where MVCC cannot arbitrate: write-write conflicts, in `LockManager`, with intent modes so object-level operations (drop table, reindex) coexist with entry-level writes.

## A child root — no area dependency

This package is a child root the area root aggregates (root → Transactions,
never the reverse — the 2026-07-13 inversion; see the area DESIGN.md decision
log). The transaction vocabulary lives here — `TransactionId`,
`TransactionState`, `TransactionSequence`, `IsolationLevel` — and the root's
`DatabaseTransaction` base consumes it through the root's child-root
reference. The contracts in this package speak only Transactions-owned types:
the doc-level nods to the root's `DatabaseTransaction` are *named*
(`<c>`), not referenced (`<see cref>`), and the adaptation between
`TransactionContext` and the public `DatabaseTransaction` surface belongs to
whoever owns both vocabularies — the model engines' session/transaction
implementations above the root (the area's standing cycle-avoidance shape). `Storage`
is the one reference (child-to-child): the journal/page
substrate the implementations bind to. The per-database composition below adds
no project or package dependency, including no dependency on Indexing.

## Type shape: sealed kernel types, three abstract seams (#1257, #1258)

Storage's raw page allocation and free methods are internal (#1270). Transactions tests
that construct page workloads use `AllocatePageForWrite` and `OpenPageForWrite` in committed
physical brackets, including the checkpoint latency probe; no cross-assembly visibility grant
or unjournaled setup is needed.

The kernel types follow the [Database type-shape rules](../../../../.claude/rules/database-area.md#type-shape).

- **Sealed, with internal constructors:** `TransactionManager` (since #1257) and
  `TransactionContext` (the most-consumed kernel contract, so every call on it is direct).
  Each has one implementation and is created here by `TransactionManager.Create` and
  `TransactionManager.BeginAsync`, respectively. `LockManager` is sealed with a public
  parameterless constructor (`new LockManager()`, owner decision 61; "The lock manager
  implementation", below).
- **`TransactionContext.PinStatementSnapshot()`** returns a statement view: it shares the
  transaction's id, sequence, isolation level and state, and fixes the snapshot at the call.
  Documents, Graph and Blob pin one per read-committed operation, so every metadata lookup and
  every chunk read of the statement makes one visibility decision; each used to carry an
  identical private decorator for it. Sql and KeyValuePair take no view: their statement
  context captures the snapshot once and the statement runs under the transaction's own
  context, because phase two must re-read that context's fresh snapshot where a write waited
  for a lock (a Sql cascade's index deletes did, #1363 review, until #1370 matched them by
  their stamps instead). The view keys brackets and stamps by the shared sequence,
  and a manager refuses to commit or roll back a view. `PinCommittedSnapshot()` returns the same kind
  of view over what is committed by now: for a Documents statement that begins again after a write
  conflict, and for a Key-Value or Blob write that holds its locks. An autocommit transaction reads
  through its begin snapshot otherwise. The versions it can
  see stay, because the begin snapshot, or the pin of a read-committed statement, is older. The end claim and the apply admission
  live on the transaction's own context only; a view forwards them, so an apply admitted
  through a view is one the transaction's end waits for.
- **Abstract, for a variant set or an inverted seam:**
  - `TransactionRecordSpace` (protected constructor): the five model storages each supply one
    from their own assemblies, and the coordinator drives them;
  - `RecordVersionIndex` (protected constructor): Indexing's `BTreeRecordVersionIndex` and the
    `DocumentCatalog` and `GraphStore` index-undo adapters, which the version store's ledger
    calls back;
  - `VersionStore` (`private protected` constructor): both leaves, `RecordSpaceVersionStore` and
    the in-memory store `VersionStore.CreateInMemory()` returns, live here, so only this
    assembly and its own tests (through the `InternalsVisibleTo` grant) can derive.

  Each public member is non-virtual and calls a `protected abstract …Core` member. The public
  member checks what every leaf checked before: a null storage transaction for the adapters, a
  canceled token for `AppendVersionAsync`, and a null snapshot and a canceled token for
  `GetVisibleVersionAsync`. `PruneAsync` and `PurgeWriterAsync` check nothing in the base,
  because the two stores observe cancellation at different points.

## Recovery cancellation (49a)

`TransactionRecovery.Analyze`, `TransactionCoordinator.AnalyzeAndScrub` and `CompleteRecovery`
accept cancellation. Verification observes it between frames and checkpoint entries.
Classification checks each writer and commit identity in the summary. A scrub checks before each
page, slot and mutation batch. Once a batch starts, it runs to completion.
`CompleteRecovery` checks before starting the completion checkpoint. Scrub commits may precede
cancellation. A caller must preserve the classification journal until all recovery stages
complete: SQL marks an interrupted open `RecoveryInterrupted` before closing the unpublished
storage, preventing its normal shutdown checkpoint. The next open reclassifies and finishes
scrubbing instead of treating the remaining abandoned stamps as committed.

## Version lookup integrity (#1160)

`VersionStore.GetVisibleVersionAsync` takes the physical owner as `objectId` for
page-backed versions. A reclaimed location, a page belonging to another owner or an
invisible version returns absence. A checksum failure propagates `StorageCorruptionException` with
`CK06003` and the page id; the record-space test corrupts media after eviction and proves
both failure and a successful lookup after repair. Engines translate the storage failure
at their own boundary. The short-record rule is tracked separately by #1372.

## Identity vs. ordering: `TransactionId` vs. `TransactionSequence`

`TransactionId` is a GUID — a good *external* identity for sessions, diagnostics, and the wire protocol, but unordered. Visibility decisions need a total order, so this project also has `TransactionSequence`, a monotonically increasing `ulong` assigned at begin. Readers and writers both keep storage-counter sequences; no virtual identifier is introduced, and the public session surface remains free of MVCC mechanics.

A context makes its `TransactionId` when somebody first reads it. A random GUID costs a system
call (about 300 ns on Linux), and an auto-commit read or a statement pin never shows its identity.
Every handle of a transaction (a statement view, a replacement after `SET TRANSACTION`) reads the
identity of the context the manager began, and two first reads at once agree on one.

## Snapshot semantics

`TransactionSnapshot` captures `(owner, minimum, maximum, active-set)` and answers `IsVisible(writer)`:

- own writes → visible;
- `writer >= maximum` (began after capture) → invisible;
- `writer < minimum` (decided before the oldest in-flight) → visible;
- otherwise → visible iff the writer was not in the active set.

Note the deliberate simplification: a version whose writer *aborted* below `minimum` must never be consulted, so the version store — not the snapshot — is responsible for unlinking aborted versions during rollback/recovery. That keeps the snapshot a pure value object with no commit-log lookup. This duty is a contract member: `VersionStore.PurgeWriterAsync(writer)`, called by the manager on rollback/abort and by recovery for every sequence the journal cannot prove committed.

**What a snapshot copies.** The active set is the ascending list of the active transactions whose
sequence somebody can test for visibility (`Internal/ActiveSequences`), kept beside the active
table under the manager's lock. A visibility check looks a writer up by binary search. Four rules
hold for it, and the first three keep the copy cheap:

- **A snapshot pin is not in it.** A pin never stamps a version, so no snapshot has to know that
  it is active. Its begin and end leave the list alone. The prune bound still counts it.
- **Snapshots share one copy.** The array is made at the first capture after a writer began or
  ended, and every capture until the next such change keeps the same array. Nobody writes to it.
- **A capture outside a begin takes no lock while nothing changed.** The first capture after a
  change publishes the array with the next sequence as one immutable `ActiveWriters`. Later
  captures read that reference. A writer's begin and end withdraw it under the manager's lock,
  before they return and before the end releases a lock. A capture that follows a commit or a
  lock grant therefore never sees the earlier state. The published next sequence can trail the
  storage counter by the sequences of pins and of non-manager consumers. None of those stamps a
  version, so the maximum stays a correct bound.
- **A visibility marker is in it.** `BeginVisibilityMarkerAsync` begins a pin whose own sequence
  other sessions test: SQL publishes a table rewrite under it, and a snapshot that does not see
  the marker keeps reading the retired rows. Its begin and end are changes like a writer's. In
  all else, the gauge and the events included, it is a pin. The sequence of an ordinary pin must
  never be tested, because a snapshot captured while that pin is active reads it as decided.

PostgreSQL shares the idea: `GetSnapshotDataReuse` returns the last snapshot as long as no
transaction with an xid completed since (`src/backend/storage/ipc/procarray.c`). A Cohesion
transaction has its sequence from its begin, not from its first write, so here a reader's begin
and end are changes too, unless it is a pin.

`ReadCommitted` refreshes the snapshot per statement; `Snapshot` (the default) and `Serializable` fix it at begin. The refresh mechanism: the context's `Snapshot` property captures the writers in flight on every access while the transaction is active — each statement reads it once. `Serializable` layers conflict detection on top and is a post-MVP feature — the enum member exists so the surface doesn't churn. A lock-protected integrity check can call `TransactionContext.CaptureCommittedSnapshot()` to include committed writers and its own changes under either isolation level.

The model can register a cancellable `TransactionContext.BeforeCommit` validation on the shared
end latch. Explicit commit runs it under the root end gate, after active operations have drained
or been refused. Automatic commit runs it after statement execution. Failure rolls the context
back before its commit record can be written. A successful check holds any acquired transaction
locks into kernel commit. Ending the context clears the registration. Replacing the isolation
handle shares the latch and registration. The ordinary unregistered latch keeps its allocation size.

## The manager implementation

`TransactionManager` is a public sealed type with an internal constructor (#1257, the
concrete-first rule in `database-area.md`): there is one manager implementation, so the
`ITransactionManager` interface and the `DefaultTransactionManager` behind it collapsed
into it. It stays public, not internal, because `TransactionCoordinator.Manager` exposes
it and foreign test assemblies (Indexing.Tests, Sql.Tests) read it. Two factories build
one: the public `TransactionManager.Create(lockManager, versionStore, sequenceAllocator?)`
returns a standalone manager over an in-memory log, and an internal overload that also
takes the log serves the coordinator's composition and this package's own tests. The
durable manager of a database is the one `TransactionCoordinator` composes over its
storage journal. Lifecycle ordering encodes the write-ahead rule: commit
appends the commit record and awaits durability *while the transaction is still in
the active table* — no snapshot can observe it as committed before its record is on
stable storage; only then does it leave the table and release its locks as a set. A
commit whose record cannot be written aborts, ending the transaction the way a
rollback does (state `Faulted`; see "Ending a transaction" below), and surfaces
`TransactionAbortedException`. A commit whose record was written but whose durable
flush failed is different, and is described next. `OldestActive` is
`min(active)`, or `lastAssigned + 1` when idle. It is not a pruning bound on its own: the
internal `PruneBound` also takes the minimum of every active snapshot or serializable
transaction's snapshot, under the lock the begin holds while it captures that snapshot
("Shared per-database composition", below). A manager rejects a
context begun on a different manager instance (identity check, not just type check).

### Beginning and ending under several clients

Every statement of an auto-commit client begins and ends a transaction, and a READ COMMITTED
statement begins and ends a pin, so the manager's one lock is what clients meet first.
It protects the tables below and the in-memory publication of a
[commit that carries pages](#a-commit-that-carries-pages).

- **One begin step.** A coordinated manager assigns the sequence, captures the snapshot, enters
  the context in the active table and counts it in the `current-transactions` gauge in one take
  of the lock. It makes no log call: only a first apply enrolls a writer in the journal.
- **One table of open transactions.** `TransactionCoordinator.GetOpenContexts` reads the
  manager's active table. A context carries a flag that says whether the coordinator still lists
  it as open. A transaction that left the active table while the coordinator completes its end
  (the version store takes its tombstones over) waits in a second, small table until then.
- **An ordinary read-only end takes one step.** It applied no statement and made no
  savepoint, so it has no ledger entry and no record in the coordinator's log. `TryEndReader`
  claims its end, sets the state, and takes it off the active table and the list of open
  transactions in one take of the lock, then releases its locks. The ordinary end takes over
  whenever one of these conditions fails, and it alone decides every refusal.

A transaction has effects once an apply was admitted or a savepoint was made. The context notes the
first one (`HadEffects`), and the version store is told of a commit only then. A caller that
registers versions with the version store outside an apply breaks the write-ahead rule and gets
neither pruning nor undo for them.

**The locks of a reader.** Most readers hold none, so their end asks the lock manager first
(`LockManager.MayOwn`), without the lock manager's lock. The lock manager counts its owners by
the low six bits of their sequences. A false yes is possible and costs one release that finds
nothing. A false no is not possible for a request that finished before the end began. A request
that runs at the same moment is covered by a pair of full fences. The request raises the count,
then its caller checks the transaction's state after the grant. The end sets the state, then
reads the count. One of the two sees the other: the end releases the grant, or the caller gives
it back ("Ending a transaction under a running statement", rule 3).

**Disposal.** A reader has ended when its end leaves the manager's lock, so disposal has
nothing to wait for: it finds the transaction active and aborts it, or does not find it. The
release of the reader's locks can follow the disposal. It touches the lock manager alone, never
the storage that closes next.

### A commit record that was written but not made durable

Both journal logs append a commit record, then wait for its confirmation. The gated log
removes the writer under the log monitor and releases that monitor before the wait.
`Storage.EnsureCommitDurableAsync` applies the selected policy. The standalone journal log
calls `StorageJournal.EnsureDurableAsync` directly. A single client forces inline. During
another force a client leaves its LSN with the journal and suspends. The next force covers
the whole waiting batch. A checkpoint starting between append and confirmation lists no such
writer. Its WRITE forces the commit before END can advance the durable redo point. The manager keeps
the writer active and holds its logical locks until the outcome.

A caller that synchronously waits on the transaction marks `TransactionContext.BlockingCaller`.
The owning context and its statement views share this bit. Statement admission then uses the
blocking interlock entry, and the same log append path selects blocking confirmation. This
lets a synchronous stream close or key-value bootstrap make progress even when every pool
worker is busy. No log monitor or statement permit crosses the confirmation wait. The
continuation may run on a different thread. Completed waits take the direct return path.
Suspended commits reuse pooled async state machines where only engine code awaits them. The
commit methods of this package are such methods: their task is awaited once, and a caller that
has to block converts it with `AsTask()` first. What an engine hands to the developer is an
ordinary task (root `DESIGN.md`, "A result can be blocked on").

After append there is no cancellation. An inline failure and a failed continuation both
produce `TransactionCommitUnconfirmedException`. The manager ends the transaction as
**committed**, removes it from the active table, releases its locks and reports the exception.
An append failure before the record was written still aborts the transaction.

A written commit record cannot be taken back. Recovery classifies a writer as committed
whenever its commit record is in the journal, and the gated log drops the writer from the
checkpoint's active list as soon as the record is appended, so a later checkpoint presumes
it committed. Until the #1226 integration review the manager treated the flush failure as an
abort and undid the writer. That was false whenever the record reached stable storage
anyway: after a crash the writer came back committed, and when the undo was deferred
("Ending a transaction", below) its versions stayed in the record space beside a commit
record, so even a clean close brought back a transaction its caller had been told was
aborted. The outcome is now the one a crash decides: committed if the record survives,
nothing at all if it does not. No later transaction can be durable without it, because its
own commit record follows this one in the journal and a flush covers everything before the
record it flushes.

**The failed flush takes the database offline (#1243).** On a WAL flush that fails,
PostgreSQL stops the server (`issue_xlog_fsync` raises `PANIC`,
`src/backend/access/transam/xlog.c:9877-9937`; `RecordTransactionCommit` flushes the commit
record inside a critical section, so any failure there is `PANIC` too,
`src/backend/access/transam/xact.c:1470-1583`), because a retried fsync can report success for
bytes the operating system already dropped. The storage does the equivalent without stopping
the process: the failing flush latches the journal and the storage offline
(`StorageOfflineException`, `CK06002`; `Database.Storage` DESIGN.md, "A failed durable flush
takes the storage offline"), and the unconfirmed commit carries that exception as its inner
exception (`StorageOfflineException.Find` locates it). From then on nothing is written to the
database's files — no append, no checkpoint, no undo, no write-back, not even at close — and
every engine refuses every operation on it, in process and over its wire server, with
`DatabaseOfflineException` and the engine's own code, until the database is reopened. The
reopen runs recovery over the journal as the media holds it, which keeps the commit if its
record's bytes survived and undoes it if they did not: the caller's "unconfirmed" is decided
exactly as a crash at that moment would decide it.

So no other transaction reads the writer's effects before the outcome is known: the database
refuses every statement once the flush failed, and the coordinator's close skips the undo of
the transactions still active (`DisposeAsync` treats a refused abort on an offline storage as
expected; the reopen's recovery aborts and scrubs them). Before #1243 the kernel kept running
after the failure, other transactions could read the writer's effects, and the next commit's
flush could succeed over records the failed one had lost. The area root carries the outcome as
`DatabaseTransactionCommitUnconfirmedException`, which every engine translates the kernel
exception to, and which is not retryable.

## Ending a transaction: a started rollback always completes (#1226)

**One cancellation rule for commit and rollback (#1246).** The caller's token is observed
only before the manager claims the end. A token canceled by then throws
`OperationCanceledException` without claiming the end, changing visibility, undoing writes,
releasing locks or writing a lifecycle record; the transaction remains usable. Once claimed,
the end ignores caller cancellation while it drains admitted applies and appends or flushes
the log. Commit still reports real append failures as `TransactionAbortedException`, or a
written record whose durability failed as `TransactionCommitUnconfirmedException`; cancellation
cannot turn a started commit into either failure or a `CommitRecordWriteFailed` event.
The ordinary end of a read-only context appends and flushes nothing (#1280).

Every model's explicit transaction uses the root end state machine. Automatic commit also
owns an uncancellable end once execution has completed: SQL and KeyValuePair pass no caller
token to the coordinator, matching Documents, Graph and Blob. SQL catalog DDL that self-committed
finishes mandatory cleanup without caller cancellation and delivers its committed result. Statement execution
and lock waits continue to observe their tokens before that automatic end.

This rule covers the in-process result. A wire connection that dies after commit may drop the
outcome frame: SQL and Key-Value server sessions stream results with the connection token.
The durable commit cannot guarantee delivery over a dead connection.

SQL and Key-Value execution-completion tests cancel inside the statement apply callback after
execution, before coordinator/log commit entry, and prove the session fix through success,
affected count and reopen persistence. Documents, Graph and Blob cancellation tests and the
explicit-transaction engine cases are regression guards; their late-flush cancellation was
already handled by the old session path.

PostgreSQL likewise holds interrupts through commit cleanup:
`src/backend/access/transam/xact.c:2382-2383` (`HOLD_INTERRUPTS`) through
`:2548` (`RESUME_INTERRUPTS`). The Cohesion boundary is the manager's end claim, shared
with rollback and disposal. Its lock order is manager `_sync` then context end latch;
both are released before apply draining or journal append/checkpoint gates are entered.

A rollback, once it starts, ends its transaction whatever fails or is canceled. The
start is a claim: `CommitAsync`, `RollbackAsync` and the abort that disposal forces
each claim the context's end first, so exactly one of them runs. A second attempt
while one runs fails with `TransactionAbortedException` ("already ending"), and a
commit can never race a rollback of the same writer. The same claim closes the
context to statement applies ("Ending a transaction under a running statement",
below): the context carries one end flag, so the end that wins the claim is also the
end every later apply is refused for. Both end methods observe the caller's token only
before the claim: a token canceled by then throws `OperationCanceledException` and
leaves the transaction active and untouched. After the claim no token reaches the
rollback, and it throws nothing:

1. **Drain.** The rollback waits for the statement apply already admitted for the
   context, if one is running. The wait observes no token and is bounded (nothing
   awaited inside the apply gate may actually wait), so it cannot stop a started
   rollback; a commit drains the same way before its commit record. A failed
   statement's bracket rollback inside the gate does wait for one thing: the readers of
   each B-tree the bracket changed, whose latch it holds while it restores the tree's
   pages (#1371, `Database.Storage` DESIGN). A reader holds that latch only while it
   materializes a range and waits for nothing the gate holds, so that wait is bounded too.
2. **Undo.** `VersionStore.PurgeWriterAsync(writer)` removes the writer's versions.
3. **State.** The state becomes `RolledBack`, or `Faulted` for an abort a failed commit
   or disposal forced.
4. **Abort record.** The transaction log's `AppendAbortAsync(writer)`. A failure is ignored.
5. **Release.** The writer leaves the active table, then its locks are released, which
   also fails any lock request of it still queued.

**The abort record is advisory.** Recovery classifies by commit records alone:
`TransactionRecovery.Analyze` puts every sequence it meets (in a begin, page image or
rollback record, or in a checkpoint's active list) into `Aborted` unless the journal
holds its commit record. A writer whose abort record
was lost therefore reads as aborted after a crash, exactly like one whose record was
written, and the open-time scrub of an already-undone writer changes nothing because
it is stamp-checked. PostgreSQL relies on the same presumption: `RecordTransactionAbort`
does not flush its abort record "since the default assumption after a crash would be
that we aborted, anyway" (`src/backend/access/transam/xact.c:1825-1827`), loss of an
abort record "is noncritical; the presumption would be that it aborted, anyway"
(`xact.c:1456-1458`), and marking the transaction aborted in clog is "not absolutely
necessary" because "in event of a crash we'd be assumed to have aborted anyway"
(`xact.c:1885-1890`; PostgreSQL commit `85f55534e80`). The coordinator's journal-bound
log drops the writer from the checkpoint's active list even when the append fails:
the manager appends the record only after the undo completed, so nothing of the
writer is left for recovery to scrub.

That presumption covers an abort record that never reached the log, not a write that
failed part way. PostgreSQL treats any failed WAL write as fatal (`ereport(PANIC,
"could not write to log file ...")`, `src/backend/access/transam/xlog.c:2529-2532`),
because bytes a failed write left behind would end recovery's read of the log before
every later record. This journal gives the same guarantee without stopping the
process. Since #1252 an append writes nothing: records wait in the journal's append buffer
until it drains. The abort record's append itself fails only when the journal is already
offline, or when it has to drain a full buffer and that write fails; otherwise the record is
lost, if at all, with the later drain that carries it (the next commit's, a checkpoint's),
after the rollback returned. Either way the failed write takes the storage offline, so nothing
is written behind the bytes it left (`Database.Storage` DESIGN.md, "The append buffer"). The
rollback still ends; the reopen's recovery reads the writer as aborted. The engines' rollback
tests lose the record that second way, failing the drain that carries it
(`FailJournalWritesContaining`). Ignoring a failed
abort record therefore never hides a later commit record from recovery. (Until #1252 a
failed append cut its partial frame back off and the storage stayed online.)

**The token stops at the start.** A rollback stopped half way would keep the locks of
a writer whose work it only partly undid, the zombie this rule removes. PostgreSQL
holds interrupts through the whole of `AbortTransaction` ("Prevent cancel/die
interrupt while cleaning up", `xact.c:2860`). Graph's transaction already followed the
rule (#1188); the SQL, KeyValuePair, Documents and Blob transactions now observe the
caller's token before the start and pass none to the coordinator.

**When the undo itself fails.** This is the one failure a rollback cannot absorb by
ignoring it. The writer's versions are still in the record space, and the snapshot has
no commit-log lookup ("Snapshot semantics", above), so the writer must keep reading
as in flight. The transaction still ends: the caller's rollback returns and the state
is `RolledBack`. But the writer stays in the active table, keeps its granted locks, and
gets no abort record, so checkpoints keep carrying it in their active list. Its queued
lock requests fail at once, exactly as the release at any other end fails them: the
transaction has ended, so a statement of it parked on a lock must not wait for a grant
it could only give back (the default lock manager's internal `AbandonPending` fails the
queue without releasing a grant). A request it makes after that point is refused at once
too, unless it re-requests a lock it already holds as strongly: queued, it would join the
wait-for graph, where a live transaction could be chosen as the deadlock victim of one that
has already ended, and granted, it would be held until the undo completes. Its end claim
keeps refusing its statement applies even though the active table still holds it. The manager owns
this deferred undo. The coordinator retries it — `RetryDeferredUndo` when the retry schedule
below says one is due, and every `RunVersionPurgePass` — and when the undo completes the manager
appends the abort record, removes the writer from the active table and releases its locks. Holding the locks until the undo completes follows
PostgreSQL, which holds regular locks "till we finish aborting" (`xact.c:2873`). Neo4j
releases them in a `finally` whether or not its rollback threw
(`community/kernel/.../KernelTransactionImplementation.java:1216-1229`, `1614-1623`;
commit `54a7dcf7c25`), but its rollback only discards in-memory transaction state and
leaves nothing on disk to undo; this kernel's undo is physical. Releasing them first
would let the next lock holder build on versions about to be undone, and the Graph,
Documents and Blob engines' latest-state checks, which build a snapshot from the open
contexts under the database writer lock, rely on no lock holder leaving effects
unresolved. A manager composed directly through `TransactionManager.Create` has no
version-purge pass, so its deferred undo is retried only at disposal, and the writer's
locks are held until then (the factory's remarks say so).

The cost of that rule is an availability one, and it is a deliberate departure from the
literal wording of #1226's first acceptance criterion ("always releases the context's
locks"): while an undo keeps failing, every writer that conflicts with the rolled-back
one waits. Graph and Documents take one database writer lock, so there that is every
writer. The alternative, releasing first, trades the wait for reading rolled-back writes as
committed, which no engine may do.

**The retry runs on its own backoff (#1226, owner decision of 2026-10-04).** Until then the
only retry was the version-purge pass, one `MaintenanceInterval` (60 seconds by default) after
the failure, so even a transient failure — one journal write refused, before #1252 — held every
conflicting writer for a minute. Now the manager schedules the retry itself (`DeferredUndoBackoff`): the
first is due `DeferredUndoRetryDelay` (100 ms) after the deferral, each retry that leaves a
writer deferred doubles the delay up to `DeferredUndoRetryLimit` (the engine's maintenance
interval), a new deferral starts the schedule over, and the schedule stops once nothing is
deferred. The coordinator invokes `OnUndoDeferred` when an undo is deferred, which wakes the
engine's version-purge worker; the worker sleeps no longer than `NextDeferredUndoRetry` and calls
`RetryDeferredUndo`, which does nothing until a retry is due. A transient failure therefore
releases the writer about 100 ms later: every engine's storage-operations test makes one undo
fail with an hour-long maintenance interval and has the next writer proceed within 1% of it (in
practice a few hundred milliseconds). The failure is a page write lock another storage bracket
holds while the rollback runs (the shared test object `PageWriteLockHolder`); until #1252 it was a
failed undo journal write, which now takes the storage offline instead, so a journal fault is no
longer one a retry can outlive. A failure that persists is retried at 0.1, 0.2,
0.4 … seconds, then once per maintenance interval, so it cannot spin. The purge workers record a
retry that fails again with anything other than a busy page or bracket as a worker fault and
keep running; before, the exception escaped the worker's pump loop and stopped the worker for
good, leaving every deferred writer stuck until the database closed. The purge workers report
such a failure for its database with no backoff of their own
(`DatabaseEngineWorker.ReportFailure(name, exception, TimeSpan.Zero)`, #1268 review), so this
schedule alone paces the retries, and one database's failing undo delays no other database's
retry. (For a while #1268 slept the whole worker a second after any failed pass, which floored
every database's retries at a second.) A busy page or bracket (`StorageTransactionException`,
which the page write lock above raises) is no failure: the workers retry it on the next pass and
report it only as unfinished work (`ReportUnfinished`), which keeps an earlier failure of the
database recorded but never records one, so an undo that a held page keeps failing is retried on
the schedule and never surfaces as a fault. The schedule reads a `TimeProvider` (the
coordinator's internal constructor), so `DeferredUndoBackoffTests` and the coordinator's tests
drive it without waiting.

**An offline storage ends every lock wait (#1268 review).** An offline database undoes nothing:
a transaction that was writing when its storage went offline keeps its locks until the reopen,
whose recovery aborts it, for the same reason a deferred undo keeps them (releasing them first
would let the next holder build on versions that were never undone). A request queued behind
such a transaction would wait for a release that never comes, and in every engine only the
reopen ended it (reproduced with an explicit transaction holding the lock in all five engines).
`TransactionCoordinator.AbandonLockWaits(cause)`, which each engine wires to its data storage's
`OnOffline` hook, fails every wait in progress and every later one with
`TransactionAbortedException` whose inner exception is the storage's offline error, which the
engines translate into their coded offline refusal. Every way a storage goes offline raises that
hook: a failed durable flush (#1243), a failed drain of the journal's append buffer (#1252,
`StorageOfflineCause.JournalFlush` like the fsync), a failed header slot write (#1268) and a
rolled-back page that cannot be restored; the coordinator's tests end the waits on both journal
failures. A request the lock table can grant
at once is still granted: the coordinator's lock view tries the grant first, so an uncontended request
costs nothing more, and only a request that has to wait links its token with the abandonment.
The waits are failed asynchronously (`CancellationTokenSource.CancelAsync`), because the hook
may run under the storage's locks. Neo4j's lock client ends the waits of a stopped client the
same way (`community/lock/src/main/java/org/neo4j/kernel/impl/locking/forseti/ForsetiClient.java:1081-1085`).

Any failure inside the undo is an undo failure like any other. The undo's
storage bracket fails to begin, to touch a page or to commit, rolls itself back, and
the writer is deferred. A storage bracket ends even when its own begin or rollback
record cannot be appended, and a page whose full page image cannot be appended is left
unlocked (`Database.Storage` DESIGN.md, "Failed appends"), so a failed undo leaves
nothing behind in the storage: checkpoints keep running while the writer waits, and
the retry can touch the same pages. A failure that is a journal write takes the storage
offline since #1252 ("The append buffer" there): the retry is then refused like every other
write, and the reopen's recovery scrubs the writer.

The piece holding a writer's begin record can be reused while its versions remain
in data pages. The checkpoint that retires it lists the writer in the record at the new
redo point. That record is durable before the header names it. If the checkpoint is
interrupted, recovery can still follow the previous slot and its journal to the writer.
`AnalyzeAndScrub` finds the writer in either case. The same holds
for any writer still in flight at a checkpoint, deferred or not.

**Only the manager releases a managed writer's locks.** The manager releases a
transaction's locks as a set at the moment the transaction leaves its active table,
which covers any grant the transaction received after it ended. The lock manager the
coordinator hands to engine code (`TransactionCoordinator.LockManager`) therefore
ignores `ReleaseAll` for a transaction the manager still tracks. Engine code calls it
when an operation of a transaction that ended while the operation waited receives its
grant late (the Graph and Documents writer-lock helpers, the graph store, and the
Blob and KeyValuePair lock acquisitions do; "Ending a transaction under a running statement",
rule 3). Before that rule, such a call released a deferred writer's database writer
lock before its undo ran, and the next writer's latest-state snapshot, built from the
open contexts, read the rolled-back versions as committed. For a transaction the
manager no longer tracks, the call releases as before. The two rules compose: the
manager sets the ended state before it removes the writer from the active table, and
removes it before it releases, so an engine's post-grant check always sees the end,
and its `ReleaseAll` either lands while the manager still tracks the writer (the
manager's release, which follows, covers the late grant) or after it (the call
releases the late grant itself). The view decides only who releases, not whether an
ended owner's queued requests fail: the manager fails them itself, through the lock
manager underneath, at its release or, for a deferred end, at the end. A `ReleaseAll` the
view absorbs neither releases a grant nor fails a request; the engines call it only after
their own request was granted, so they have nothing queued for it to fail.

**Closing with an undo that still fails.** Disposal aborts every transaction still
active, waits for every commit or rollback already running (so storage never closes
under one), retries every deferred undo once more, and rethrows an undo that still
fails after everything else is done. That writer's versions survive the close, and only
the next open's recovery can remove them, which it does only if the journal still
classifies the writer at that open. An idle storage closes with a checkpoint listing
no active writers. This would retire the very records that identify the failed undo.
Before rethrowing, the coordinator opens one storage bracket per such writer under
its own sequence (`Storage.BeginTransaction(long)`, which writes nothing). Storage
then takes its non-idle close path. It flushes the pages and journal and raises the
header floors while keeping the published redo point. The next open finds the writer
in that checkpoint or in a later begin record, without a commit record, and scrubs
it exactly as after a crash. Every engine closes its storage even if coordinator
disposal throws.

**Closing under a background writer.** A database can be closed while its engine runs, and the
engine's workers then still write to it: the index cleanup, the version purge, the table
reclamation. The manager knows nothing of them, because they open storage brackets and no
transactions. When the storage closed under such a bracket, its close failed with "Checkpoint
requires no active transactions" or "Dirty pages remain pinned". No committed row was lost and
the files were released, but the caller of the close got the error. So the last step of the
disposal, after every abort and undo, closes the interlock. Every writer enters it, so one place
covers all of them. Writers that wait and writers that come later get `ObjectDisposedException`,
which the workers settle as a closed database, and the disposal waits for the writer inside. That
is short: a pass holds the interlock for a few pages at a time. Mandatory cleanup that waits when
the disposal starts still runs. After the disposal it is refused too, so an undo that the purge
retries at that moment stays for the recovery of the next open. Stopping each worker's queue
instead would need one stop per queue and per engine, and the next worker would forget it. A new
coordinator on the same storage opens the interlock again, unless the storage is offline.
A disposal that its caller starts inside a write of its own does not wait for that write.

A pass confirms its commits after it has left the interlock, so the storage can close in between.
The close has then flushed them, and a disposed journal confirms what is already durable. Before,
the worker found a disposed journal and took the storage offline as if the flush had failed.

**The sequence allocator (why an external hook and not a seed).** An engine that
pairs manager transactions with storage brackets passes the storage's own
allocator (`Storage.ReserveTransactionSequence`) so both layers share **one
sequence namespace**. The per-database composition uses separately sequenced
physical statement brackets; only the logical transaction's own commit proves
its writer stamp committed. Internally sequenced storage brackets can never
collide with manager assignments. The
alternative — seeding the manager once at open and letting two counters run —
was rejected because any storage-side allocation after the seed (an auto-commit
record bracket) reintroduces collisions. The allocator is invoked *inside* the
manager's begin lock, atomically with active-table insertion, which is what
keeps snapshot capture race-free: another transaction's snapshot either sees
the new sequence in the active set or was taken before it existed. Sequences
the allocator hands to non-manager consumers never stamp row versions, so the
snapshot maximum (`lastSeen + 1`) remains a correct visibility bound even when
it trails the storage counter.

## The lock manager implementation

A lock table keyed by `LockResource` with the classic five-mode compatibility matrix
(S/U/X/IS/IX), every mode an owner was granted kept beside the others, same-owner
upgrades (an owner's own grants never block it), a FIFO queue per resource in which a
request waits behind the conflicting requests ahead of it (a holder's request goes ahead
of the requests that wait for it), FIFO wake-up whenever a grant or a queued request
leaves, and wait-for-graph deadlock
detection: a request that would close a cycle aborts *itself* with
`TransactionDeadlockException` — the
newest-waiter-as-victim policy, chosen because it needs no cost model and the victim
is retryable by construction. Waits are `TaskCompletionSource`-based and honor
cancellation. `ReleaseAll(owner)` ends the owner's participation in the table: it
releases the owner's grants and fails the owner's own queued requests with
`TransactionAbortedException`, because a grant arriving after the owner ended would hold
the resource for a transaction that can never release it (see "Ending a transaction
under a running statement"). The lock manager also has an internal
`AbandonPending(owner)`, the first half alone: it fails the owner's queued requests and
keeps its grants, for the end of a rollback whose undo is deferred ("Ending a
transaction"). Until `ReleaseAll` the owner stays abandoned: `AcquireAsync` refuses its new
requests with `TransactionAbortedException` and `TryAcquire` returns false, except for a
request the modes it already holds on the resource cover (every mode the request conflicts
with already conflicts with one of them), which changes nothing for anyone else. No public
member was added for it.

**Per-wait timeouts (#1231).** EnterLockTimeout(TimeSpan) is a public, flow-local disposable
scope: zero disables it, nested scopes restore the previous duration, and concurrent flows have
independent settings. It covers direct and nested unique-index requests in standalone and engine
modes, without a shipped visibility grant. Durations must be non-negative and at most int.MaxValue
milliseconds, matching PostgreSQL's bound (guc_parameters.dat:1617-1625). Only a contended wait
creates a timer source; each wait gets a new budget, as
PostgreSQL's ProcSleep does (src/backend/storage/lmgr/proc.c:1407-1425). A timeout removes the
queued request and throws TransactionLockTimeoutException (SQLSTATE 55P03). The caller owns
rollback and release of the owner's earlier grants. Caller cancellation and storage abandonment
keep their existing meanings. Separate caller, timer and abandonment registrations carry their
cause into queue removal under `_sync`; the first removal fixes both the exception and event
outcome, even if another deadline expires before the continuation resumes. This follows
PostgreSQL's earlier-deadline rule (src/backend/tcop/postgres.c:3590-3600).
The apply-gate refusal still runs before any wait: lock waits precede the coordinator's apply
gate and storage/index latches. Cancellation callbacks take only the lock table's _sync;
registrations/timers are disposed outside _sync. Grant/end and cancellation now arbitrate under
_sync: cancellation can complete only a request it removed, so it cannot replace a grant whose
notification has not yet run. LockTimeoutTests checks Timeout events, independent flows, scope
restoration, individual budgets and other end reasons. Per-manager internal hooks control timer
expiry and pause after grant dequeue but before notification; the arbitration test cancels both
tokens in that interval and counts that interleaving, requiring grant as its sole outcome.

**Unwritten statement marks (#1668).** LockManager.MarkStatement(owner) returns an opaque,
allocation-free LockStatementMark with value equality over manager identity, owner and grant
boundary. Each resource's first grant to an owner carries a monotonic
stamp beside its mode mask; a mark records the manager, owner and current stamp. Re-grants
and upgrades keep that first stamp. ReleaseSince(mark) removes only resources whose first
grant is newer, visits only that owner's resource list, and wakes the same FIFO queues as
ReleaseAll. It does not end the owner. Existing resources keep every mode, including a new
upgrade: no downgrade is attempted. Default/foreign marks are refused; callers serialize the
owner's lock requests, have no pending request when releasing, and use a mark only within
one transaction lifetime. An abandoned writer retains every grant for deferred undo.
MarkStatement reads the grant sequence atomically without taking the manager-wide lock. The
caller serializes the owner's requests, so all its earlier grants have completed and no later
one can race the mark; concurrent grants to other owners do not change that owner's boundary.
First grants advance the sequence with Interlocked.Increment, paired with Interlocked.Read.
The mark/re-grant allocation guard runs only in Release, with tiered compilation disabled, as in
every test project of the area. Its populated-table, uncontended loop still requires
exactly zero bytes over 1,000 operations after 100 warmups; runtime tier transitions cannot
define the production allocation contract. The Linux failure after #1689 reported 1,792 bytes;
Initial unpressured Windows runs did not reproduce it, including with tiering enabled. The optimized path adds no
entry, owner list, waiter or grant and allocates no product object. A forced 16-byte-array
allocation per mark fails the guard before restoration. This changes test execution, not
locking semantics. PostgreSQL likewise handles an already-held lock through its local grant
path (src/backend/storage/lmgr/lock.c:969-982); no reference code is copied.

**Exact counters also exclude background-GC accounting (found during #1288).** Tiering
control alone is insufficient: the Storage map's new zero-byte guard passed alone but
reported 7,288 bytes in the full Release suite. A standalone .NET 10.0.13 win-arm64
control measured only counter reads and `SpinWait`, yet background GC produced four
8,136-byte deltas in 256 intervals; the same executable with concurrent GC disabled
reported zero in every interval. Explicit allocation controls were 64 bytes in all
32 samples in both modes. Replacing `SpinWait` with the existing 1,000 mark/re-grant
loop produced seven nonzero intervals out of 2,048 with background GC, and none
without it. The zero-byte assertion and operation count therefore remain unchanged;
this test host disables concurrent GC and checks the actual `ConcurrentGC` runtime
configuration. A real-allocation positive control remains observable. Runner parallelism
is uncapped. `resources/Database/Directory.Build.props` gives every test host of the area
the same setting, because the engines' tests pin allocated bytes too.

This matches the upstream accounting defect [dotnet/runtime#134724](https://github.com/dotnet/runtime/issues/134724)
and its proposed [fix #134855](https://github.com/dotnet/runtime/pull/134855).
The consulted runtime source computes the counter after subtracting the unused context
(`src/coreclr/vm/comutilnative.cpp:859–868`); the normal collection path retires those
bytes (`src/coreclr/gc/allocation.cpp:1123–1130`), while background context clearing
zeroes its pointers (`:1149–1158`). No runtime code is copied or changed. The test-only
configuration gives a platform-independent measurement without an allowance, a minimum
of retries or suppressing product allocations. The runtime fix remains an upstream follow-up.

This operation performs no undo: it releases only after unwritten arbitration or a failed
statement bracket that has already been fully restored physically (#1231). Surviving writes
retain transaction-duration locking. SQL ON CONFLICT uses it to
release its whole unapplied arbitration before an AcquireAsync row wait, then keeps the
wait's row grant and takes a new mark before restarting. Each restart retains a superset of
the rows it waited for, whose previous holders have finished; re-granting its own row cannot
start another symmetric hand-off. Later back-offs keep earlier waited rows too. The wait remains an edge
in the detector, with existing cancellation and abandonment handling; no transaction-end
primitive is needed. Snapshot rejects a committed changed row; ReadCommitted re-arbitrates;
rollback undoes stamps before release. Arbitration has made no heap/index or ledger change,
opened no data apply bracket and projected no RETURNING row. Only defaults/identity allocations
may already have side effects; replay deliberately evaluates them again. The final apply
retains ordinary transaction-duration locks. Pre-statement grants/upgrades survive, and
reversed multi-row key acquisition can still deadlock. Multi-row upserts retaining waited rows
in opposite orders can also deadlock row-against-row; the detector chooses a retryable victim,
the residual exposure of avoiding livelock (PostgreSQL execIndexing.c:85-95). PostgreSQL's reference waits and
rechecks in src/backend/executor/execIndexing.c:882-901 and restarts after row changes in
nodeModifyTable.c:1146-1172,2850-2874. No new public interface or visibility grant is needed.

**An owner keeps every mode it was granted (#1390 review).** The table keeps a mask of the
modes each owner holds on a resource, and a request conflicts with an owner when any of its
modes does; PostgreSQL keeps the same mask per holder (`holdMask`,
`src/backend/storage/lmgr/lock.c:1702-1709`). Until the #1390 review it kept only the
strongest mode by a fixed order (IS, S, IX, U, X), which the five modes do not have.
Intent-exclusive then update kept update, which allows shared, and lost intent-exclusive's
conflict with it: a shared request queued before the update still waited, since nothing woke
it, but the detector, which reads its edges from the table, found none, and a cycle through it
went unseen (the #1390 review's scratch test saw no deadlock within 3 s on `a60f850c`, where
`19b1a495`, whose edges were recorded at the request, aborted the requester in 74 ms; the
committed test times out at 5 s on `a60f850c`). Intent-exclusive then shared kept
intent-exclusive, and another owner's intent-exclusive, which shared conflicts with, was
granted beside it, on both commits. The shipped engines never combined those modes on one
resource (objects take IS, IX or X; entries S or X), but `LockManager` is public with all five.
`LockManagerTests` holds both cases.

**The wait-for graph is read from the table (#1390).** Until #1390 the detector kept a graph
of its own: a request that queued recorded edges to the owners holding the resource at that
moment, and the edges stayed until the owner's wait ended. But the holders a waiter waits for
change while it waits. A release wakes the request queued ahead of it and grants that request
the resource; a compatible request was granted past it (a grant depended on the modes held,
never on the queue, until the #1390 review); the holder it first waited for leaves. The recorded edges then named
transactions that had left and missed the ones that came, so two transactions could wait for
each other with neither edge in the graph, and both waited until something canceled one of
them. A granted or canceled request also dropped every edge of its owner, those of the owner's
other queued requests with them. The #1370 review's SQL stress runs saw two to five waits per
run pass 10 s. The committed probe of that workload (`SqlLockWaitTests` in `Database.Sql`,
Release, 60-second runs) was run twice on `19b1a495` with a diagnostic that reported each wait
still queued after 1 s: the holders the table showed, whether the recorded graph had an edge to
each, what each holder was queued for in turn, and whether the table held a cycle through the
waiter. Each run saw 40 waits pass 10 s and none end between 1 and 10 s, and all 80 are
accounted for. Twenty were the members of ten two-transaction cycles; the other 60 were queued,
directly or through a chain, behind a member. In every cycle one member's recorded edge named a
transaction that had released the resource, which another transaction now held, so the graph
had one edge of the cycle and the detector never saw it. Each cycle lasted until the probe
canceled a wait at 12 s. Nine were the referential cycle the Sql engine's lock order allows (its
DESIGN.md, "Referential enforcement locks parent rows"): a cascading `DELETE` holds a parent row
and waits for a child row, while a child writer holds the child row and waits, in its
foreign-key check, for the shared lock on the parent row. In one of them an `UPDATE` of the
child had queued for the parent row while another transaction held it; that transaction's
release granted the row to the cascade, queued ahead of the update, and the update's only edge
still named the transaction that had left. The tenth was two child-table writers in explicit
transactions, each holding the row the other's next statement needed. In seven of the nine
referential cycles the child writer's edge was the stale one, in two the cascade's. Every
transaction a long wait reported was itself in a statement
waiting for a lock of this table, never committing, between statements or idle, and every queued
request had a conflicting holder: no long wait came from a lock held across another kind of
wait, and none from a lost wake-up. With the fix, five 60-second runs of the same probe saw no
wait reach 1 s (72,674 to 81,287 commits, 24,948 to 28,165 lock waits and 1,256 to 1,447
deadlock victims a run), nor did a 300-second run of the fixed lock manager under the base's Sql
engine (298,671 commits, 5,294 deadlock victims).

Now the lock manager keeps only each owner's queued requests, and the search reads the edges from
the table as it stands. The requester waits for every owner that holds, in a conflicting mode,
a resource one of its queued requests is for, and for the owner of every conflicting request
queued ahead of it ("Grants respect the queue" below). The search follows every queued
request of each owner. A cycle first tries queue repair (#1420); an unavoidable held-lock
cycle still chooses the requester as victim. PostgreSQL likewise reads its current lock table
(`src/backend/storage/lmgr/proc.c:1880–1891`), distinguishes hard holder edges from soft queue
edges (`deadlock.c:561–583,624–768`), and tries queue reorderings before aborting.

**Soft-cycle repair (#1420).** Under `_sync`, construct a dependency graph containing every
conflicting held-lock edge of every queued request. A cycle in those hard edges cannot be
repaired by queue movement: return without changing any live queue. Otherwise retain existing
conflicting FIFO edges greedily, adding one only when it cannot close a cycle in this graph.
Stable topological owner ranks then give consistent orders to all affected resource queues,
including owners waiting on multiple resources. An omitted edge already has the reverse path,
so the resulting order reverses the dependency that could not coexist with retained edges.
Every final hard or queue edge follows the same acyclic rank order. Queues without a detected
cycle retain their ordinary FIFO/holder placement rules.

This follows PostgreSQL's queue-reordering behaviour (`src/backend/storage/lmgr/deadlock.c:310–370,860–996`)
without copying its backtracking search. The polynomial graph construction preserves a maximal
consistent set of FIFO edges, rather than searching for a minimum number of moved waiters.
No new grant is permitted against an incompatible holder. Queue moves keep the original waiter,
completion, cancellation and timeout registrations; notification remains outside `_sync`.
A queue's private order version restarts a wake scan if grant-time repair reordered it.
A hard-cycle failure leaves all queue orders intact. Temporary graph storage is allocated only
after a detected cycle; no hot-path process-wide atomic or public API is added.

`LockQueueReorderTests` checks repair across the five modes, multiple queued requests per owner,
hard-cycle refusal without partial movement, and cancellation after dequeue/before notification.
The prior #1390 test that required a soft-cycle victim now requires repaired completion while
retaining actual held-lock blockers. Hard-deadlock tests remain. Neo4j verifies actual held-lock
cycles before selecting a victim (`community/lock/src/main/java/org/neo4j/kernel/impl/locking/forseti/ForsetiClient.java:829–860`);
RavenDB instead queues writes on a merger thread (`src/Raven.Server/Documents/TransactionMerger/AbstractTransactionOperationsMerger.cs:101–134`).
Those ownership models were consulted; neither is copied into this shared lock manager.

A grant can add edges as well, from each request queued on the resource whose mode conflicts
with the one granted and with nothing the grantee held before, to the grantee. A queued request
granted by a wake-up adds none: a conflicting request behind it already waited for its owner, and
none ahead of it conflicts. A holder's new request granted at its place, ahead of the first
request that waits for it, can add one only from a request behind that place that conflicts
with neither the grantee's held modes nor that first request. Worked through the matrix for a
request blocked by another holder, no such request exists: whatever mode blocks it would
conflict with the grantee's modes or the mode granted. One blocked only by requests ahead of it
leads back to a holder the same way, or to a request that waits for the grantee, so it already
waits for the grantee. A scratch model check that drove a standalone lock manager through 80,000
random requests, releases, cancellations and `TryAcquire` calls over all five modes, two queued
requests per owner allowed, against an oracle of the queue (200 seeds of 400 steps), checked it:
of 7,331 grants of a holder's request ahead of a waiter, none gave an edge to a request that did
not already wait for the grantee, and none of 3,866 deadlock victims was chosen by a grant. It
also saw no grant at once the oracle refused or the reverse, no request left queued that could
be granted, no cycle left standing, no victim off a cycle and no two owners holding conflicting
modes. The
grant-time search the queue-jumping rule needed stays as a check: an owner may wait for two
resources at once (the public `AcquireAsync` allows it), so a grant to an owner with a queued
request that adds an edge searches from that request, and a request it finds on a cycle would
fail as the victim with `TransactionDeadlockException`, its `LockWaitStop` outcome `Deadlock`.
The search at the request sees every cycle the queue makes: every edge a request adds when it
queues starts or ends at its owner (its own blockers, and the requests behind its place that it
now blocks), and taking a request off a queue only removes edges.

**Every wait a lock holder makes is a lock of this table, or bounded.** The detector sees the
lock table only, so a transaction that holds locks must never wait, unbounded, for anything
else. The kernel's other waits keep to that:

- **The apply gate** of the coordinator (one statement applies at a time) is held while a
  statement applies its writes, and every writer, undo and prune of the database waits for it.
  A statement acquires every lock its apply needs before it takes the gate, and the locks its
  index maintenance requests inside the gate are re-grants that complete at once: a holder's
  request goes ahead of the queued requests that wait for it ("Grants respect the queue" below),
  and every request a re-grant conflicts with waits for it, so a queue cannot make a re-grant
  wait. The rule was
  documented and unchecked; the coordinator's lock manager now enforces it. A request that
  would wait while its flow holds the gate fails at once with `InvalidOperationException`, and
  the statement's bracket rolls back, instead of stalling every writer of the database behind a
  wait the detector cannot see. This is PostgreSQL's rule for buffer content locks, which have
  no deadlock detection (`src/backend/storage/lmgr/README:20-29`): `heap_delete` unlocks the
  buffer before it waits for the tuple lock (`src/backend/access/heap/heapam.c:2920-2923`).
- **The B-tree latch** (`StoragePageLatch`, `Database.Storage`) is never held across a lock
  request. `BTreeIndex` takes a unique key's lock before it enters the latch. A reader holds the
  latch only while it materializes a range, and a rollback that restores a tree's pages waits
  only for those readers.
- **Page write locks** never wait: a page another storage transaction has write-locked fails
  the write (`StorageTransactionException`).
- **The database writer lock** of the Graph and Documents engines is `LockResource.Database()`
  in this table, so its waits are in the graph. So are the locks that Blob takes on names.
- An end's drain of its own statement apply, the journal flush of a commit and a rollback's wait
  for the apply gate are bounded, because nothing they wait for waits for a lock.

**Grants respect the queue (#1390 review).** A request is granted when no other owner holds a
mode it conflicts with and no request of another owner queued ahead of its place conflicts with
it; otherwise it waits at that place. The place is the end of the queue, except for a request
of an owner that already holds the resource: it goes ahead of the first queued request that
waits for the owner (one whose mode conflicts with a mode the owner holds), which cannot be
granted before the owner ends anyway. A re-grant is therefore granted at once, since every
request it conflicts with waits for the owner. The queue is woken in order whenever a grant
leaves it or a queued request leaves without one (canceled, failed as a deadlock victim, or its
owner ended). That is PostgreSQL's lock manager: `LockAcquireExtended` queues a request that
conflicts with a queued one (`src/backend/storage/lmgr/lock.c:1136-1143`), `JoinWaitQueue`
places a holder's request ahead of the first waiter that waits for it and grants it there when
nothing ahead conflicts (`proc.c:1264-1314`), and `ProcLockWakeup` wakes the queue in order
after a release or a waiter's removal (`proc.c:1828-1863`). A holder that could pass the whole
queue would let owner after owner join in a mode a waiting request allows (intent-shared beside
a waiting intent-exclusive) and then upgrade past it (`LockManagerTests`, "A holder's request
queues behind a queued request that does not wait for it").

Until the review a grant depended on the modes held only, so a stream of compatible grants kept
a conflicting request waiting for as long as the stream lasted. The probe concentrated on one
parent row with one cascading deleter and fourteen child writers, every transaction explicit
and pausing up to 5 ms after each statement (`COHESION_DATABASE_LOCK_WAIT_PROBE_SHAPE=1,1,14,1`,
the review's starvation workload), showed it: on `a60f850c` two 60-second Release runs saw
twelve and twenty waits of 1 s or more, every one the deleter's exclusive request on the parent
row while the writers' shared grants passed it, the longest 11.3 s and 6.3 s; the deleter
committed one delete in the two. The review's own probe of that shape saw seven consecutive
waits of the deleter canceled at 12 s. With the queue no wait reached 1 s. The rule also lets a
DDL statement's exclusive table lock through a stream of writers' intent locks, which could keep
it waiting the same way. The #1163 guard refuses 1,000 later intent requests behind queued DDL;
SQL's concurrent DDL stress keeps all three writers running through catch-up and counts commits
during each exclusive table wait: only the already-admitted writers may finish.

**The queue does not make a hot row's cascade succeed, and it costs a hot row throughput.** The
same probe, run for 60 s in Release without tiered compilation, twice on `a60f850c` and twice
with the queue, alternating, on one machine (shape: parents, deleters, child writers, and
whether every transaction is explicit; each cell gives the two runs):

| Shape | Commits | Deadlock victims | Parent deletes committed | Waits of 1 s or more (longest) |
| --- | --- | --- | --- | --- |
| 6,3,5 (the default) | 74,630, 81,824 → 82,201, 80,961 | 1,360, 1,508 → 2,090, 1,962 | 10,805, 11,758 → 12,372, 12,269 | none → none |
| 1,2,8 | 133,714, 145,117 → 59,087, 58,763 | 1,918, 2,047 → 8,735, 9,344 | 458, 602 → 932, 587 | none → none |
| 1,1,14 | 148,034, 219,201 → 76,530, 78,566 | 586, 881 → 5,790, 6,033 | 6, 7 → 3, 0 | 14 (3.5 s), none → none |
| 1,1,14,1 | 25,650, 35,990 → 20,771, 23,089 | 139, 218 → 2,256, 2,526 | 1, 0 → 10, 0 | 12 (11.3 s), 20 (6.3 s) → none |

The #1390 review's four scratch workloads (unique and plain secondary indexes with two-level
cascades and checkpoints; the one-hot-row starvation shape; several rows per transaction with
index range updates; KeyValuePair writers on six hot keys), 90 s each with the queue, saw no
wait reach 1 s (the longest 523 ms) and no error but the conflicts each workload provokes; the
coordinator's refusal of a wait inside a statement apply never fired.

Before #1420, with one hot parent row the cascade starved on `a60f850c` by waiting, and starved with the queue
as the deadlock victim, with no long wait. The cascade's queued exclusive request now holds back
the child writers' shared requests on the parent row, and the writers queued behind it hold
child rows from their earlier statements. When the cascade is granted the parent row and asks
for those child rows, each request closes a cycle, and the cascade, the requester, is the
victim; the writers queued behind it waited for a statement that then rolled back. The Sql
engine's lock order makes the cycle (its DESIGN.md, "Referential enforcement locks parent
rows"), and the victim rule decides who loses it: PostgreSQL's victim is the waiter whose
`deadlock_timeout` fires first after the cycle forms (`CheckDeadLock`, `proc.c:1915-1932`), which
here would often be the child writer that queued first. PostgreSQL also takes a different rule
for this very lock: a foreign-key check's `FOR KEY SHARE` row lock does not sleep while no key
update or delete has reached the row, so it passes a deleter that is still waiting
(`src/backend/access/heap/heapam.c:4914-4950`), as this table's grants did before. The queue is
kept because it bounds every wait (the #1390 gate) and is the rule of PostgreSQL's,
SQL Server's and InnoDB's lock managers; letting a parent row's shared requests pass a queued
exclusive one again, a victim rule that spares the cascade, or a cascade lock order without the
cycle required an owner decision. D2 chooses the unwritten cascade release/wait/retain/restart
protocol, using #1668 statement marks, while preserving queue fairness outside soft-cycle repair.
The 2026-10-24 owner decision bounds this protocol per cascade statement: the first two
refusals release new attempt grants; from the third refusal onward the statement retains
its closure grants and queues normally on each refused resource. Completed wait grants
remain retained throughout. This prevents repeated release/rebuild from admitting hot child
inserters indefinitely; it does not suppress genuine held-lock deadlocks or change victims.
The shapes above remain the before/after measurement workloads.

**The first requests of a queue look for their grant before they sleep.** Documents, Graph and
Blob let one writer into a database at a time: every write takes `LockResource.Database()`
exclusively. A request that slept needs a thread and 10 to 50 µs to run again, about as long as
one write in memory, and the lock stays unused meanwhile. Two clients together wrote less than
half of what one wrote. So the first two requests of a queue watch the end of their own wait on
the caller's thread (`LookForGrant`). The first one does so for up to 150 µs. The second one
waits for two writes and looks up to 300 µs: with 150 µs three clients kept the gain only in some
runs. A look of more than 150 µs in the first place would outlast some durable commits, where it
takes about 40 % more processor time for each write. With one request looking, three clients fell
back to the old rate: the second request slept, became the first one with the next grant, and
nobody was awake for the grant after that. A request's place in the queue, the search for cycles,
the timer and the registrations of the cancellation, the timeout and the offline storage are all
set before it looks. Nothing changes in the order of the grants or in what ends a wait.

A look costs processor time, so it is bounded. At most two requests of a lock manager look at a
time, and no more than half of the cores: below four cores one request looks, and with one core
none does. The bound counts for one database, not for the machine. A look that finds its grant
adds one to a credit of at most eight, and a look in vain takes one. Without credit one request
of sixteen looks, then, after each further look in vain, one of 32 and one of 64. The first one
that finds its grant gives the whole credit back, because one point would not do: a client that
sleeps makes the wait of the next one longer than a look, so three clients that all slept stayed
that way, and one run wrote twice as much as the next. Behind a durable commit or a long
transaction a wait is longer than a look, so the requests of such a database soon sleep at once,
as before, and look again when the waits get short. With four or more clients that write all the
time nobody looks: a request arrives behind the first two, and a request that already sleeps does
not start to look when it moves up. Such a queue works as before. HotSpot's monitors spin in the
same way before they block, for a time that grows and shrinks with their success. A request that
looks can be granted while its caller still waits for the task, so `AcquireAsync` may return a
completed task for a request that waited. `LockWaitLookTests` lets a look last an hour, so a test
knows which requests look.

**A wait still queued at the threshold is reported (#1390).** `SlowLockWait` is written as a wait
ends, so a wait that never ended was never reported. A request that queues while a listener takes
the source's warnings arms a one-shot timer for the slow-lock-wait threshold. If the request is
still queued then, it writes `LockWaitBlocked` once (event 19, "Diagnostics" below), naming the
transactions it waits for (holders, and the owners of the requests queued ahead of it that it
waits behind) and what each of those has queued in turn. That report is PostgreSQL's
`log_lock_waits` "still waiting for" message (`proc.c:1688-1704`). With no listener the request
arms nothing. The description is built under the lock table's lock and ETW drops an event
larger than 64 KB, so it is bounded (#1390 review): at most 16 blockers of the waiting request,
4 queued requests of each, and 4 blockers of each of those, the rest counted (`... (+N more)`,
`and N more requests`).

**A lock takes little memory.** A transaction keeps a lock for every key it writes until it ends, so
a million inserted rows are a million entries. Nearly every entry has one holder and never a queue.
So an entry stores one holder in place. Its list of further holders and its queue exist from the
moment somebody needs them. The table is a set of entries that finds an entry by its resource, so
it stores the resource once. When an owner ends and leaves a table of more than 1,024 places with
seven of eight free, the table gives them back. What an owner holds is a list of entries, 8 bytes
for each.

| One transaction, one session | Bytes for each | Time for each |
| --- | --- | --- |
| Exclusive lock on one of 1,000,000 keys | 116, of which the entry is 80 | 400 ns to take, 95 ns to release |
| Row inserted into an SQL table with a primary key | 141, with one lock | |
| Row updated by SQL | 281, with two locks | |
| Pair written by Key-Value | 272, with two locks | |

The lock manager never escalates. SQL Server replaces the row locks of a statement by one lock on
the table once they reach 5,000, and other writers of the table then wait, also those on other rows.
Here every written key keeps its own lock, so the number of rows a transaction writes never changes
who waits. PostgreSQL has no such limit either, because it notes a row's lock in the row. The one
place that takes a single lock after a number of them is Graph's `MERGE`, for its patterns.

**Release visits only the owner's resources (#1363 review).** Beside the table, the lock manager
lists the entries each owner holds, in the order of their first grants. `ReleaseAll` walks that
list and the owner's queued requests instead of the whole table, and `AbandonPending` walks the
queued requests. Waking waiters only there loses nothing: a request waits only for the grants and
the queued requests of its own resource, and the two lists name every grant and queued request of
the owner, so no waiter elsewhere becomes grantable when an owner leaves. An end that enumerated
the table would pay for every other transaction's locks. In a table of 200,000 places, an
auto-commit KeyValuePair `GET` took 158 µs that way and 2.1 µs with the owner's list, and a Sql
primary-key seek 321 µs and 16 µs (in-memory engine, Release, four alternating process pairs pinned
to the same cores). `ReleaseSince` and the rollback to a savepoint take their entries off the end of
the list. PostgreSQL's `LockReleaseAll` likewise walks the backend's own lock table and proc-lock
lists, never the shared table (`src/backend/storage/lmgr/lock.c:2338`, `:2377`, `:2511-2540`).

The #1250 timing guard releases ten owned locks beside 1,000 versus 100,000 foreign locks.
It alternates sizes in one non-parallel process, compares the minima of five rounds, and allows
an eightfold ratio; a whole-table scan grows with the hundredfold increase in foreign entries.

**One sealed type, with an engine mode (#1258).** `LockManager` is a sealed class with an
internal constructor and `new LockManager()`; the `ILockManager` interface and the internal
`DefaultLockManager` it fronted are gone, so every manager has `AbandonPending` (before, a
lock manager of another type passed to `TransactionManager.Create` left a deferred writer's
queued requests queued). The coordinator used to hand engine code a private decorator over the
manager's lock manager; a sealed type cannot be decorated, so the decorator became an internal
mode of the one instance, installed once by the coordinator
(`EnterEngineMode(manager.IsTracked)`):

- the public `ReleaseAll` releases nothing for a transaction the transaction manager still
  tracks, which is what keeps a rolled-back writer whose undo is deferred holding its locks
  (#1226); the manager releases through the internal `ReleaseAllUnfiltered` when the
  transaction leaves its active table;
- a request that has to wait also ends when the storage goes offline (`Abandon`, called by
  `TransactionCoordinator.AbandonLockWaits`, #1268), failing with `TransactionAbortedException`
  whose inner exception is the storage's offline error; a request granted at once costs what
  it did.

A lock manager from `Create` has no mode installed and behaves exactly as before. The #1226
lock-retention and #1268 abandon tests gate the change.

## The WAL binding

Storage owns the physical journal (`Database.Storage`); the transaction log is the *logical* seam: begin/commit/abort records with the write-ahead rule (commit acknowledges only after durability). Group commit is an implementation freedom, not a contract change. This split lets the transaction manager be tested against an in-memory log (`TransactionLog.CreateInMemory()`) while the real one rides the storage journal (`TransactionLog.CreateJournalBound(StorageJournal)`: commit appends and calls `EnsureDurableAsync`, so concurrent commits share flushes). `TransactionRecovery.Analyze(journal)` is the restart-side counterpart: a sequence committed iff its commit record is durable; everything else is aborted and must be purged from version stores.

**The log is internal (#1257).** `TransactionLog` is an `internal abstract` class in `Internal/`, and its two factories are internal statics on it: every variant (the in-memory log, the journal-bound log, the coordinator's gated journal log) lives in this assembly, and the only other derivations are this package's own fault-injecting test doubles, which reach it through the assembly's `InternalsVisibleTo` grant. The public `ITransactionLog` interface and the `public static class TransactionLog` factory are gone; only tests ever called the factories.

## Error model

`TransactionDeadlockException` and `TransactionCommitUnconfirmedException` are sealed leaves
(#1264). `TransactionAbortedException` remains the shared base for retryable abort variants.

A hard deadlock refuses the lock request; it does not roll back the victim transaction.
Under SQL statement atomicity, earlier explicit-transaction work and locks stay active
until the caller rolls the victim back, allowing surviving waiters to progress. SQL
translates the refusal to structured CS04065, mapped to SQLSTATE 40P01.

`TransactionAbortedException : Exception` for engine-initiated aborts (an independent exception root — this package is a child root and must not depend on the area contracts; a model engine that surfaces an abort through the area's session contract wraps it in a `DatabaseException` at the model boundary, the same rule the engines apply to `StorageException`); `TransactionDeadlockException : TransactionAbortedException` for deadlock victims (retryable by construction). `TransactionCommitUnconfirmedException : Exception`, a second independent root, for a commit whose record was written but not made durable: the transaction is committed, so it is deliberately not an abort and not retryable ("A commit record that was written but not made durable", above); engines wrap it in the area's `DatabaseTransactionCommitUnconfirmedException`. Caller-initiated rollback is not an error: once started it throws nothing (#1226); before the start it throws only for a canceled token or a context it cannot end, and `ObjectDisposedException` once the manager's disposal began.

The version store throws the storage library's errors unchanged when a version page cannot be read: `PurgeWriterAsync` (a failed undo, which requeues the writer), `PruneAsync` and so `RunVersionPurgePass` (each after reclaiming everything else it can), and `GetVisibleVersionAsync`. A version reclaimed beneath its ledger entry is not one of them (#1342; "Shared per-database composition (#918)", below).

## The engine binding (first adopter: the SQL engine)

The area's recorded *isolation split-brain* — a complete MVCC manager no engine
used — closed with the SQL engine's session binding (area DESIGN.md §3.8;
work items under #862). The integration kept this package exactly as shaped:

- The **model engine session** binds the root's `DatabaseTransaction` to a
  `TransactionContext` from a per-database `TransactionManager` — the binding
  lives above both vocabularies (the SQL and KeyValuePair session/transaction adapters),
  per this document's "child root" section; nothing here learned about the area
  contracts. Kernel aborts cross the model boundary wrapped in the root's
  `DatabaseTransactionAbortedException`.
- The root's isolation-level seam plumbs this package's `IsolationLevel` enum
  end-to-end: the manager's per-level semantics (`ReadCommitted` per-access
  refresh, `Snapshot` fixed at begin) are engine behavior now. `Serializable`
  is rejected by the SQL engine until serialization-conflict detection exists —
  the contract forbids running weaker than requested.
- The engine's transaction log is journal-bound to its storage's WAL; the
  sequence allocator (above) unifies the sequence namespace, and per-statement
  storage brackets are the physical WAL brackets beneath the manager (their
  commit records ride the same journal; the manager's commit record owns
  durability through journal ordering). `BTreeIndexManagerOptions.TransactionSource` (in
  `Database.Indexing`, a delegate since #1258) is the pairing seam the engine adapts from the shared coordinator —
  resolving a context's current statement bracket. Recovery drives the
  version store's aborted-writer purge from `TransactionRecovery.Analyze` at
  every database open. The journal summary includes checkpoint-listed writers, so
  classification survives reuse of earlier pieces while transactions remain in flight.
- The shared `RecordSpaceVersionStore` derives from `VersionStore` over the engine's
  record access adapter (the in-memory store remains for tests and
  embedded working state): row versions live in data pages as stamped records,
  and the store is the *ledger* of each writer's effects, which is what makes
  `PurgeWriterAsync` a physical logical-undo and `PruneAsync` a physical
  space reclamation. `LockManager` arbitrates row-grain write conflicts
  (exclusive locks on row identity, intent locks at table grain for DDL — the
  B+Tree uniqueness precedent generalized), and deadlock victims cross the
  model boundary as the root's `DatabaseTransactionDeadlockException`.
- The engine's version-purge worker drives the reclamation duties on its own
  timer (#910): it retries the undo of rolled-back writers whose inline undo
  failed, releasing each writer once its undo completes (#1226, "Ending a
  transaction" above), and prunes below the safe snapshot bound — the minimum
  snapshot floor across active transactions, not `OldestActive` alone, which
  can trail a live snapshot's view (see the Sql DESIGN.md for the recorded
  bound decision). With that, all four §3.8 steps are implemented.

## Shared per-database composition (#918)

`TransactionCoordinator(storage, journal, records)` owns one manager, lock manager,
record-space version store, gated transaction log, and statement apply gate
per database. Pass the journal belonging to that same storage. The caller owns
the storage/journal lifetime and disposes the coordinator before closing them,
and closes them even when the coordinator's disposal throws ("Closing with an
undo that still fails", above).
SQL and KeyValuePair use this composition directly; there is no engine-specific
copy of its ledger, recovery, prune-bound, or journal-gate mechanics.

The seam follows the executable differences between the original implementations:

- `TransactionRecordSpace` supplies read/update/delete and physical location
  packing/unpacking. The recovery walk is defined on
  `RecordSpaceVersionStore.ScrubRecovered`. SQL retains its object-id/column tuple and row APIs. KeyValuePair
  retains its key/value tuple and entry APIs. Their current location encoding is
  `(pageId << 16) | (ushort)slotIndex`, but the ledger treats it as an opaque identity.
- `RecordVersionIndex` supplies stamp-checked erase and clear-deleter operations
  over encoded key bytes. Indexing supplies `BTreeRecordVersionIndex` for record locations
  and `BTreeEntryUndo` for row numbers. `DocumentCatalog` and `GraphStore` have their own
  adapters. Indexing references Transactions, so a reverse reference would form a cycle. The ledger
  copies keys at registration, keeps index undo in the same physical bracket as record
  undo, and retries the same entries on failure.
- The engine adapts `TryGetStorageTransaction` to the existing Indexing pairing
  seam, retaining its `DatabaseException` when no statement bracket exists.
  Transactions never references the area root or its exceptions.

`RecordSpaceVersionStore` records the physical owner when the statement reports
a creation or tombstone under the write gate. While the writer holds the allocation
stable, `StoragePageManager.GetPageOwner` pins the pool frame directly. The resident
read allocates no handle and takes no free-space-map lock. An evicted page follows
the normal checked reload path. A page-backed `AppendVersionAsync` rejects an
`objectId` different from the page owner before registering undo.
Undo, recovery and pruning carry
that owner with each retained location. The owner-aware `Storage.TryReadRecord`
rejects a missing slot or a freed, repurposed or differently owned page before
copying a record. Even at a matching owner, logical rollback deletes a creation
or clears a tombstone only when its current stamp matches the recorded writer.
A failed physical statement discards its suffix.
Only committed tombstones enter `PrunableVersions`. Rollback never searches that queue
(#1363 review). Pruning requires `deleter < safeBound` and rechecks the owner and current
deleter before deleting the record. Index undo stays in recorded order.

### Old row rounds (#1543)

The queue holds chunks of 512 locations in commit order. Each chunk remembers its oldest
deleter. The bound can exclude the whole chunk without a visit to each location. There is no
copy of the backlog. The tombstones of an earlier process are not in the queue. "The search for
old deletions" below says who adds them.

`RunVersionPurgePass` starts a round with the current queue length. Each of those locations
gets one turn. Late arrivals and entries put back wait for the next round. The first visit
and each `ContinueVersionPurge` visit process at most 65,536 candidates below the bound.
`HasVersionPurgeWork` tells the worker whether another visit is due. The worker returns
after 25 ms while a round remains open. A failed continuation owes a full pass after
`FailureBackoff`. It counts toward the same offline window. A busy page is retried
without an offline strike.

One hold of the apply gate removes at most 64 versions per storage bracket. An uncontended
hold ends after one bracket. A writer can build a backlog while purge waits for the gate.
After a wait, purge can start more brackets for up to the time it waited, capped at 100 ms.
Each bracket commits without waiting for durability. After releasing the gate the store
confirms pending commits at 16 MiB. A checkpoint pause ends the visit and preserves the round.
A direct `PruneAsync` runs the round without the worker's visit limit.

A version page the store cannot read stays pending (#1342). The error can be a
`StorageCorruptionException`, `StorageIOException` or the device's `IOException`. A failed
undo requeues the writer and keeps its versions hidden. Pruning puts back just the unreadable
record, commits the other removals and throws the first read failure once at round end.
A failed write or commit puts the entire bracket at the back and ends the visit. The
next pass reaches the records behind it first. The full pass also tries independent pruning
before rethrowing a queued undo failure. One unreadable page therefore costs one tombstone or
one writer, not the whole record space's reclamation. The failure still reaches the purge
worker, which reports it and retries with backoff.
PostgreSQL's `VACUUM` errors out of the relation instead: its heap pass reads each
block through the buffer manager (`src/backend/access/heap/vacuumlazy.c:1401`),
which raises `ERRCODE_DATA_CORRUPTED` for an invalid page
(`src/backend/storage/buffer/bufmgr.c:8889`, `:8913-8919`). The per-candidate split
is affordable here because a prune candidate is one record, not a page to rewrite.
Before #1342 the store read
every `StorageException` as "the slot is gone": an undo that met an unreadable
page forgot the aborted writer with its version still on the page, and once the
page read again every snapshot read the rolled-back write as committed
(`TransactionCoordinatorRollbackTests`, the malformed-page case); a prune
dropped the candidate and left the dead version on its page for good. The
ledger's reads go through the storage the store brackets, not through
`TransactionRecordSpace.Read`: classifying a location needs the page header and
the free-space map, which the record-space seam does not expose, and every
record space reads the same slotted record the storage returns.

### The search for old deletions

A row that was deleted before the database was opened still takes space, and only its page says so.
An open reads all pages for that only when recovery has a writer to undo: one that was unfinished,
that rolled back after the last checkpoint, or that the checkpoint's writer list names. The records
of such a writer can be in any page, and no statement may run before they are gone. That scan
(`ScrubRecovered`) queues the old tombstones too.

Every other open reads no record. This covers a clean close, and a crash that found only committed
writers. `AnalyzeAndScrub` notes the length of the file and the recovered floor (`StartSearch`), and
the version purge searches the pages later, while statements run:

- `HasVersionSearchWork` tells the worker that pages are left. The worker begins with its first full
  pass, one maintenance interval after the open. A visit reads at most 256 pages and starts a round
  of removals when it found something. The next visit follows after 25 ms. A process that ends
  before the search does begins again at the first page.
- `RunVersionPurgePass` ends the search before it removes anything, so its count covers every old
  version. An undo that fails in the same pass does not stop it. The workers call the pass with
  `finishSearch: false`.
- A hold of the apply gate ends after 16 pages, or with the page during which 1 ms has passed. A
  page that is not in memory is read inside the hold. A client that waits for the gate gets it after
  at most six more holds, and after the first one that takes longer than 200 µs ("The gate" below).
  A visit of the worker stops while new writers are paused for a checkpoint.
- A page is read under the rules of a removal. At that moment it must be allocated and be a data
  page, and its owner is read with it. The search takes only tombstones below the recovered floor.
  The deleters above it belong to this process, and their tombstones are in the ledger or the queue.
  A page that was freed and used again holds nothing below the floor. Pages behind the noted end
  came after the open.

**Damage.** A damaged data page does not stop an open that has no writer to undo. A read of its rows
fails with `CK06003`. All other rows stay readable, and new rows go to other pages. The search skips
such a page and throws the error of the first one. Storage event 16 names every page whose checksum
fails. The error waits for the next purge when this one is canceled or has a failure of its own. An
open that has to undo a writer reads every page, so it refuses a damaged one: the page could hold
versions of that writer.

An I/O error or a page cache in which every frame is pinned may pass. The first three such failures
of a search each end their visit, which throws the error, and the next visit reads the same page
again. After that the search skips these pages as well, so a broken sector cannot stop it. The space
of a skipped page comes back when a later process searches it.

### Ending a transaction under a running statement

A transaction can end on another thread while one of its statements still runs: a session
closing, a caller's rollback racing its own statement, or a host rolling back a wire
session's transaction while a wire command waits. Until the #1225 review the kernel let the
statement go on: `ApplyStatementAsync` opened brackets for any context, and the rollback's
`PurgeWriterAsync` took the writer's ledger before it waited for the apply gate. A bracket
that applied after the undo, or while the undo waited for the gate, stayed stamped with the
rolled-back sequence and in no undone ledger. Every snapshot reads a sequence that is
neither active nor in progress as committed, so readers saw the rolled-back writes; and once
a checkpoint retired the abort record, recovery classified those stamps as committed and
seeded their tombstones for pruning, so the purge reclaimed the content of records that were
never deleted (a Documents or Blob delete running under a rollback lost committed data
durably).

The kernel now closes a context to statements when its end begins, with three rules:

1. **Admission under the gate.** `ApplyStatementAsync` admits a bracket only after it holds
   the apply gate, and only for a context the manager still holds active whose end has not
   begun (by sequence, so statement wrappers sharing the sequence are covered). Otherwise it
   throws `TransactionAbortedException` and applies nothing.
2. **The end drains the context first.** `CommitAsync`, `RollbackAsync` and the abort a
   failed commit or disposal forces claim the context's end (the #1226 claim, "Ending a
   transaction", above), which closes its apply admission, then wait for the one apply
   already admitted to exit, before the commit record, the undo or the abort record. The
   wait is bounded: nothing awaited inside the gate may actually wait. The undo therefore
   reads a ledger no bracket can still add to, and the commit record follows every bracket
   stamped with the sequence. The `committed` step of an apply is part of it: a model changes
   there what it keeps in memory beside the storage, and the undo finds that change. A
   rolled-back writer whose undo is deferred stays in the
   active table, but its claim keeps refusing its applies.
3. **The end fails the owner's queued lock requests.** The manager sets the ended state, then
   calls `ReleaseAll`, which fails the owner's pending requests as well as releasing its grants,
   so a statement parked on a lock fails at once. A rollback whose undo is deferred fails the
   pending requests the same way but keeps the grants until the undo completes. A request
   queued just after that point is granted later; the engines check the context after every
   grant they wait for and give back a grant made to an ended transaction (Graph and
   Documents for the database writer lock, Blob and KeyValuePair for their own locks), through the
   coordinator's lock-manager view, which leaves the release to the manager while the manager
   still tracks the transaction. Setting the state before the release is what makes that check
   sufficient: a grant made after the release always observes the end.

Neo4j terminates a transaction the same way: termination stops the transaction's lock client
(`community/kernel/src/main/java/org/neo4j/kernel/impl/api/KernelTransactionImplementation.java:949-958`),
which marks itself stopped, waits for the lock operations in flight to finish and then releases
all its locks (`community/lock/src/main/java/org/neo4j/kernel/impl/locking/forseti/ForsetiClient.java:578-593`);
a request waiting in the lock loop checks the stopped flag and throws (`ForsetiClient.java:230`,
`1081-1085`), and every later operation of the transaction is refused by `assertOpen`
(`KernelTransactionImplementation.java:1168-1174`). Citations are to Neo4j `54a7dcf7c25`.

A statement that fails keeps its own error. Its bracket rolls back before the failure
propagates, and when only the bracket's rollback record cannot be appended (the bracket still
ends, `Database.Storage` DESIGN.md, "Failed appends"), that advisory record's failure is
dropped rather than thrown in place of the statement's. The engines name the statement's
failure as the cause of an aborted transaction (`CD04101`, `CB04001`, `CG04007`), so a
journal error must not take its place. A bracket whose pages cannot be restored ends too and
takes the storage offline (`Database.Storage` DESIGN.md, "A page that cannot be restored takes the
storage offline"); the statement still reports its own error, and the next operation is refused.

Operation-level atomicity stays the engines' job: the kernel guarantees that no bracket lands
after an end begins, not that a multi-bracket operation commits whole. Documents and Blob
refuse a commit while an operation or stream is open, and KeyValuePair refuses one while a
command runs.

### A commit that carries pages

`TransactionCoordinator.CommitAsync(context, write, publish, cancellationToken)` commits an
engine image, such as catalog definitions, together with the rows of a transaction. The engine
keeps the proposed image private, obtains all its model grants before commit and protects
conflicting changes until publication. Readers use the published image and then take a fresh
snapshot. A snapshot already taken keeps its view. The engine must account for a publication
between those reads, for example by checking the image version again.

**Order and locks.** The checkpoint writer list answers which stamps recovery may need to
scrub. The manager's active table answers which stamps a snapshot must hide. A successful
commit leaves the two at different times.

1. The manager claims the end under its lock and the context end latch, in that order.
   Cancellation counts only before the claim. Both locks are free while the end drains
   admitted applies. A failed compensation leaves the transaction open for rollback or
   retry of the undo, unless disposal has taken responsibility for closing the database.
   In that case the commit aborts the transaction. Disposal waits for a claimed end,
   including its waits for admission and confirmation.
2. The end takes the apply permit as `PageCommit`, with the transaction sequence as owner.
   It bypasses an admission pause. It holds no lifecycle monitor while waiting, so the
   current holder can take that monitor for a deferred checkpoint BEGIN. Storage opens
   the bracket with `BeginTransaction(sequence)`. The short synchronous `write` changes
   pages through that bracket. It never waits for a model grant or ends the bracket.
   The first admitted statement enrolls the writer even if it stamps no rows. A commit
   with no such statement needs no begin record or checkpoint writer entry.
3. Under the permit, the lifecycle monitor precedes storage's bracket and journal locks.
   A durable policy requires a journal that can flush durably. `Commit(false)` appends
   the changes and **one** commit record under the transaction sequence, releases the page
   locks and returns freed pages to the allocator. The log removes the writer and samples
   `LastLsn` under the monitor. That LSN covers the record even if another append raises
   it. Only then can releasing the permit hand off BEGIN. Listing a writer whose commit
   lies before the new redo point would make recovery scrub its committed rows.
4. With both gates and all page latches released, the caller confirms the journal prefix
   through that LSN. `BlockingCaller` selects blocking entry and confirmation. Other callers
   use the asynchronous paths. The same flush can serve ordinary and page commits.
   `Grouped` uses the worker and bounded self-help. `None` drains to the handle, including
   for memory storage, and makes no power-loss guarantee. The transaction remains active
   with its logical locks throughout.
5. Under the manager lock, the manager withdraws the cached active writer list **before**
   calling `publish`. A capture that sees the new image during publication must take that
   lock. Later captures can share a fresh copy that excludes the committed writer.
   The engine may take its image monitor below the manager lock. It must release that
   monitor before taking a snapshot elsewhere and must never call back into the manager,
   wait for the permit or acquire a grant from `publish`. The manager removes the writer
   from the active table in the same critical section. After leaving it, the manager sets
   the state to committed and releases the logical locks. The coordinator retains committed
   tombstones, reports the outcome and unlists the transaction.

**Failure and recovery.** A begin or checkpoint entry identifies a row writer even before
the page bracket opens. Physical replay follows the page's LSN chain. An earlier statement's
separately committed delta on the same page supplies the base for the next change, or a
checkpoint starts a fresh chain with a full image. Replay restores unconditional pre-images
even for a stolen page. Without the shared commit record it skips the bracket's deltas and
committed images, so a new allocation is reclaimed and a pending free has no effect.
The logical scrub removes the statement's creations and clears its tombstones by stamp.

A failure of `write` or any step before append rolls back the active bracket under the permit.
It restores the pages before row undo, which may need the very stamps it restores. The
bracket's rollback record uses the transaction number. Before that record, after it and
during row undo the decision is identical. Without a commit the writer is unproven. A
checkpoint in that interval still lists it. A crash can leave any number of committed undo
batches. Scrub skips their completed work and repeats the rest, even after a second crash.
Only completed undo allows the advisory logical rollback and removal from the writer list.
The transaction ends faulted with `TransactionAbortedException`, without publication.
Failed undo retains the writer and its grants for deferred cleanup.

Once appended, a surviving record proves both the page changes and the row stamps. Loss of
the journal tail through that record loses both. A reused page gets a new full image whose
force also covers the preceding free. A checkpoint already in WRITE can publish its earlier
BEGIN because the commit follows it. A later BEGIN omits the writer and WRITE forces the
commit before END can retire it. Durable confirmation therefore protects both changes even
if power fails before or during publication.

A failure after append, including a failed flush, leaves the transaction committed in memory.
Storage goes offline, publication still runs and the caller receives
`TransactionCommitUnconfirmedException`. If publication itself throws, the coordinator
fences the storage with `ProvisioningFailure` before releasing the snapshot lock. The
caller gets `TransactionCommitUnconfirmedException` with the storage error as its cause.
The end still removes the writer and releases its grants. Reopening reconstructs the engine
image from the recovered pages.

### Record stamp prefix: the 16-byte contract

Every record supplied by the adapter starts with this prefix. `RecordVersionStamp`
owns its encoding and the two engines' codecs delegate their stamp operations to it.

| Offset | Size | Encoding | Meaning |
|---|---|---|---|
| 0 | 8 bytes | unsigned 64-bit, little-endian | Writer `TransactionSequence.Value` |
| 8 | 8 bytes | unsigned 64-bit, little-endian | Deleter `TransactionSequence.Value` |
| 16 | remaining bytes | engine-defined | Payload, left untouched by stamp helpers |

Writer zero denotes bootstrap/migrated data visible to every snapshot; deleter
zero means no deletion. A nonzero deleter is a tombstone, not physical removal.
Visibility is exactly `snapshot.IsVisible(writer) && (deleter == None ||
!snapshot.IsVisible(deleter))`. Setting or clearing a deleter produces a copy of
the same length and changes only bytes 8–15, so stamp changes cannot relocate a
record. A present record shorter than the 16-byte stamp prefix is corruption (#1372),
not an absent version: visibility, logical undo, pruning and recovery scrub report
StorageCorruptionException with page and slot. Failed undo/prune work remains tracked for retry
after repair. Exactly 16 bytes is a valid empty payload. Payload interpretation remains engine
policy; existing format fences refuse earlier formats without a legacy reader or upgrade.
B+Tree entries retain their own physical layout and existing stamp implementation.

### Recovery and checkpoint interlock

**Raw bracket admission (#1283, EN-C1).** TransactionCheckpointInterlock is one sealed concrete
coordination primitive per storage, shared by the coordinator and synchronous catalog or
reclamation scopes. SQL uses an attributed `SqlCatalog` bracket for `ReserveIndexTreeOwnerAsync`,
publication and intent removal. The interlock's weak-key registry does not retain closed
storages. Binding a coordinator gives the interlock the method that captures its writers
and starts a checkpoint. Undo and pruning service deferred requests too.
Synchronous nested scopes share their entering thread's acquisition. The outermost disposal
runs a deferred BEGIN after its brackets and page latches ended. Canceled acquisition
owns nothing, and a scope cannot checkpoint its own gate. Disposal is inert when its entering
thread does not hold admission at disposal.

Each coordinator sets `TransactionCoordinator.GuardIndependentWrites` at construction.
It defaults to false. SQL sets it to true. KeyValuePair index reclamation and the
Documents and Graph posting builds also open raw scopes with their own brackets on
coordinated storage. They use `Enter` and leave the flag false, so recursive gate
waits are refused only inside an apply (including partial undo) or on the raw
holder's own thread. Blob has no raw scope.

A flow already working on a storage never waits for its gate or acquires it again.
A participating helper uses `Enter`. Inside statement apply or partial undo this
returns an inert lease on any thread. On the raw holder's own thread it returns a
nested lease. Any other entry from a flow with an active marker throws
`StorageTransactionException`. A separate writer uses `EnterIndependent`, which
always marks its flow and refuses both kinds of nesting. A writer that can change
cached state calls `ThrowIfWriteNested` before taking its monitor.

With the flag set, the interlock carries a revocable ownership marker in the
execution context. Apply, undo, version and index pruning and independent raw scopes
retain their marker through any BEGIN handed to the releasing holder. The
apply flag remains set during its handoff. A raw release clears the thread identity
before BEGIN, so the marker alone prevents reentry. A direct checkpoint and
a worker each install their own marker for the work they run. Logical commit and abort mark the
writer append under the lifecycle monitor. Recovery marks analysis and scrub, and the completion
checkpoint, under exclusive open. A checkpoint without a coordinator installs no marker.

An asynchronous holder installs the marker after awaiting admission in the method
that runs the work. Work that captures the execution context inherits the restriction
until the operation exits, including on failure or cancellation. Exit revokes the
marker permanently. Logical end leaves the slot for the awaiting manager frame to
drop. A holder starting independent work it will not await suppresses context flow
with `ExecutionContext.SuppressFlow()`, as `DatabaseWorkerLanes` does when starting
a lane.

The value-type lease records its entering thread. While that thread holds admission, cross-thread
disposal emits event 22, asserts in Debug and throws; a refused disposal leaves admission unchanged.
Inert coordinated leases and disposals whose entering thread does not hold admission at disposal
return before the thread-affinity check. Otherwise, disposal on another thread is refused,
including an ended nested copy within that outer acquisition. A stale copy from an earlier
outer acquisition returns before the thread check after re-entry. The live coordinator binds after construction initializes every callback
dependency; it binds once; a second live bind throws, and disposal unbinds only its own registration.
A short state monitor makes the final pending-work check atomic with gate release, closing the
failed-wait handoff race. It is never held across model or storage work. A BEGIN at
a bracket exit publishes Checkpoint as its holder, so it cannot misattribute later deferrals to
the ended bracket.

Model grants precede the data gate. KeyValuePair catalog writers take the writer permit,
then the data gate, then storage and page latches. After releasing the gate and awaiting
durability they take the catalog monitor to publish. Readers take only that monitor. SQL's
[catalog publication protocol](../../Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#catalog-publication)
lets a statement holding the data gate read the catalog image during gate contention,
checkpoint handoff or commit confirmation. SQL catalog writes release the gate before confirmation and publication.
SQL reclamation takes its run monitor, the data interlock, the accounting monitor, then storage
and page latches. It releases the data interlock before catalog retirement.
A [commit carrying pages](#a-commit-that-carries-pages) takes the data gate before the
lifecycle monitor. Confirmation holds neither. Publication then takes the manager lock
before the engine image monitor. No code holding that monitor may wait for the manager.
On publication failure the callback unwinds first. The manager lock stays held while
`TakeOffline` takes the journal medium lock and then the append lock to fence the image.
No raw body waits for a model grant inside the gate. The uncontended synchronous and
asynchronous internal gate paths allocate zero bytes in the minimum of three warmed
rounds, as does the SemaphoreSlim
control. Ordinary `Enter` allocates no bytes after warming the nesting-identity set.
Lease identities make repeated disposal of copies on the entering thread idempotent.
`EnterIndependent` also allocates a marker and changes the execution context on
entry and exit.

**BEGIN under the gate.** Every release checks the size trigger with
`Storage.IsCheckpointDue(TimeSpan.MaxValue)`. It can start the checkpoint even
if the worker has had no turn. A worker calls `TryCheckpoint(TimeSpan.Zero, …)`.
If the gate is busy, it retries once under the state monitor and leaves a pending
request for the holder. This orders the request with release. Either the worker
gets the permit or a holder sees the request before giving it up.

BEGIN holds the apply gate, the log's lifecycle monitor and Storage's transaction
lock, in that order. A physical bracket outside the gate leaves the request pending.
Foreground retries wait for another worker request or for `Storage.HasActiveTransactions`
to clear after the holder's own brackets end. No bracket can cross a successful
BEGIN. The coordinator sorts the current writer sequences under the lifecycle
monitor. Storage samples the sequence floor, appends a checkpoint with that list
and sets the redo LSN and dirty generation under the journal's append gate.
Time and size now count from BEGIN. There is no I/O or page enumeration under
either transaction gate. A statement that still owns model locks pays only for
this handoff.

**WRITE and END on the lane.** Releasing the gate publishes a single-use
completion under the state monitor and wakes the worker. A queued completion is
due even after BEGIN resets the time and size triggers. A worker can collect it
while the next statement owns the gate. If the worker started BEGIN itself, it
claims the completion on release. Only one caller can claim it. A storage that no
worker serves completes at its next `TryCheckpoint` or `Checkpoint` call, or when it
closes. The state monitor,
apply gate and lifecycle monitor are all free during WRITE and END. Each engine's
`DatabaseWorkerLanes` dispatches per database, so slow I/O on one database leaves
the other databases eligible for service.

WRITE forces the checkpoint record and covers pages dirty before BEGIN. END
publishes the header only after those data writes are durable. A failed WRITE
leaves the published redo point and the journal it needs intact. A new attempt
takes a fresh writer list. A size crossing during WRITE wakes the worker again
on completion, since a pass may have consumed the signal while the lane was busy.
A deferred BEGIN failure cannot change the releasing statement's outcome. Its
original exception is held for the next worker attempt, and foreground retries
are suppressed until collection. Worker failures and offline decisions settle
per database in `DatabaseCheckpointWorker.Settle`.

An explicit `Checkpoint` drains an earlier completion or waits outside the gate
for its owner, then starts its own checkpoint and returns after END. A closing
coordinator cancels the work at a portion boundary and joins the owner, or
collects a queued completion with cancellation already requested. This covers
shutdown after the worker has stopped. An idle storage then makes its final
checkpoint. The offline fence also cancels the work and wakes parked writers.

Event 21 CheckpointBlocked accompanies every event-15 CheckpointDeferred with the actual holder
class and optional owner. A release can give the permit to a waiter before that waiter runs; that
attribution is published on admission rather than inventing an unknown physical bracket. Storage
event 19 independently lists every raw physical bracket that prevents BEGIN. The next worker
attempt receives the original failure if a deferred checkpoint fails.


### Bounded journal admission (#1283, EN-C2)

The ordinary trigger compares `JournalBytesSinceCheckpoint` with
`CheckpointJournalSize`. BEGIN resets it immediately. Admission and the hard
limit use `JournalBytesRetained`, the frame bytes after the checkpoint named by
the newest durable header. Those bytes can only retire at END. Counting from
BEGIN here would let a stalled or failed WRITE admit another full interval.
The durable checkpoint record itself is excluded because even successful
checkpoints would otherwise immediately pause small positive limits again.

At ceil(JournalSizeLimit / 2), observation requests a checkpoint and pauses
new physical write scopes, even with the ordinary size trigger disabled.
`IsAdmissionPaused` is a volatile read. `ObserveAdmissionPause` performs the
observation and request. The engine arms the interlock after provisioning,
before publication. Both worker checks treat a live pause as due. A resumed
waiter checks the threshold again in case the journal advanced during WRITE.

A pending, non-failing checkpoint may pause indefinitely without going offline. An operational
failure inside the window leaves admission paused and health Degraded (CK06006); checkpoint
success resumes admission. Persistent checkpoint and write-back failures count while paused
and take the database offline at the existing time window (100 s by default, at least three
failed passes), whatever the journal size. The second failed checkpoint with a journal past J
can take it offline sooner. Blob refuses its failing database while that worker failure is held.
The offline fence wakes every parked writer with the original error, including physical
gate waiters queued just before the pause; reopening runs recovery.
The policy follows owner decisions 25, 41 and 42, unchanged by T3-27. Neo4j's scheduler clears
failures after success and panics after persistent failure (community/kernel/src/main/java/org/
neo4j/wal/checkpoint/CheckPointScheduler.java:62-79).

A SQL write waits through a checkpoint pause and resumes at the bracket that
could not enter. The statement deadline ends that wait with CK04014 (57014).
Caller cancellation, shutdown and an offline fence can also end it. LockTimeout
bounds individual lock waits only. A self-committing statement first calls
`WaitForAdmissionAsync` on the database's storage before taking locks. This checks
the journal threshold without acquiring the gate. A pause can open again before
entry, so each bracket still checks admission.

Model grants precede the physical gate. The log monitor, storage transaction
and header locks, then page and pool latches follow it. A SQL waiter may retain
model grants, a snapshot pin, the DDL definition lease and a script's apply lease.
Checkpoint work needs none of these. A waiter holds no permit of the gate,
catalog writer or image monitor, `TruncateSnapshotGate`, reclamation run lock,
index directory lock, open storage bracket or page latch.

SQL takes `_writer` before catalog admission. A guarded acquisition interrupted
by a pause raises `TransactionAdmissionCanceledException` before the bracket
starts. The writer releases `_writer` and any publication marker and snapshot
gate before waiting. It checks the request again under `_writer` on retry.
A named admission wait reports event 25 once. A caller retrying after a refusal
passes no name because the refusal already reported that wait. Statement
applies, including index builds and row copies, wait at gate entry directly.
A KeyValuePair catalog writer holds its writer permit and waits at gate entry
outside the catalog monitor, so catalog reads continue during a pause.

Reclamation and version pruning yield on refused admission so the maintenance
lane can retry deferred undo. Page commits, whole and partial undo
and the three mandatory joint-intent cleanup discards drain through a pause.
Nested scopes reuse outer admission. Checkpoint work bypasses the pause.
No holder waits for model grants.

Every admission back-out releases under _state, ordered with TryCheckpoint's second look, and
signals pending work. The state monitor never spans storage/model work or event callbacks.
Explicit checkpoint success clears foreground retry suppression while retaining an uncollected
deferred failure's identity. Unconfigure clears failure, busy/request/suppression state and the
standalone limit. CloseAdmission is private; the interlock composes the completed model's
offline hook when the positive limit is armed. Shutdown disables pausing before server/worker
joins and mandatory database cleanup; accepted cleanup can finish before storage disposal.
The coordinator's disposal then closes the admission ("Closing under a background writer").

Healthy admission adds volatile reads without allocation. Running and completed episodes both
contribute to journal-admission-pause-milliseconds. Events are listener-gated and emitted outside
_state; process-unique episodeId pairs pause, failure-transition and resume even if callbacks
arrive out of order. Counters are maintained without listeners.

| Id | Event | Payload |
| --- | --- | --- |
| 23 | AdmissionPaused | database, reason (CheckpointPending/CheckpointFailure/BracketOpen), bracketClass, owner, journalBytes, journalSizeLimit, episodeId |
| 24 | AdmissionResumed | database, reason (CheckpointCompleted/Closing/Unconfigured/Disabled), durationMilliseconds, episodeId |
| 25 | AdmissionWait | database, bracketClass, owner |
| 26 | AdmissionPauseFailed | database, reason (CheckpointFailure), episodeId |

The four-writer load tests use a 64 KiB trigger and J = 256 KiB. That gives a
worker only 64 KiB of headroom between a size request and the pause, less
whatever the triggering statement wrote beyond the threshold. Writers can
consume this while the worker wakes or writes. The tests require every pause
to resume and the observed peak to stay at or below J. A test-only negative
control turns admission pausing off. It must report zero pauses and average
at most J bytes per worker completion, including the last partial interval.
Its peak is recorded, but a descheduled worker then puts no bound on a single
interval. Each of three blocked episodes records the writers' waits and total
pause time. Once all four park, no new records may appear. With pausing
disabled the current journal must cross J again in each episode because
the lifetime peak could describe an earlier one.
Graph and Documents serialize writers through a retained database grant; their probes
cancel only after each recorded wait, finish cleanup and hold that writer outside the engine
until recovery so
all four can reach admission. Other models retain their paused kernel waiters.
Durations remain diagnostics. The non-parallel admission race runs for at least a second and
until at least 1,000 pause/resume/back-out cycles complete, with a 45-second ceiling.
One admitted huge bracket, mandatory undo and already-enrolled lifecycle records can overshoot J;
there is no mid-bracket refusal. An untimed pending checkpoint wait has no new deadline option.
The provisioning queue remains serial across databases. Its true bound is the current job and
mandatory cleanup, including object-lock, forced-checkpoint and device waits, so it has no finite
deadline. A startup script retains its apply lease during the checkpoint wait.
The worker visits the registered database while the script runs.

The merged raw-site audit covers every BeginTransaction call under Database src and shared:
SQL catalog (including `ReserveIndexTreeOwnerAsync`), key/value catalog, reclamation, statement
apply, page commit, undo and prune enter the matching storage interlock.
RecordSpaceVersionStore recovery, SQL and key/value constructor index scrubs,
DocumentCatalog.RecoverIndexesAsync and GraphStore.RecoverIndexesAsync run before sessions
and remain ungated. KeepDeferredWritersInFlight adopts failed undo writers at
disposal to retain the journal records that still list them. Storage's protected
InsertRecord/DeleteRecord/ UpdateRecord one-shot wrappers and standalone BTreeIndex pruning retain
caller-owned exclusion; engine pruning invokes the latter under the data gate. No Blob
normal-operation raw site exists. Graph graph-type kinds 6-8 reuse GraphCatalog
SaveAsync/DeleteAsync and their coordinated statement applies, as do the existing Graph and Blob
catalog writes; Documents catalog mutations use its coordinator too. SQ-K4 adds no raw bracket or
catalog-write bypass (#1787, #1806). The recovery sequence preserves the journal until all its
consumers finish.

1. Open storage with its automatic open-time checkpoint deferred, allowing
   physical WAL recovery without discarding logical transaction classification.
2. Attach the engine's persisted indexes.
3. `AnalyzeAndScrub` classifies the verified journal summary, including the
   writers at the published redo point. With an unproven
   writer it reads every page, removes the records that writer created, clears its tombstones
   and seeds surviving committed tombstones for pruning. Without one it reads no page ("The
   search for old deletions"). It then reserves a storage sequence as the recovered floor,
   above every pre-restart stamp.
4. The engine scrubs its attached indexes with that same plan in a durable
   storage bracket.
5. `CompleteRecovery` checkpoints after both purges, before sessions can begin.
   Advancing the redo point earlier would retire the lifecycle records needed to classify index
   entries. SQL skips `CompleteRecovery` on a clean open because the checkpoint already
   describes an idle database.
   SQL and KeyValuePair keep checkpoint requests from interrupting recovery. A
   declared create resuming bootstrap defers the checkpoint until its final catalog
   commit, then forces a coordinated checkpoint to record completion.

**Classification from the verification pass (#1669).** `TransactionRecovery.Analyze`
asks the journal for its immutable `StorageJournalSummary`. A format 7 header
selects a logical byte position and LSN. If it names a checkpoint, the verified
first frame must be that checkpoint. A missing or mismatched redo point refuses
open before recovery can modify the files. The scan follows linked pieces in
logical order, ending at the first invalid frame. The first checkpoint supplies
the initial writer set. Later checkpoint records are unpublished BEGINs. They
cannot reset or add to that set. This preserves the evidence for a transaction
that started before, and committed after, an interrupted checkpoint.

The summary includes the positive sequences from that initial list and later
non-checkpoint headers, their maximum and the committed identities. Transactions
subtracts commits from writers seen. Storage owns framing, checksums and physical
replay. The scrub policy stays here.

Each engine supplies its deferred journal after index attachment. Documents and Graph also call
`Analyze` for the retirement checks of their format check, before recovery writes a page. Each open
supplies its own verified extent. The format check and coordinator can share the same snapshot
until recovery verifies the journal again for its writes. No page payload
crosses the assembly boundary for classification. After an append, checkpoint or
unrelated read, Storage scans the current journal with its borrowed reader, including
buffered appends after draining and only the surviving medium if offline.

**The scrub writes on top of redo-only physical recovery (storage format 7).** Step 1's
physical recovery replays each page from its full page image and the committed deltas after it,
overwriting every stolen write of a bracket that never committed, and writes each rebuilt page
with the LSN of the last record it applied (`Database.Storage` DESIGN.md, "Recovery replay
rules"). The redo point stays where open set it until step 5,
normally at the journal's checkpoint: the scrub's brackets in steps 3 and 4 touch pages above it,
journal no new page image, and chain their deltas onto the recovered LSNs. (A recovered page at or
below the header's LSN floor, which a non-checkpoint header write leaves above the checkpoint, is
imaged again instead; either way the next open rebuilds it from the journal.) A crash during the scrub leaves the original
records followed by some of the scrub's; the next open replays both through the same chain, which
rebuilds the pages the first scrub changed, and scrubs again — idempotently, since the stamp
checks skip versions already removed. `TransactionCoordinatorScrubCrashTests` cuts power at every
write the scrub makes (journal drains and pages it steals through a three-page pool, whole and
torn) and checks after each that the reopened coordinator scrubs every writer and keeps the
committed version, and that the scrub's records are deltas based on the recovered LSNs with no new
image.

Before the first append reaches a torn end, Storage removes the unverified
suffix and forces the cut. A subsequent scrub cannot fill a hole and expose old
frames behind it. See Storage DESIGN.md, "The journal (write-ahead log)" and
"Checkpoints".

**Lazy enrollment and read-only ends (#1280).** Begin reserves a storage-counter sequence,
captures the snapshot and inserts the context into the manager's active table under its begin
lock. The coordinated manager appends nothing for a begin, and its log tracks no reader. The
first admitted apply calls EnterWriter before opening its physical bracket: it appends one logical
begin record and adds the sequence to the writer set.
An apply remains a writer even if its callback makes no changes or its bracket rolls back; this
conservative classification avoids inspecting model mutations. Later applies append no second
logical begin. An ordinary end outside that set skips the log gate, lifecycle records
and confirmation. This includes autocommit reads, explicit read-only transactions,
read-committed snapshot pins and readers aborted during disposal. They still end through the
manager, leave the active table and release their locks; visibility and pruning horizons do not
change. A reader cannot report an unconfirmed commit because it appends no commit record. The
engines' offline refusal and the storage sequence allocator's offline check still apply.

**Checkpoint-independent readers (#1269).** Storage reservations use Interlocked rather than
the checkpoint's transaction lock. Sequence assignment, snapshot capture and active-table
insertion still happen together under the manager's begin lock, preserving visibility and
pruning horizons. Writer enrollment is a concurrent membership table whose mutations and
checkpoint enumeration still hold the log gate. End admission has closed and drained every
apply before commit/abort reads that table, so an absent sequence cannot become a writer;
the reader fast path needs no checkpoint gate. A blocked-data-I/O test completes 32 reader
begins, cached pins and mixed commit/rollback ends while the data write is stalled,
then promotes a reader reserved above the captured header floor and verifies crash recovery.

The physical-file checkpoint latency probe is opt-in via `COHESION_DB_PROBES=1`, using the
same `DatabaseProbeTheoryAttribute` convention as Blob's growth probes; default suites
report it as skipped. Its latency percentiles remain measurements without timing thresholds.

A reader's sequence number may be reissued after a crash: allocation resumes above the
maximum sequence in the surviving journal and the persisted storage sequence floor, which
may not include that reader's reservation. This is harmless because readers stamp no versions
and persist nothing; no durable state can refer to the reissued reader sequence.

Only writers appear in the checkpoint (#1242). A transaction joins the writer set before its first
stamp, and leaves with its commit or abort record; a rolled-back writer whose undo is deferred stays
until undo completes. A reader spanning a checkpoint has no journal record or checkpoint entry. If
it later stamps rows, its first begin record enrolls it under the same monitor before any
stamp, so recovery still classifies and scrubs it after a crash. There is no separate active-log or
journaled-reader set to reconcile after a failed checkpoint. The standalone
JournalTransactionLog follows the same rule, enrolled by the manager's apply admission; it does
not own checkpoints. Its internal callers must admit every stamped write and provide any
checkpoint's writer list themselves. Public standalone managers use an in-memory log.

Manager and context locks never wait on the checkpoint gates and are released
before enrollment. A failed begin append releases admission before propagating
the error so end and disposal can still drain. Commit appends and removes the
writer under the lifecycle monitor, then confirms outside it. If BEGIN wins the
monitor, the writer appears at the redo point and the commit follows. If commit
wins, WRITE forces it with the checkpoint record, including commits whose callers
do not wait. Before publication the previous redo point still covers either order.
The manager keeps a waiting writer active until confirmation, or ends it as
committed if the flush fails after append ("A commit record that was written but
not made durable"). Statement brackets normally commit without waiting. Logical
commit orders their records before confirmation. DDL and bootstrap may still
request immediate durability.

`TransactionCoordinatorRecoveryTests` exercises writer enrollment, reader promotion,
handoff, and lifecycle races. `TransactionCoordinatorRollbackTests` checks 1,000
writers across complete and interrupted checkpoints. The old begin records
survive a torn unpublished checkpoint. `TransactionCoordinatorCheckpointCrashTests`
cuts power at whole and torn writes with 40 writers and a reader. The SQL engine's
`CheckpointJournalSize_LongStatementInAnotherDatabase_ShouldKeepTheJournalBounded`
holds one gate while a second database continues to checkpoint. A foreign-storage
refusal counts as an operational failure even on deferred BEGIN. Only ordinary
local bracket contention is retried as busy.

**Maintenance is refused inside a statement apply.** The gate is not reentrant, so a
checkpoint or version purge asked for from an `ApplyStatementAsync` callback would wait forever
for the gate its own caller holds. The coordinator marks the apply's asynchronous flow (an `AsyncLocal`) and
`Checkpoint`, `TryCheckpoint` and `RunVersionPurgePass` throw `StorageTransactionException`
at entry, before undo or pruning work; before the review the purge call hung with an index pruner.

Logical undo, pruning, and recovery scrub apply at most 64 record/index mutations
per physical bracket. A blob transaction can contain many thousands of chunks;
retaining every touched page's pre-image in one undo bracket would otherwise
buffer the entire object (the storage also bounds a bracket's pre-images since #1253, by
spilling them to the journal past a budget, but batching keeps undo brackets short). Each
batch commits before the next begins. Stamp checks
make retries idempotent even when earlier batches committed before a later batch
failed: the full ledger is requeued, already-undone versions are skipped, and the
remaining work completes.

During exclusive recovery the scrub scans every allocated Data page in physical
order, including unregistered and abandoned owners. With one scan pin per page
it reads the owner and slot count, skips zero-length slots and reads just the
16 stamp bytes of each live slot. A shorter live record is corruption. A zero
stamp needs no action. The scrub queues locations and stamps, releases the pin,
then drains full batches and carries any remainder to the next page. At most one
page of candidates plus an incomplete batch waits for undo. Each bracket reads
the record again against the saved owner and both stamps before mutating it.
The limits of the undo ledger bound its memory. Only the prune queue holds all committed
candidates. Its visits use one fixed batch buffer.

The safe prune bound starts at the higher of the next sequence and `recoveredSequenceFloor`.
The manager lowers it, under one take of its lock, to every active sequence, to the snapshot
`Minimum` of every active snapshot or serializable transaction, and to the begin snapshot's
`Minimum` of every transaction that left the active table while the coordinator still completes
its end (`TransactionManager.GetPruneBound`). A snapshot captured while an older writer was
active can retain a floor below the current oldest active transaction, so using only the oldest
active sequence would reclaim visible data. The bound is read under the manager lock that
`BeginAsync` holds while it assigns the sequence, captures the snapshot and enters the active
table, so it covers a transaction from the moment its snapshot exists. A floor counted any
later leaves a window in which a purge pass prunes below it: the reader then finds neither the
reclaimed version nor its successor, whose writer it saw in flight, and reads an existing record
as absent (`Prune_SnapshotBegunOnTheManagerAlone_ShouldKeepTheVersionItSees` holds this).
A read-committed transaction adds only its sequence: its
`Snapshot` is captured afresh on every access, so between statements it holds the bound no
further back than itself, as a PostgreSQL backend resets its `xmin` once it holds no snapshot
(`src/backend/utils/time/snapmgr.c:937-955`). A read-committed statement's snapshot keeps the
floor of the moment it was captured, which the manager does not track: a statement view
(`PinStatementSnapshot`) in the Documents, Graph and Blob operations, the snapshot the
statement context captures once in Sql statements and KeyValuePair commands. So every such
statement pins its floor with a snapshot transaction of its own, begun before the capture and
rolled back when the statement ends, on every path. Beginning the pin first is what makes it
sufficient: every sequence active at the capture and older than the pin was already active at
the pin's, so the pin's floor is at or below the statement's, and at or below that of any
snapshot the transaction's own context captures later in the statement. The pin only holds the
bound; the statement does not read through it. A
PostgreSQL backend keeps a running statement's floor the same way: `SnapshotResetXmin` leaves
the backend's `xmin` alone while a snapshot is active and otherwise holds it at the oldest
registered snapshot (`snapmgr.c:941-954`), so the horizon cannot pass a statement still
reading. `BlobReadCommittedTests` holds both halves: the pin
keeps the version while the stream is open, and the next pass reclaims it once the stream
ends, with the read-committed transaction still active.

Sql and KeyValuePair took no pin until #1363, and lost rows exactly this way: a writer that
began before the reader's transaction was in flight when the statement captured its snapshot,
committed while the statement read, and a purge pass then reclaimed the versions it had
tombstoned before the statement reached them. An adversarial probe (one statement per
read-committed transaction from four readers, two writers replacing and deleting rows in
snapshot transactions held open for up to two milliseconds, a purge loop) lost 6,332, 5,406 and
4,278 rows in 3,505, 3,062 and 2,411 of 32,000 to 37,000 Sql statements in three 30-second runs,
all in scans and joins, and 2,149, 2,240 and 1,536 keys in 630, 668 and 434 KeyValuePair scans;
point reads, whose window between capture and read is far shorter, lost one key in about 516,000
and no row. With the purge loop stopped it lost none, and with the pin it lost none in two
30-second runs of each model (about 60,000 Sql statements, 41,000 scans and 331,000 point reads)
(`SqlReadCommittedSnapshotPinTests`, `KeyValueReadCommittedSnapshotPinTests`).

The purge pass retries failed abort undo before pruning, exactly as before. A retry that
fails again no longer ends the pass: the pass still prunes, and rethrows the retry's
failure at its end. A writer still deferred stays in the active table, so the bound never
passes its sequence and the prune reaches only committed tombstones older than it; before
this, one undo that kept failing stopped all reclamation.

### The gate: running clients pass its waiters, a bounded number of times

`ApplyGate` holds the one permit of a storage. A hold in memory takes about 10 µs. A client that
sleeps needs a thread and 10 to 50 µs to run again. A gate that gives each release to the longest
waiter, as `SemaphoreSlim` does with its asynchronous waiters, leaves the permit unused while that
client wakes: in memory two clients wrote a third of what one wrote. So the gate works like this.

- **A release frees the permit, and a client that runs takes it.** PostgreSQL's `LWLockAcquire`
  does the same and says why (src/backend/storage/lmgr/lwlock.c, "it might seem better to have
  LWLockRelease actually grant us the lock"): a hand-over costs a switch of the process for every
  acquisition, and a process has to be able to take the lock many times in one time slice.
- **The first waiter has its turn after six releases that passed it, or once these took 200 µs.**
  That release gives it the permit, whether it runs or not, and nobody can take it first.
  PostgreSQL has no such bound. Go's `sync.Mutex` gives its lock over after a wait of 1 ms, and
  Linux's `mutex` has a similar hand-over to its first waiter. After a hold of more than 200 µs,
  such as a long statement, the first release that finds a waiter already
  gives it the permit.
- **Waiters keep their order.** A waiter with *n* others before it gets the permit after at most 7
  × (*n* + 1) holds, besides the one that ends while it queues. An explicit checkpoint waits as
  a client does and has the same bound. A worker leaves BEGIN to the holder.
- **Halfway to its turn the first waiter is woken**, so that it runs when the permit becomes its
  own. A release that finds nobody at the gate wakes it too.
- **A client that comes watches the held permit for up to 200 µs before it queues.** In one
  storage at most two do at a time, and no more than half of the cores. A waiter that was woken
  watches as well before it sleeps again. After a hold of more than 200 µs nobody watches, because
  the next hold may be as long. With one core nobody ever does, and each release gives the permit
  to the first waiter, as before.
- **A client that comes makes way for a waiter that needs a thread.** An asynchronous commit
  follower releases its thread, but a flusher and synchronous callers still occupy theirs.
  A client watching the permit could keep its new owner from running. Until the owner runs,
  every arriving client queues at once. For a waiter that was only woken, one client does.

A wait ends as it did with `SemaphoreSlim`: a cancellation, the end of the timeout and a storage
that closes take the waiter out of the line, unless a release gave it the permit first. Then the
wait succeeds. Two more things carry over. The caller of a canceled wait goes on with a thread of
the pool, never with the thread that canceled, which may hold the permit or a lock that the caller
needs. A thread that is interrupted while it waits leaves the line, and gives the permit back if
it got it. A waiter that leaves after it was woken wakes the next one. `ApplyGateTests` counts
releases to prove the bounds, for a waiter that never runs, for waiters in a line, and for a
checkpoint between writers that leave no gap.

A prune round asked the gate whether it had to wait, and held the permit for more than one batch
only then. A wait that ends while the client watches completes at once and cannot be told from a
free gate. The round now holds the permit for as long as it waited, up to its limit, which after a
free gate is one batch.

### The coordinator's test hooks (#1257)

The coordinator takes `Storage` and `StorageJournal`, the abstract bases, since the
`IStorage` and `IStorageJournal` interfaces were deleted. Three coordinator tests'
storage and journal doubles used to intercept the coordinator's calls through those
interfaces: they re-implemented `IStorage.Checkpoint` and
`IStorage.ReserveTransactionSequence`, and decorated the journal to reject abort records.
`Storage.Checkpoint`, `Storage.ReserveTransactionSequence` and
`StorageJournal.AppendRollback` are non-virtual, and a test cannot hand `Storage` a journal
of its own, so the interception moved to the type that makes the calls
(`database-area.md`, "Test doubles"). The coordinator carries the following internal hooks, reached
only through this package's `InternalsVisibleTo` grant to its own tests:

| Hook | Where it runs | Used for |
|---|---|---|
| `BeforeCheckpoint(long[] writers)` | under the lifecycle append gate, just before `storage.BeginCheckpoint(writers)`, inside the same `try` | the writers a checkpoint lists, a checkpoint held open against a concurrent lifecycle append, a failed checkpoint |
| `SequenceReserved()` | in the manager's sequence allocator, after the storage reserved the sequence and before the context returns | a begin that reached the coordinator while a checkpoint holds the append gate (the reader may now finish; its first apply waits) |
| `BeforeBeginReturnsAsync(TransactionContext context)` | after the manager registered the transaction, before its begin returns, with no lock held | pause begin while disposal aborts its context and completes (#1351) |
| `BeforeCommitRecord(long sequence)` | under the lifecycle monitor just before the commit append | refusal of independent writes and recursive apply during commit |
| `BeforeAbortRecord(long sequence)` | inside the `try` of the abort record's append, before the journal append; a throw rejects the record | a lost abort record on a storage that stays online |
| `UndoMarkerValidated()` | after optimistic rollback-to validation, before control admission | release on another flow invalidates the marker before the admitted recheck |
| `UndoControlAdmitted()` | after create/release admission, before its marker mutation | a concurrent statement waits; a second control is refused |

Each is `null` unless a test sets it and runs once per corresponding operation, never per row.
The manager's `ApplyWaitingForUndoControl()` hook records a statement reaching its memory-control
wait under the context end latch. Each rewritten test asserts that its hook fired: the
`Checkpoint` helper of the rollback tests starts its capture unset and requires it set.
The manager's internal FailedCompensationDrained hook runs after the drain observes the fence and
before disposal arbitration, with neither manager nor context latch held. The disposal race test
requires exactly one callback and verifies the aborted state and released holdings.

**Stream-level triggers cover the rest.** #1252 made every journal append a write into a
user-space buffer, so a failed journal write now happens at a drain, and a failed drain
takes the storage offline. The tests of an undo whose journal writes fail
(`RollbackAsync_StorageWentOfflineBeforeTheUndo_…` and
`RollbackAsync_UndoRecordsLostAtTheNextDrain_…`, which replaced
`RollbackAsync_UndoBracketJournalWriteFails_…`) fail the journal's backing stream
(`FaultingMemoryStream.FailWrites`) and need no hook. The abort-record hook stays because
no stream-level failure rejects one record and leaves the storage online.

## Diagnostics

The kernel raises its own events through one internal event source, named for the assembly:
`Assimalign.Cohesion.Database.Transactions` (`src/Internal/EventSource/TransactionEventSource.cs`). Every engine model composes its
database's kernel through `TransactionCoordinator`, so the one source covers the transactions of
all five engines. The explicit transaction a session runs is the root's
(`Assimalign.Cohesion.Database`); the events here are the kernel transactions: one under each
explicit transaction and one per autocommit statement. In every model, statement snapshot pins
use `BeginSnapshotPinAsync` and end through `RollbackAsync`. Their immutable kind is assigned
under the manager lock before active-table insertion (#1351), preserving the snapshot/prune
ordering described above. Pins remain registered for pruning but move neither the current-transactions gauge nor the
three transaction rates and emit none of the Verbose begin, commit or rollback events, including
when disposal aborts them. Real transaction rollbacks and failures still count. The conventions
every Database source shares (failure payloads, `Start`/`Stop` endings) are in the area's
[`DESIGN.md`](../../../../docs/resources/Database/DESIGN.md#diagnostics-one-event-source-per-assembly).

**The `database` payload is the storage's name.** The kernel types do not know their database,
so the coordinator hands `Storage.Name` to the two it builds, through internal members only: the
`TransactionManager` constructor's `database` parameter and `LockManager.EnterEngineMode`. The
events the coordinator writes itself read the name from its storage inside the enabled check. A
standalone `TransactionManager.Create` or `new LockManager()` reports an empty `database`.

**Payloads carry identifiers only** (event-source.md rule 11; #1343 D8): a sequence, a lock mode,
a lock resource's kind and object id, a storage-offline cause, counts, and, for the kernel's own
device and infrastructure failures (events 4, 5, 11, 13 and 17), an exception's type full name
and `Message`. No record, key or value. **`resource` never carries an entry's id**
(`TransactionEventSource.DescribeResource`): it is `Database`, `Object:<objectId>` or
`Entry:<objectId>`. A unique index's and a KeyValuePair key's entry id is an unseeded FNV-1a hash
of the key (`IndexKey.Hash`), and an unseeded 64-bit hash of a key drawn from a small domain is
the key, since enumerating the domain reverses it. The lock manager cannot tell such an entry from
a Sql row-location entry (its packed page and slot): both are `LockResourceKind.Entry`, and the
key-hash identity is the published pre-acquire contract the Sql executor depends on, so no new
resource kind separates them. Every entry is therefore written as its object; the object id still
locates the table, collection or key space, and a Sql row's location is dropped with the rest.

Keywords: `Transactions = 0x1`, `Locks = 0x2`, `Checkpoints = 0x4`, `Purge = 0x8`; the other
events check `EventKeywords.None`.

| Id | Event | Level | Keyword | Payload | Written by |
| --- | --- | --- | --- | --- | --- |
| 1 | `TransactionBegun` | Verbose | Transactions | `database`, `transactionSequence`, `isolationLevel` | `TransactionCoordinator.BeginAsync`, once the context is tracked |
| 2 | `TransactionCommitted` | Verbose | Transactions | `database`, `transactionSequence` | `TransactionCoordinator.CommitAsync`, after the manager's commit |
| 3 | `TransactionRolledBack` | Verbose | Transactions | `database`, `transactionSequence` | `TransactionCoordinator.RollbackAsync`, after the manager's rollback, also when its undo was deferred |
| 4 | `CommitRecordWriteFailed` | Warning | — | `database`, `transactionSequence`, `exceptionType`, `exceptionMessage` | `TransactionManager.CommitAsync`: the commit record could not be written, so the kernel rolled the transaction back (the caller's failed commit is the root's Error). It pairs with 13; named apart from the root's event 32 `TransactionAborted`, which is an explicit transaction an operation aborted |
| 5 | `CommitUnconfirmed` | Error | — | `database`, `transactionSequence`, `exceptionMessage` (the flush failure's: the inner exception's message) | `TransactionCoordinator.CommitAsync`, on `TransactionCommitUnconfirmedException` |
| 6 | `DeadlockDetected` | Warning | — | `database`, `transactionSequence` (the victim), `resource`, `mode` | `LockManager`, when a request's wait would close a cycle, or when a grant closed one through a request the grantee still had queued, which is then the victim (#1390; the queue's places leave that second case no way to happen with the five modes, and the search stays as a check: "The wait-for graph is read from the table") |
| 7 | `LockWaitStart` | Verbose | Locks | `database`, `transactionSequence`, `resource`, `mode` | `LockManager`, when a request is queued |
| 8 | `LockWaitStop` | Verbose | Locks | `database`, `transactionSequence`, `outcome`, `durationMilliseconds` | `LockManager`, when the queued wait ends, on the waiting flow, only for a wait whose `LockWaitStart` was written (`System.Net.Http`'s `RequestStop` shape); `SlowLockWait` is written either way, so a listener that attached during a long wait still learns how long it lasted |
| 9 | `SlowLockWait` | Warning | — | `database`, `transactionSequence`, `resource`, `mode`, `durationMilliseconds`, `thresholdMilliseconds` | with 8, written before it, when the wait lasted at least the threshold |
| 10 | `LockWaitsAbandoned` | Warning | — | `database`, `cause` (the `StorageOfflineCause` name) | `LockManager.Abandon`, from `AbandonLockWaits`, once per lock manager |
| 11 | `UndoDeferred` | Warning | — | `database`, `transactionSequence`, `exceptionType`, `exceptionMessage` | `TransactionManager`, when an abort's undo failed: the writer keeps its locks until a retry completes it |
| 12 | `DeferredUndoCompleted` | Informational | — | `database`, `transactionSequence`, `undone` | `TransactionManager`, when a retry completed a deferred undo and released the writer |
| 13 | `AbortRecordWriteFailed` | Warning | — | `database`, `transactionSequence`, `exceptionType`, `exceptionMessage` | `TransactionManager`, when the advisory abort record could not be appended (swallowed before this source) |
| 14 | `RecoveryAnalyzed` | Informational | — | `database`, `committed`, `aborted`, `maxSequence` | `TransactionCoordinator.AnalyzeAndScrub`, at its end |
| 15 | `CheckpointDeferred` | Verbose | Checkpoints | `database` | `TransactionCoordinator.TryCheckpoint`, when a statement held the apply gate (owner decision 23) |
| 16 | `DeferredCheckpointSkipped` | Verbose | Checkpoints | `database`, `reason` (`BracketOpen`: the request stays; `StorageOffline`: it is dropped) | the deferred BEGIN a statement runs as it ends |
| 17 | `DeferredCheckpointFailed` | Warning | — | `database`, `exceptionType`, `exceptionMessage` | the same, when it failed; the next `TryCheckpoint` throws the failure and its worker reports it (root event 1) |
| 18 | `VersionPurgePass` | Verbose | Purge | `database`, `versionsPurged`, `versionsWaiting`, `durationMilliseconds` | `TransactionCoordinator.RunVersionPurgePass` and `ContinueVersionPurge`, when the pass or visit ran to its end (a failure it then rethrows included) |
| 19 | `LockWaitBlocked` | Warning | — | `database`, `transactionSequence`, `resource`, `mode`, `durationMilliseconds`, `blockers` | `LockManager`, once per wait still queued when the slow-lock-wait threshold passes, from a one-shot timer the wait arms only while a listener takes warnings (#1390). `blockers` names each transaction the request waits for: a holder as `<sequence>:<modes held>` (modes joined by `+`), the owner of a conflicting request queued ahead of it as `<sequence>:queued <mode>`. Each is followed by what that transaction has queued itself: `" waiting for <mode> on <resource> (<its blockers>)"`, one level deep, so a cycle of two shows in one report and each waiter of a longer chain reports its own step. Bounded (#1390 review): 16 blockers, 4 queued requests of each and 4 blockers of each of those, the rest counted as `... (+N more)` and ` and N more requests` |
| 20 | `TransactionIsolationChanged` | Verbose | Transactions | `database`, `transactionSequence`, `isolationLevel` | successful `ReplaceIsolationLevel`, only when the effective level changes; no rate or gauge transition |
| 21 | `CheckpointBlocked` | Verbose | Checkpoints | `database`, `bracketClass`, `owner` | each deferred checkpoint, attributed to the gate holder or the next admitted handoff |
| 22 | `CheckpointLeaseThreadMismatch` | Error | Checkpoints | `database`, `enteringThread`, `disposingThread` | cross-thread disposal while its entering thread holds admission is refused, including an ended nested copy within the same outer acquisition; older outer copies are inert after re-entry; leaves admission unchanged |
| 23 | `AdmissionPaused` | Verbose | Checkpoints | `database`, `reason`, `bracketClass`, `owner`, `journalBytes`, `journalSizeLimit`, `episodeId` | threshold observation |
| 24 | `AdmissionResumed` | Verbose | Checkpoints | `database`, `reason`, `durationMilliseconds`, `episodeId` | checkpoint, offline, disable or unconfigure |
| 25 | `AdmissionWait` | Verbose | Checkpoints | `database`, `bracketClass`, `owner` | first pause wait or non-waiting refusal |
| 26 | `AdmissionPauseFailed` | Verbose | Checkpoints | `database`, `reason`, `episodeId` | pending episode later fails |

**Lock waits.** Only a request that queues writes 7 and 8; one the table grants at once, one it
refuses and a deadlock victim never wait. 7 and 8 are a `Start`/`Stop` pair on one flow
(event-source.md rule 8): the stop is written in the `finally` around the waiter's await, whatever
ended it, and names how in `outcome`, the one `Stop` of the area whose ending is a domain outcome
rather than the area's `status` (the area `DESIGN.md`): `Granted`; `Cancelled` by the caller's
token; `Timeout`, because the individual lock timer expired; `Ended`, because the owner's transaction ended while it waited; `Deadlock`, because a grant
closed a cycle through it (#1390; since the #1390 review's queue no grant can, and the outcome
stays for the check that would report one); or `Abandoned`, because the storage went offline. The
cause captured when the request leaves the queue drives both this event and its exception. The cancellation
registration is disposed inside that `try`, as soon as the await ends and before the stop is
written, the order the wait had before it was traced. The wait is timed whether or not anyone
listens: it already costs a queued waiter, a completion source and a registration, and a listener
that attaches during a long wait then learns its full length (#1343 D5). The deadlock victim's
event is written after the lock table's lock is released, just before the refusal is thrown; a
victim a grant chose has its event written after the lock is released, just before its wait is
failed. `LockWaitBlocked` (19) is written on the timer's thread, after the lock table's lock that
its description was read under is released.

**Events written under a lock.** `LockWaitsAbandoned` (10) is written from the storage's offline
hook, which can run under `Storage`'s transaction lock,
as Storage's own `StorageOffline` is; a listener's synchronous work runs there, as was decided for
the buffer pool's events. No other event here is written under the lock table's or the manager's
lock.

**The slow-lock-wait threshold** is an EventSource argument, not API (#1343 D7): each session that
enables the source sets it to its `SlowLockWaitThresholdMs` argument, or to 1000 ms when it passes
none or a value that is not a finite, non-negative number, as the in-process forwarder does. The
last enabling session wins, and any session's disable restores the 1000 ms default until the next
enable, as the root's `SlowStatementThresholdMs` does: a brief tool session's 0 ms never outlives
it under a forwarder that stays enabled. PostgreSQL logs lock waits
past `deadlock_timeout` (1 s) by default (`log_lock_waits`, `src/backend/storage/lmgr/proc.c:1700`);
the 1000 ms default follows it (#1343 Q2, applied 2026-10-08).

```bash
dotnet-trace collect --process-id <pid> \
    --providers "Assimalign.Cohesion.Database.Transactions:0x2:4:SlowLockWaitThresholdMs=250"
```

**Counters.** All nine are created on the first enable command; their backing fields are updated
with `Interlocked` on every transition whether or not anyone listens, so a tool that attaches late
reads exact values.

| Counter | Kind | Transition |
| --- | --- | --- |
| `current-transactions` | gauge | +1 when the manager registers a context for the coordinator (excluding pins); −1 once per context when it is no longer listed as open: a reader's one-step end, `UntrackEnded` after any other end, or `DisposeAsync` for each context still listed |
| `transactions-per-second` | rate | a tracked context other than a snapshot pin begins |
| `commits-per-second` | rate | a context other than a snapshot pin ends `Committed` (an unconfirmed commit included) |
| `rollbacks-per-second` | rate | a context other than a snapshot pin ends rolled back or aborted, including an aborted commit or disposal's abort |
| `total-deadlocks` | total | each deadlock victim (event 6) |
| `lock-waits-per-second` | rate | each queued request (event 7) |
| `journal-admission-pauses` | total | each pause episode |
| `journal-admission-waits` | total | each first wait or non-waiting refusal |
| `journal-admission-pause-milliseconds` | total | completed and currently running pause time |

The transaction rates and gauge exclude snapshot pins. GetOpenContexts and PruneBound still
expose retained pin registrations. A pin keeps its ordinary manager registration, sequence, fixed snapshot,
end claim and lock release. It writes no journal lifecycle records (#1280); registered statement
snapshots without kernel contexts are outside #1351. The lock counters count every lock manager.
The transaction rates move once at a non-pin kernel transaction's begin and once at its end,
which is once per autocommit statement (#1343 D6 reads statement throughput from
`transactions-per-second`), beside a per-database lock; only writers append journal records
(#1280). No counter moves per row or per frame. The transaction and lock backing fields are process-global and sit
together, so the begin and end `Interlocked` operations of every database in the process share
them (#1343 D6 sanctions these counters).

**A begin racing the coordinator's disposal.** The manager registers a context, lists it as open
and counts it in the gauge in one take of its lock, which disposal takes to set its flag. A begin
is therefore refused, or disposal finds its context, aborts it and counts it out. The flag on the
context decides who counts it out, so an end that completes at the same moment does not count it
again. The internal `BeforeBeginReturnsAsync` hook pauses a begin after the registration, and a
non-parallel test completes disposal before the begin returns. The
test requires one observed crossing of that window; its timeout is only a hang ceiling. The
gauge must return and all rates stay fixed. Cancellation before begin, a refused
second end, a canceled rollback followed by disposal, and each successful end path are covered
by exact counter deltas. Each model retains and sums every published increment for read hits
and misses through publications after the reads finish, then verifies that its real explicit
rollback still counts. The canonical recorder is wrapped by a test-side rate history.

**Cost when nobody listens** (event-source.md rule 9): every write is behind
`IsEnabled(level, keywords)`, and every `ToString` and the storage name read are inside it. An
uncontended `LockManager.AcquireAsync` reaches no instrumentation before its grant. Two
`TransactionEventSourceTests` delta tests pin it. The engine-mode path every engine uses never
enters `AcquireCoreAsync`: a re-grant allocates 0 bytes, and a new resource allocates exactly what
the `TryAcquire` it runs does. The standalone path (`new LockManager()`) runs `AcquireCoreAsync`,
the method the lock-wait and deadlock events are written from, on every request, and in an
optimized build allocates nothing for it. Until #1390 it allocated the 56-byte closure of its
cancellation registration per request, which the compiler created at the method's entry because
the closure captured a parameter; the callback is static now, and the queued waiter its state
(Release, `19b1a495` and #1390: 56 and 0 bytes per uncontended standalone request, 0 and 0 in
engine mode). A Debug build also allocates the async state machine, which the compiler emits as a
class there, so the test checks the bound only in an optimized build; CI tests Release. A wait
arms the `LockWaitBlocked` timer only while a listener takes the source's warnings.
Only a listener taking event 18 enables visit timing. `versionsWaiting` counts queued row
versions, including pinned ones and arrivals for the next round. It does not count old deletions
on pages that nobody has searched.

## Version directory of a catalog

`shared/RecordDirectory/` is source that a model compiles into its own assembly (module
`RecordDirectory`). Blob and Documents build their catalogs on it. A `RecordDirectory<TRecord>`
keeps every stored version of the named records of one kind in memory, so a lookup and a listing
read no page. `TRecord` is what the model wants to know of a version without its record. The names
lie under a parent id: the blobs of a container, the documents of a collection.

**One history per name.** A `RecordHistory` links the versions of a name in the order in which they
were written. A `RecordVersion` holds the place of its record, its writer, its deleter and the
`TRecord`. A lookup starts at the newest version. The first version whose writer the snapshot sees
decides. When the snapshot sees its deleter too, the name is absent, and no older version counts.
This is the rule of one visible version per chain that PostgreSQL's heap-only tuples follow
(src/backend/access/heap/README.HOT:171-176, 187-192).

**What the model has to guarantee.** One transaction at a time changes the records of a name: a
writer holds the model's lock from its first change to its end. That lock covers the name in Blob
and the whole database in Documents. The versions of one writer therefore lie side by side, and a
history is in the order of the commits, even when a ReadCommitted writer began before the versions
it replaces (#1281). When a writer replaces its own version, nobody can
see the old one, and it leaves the history at once. It stays while the writer has a savepoint,
because the writer can go back to it. `TransactionRecordSpace.OnUndoScopesChangedCore` tells the
model which writers have one.

**The directory follows the storage.** A change enters it at the point where no snapshot can tell
the difference:

| Change | When the directory changes |
| --- | --- |
| Save | After the bracket has committed, inside the apply: the previous version gets its deleter, and the new version is added |
| Delete | After the bracket has committed, inside the apply: the version gets its deleter |
| Undo to a savepoint or of a whole transaction | Before each record: a version leaves, or its deletion is taken back |
| Purge | Before each record: the version leaves |
| Open | After recovery: all versions without a deleter are added |

A save and a delete are entered before their transaction can end. A transaction can end on another
thread as soon as its apply is over: its session closes, or its caller rolls it back. An undo that
runs before the change is entered finds nothing to take back, and the change then stays with the
sequence of an ended writer, which every later snapshot reads as committed. The `committed` step of
`TransactionCoordinator.ApplyStatementAsync` is the place for it. It runs when the bracket can no
longer fail and before the apply lets an end proceed. A snapshot that sees the transaction was
taken later and finds the change; for every other snapshot it makes no difference. When the
bracket of an undo or a purge fails, the directory is ahead of the storage until the retry. No
snapshot sees that either: what the purge deletes is deleted for all of them, and a transaction
whose undo has failed stays in flight for all others and runs no statement itself (CK04009). A name
without versions leaves the directory, and so does a parent without names. The model's record space
sees each change of an undo and of the purge in `UpdateCore` and `DeleteCore` and reports it.

**Locks.** A lookup takes no lock. It finds the name in a table whose readers never wait and follows
the links of the history. A change of the directory and a listing's copy of the next 256 names take
one lock for that step alone. Nothing else is taken under it, and it is never held across a page
read, the decoding of a record, a sort or an await. A name that a snapshot sees cannot leave during
its listing, and a name written after the snapshot is left out.

**Order.** The names under one parent also lie in ordinal order, in blocks of at most 256. A listing
and a prefix scan therefore need no sort, and a new name moves a part of one block. Names that grow
with time fill one block after the other.

## Non-goals

- No distributed transactions / two-phase commit — single-node ACID first.
- No lock escalation policy in the contract — an implementation concern.
- Named SQL/OQL/GQL savepoints use the XT-2/XT-3 memory-only undo and lock substrate (XT-4).

## AOT posture

Static composition, contracts and value objects; a sorted array for the active
set. The shared composition and engine adapters use ordinary calls and BCL
synchronization. No reflection, dynamic code generation, or `Microsoft.Extensions.*`.
Foreign marker tests use owned coordinator savepoint tokens; only the batch-observer setter
retains a test-only UnsafeAccessor. Lock-journal tests read a nullable internal
count snapshot through this project's existing test grant; the ordinary grant path does not read it.
The event source writes only strings, integers and doubles, which bind to the trim-safe
`WriteEvent` overloads; a NativeAOT application receives its events only with
`<EventSourceSupport>true</EventSourceSupport>`, and nothing depends on delivery.

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

Reference consulted: RavenDB test/StressTests/Voron/InvalidReleasesOfScratchPages.cs:39–68 and :71–103 use LongRunning stress drivers. No code was copied.

## Index pruning in the version-purge pass (#1195)

The four-argument `TransactionCoordinator` constructor retains an index callback for the lifetime
of the database. `PruneBound` combines the active sequences, the snapshot minima of open
transactions and the recovered floor, all under the manager lock. The manager lock
never waits for coordinator apply or log gates.

`RunVersionPurgePass` retries undo, searches for old deletions and makes the first row visit. It
then takes the apply gate and calls the index pruner with the safe bound and cancellation token.
SQL, KeyValuePair, Documents and Graph bind their current manager, including after catalog
reattachment.
The sweep looks at up to 64 leaves. Blob has no B+Tree manager. `ContinueVersionPurge`
works on rows alone. The index maintenance worker processes queued leaves separately.

The full pass includes removed index entries in the returned count and event 18. A recoverable
row failure allows independent index work before the pass rethrows the first deferred failure.
Cancellation, disposal and out-of-memory failures escape immediately. The gate is released even
when an asynchronous callback fails. The callback must bound its work and must not request a
checkpoint under the gate. Statement rollback follows the approved #1393 design.

## Confirmed record decoding (D1, #1372)

The record-space version store rejects a present record shorter than
RecordVersionStamp.HeaderSize in visibility, undo/pruning stamp reads and recovery scrub.
Reclaimed locations remain absent; short present records cannot silently settle ledger work.
The shared StorageCorruptionException carries the physical page, slot and existing CK06003.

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

## #1420 measurements

Release Windows ARM64 / .NET 10.0.13, tiering and background GC disabled in the standalone
measurement host, shared machine. The committed #1390 probe runs one warm-up and twelve
interleaved five-second samples per shape on each version. Precise active durations normalize
commits/victims; setup-only reflection invokes the existing test helper outside its worker hot
loops. These are development-scale measurements, not rankings or per-sample timing assertions.
The before DLLs are frozen, and loaded SQL/Transactions/Storage hashes are checked on the fixed
operation probe. No unexpected failure or wait of ten seconds was recorded in either phase.

| Shape | Median commits/s before -> after | Median victims/s before -> after | Median victims / 1,000 commits before -> after | After samples above before commit-rate median |
| --- | --- | --- | --- | --- |
| 6 parents, 3 deleters, 5 writers | 899.412 -> 1440.178 | 17.825 -> 23.169 | 20.234 -> 16.419 | 12/12 |
| 1 parent, 1 deleter, 14 explicit writers | 246.993 -> 355.118 | 28.369 -> 27.155 | 115.068 -> 77.325 | 12/12 |

Absolute default-shape victims increase from 1,095 to 1,401 while more work commits; its parent
deletes increase from 8,261 to 12,693. Hot-shape victims decrease from 1,752 to 1,613 and parent
deletes increase from zero to 24, but only four of twelve samples make parent-delete progress.
Its median parent-delete rate remains zero. D2 therefore improves this measured shape without
guaranteeing uniform cascade progress. Earlier grants and retained wait grants can still form
hard cycles; this result does not authorize key-share modes or a different victim policy.

A separate fixed operation deletes one parent with 32 children and rolls back outside the
measured interval. After one warm-up, twelve batches of 100 deletes measure median
80,958.5 -> 81,858.5 ns/delete and 108,032 -> 108,056 B/delete. Four of twelve final duration
samples are at or below the old median. Allocation is the precise process-wide GC counter,
including engine workers; periodic worker samples are visible in the raw data. Every batch
validates the restored child ids/parent values outside timing. Digest FBF326266BA187D1 is
unchanged. The additional 24 median bytes are on DELETE; no context/metrics field was added
to the SELECT path. Stored-query allocation remains a required Release guard.

Raw measurements/hashes/harness: temporary wave11-1420-probe-before/after.jsonl,
wave11-1420-delete-before-v2/after.csv, wave11-1420-delete-final-hashes.json and
Wave11CascadeProbe/Wave11DeleteProbe. The initial delete baseline without the final payload
verification is retained separately; the figures above use the final matching harness on both
versions. The local Windows results do not replace official quiet-host profiling.

## Measurements (#1669)

A physical-file probe measured Release on .NET 11 with four shared cores and a warm
file cache. Each version had five warm-ups and 13 measured opens per workload.
Each open started from the same crash bytes restored outside the timer. Timing
started before opening the handles and ended after
`TransactionRecovery.Analyze(journal, cancellationToken)`.
The writable open deferred its checkpoint. The timer includes the durable data flush
and excludes model preflight, scrub, checkpoint and disposal.

Both workloads used 7,000-byte records and 100 updates per bracket. For images,
each bracket changed one byte on 100 distinct pages sampled from 8,000 with seed
1669. The journal reached 50,143,085 bytes after 161 brackets. For deltas, each
bracket changed 64 bytes on each of the same 100 pages. The 4,296 brackets produced
429,600 updates and a 50,010,534-byte journal.

Times are milliseconds. Each column gives independent phase medians and the total
median with its full range. The phases need not sum to the total.

| Phase | Images before | Images after | Deltas before | Deltas after |
|---|---:|---:|---:|---:|
| Initialization, CRC and page planning | 15.961 | 17.726 | 33.078 | 22.530 |
| Select applicable pages | 0.467 | 0.607 | 0.035 | 0.033 |
| Remaining redo, checksum stamping and writes | 156.287 | 34.993 | 32.409 | 0.305 |
| Durable data flush | 26.460 | 22.307 | 0.699 | 0.478 |
| Page header scan | 6.759 | 6.349 | 0.113 | 0.110 |
| Transaction classification | 22.177 | 0.033 | 27.120 | 0.236 |
| Other open work | 0.601 | 0.567 | 0.234 | 0.259 |
| **Total** | **230.076** (200.234–270.511) | **84.343** (80.079–90.608) | **93.757** (92.679–109.246) | **24.315** (21.047–26.144) |

Verification and page planning already shared a scan before this change. The same
phase now includes building candidate pages and the transaction summary. Images
span two ranges, so the remaining redo includes replay of the second range. Writes
and durable flush dominate there. All hot pages fit in one range, so verification,
planning and applying the deltas dominate that workload.

The original base was unavailable. The yardstick assumes the starting tree was
already 2.1× faster for images and 1.6× for deltas, so a 5× goal requires about
2.4× and 3.1× more respectively. The **measured** median speedups over the starting
tree were **2.73×** and **3.86×**. Multiplying by the assumed factors gives
**5.73×** and **6.17×** against the base.

A separate check reversed the order of the two versions between two comparisons.
Each process again warmed up five times and measured seven opens per workload,
giving 14 measured opens per version. The same files and binaries gave these totals.

| Workload | Before, ms | After, ms | Measured speedup | Estimated vs base |
|---|---:|---:|---:|---:|
| Images | 196.685 (170.643–251.021) | 106.074 (96.482–118.009) | 1.85× | 3.89× |
| Deltas | 91.228 (89.222–97.289) | 24.583 (23.352–26.940) | 3.71× | 5.94× |

The image workload did not consistently reach 5× on the shared machine. The largest
variation came from redo and writes. Their median changed from 156.287 to 114.644 ms
on the starting tree and from 34.993 to 48.681 ms with grouped writes. The latter
still required a further 25.273 ms median for the durable flush. The delta workload
cleared the yardstick in both comparisons.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.
`LockManager()` is public; the parameterless `Create()` factory is removed. FIFO grant order, statement marks and deadlock handling are unchanged.

## Debugger inspection convention

Transaction debugger views filter private/internal coordination state. Reviewed public identity, sequence, isolation and state values may be projected; snapshot capture, prune-bound work, oldest-active scans, lock-taking counts and retry-clock/provider calls are omitted. The views do not enter a transaction, acquire a lock, refresh a snapshot or expose internal-only counters.

Concrete eligible types carry their own concise display and private nested DebugView at the end of the type; an effective inherited display/proxy pair is reused. Projections are public read-only members of that private view and never reveal private/internal data. Empty views use the constant type name. Debugger attributes and nested infrastructure add no public API, instance fields to existing runtime types, storage/wire format change or successful-path work.
