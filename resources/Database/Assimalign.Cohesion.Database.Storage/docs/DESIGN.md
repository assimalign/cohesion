# Assimalign.Cohesion.Database.Storage — Design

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
recognized by name in every model. Sql also recognizes its configured temp directory and
ancestors under the root, using Path.GetRelativePath's platform comparison; the other four
models have no configurable temp directory.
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

## Temporary space (#1789, #2167)

StorageTempSpace, StorageTempStatement, StorageTempRun, StorageTempRunReader,
StorageTempSorter, StorageTempSortReader and StorageTempPartitions are sealed public leaves.
The model owns one space and supplies a required free-space reserve delegate; Storage references
no model. StorageTempException carries an unprefixed message, a CK05 identity and the I/O cause.
Every engine keeps its space internal. Two kinds of data use it. SQL queries write their sorts,
hash tables and spools here for as long as the statement runs; OQL and GQL queries stay in memory
and keep their refusals. Transactions of all five models write the undo that no longer fits in
memory here, and those files live until the transaction ends (the
[Transactions design](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#temporary-files)).

A space fixes its engine quota after sweeping: an explicit nonnegative quota, or min(10 GiB,
floor(available volume bytes / 4)). Leftovers do not shrink the quota for the engine's lifetime.
The free-byte probe uses the actual directory volume (GetDiskFreeSpaceEx on Windows, including
mounted volumes and UNC shares; DriveInfo/statvfs on Unix), using the nearest existing ancestor
before lazy directory creation. A probe overflow means effectively unlimited free space.
An unavailable probe leaves quota zero until CreateRun retries successfully. A lease, sweep or
probe IOException (including PathTooLongException)/UnauthorizedAccessException warns and lets
the engine start; CreateRun retries all setup and refuses only that statement with CK05005 if
it remains unavailable. Every temporary
file create, read, write or close I/O failure, including ENOSPC, is CK05005 with its original cause.
Failed append/seal releases the run; failed reads permanently fail that reader, retaining ownership
with its statement. No temporary failure takes durable storage offline.

Every new physical page checks the statement quota, engine quota and live model-supplied reserve.
The space caches available bytes, refreshing outside Gate after 128 reserved pages
(1 MiB) or a sample age above one second (Environment.TickCount64). A would-be CK05003
re-measures once before refusing, so freeing disk after a refusal permits a later reservation.
Ordinary refresh uses TryEnter on _probeGate; a stalled probe lets other statements use the
stale sample with the engine's own reservations still subtracted; a stalled or repeatedly discarded
probe has no page-count or age bound on staleness. The before-refusal refresh may wait and accepts
its fresh value even when a release races it, treating that release as already reflected. A release
during an ordinary probe invalidates that sample and leaves the next reservation eligible to retry.
A close reflected in a sample before its release accounting can be credited twice until the next
accepted sample. The estimate subtracts
reservations since the sample and buffered unwritten pages present at the sample, crediting
releases after the sample. Other processes and database writes can consume
space inside that window; this is admission headroom, not an OS disk reservation.
Gate covers accounting and the statement/run registries only. Each run locks its own reads,
writes and disposal. Lock order is run lock, then _probeGate, then Gate, never the reverse;
no syscall, sort, merge or event callback runs under Gate. The internal pre-create fault hook
runs after directory setup, outside its monitor; creation rechecks disposal before opening.
Injected cancellation therefore cannot carry directory ownership into asynchronous cleanup.
Parent disposal snapshots registries under Gate,
then releases it before disposing children, continuing after close failures. Callers must not
hold a storage page latch across these calls. An unrelated statement can read, cancel, dispose
or create a run while another statement is blocked in page I/O.

The SQL engine reserves free space for each published database, counting at least one.
Each contributes its buffer pool capacity, journal cap and one reclamation bracket
(`SqlCopyBudget.BracketBytes(SqlTableReclamation.BatchSize, 0)`). For their sum plus 1 MiB,
`TempFreeSpaceFloor` reserves another quarter, rounded up, with a minimum addition of 1 MiB.
The result saturates on overflow. A refused spill preserves database headroom. An in-memory
engine uses the 1 MiB minimum because it has no journal on the temporary volume.
The other four engines count the buffer pool and the journal cap of each open database, plus the
same quarter (`DatabaseTempSpace`). They have no reclamation bracket. Their sum saturates as well,
so a journal limit of `long.MaxValue` leaves no room for temporary files.

Files are lazy, delete-on-close, sequential-scan and opened with FileShare.Delete only. The run
caches its handle once. A directory belongs to one spilling engine: two engines over one root
can start and open different databases; a second spill refuses with CK05005 and names
that each needs a directory of its own. The space adds no subdirectory for an engine; the caller
names the whole path. SQL uses `.cohesion-temp` below its root, or `TempDirectory`. The other
models have no option, so each uses the folder of its model, such as `.cohesion-temp/graph`, and
engines of different models can share a root. On Unix the space creates a missing parent with mode
0700 as well.
Startup releases its sweep lease immediately, keeping idle format preflights free of sidecars;
the first run reacquires and sweeps again, holding the lease until space disposal. Both the
lease path and temporary directory must have no LinkTarget; the lease path is checked again
after opening. Unix lease permissions are applied through its open handle. Windows opens the
lease with FileOptions.None and FileShare.Delete, and deletes its path before closing, so closing cannot
delete a symbolic link target. Unix keeps delete-on-close because runtime lock verification
uses it; a second exclusive open verifies flock before sweeping. Unsupported/disabled flock
warns once at startup when the directory exists, or at first failed use when it was absent,
preserves potential live files and refuses a later spill with CK05005. The Warning carries
the cause's exception type. Cleanup failures are counted without replacing the initiating error.
Sweeping removes only cohesion-<32 hex GUID>.ctmp, preserving other files/subdirectories.
TempFixture has crash and lease-probe modes; the latter retries at CreateRun and verifies the
coded refusal without sweeping when Unix locking is disabled.

Each logical record starts with a four-byte little-endian length. The writer divides
the opaque payload into consecutive fragments of at most 16,384 bytes. All but the last
are full. The remaining length identifies the last fragment even at an exact multiple.
There are no continuation headers, extra tail fragments or alignment gaps. The same
writer handles a contiguous record and the sorter's header, key and value spans.
Each fragment can cross pages. A run of N records therefore reserves
ceil((4N + sum of logical lengths) / 8160) physical pages, including any open tail.
The reader copies each chain into the caller's single destination sized by MaximumRecordLength.
RecordCount, prefix snapshots, saved positions and fixed strides describe logical records.
Cancellation is checked between pages and fragments. A failed writer releases its run,
and a failed reader leaves cleanup to the run or statement owner.
Empty records/runs are valid. The private version 3 format has a 32-byte header on each
8192-byte page. It contains the magic, version, page ordinal, used payload length at
bytes 16..17, first record-header offset at bytes 18..19, random 64-bit run identity
at bytes 20..27 and CRC-32C at bytes 28..31. The first offset is relative to the payload.
The writer stores 65535 on pages containing only a continuation from a preceding page.
The checksum covers the entire page with its checksum field zeroed.
Reads check version, ordinal, run identity, used length, checksum, record boundaries and EOF
before publishing buffer positions. Any read exception after argument checks permanently fails
the reader; later calls raise CK05004 with a previous-read-failed message and without I/O,
damage events or damage counters, even after cancellation before consuming bytes.
OpenPrefixReader(memoryGrant) captures a growing run's current record count, byte end and
record widths under its writer lock. The cursor reads the active tail under the same lock.
Once the writer flushes that page, later seeks read and verify its disk image. Later appends
cannot extend this cursor's seek bounds or change its required destination size. Recursive
working tables use these independent prefixes while the next generation is still arriving.

StorageTempRun.Position saves an opaque record boundary before Append. OpenReader(memoryGrant, position)
and Seek(savedPosition) validate the destination on the next read. The reader starts at the
destination page's recorded first header and follows length prefixes up to the requested
byte. For equal-width records it checks the stride directly. This takes at most one page
of framing work even when earlier records span several pages. Seeking inside a length
prefix or payload makes the next read raise CK05004 and permanently fails that reader.
Seek readers validate each visited page's identity, ordinal, used length and checksum,
plus the tail and EOF. Unsealed/disposed runs refuse, and out-of-range positions or
insufficient grants fail argument validation.
SeekFixedRecord(ordinal) supports fixed-width runs such as a window partition's position
index. It verifies equal record widths before translating an ordinal into a boundary.
Both operations allow seeking to EOF and preserve a prior read failure.
This disposable format is independent of durable storage format 6 and its physical index-owner
directory. Temp runs allocate separate files, never owner pages or free-space-map entries; owner
retirement never sees or reclaims temp runs, and temp cleanup never changes the owner directory. No
WAL, MVCC, recovery or StorageBufferPool participates, and no durable I/O counter moves.

Keys encode direction, collation and NULL placement; a unique Int64 input ordinal breaks ties.
The sorter uses a grant of at least 64 KiB, an explicit maximum framed record (key + value + 16)
and a grant-minus-32-KiB workspace. Its separate 8-KiB output page and bounded 64 * FanIn run
directory fit the rest; one directory slot is reserved for merge output.
FanIn = min(16, floor(workspace / (8192 + maximum record))), at least 2.
Create and CreateWithSortedPrefix overloads accept maximumOpenRuns (at least FanIn + 1),
reducing the directory and merging sooner; the ordinary overloads keep 64 * FanIn. SQL
uses 64, or 32 for a hash join build sorter, including a merge-output slot. The ceiling is exercised by a counted 20,000-row
test; concurrent sorts/results still add up across the process. Runs accumulate during
generation until the directory is full apart from that output slot, then the FanIn smallest merge
repeatedly until the directory is at most half full.
CreateWithSortedPrefix writes a caller-sorted prefix before allocating the arena. The caller
releases its original rows as enumeration advances; framing is written from three spans
without an additional record-sized scratch array. Prefix ties precede subsequent appends.
Complete flushes and merges
the smallest remaining runs down to FanIn (at most eight when actual records exceed grant / 64,
leaving room for a decoded consumer row), doing the partial group first to minimize writes
(Huffman-style); the global input ordinal makes merge-tree shape irrelevant to stability. It returns
StorageTempSortReader owning those runs; the final heap merge runs in MoveNext without a new
output file. At most FanIn initial runs write each row once. The reader retains count times
(8 KiB + actual maximum record) and Complete releases the rest of the workspace. It refills the previous
winner at the next MoveNext, preserving borrowed Key/Value until then. An exhausted owned input
immediately closes its reader and run, returning quota as the merge proceeds; a close failure is
counted without failing MoveNext. Reader
disposal deletes its remaining inputs; statement disposal also closes them. OpenReader forks
an unstarted owning final reader into independent nonowning cursors. Forking discards the
template workspace and prohibits starting that template; it remains the file owner until
all consumers finish. A fork releases only its own buffers, so rewind/concurrent delivery
never deletes another reader's input. BufferBytes states the required read workspace.
StorageTempSortPrefixTests pins its two-run physical peak exactly at 212,992 bytes.
Statement PhysicalBytes/PeakBytes expose live and peak reservations.

For a key-only sort, equal keys have indistinguishable empty values. The sorter omits
the 16-byte sort frame on disk for leading bare keys. The run records their count.
The reader reconstructs the frame in its existing head buffer, giving those ties
priority over any later nonempty values. Once values appear, the sorter writes full
frames with input ordinals. Arena width, fan-in and run selection still account for
the full frames. SQL uses this layout to merge packed hash join records directly.

An exclusive merge consumes these compact runs one page at a time. Before reading
the next page it uses the exhausted buffer to move the tail into the vacated slot
if the tail is still ahead. It truncates the file by one page before releasing the
physical reservation. For N original pages, logical page i now lies at physical
min(i, N − 1 − i) when needed. Page identity and CRC still refer to logical i.
The reader validates that page as usual. The last page closes with the run.
Disposal after failure releases just the remaining physical pages. Forked cursors
always retain immutable files until their owner closes.
RecordsWritten/KeyComparisons are internal test counters; two input sizes
bound merge depth and write growth, while differential cases cover several grants and levels.
Hash partition instances require serialized use. Partitions are lazy files selected by hash
modulo count; their grant covers an 8-KiB writer plus 512 bytes bookkeeping per partition.
Consumers own skew/repartition policy and match flags.

Reference behavior, without copying code: PostgreSQL balanced k-way sorting
(src/backend/utils/sort/tuplesort.c:15-42), on-the-fly final merge (tuplesort.c:161), private BufFile
buffering (src/backend/storage/file/buffile.c:71-104), pre-write quota checks
(src/backend/storage/file/fd.c:2251-2274), startup availability (fd.c:3316-3318), and owner-only
file/directory defaults (src/common/file_perm.c:19-20; src/include/common/file_perm.h:38).

Temp data is **unencrypted**. On Unix after a kill, and on every OS after power loss, row data
can stay on disk until an engine next opens that directory. Windows process exit deletes
delete-on-close runs; OS-level backups of RootPath can capture live temp files. Unix creates
new directories 0700 and run/lease files 0600, deliberately stricter than data-file permissions,
and refuses group- or other-writable directories. On Windows an explicit directory keeps its
inherited ACL. File-engine option checks reject a first segment a database could take
(a leading dot is safe) below RootPath
and any link component below the root. Encryption at rest must cover these files when it arrives.

Limits: peak disk is bounded by compact data pages (including the 4-byte run prefix per sort
frame), plus the largest intermediate merge, plus one 8-KiB rounding page per initial run
(and one output page). This is not a
(1 + 1 / FanIn) bound: at 2 * FanIn - 1 equal runs, the largest merge includes FanIn runs,
giving a ratio of 1 + F / (2F - 1), where F = FanIn, before page rounding. Seventeen 52,608-row runs of 1,020-byte sort
frames finish inside a 1-GiB quota; a late larger merge can still need more headroom.
At FanIn 3, 2,000 equal 216-row runs (51.7 MiB) measured 6.9535 times input writes at depth 7;
500, 5,000 and 20,000 runs measured 5.7720, 7.8458 and 9.2722 times at depths 6, 8 and 10.
At most 64 * FanIn run handles are live per sorter (1,024 at FanIn 16), plus the directory lease;
concurrent statements add up. File handle exhaustion (EMFILE) surfaces as CK05005 and releases
the failing sorter's owned runs. EMFILE is process-wide, so other opens in the process can fail
while a sort is at the limit. FileStream objects, handles, paths and statement run-registry entries
are outside the fixed-buffer grant and grow with the live run count. No handle virtualization is introduced. SQL's root consumer can additionally own a staged input/output run. Failed closes return accounting but credit
only unwritten pages as free headroom, since disk reclamation was not confirmed.
The arena is allocated for the full grant at creation after any sorted prefix is drained.
Final readers use actual record sizes, and wide records cap the final fan-in at eight;
growing the arena on demand and multi-page input buffers remain unimplemented. A record
over the declared maximum is a coded CK05006 refusal. The quotas of the engine and of the statement
bound capacity; capacity depends on encoding width, page rounding and merge shape; SQL completes ten
grants of compact ASCII rows at a quota of four grants (see DIALECT), while wider encodings can
refuse earlier.

| Code | Temporary storage condition |
|---|---|
| CK05001 | Engine physical-byte quota exceeded |
| CK05002 | Statement physical-byte quota exceeded |
| CK05003 | New page would cross the engine free-space reserve |
| CK05004 | Temporary page/record damaged, or reader previously failed |
| CK05005 | Temporary space unavailable, including lease, probe, sweep and file I/O |
| CK05006 | Encoded sort record exceeds its declared maximum |

The Storage EventSource owns exact process counters even without listeners. Events 21
TempSpaceBytes (Verbose, deltaBytes/currentBytes), 22 TempSpaceRefused (Verbose, code), 23
TempSpaceUnavailable (Warning, code/exceptionType) and 24 TempSpaceDamaged (Error, code) use Keywords.TempSpace
(0x10); callbacks run outside Gate. Counters: current-temp-bytes (gauge), temp-pages-written-per-second,
temp-refusals-per-second (including CK05005 and CK05006) and temp-damage-per-second (rates). No path, key or row enters events.


## Bracket commit failure injection (#1726)

The internal TransactionCommitting observer runs before commit journals a page or ends the bracket.
Graph's foreign tests bind its setter with UnsafeAccessor and require an active bracket and exact
callback counts. A thrown callback therefore exercises the normal physical rollback and model
compensation path without taking storage offline or introducing a public test surface.

## Checkpoint accounting and unsafe-storage failures (#1447)

`JournalBytesSinceCheckpoint` excludes the last completed checkpoint's own record, and
`IsCheckpointDue` uses that count for its size test. A checkpoint-only journal is never due,
even with a one-byte threshold; appends still trigger the existing once-per-cycle wake.
The count is advisory across a concurrent checkpoint and introduces no journal-format change.

Journal frame writes, drains and flushes fence on
failure, including ENOSPC or an exception before the provider reports any written byte: the
medium outcome cannot be proved. Unconfirmed commit waits, failed durable data-file flushes
and failures after issuing a checkpoint header-slot write retain their fences. Engine-wide
write-back/checkpoint/write-ahead-flush/version-purge failure windows and the repeated
failed-checkpoint journal limit retain their offline policies; so do post-commit publication
faults and interrupted open-time recovery. A read error or a prepared-page write refusal alone stays
online.

## Maintenance due hints (#1279)

Storage.HasPendingCommits reads the grouped durability gate's requested/durable LSNs under its
short monitor without performing I/O. Storage.DirtyPageCount reads a resident dirty-page count,
including pinned pages, in constant time. Each buffer entry serializes dirty/clean version
transitions with a short entry monitor and adjusts the count once per clean/dirty transition;
writing an old image cannot clear a concurrent change. Pool operations may enter that monitor,
but dirtying a page never enters the pool monitor, and neither monitor spans device I/O for
these hints. Recycling clears its entry's contribution before reuse. These are advisory due
checks for all five model workers, not guarantees that a following operation will find work.
They expose no buffer entry, lock or internal component type and preserve durability ordering.

## Cancelable recovery and engine fences (49a)

The protected `OpenExisting` accepts cancellation, observed during journal initialization, each
physical recovery pass and the page-header scan. Replay retains its journal until completion,
so cancellation can safely replay from the same records on the next open. Atomic checkpoint work
is allowed to finish once entered. SQL also passes cancellation through its logical transaction
classification and scrub. If that scrub is interrupted after committing a batch, it fences the
unpublished storage with `StorageOfflineCause.RecoveryInterrupted` before disposal; ordinary
shutdown must not checkpoint away the remaining classification records. The original cancellation
or recovery error still reaches the caller. `ProvisioningFailure` is the other new engine cause:
in-memory publication failed after a catalog commit and recovery must decide the published state. Both reuse the
existing offline write fence and add no new events or on-disk storage format.

`HasOwnerPages(ownerId)` is a constant-time data-page allocation query beside `GetOwnerPages`.
`GetOwnerIndexPageCount(ownerId)` probes the separate index directory with the same constant-time,
allocation-free contract (#1808). Retirement checks both directories before removing an intent;
a short release batch cannot prove that the physical owner is empty.
It reads the native owner directory without loading a page or copying its ids. The existing
owner-scoped iterator snapshots the entire directory before its first `MoveNext`, so it is not
a bounded presence probe. Final-slot deletion, commit, rollback and recovery maintain the same
directory; retained versions keep a chain populated. SQL uses this query to classify deferred
work without adding table-size work to Build. No model metadata or new interface enters Storage.

The physical layer of the Data Platform kernel (area architecture:
[docs/resources/Database/DESIGN.md](../../../../docs/resources/Database/DESIGN.md) §3.2). This document records the design
decisions that shape the storage model; the program-level requirements it satisfies are
R1 (ACID), R3 (shared kernel), and R6 (NativeAOT) in the area design.

## Design intent

One model-agnostic physical substrate: fixed-size pages, a pin-counted buffer pool, a
slotted-page record layout, and a write-ahead journal. Model engines bring *layouts*
(what bytes mean inside a page body) but never their own paging, caching, or logging.
The guardrails that keep this layer trustworthy are structural: every page load is
checksum-verified, every write-back is checksum-stamped, and durability flows through
the journal only — there are no side files.

## Type shape: one abstract base, sealed everything else (#1257, #1258)

The storage API follows the [Database type-shape rules](../../../../.claude/rules/database-area.md#type-shape).

- **`Storage`** is the one abstract base, and a variant set: its five leaves (`SqlStorage`,
  `KeyValueStorage`, `GraphStorage`, `DocumentStorage`, `BlobStorage`) live in the model
  storage assemblies, so the constructor stays `protected` and the type carries the deviation
  marker. Its public members are non-virtual, and none is abstract: `Model` is fixed per
  storage, so the leaf passes it to the constructor and the getter reads a field (rule 6).
- **`StorageJournal` is one sealed type.** It had one leaf, `StreamJournal`, in this assembly,
  and no test or other assembly derived from it, so the audit phase 2 owed it (after #1236's
  journal format settled) found no second variant to justify a base. The leaf was folded in:
  the medium operations (frame writes, flushes, the read scan, truncation, the positional read
  of a spilled pre-image) are private members. Its deviation marker went with the base. It has
  **no public constructor** (rule 1, owner decision 27 of 2026-10-06): the former leaf's three
  constructors became `StorageJournal.Create` overloads over a `Stream`, a `StorageStream` or an
  `IFileSystemFileHandle`, each refusing a null medium and a stream it cannot read, write and
  seek, and the file factories keep their `StorageJournal.FromFile` name, which says what they
  open, as `StorageStream.FromFile` does. `Storage` builds its own journal through
  `Create(Journal, leaveOpen: true)`.
- **The sub-components a public `Storage` member returns are sealed public types** with
  internal constructors: `StoragePageManager` (`Storage.PageManager`), `StorageFreeSpaceMap`
  (`Storage.FreeSpaceMap`), `StorageUnitIterator` (`Storage.GetUnitIterator`) and the
  `StorageUnit` struct it yields unboxed, `StorageTransaction` (`Storage.BeginTransaction`) and
  `StoragePageHandle`. Indexing, the model catalogs and stores, Transactions and Sql call
  through them in other assemblies, so they cannot be internal, and every call on the per-page
  and per-record paths is now direct. The page manager is not disposable: the storage owns
  it, and its former `Dispose` did nothing.
- **`StoragePageLatch` is sealed with a public parameterless constructor** (owner decision 61). Indexing
  creates one per tree and passes it to the latched page-write overloads, so it is public; its
  creation order, its owner check and its waiter count are internal (#1371, "No reader sees a
  rollback's restore half done"). The restore sequence a record read confirms against lives on
  the internal buffer-pool frame, so the fix adds no other public surface.
- **`StorageStream` is a sealed public adapter.** Its existing stream and handle constructors,
  file factories and public operations retain their ownership, positional-I/O and durability
  contracts. No shipped or test type derives from it; subclasses would bypass the concrete
  storage boundary. The free-byte map's private heap entry uses an explicit constructor and
  retains the same fields and one entry per registered page.
- **The buffer pool is internal.** `Storage.BufferPool` returns the internal
  `StorageBufferPool`; only the storage and its own tests read it.
- **The unused `IStorageBackupManager` and `IStorageRecoveryManager` placeholders were
  deleted**: neither had an implementer or a caller. Backup and recovery are members of
  `Storage` itself (open-time recovery, checkpoints), not separate managers.

A test that used to intercept a non-virtual member by re-implementing `IStorage` or
decorating `IStorageJournal` now uses a hook on the type that makes the call (the
transaction coordinator's internal test hooks), never protected surface on `Storage`.

## Cancellable structure reads (#1542)

Cancelable latch acquisition checks the token between approximately 10 ms waits; a
non-cancelable token blocks indefinitely until it can acquire the shared hold.

StoragePageLatch.EnterRead(CancellationToken) observes cancellation while a writer or physical rollback owns the structure latch. Cancellation takes no shared hold, including the race where acquisition succeeds as cancellation arrives. The existing un-tokened API remains unchanged. B+Tree batches use this overload; lock order stays transaction locks -> tree latch -> page pin/pool monitor, with no awaits under the tree latch.

## The page model

`Page.AsSpan` and `AsBodySpan` validate a single snapshot of the overflow body length
before constructing a span (#1162), including over caller-owned memory. The owner default
is to throw `StorageCorruptionException` with the page id for a length outside
`0..Page.Size - Page.HeaderSize`; clamping could silently change the meaning of damaged
content. Pool loads reuse the same check with the physical page id. Multi-page overflow
storage remains reserved: `OverflowSize` currently means the body length inside one
8 KiB buffer. The pointer constructor requires that full buffer; its length-taking overload
rejects undersized caller memory before reading any header, and ignores extra bytes.
A default page's span accessors throw `InvalidOperationException` before dereferencing.
The memory-safety goal is shared with Neo4j's bounded cursor access
(`community/io/src/main/java/org/neo4j/io/pagecache/impl/muninn/MuninnPageCursor.java:517-533`);
Cohesion throws immediately rather than deferring the cursor's out-of-bounds flag.

- **8 KiB pages, 96-byte header.** The header layout (`Page.Header`) is an explicit
  struct persisted on disk, so field offsets are a wire contract: id (0), LSN (8),
  checksum (16), flags (20), type (21), slot count (22), free-data end (24), overflow
  size (28), reserved nonce/MAC space for encryption at rest (32–63), then the
  owner tag (64) driving per-owner record chains (72–95 reserved).
- **Free and reclaimed pages (format 6).** `PageType.Free` is zero and only an
  entirely zero-filled page may carry it. Freed pages use `PageType.Reclaimed` (10), retain
  checksummed metadata and rebuild the free-space map at open. Before classifying either
  kind as reusable, open reads the whole page and validates it: a zeroed first sector of a
  live page cannot silently remove that page from its owner or expose it to allocation.
- **Page LSN.** Every page carries the LSN of the journal record that last modified it
  (in storage format 6, its full page image or its last committed delta, a bracket's
  uncommitted changes carrying none). This is the hook for the write-ahead rule (a page may
  not be written to the data stream until the journal is durable up to its LSN), for rule F
  (a page at or below the last checkpoint's LSN is imaged on its next change), and for
  ordered recovery (a delta names the LSN it applies on top of, "Recovery replay rules").
- **Checksums on every read path.** CRC-32C over the full page with the checksum field
  zeroed (storage format 2, "Checksums" below). Stamped centrally in the buffer pool's
  write-back (the only path to the data stream), verified centrally in the buffer pool's
  load (the only path from it). A stored checksum of zero is accepted only for an entirely
  zero page. A computed CRC of zero is stored as `0xFFFFFFFF`, reserving zero for
  uninitialized pages; page 0 is outside the pool and retains its separate checksums.

### Page 0: the identity block and two alternating header slots

`InitializeNew` reserves page 0 and extends the data file to two pages. It writes
the empty owner-zero data page at page 1, flushes, writes the identity and
generation-one slot at page 0, then flushes again. The journal receives no
record until both flushes succeed. Synchronous and grouped durability sync each
flush. With `None` the writes are drained without a durability guarantee. Under
durable policies a verified header proves that the first data page reached the
medium before the header. The [restart rule](../../Assimalign.Cohesion.Database/docs/DESIGN.md#interrupted-create)
uses that evidence even when the file has been cut short.

Each checkpoint counts complete pages from the file length just before the
data flush that precedes its slot. A page id returned to the free-space map
after a refused allocation may lie beyond the end of the file. Counting it would
make an intact file appear short. Open reconstructs the map from the actual file.

`StorageHeaderSlotFormat` in the shared `JournalFormat` module lets Storage and model
creation checks verify a slot from page-zero bytes. Both require the slot magic, a valid
CRC-32C, a positive generation, non-negative floors and a consistent anchor description.
Storage also checks the identity, reads the referenced anchor chain and checks journal
coverage after a read failure. Storage decides which checkpoint is usable. SQL and
KeyValuePair read the slot ranges individually to check creation and propagate a read
failure unless the other slot proves that the creation checkpoint finished.

Open reads page 0 in two independent 4 KiB halves (#1270), completing short reads within
each half. An `IOException` or `StorageIOException` (including a premature zero-byte read)
invalidates that whole half, including any partially read bytes. If no slot verifies,
open rethrows the first read failure because the unreadable half may hold the only
valid slot. With both halves readable, two invalid slots in a recognized storage file
mean page-0 corruption (`CK06003`). A recovered leading half uses deferred identity
repair on the next slot-0 write. This extends the existing self-contained-header design
from Voron (`src/Voron/Impl/FileHeaders/HeaderAccessor.cs:71-86`) to a sector read failure.

After any half-page read error, a valid other slot is accepted only if the verified journal
still covers that generation: its first retained LSN is at or below the slot's `LsnFloor`,
or it retains a checkpoint record indistinguishable from that generation's: at `LsnFloor + 1`
with the same complete anchor. A newer idle checkpoint with the same floor and anchor matches
too; equal floors mean no journal records were discarded between the two generations, so only
the newer generation's higher `SequenceFloor` (reservations that stamped nothing) is lost.
Checkpoints retire their entire prefix, so this record must be first. The proof
runs before recovery writes any pages. An empty/torn prefix, or a newer checkpoint with a different floor or anchor,
proves nothing. Open then rethrows the header read error without writing either file.
Every accepted fallback emits Warning `HeaderReadFallback` (18), including
consecutive opens; a device degradation must not silently roll back the checkpoint anchor
or sequence floor. `StorageHeaderReadTests` exercises both slot orders, journal restart,
empty journals, both coverage proofs, warning payloads, rows and sequence monotonicity.

The page-header scan cannot cheaply reconstruct the sequence floor: the shared 96-byte
header carries an LSN and owner, but no transaction sequence, and record bodies are opaque
model data. Interpreting version stamps here would cross the model boundary and still miss
reserved sequences with no rows. Sequence assignment therefore resumes above the verified
header floor and the retained journal's maximum; the coverage proof prevents accepting an
older floor after a newer checkpoint has discarded its journal witnesses. No disk layout or
format version changes.

`StorageFileHeader` sits in the **body** of page 0, after the standard 96-byte page header,
not at file offset 0. An earlier draft overlaid it on the page header, which made page 0
un-checksummable and un-typed. Storage format 2 (#1251) splits what page 0 holds by how
often it changes:

```
Page 0 (8 KiB)
┌──────────────┬──────────────────────┬──────────┬────────────┬──────────┬────────────┐
│ page header  │ StorageFileHeader    │ reserved │ header     │ reserved │ header     │
│ 0..96        │ 96..352 (identity)   │ ..512    │ slot 0     │ ..4608   │ slot 1     │
│              │                      │          │ 512..4096  │          │ 4608..8192 │
└──────────────┴──────────────────────┴──────────┴────────────┴──────────┴────────────┘
```

- **The identity block** (magic, format version, page size, model, storage id, creation
  time, name, and its own CRC-32C) is written when the file is created. Magic and format
  version stay at page offsets 96 and 100 in every format, which is what lets the format
  fence read them before anything is verified ("Storage format 2 and the format fence").
- **Two header slots** carry everything that changes: the generation counter, the LSN floor,
  the transaction sequence floor, page counts, the modification time and the checkpoint
  anchor, plus a copy of the identity block, each slot under its own CRC-32C. Each slot is
  3,584 bytes, seven 512-byte sectors that share no sector with the other slot or the
  identity block, and each lies inside one 4 KiB block.
- **A header write goes to the slot that does not hold the newest generation**, as
  generation + 1, rewriting only that slot's bytes (a positional write, not the page). It is
  made durable before it counts: only once the data flush after it returns does the storage
  treat the slot as the newest, so the next write goes to the other one. A crash at any
  point leaves at least one slot whole, and open picks the newest slot whose checksum
  verifies. A slot whose write tore fails its checksum — unless every sector that differed
  landed, in which case it is the complete new slot.
- **The sector assumption, and why each slot copies the identity block.** The torn-write
  model is old-or-new per 512-byte sector: that is what the slots' sector alignment rests on.
  The identity block shares slot 0's 4 KiB block, though, and a drive with 4 KiB physical
  sectors that emulates 512-byte ones (512e) turns a slot-0 write into a read-modify-write
  of that whole physical sector; power lost during it can leave the sector unreadable or
  garbage — page header, identity block, magic and format version included — while slot 1
  is intact. So each slot carries a copy of the identity block, the way each of Voron's
  header files is self-contained and restored from the other when it does not verify
  (`HeaderAccessor.cs:71-86`). When page 0's identity block fails its magic or its checksum,
  open takes the identity from the newest valid slot, and the next write to slot 0 rewrites
  page 0's whole leading 4 KiB block (page header, identity block, slot 0) in one write. The
  repair waits for a slot-0 write because writing the identity block beside a slot-1 write
  would put the newest slot, slot 0, at risk of the very loss the copy guards against. If
  both halves were read and neither the identity block nor a slot verifies, open rejects
  the file as unrecognized when its magic is wrong and reports corruption otherwise.
- **Page 0 never enters the buffer pool**, and its page-level checksum is zero ("never
  stamped"): a slot write changes only the slot, so a page checksum would be stale after
  every header write. The identity block and the slots carry their own checksums instead.
  The page manager enforces it: it reserves page 0 in the free-space map and refuses to pin,
  overwrite-pin or free it (`StorageIOException`), so a damaged page reference — a B-tree root
  id, a graph record — cannot reach the file header through `GetPage` or
  `Storage.OpenPageForWrite`, and recovery never replays a journal image onto page 0. A
  pooled copy would be stale after the next header write, and a write-back or replay of it
  would roll both slots back.
- **Tested by tearing.** The test crash simulation (`CrashSimulationStream` with a shared
  `CrashPoint`) loses power at a chosen write and keeps a durable prefix of k 512-byte
  sectors of it. `StorageFormatTests` tears a slot write after 0, 1, 3 and 6 of its seven
  sectors and opens from the previous generation each time (and from the new one when all
  seven landed); with both slots damaged the open fails as corruption. It also destroys
  page 0's leading 4 KiB block (zeros, then random bytes) and opens from slot 1, and checks
  that the identity block is rewritten with slot 0 and never with slot 1.
  `StorageHeaderPageAccessTests` covers each page-0 guard.

Page 0 used to be one page rewritten in place at every checkpoint and checksum-verified at
open, so a torn 8 KiB write (an 8 KiB page is sixteen 512-byte sectors, and power loss can
leave some written and others not) made the file set unopenable — and since #1226 page 0
carries checkpoint state the journal cannot replace. RavenDB's Voron alternates its header
files the same way: `Initialize` reads `headers.one` and `headers.two`, keeps the valid
ones and takes the higher `HeaderRevision`, and `Modify` writes `HeaderFileNames[_revision & 1]`
(`src/Voron/Impl/FileHeaders/HeaderAccessor.cs:44-99, 177-196`). PostgreSQL instead keeps its
single `pg_control` copy within one 512-byte sector so that one write is atomic
(`PG_CONTROL_MAX_SAFE_SIZE`, `src/include/catalog/pg_control.h:284-290`); the checkpoint
anchor is far larger than a sector, so Cohesion double-buffers.

## Storage format 6 and the format fence

`StorageFileHeader.CurrentFormatVersion` is 6. It covers page and slot checksums,
journal version 6, the identity block and alternating header slots of page 0,
the persisted LSN floor and the chained checkpoint anchor.

- **The fence reads the raw bytes first.** Open reads magic (page offset 96) and format
  version (100) from the raw page-0 bytes before it verifies any checksum. With the magic in
  place, any version but the current one is refused with `StorageFormatException`, whose
  message leads with `CK06001`, names the version found and the version supported, and
  points at #1152 (export with the engine that wrote the file, or open it with the newer
  engine). Only then are the slots' and the identity block's checksums verified. A wrong
  magic is "not a storage file" (`StorageIOException`) unless a header slot verifies, in
  which case page 0's leading block was destroyed and the slot's copy of the identity block
  stands in for it (its own format version fenced the same way; "Page 0" above). The order
  matters because the checksum algorithm is itself part of the format: a format-1 file fails
  every CRC-32C, and checking that first would report a version mismatch as corruption.
  PostgreSQL's `ReadControlFile` does the same — "complaining about wrong version will
  probably be more enlightening than complaining about wrong CRC" — checking
  `pg_control_version` before the CRC (`src/backend/access/transam/xlog.c:4507-4544`).
  `StorageFileHeader.IsValid()` is exact (magic and exactly the current version) where it used
  to accept any positive version.
- **Engines name the database.** Every model engine catches the refusal around its storage
  open and rethrows it with the database's name, as it already does for an index-format
  refusal. The SQL server forwards the format exception to the client.
- **Journal frames are fenced too.** A frame whose length, cycle and CRC-32C verify but whose
  version byte differs from 6 raises `StorageFormatException` with the frame position.
  Silently stopping there could drop a commit. The ordinary page-0 fence refuses older file
  sets before interpreting their journal. There is only one frame codec.

### Page integrity

Storage format 6 separates checksummed reclaimed pages from zero-only uninitialized pages and
requires a checksum on every nonzero pooled page. The open scan checks the full bytes of
free/reclaimed pages and pages whose stored checksum is zero before trusting their header.
This follows PostgreSQL's `PageIsVerified` all-zero exception
(`src/backend/storage/page/bufpage.c:148-152`): an apparently new header alone cannot prove
that the whole block is empty. `StoragePageIntegrityTests` covers a zeroed first sector,
a missing checksum, a false free header with a matching checksum, legitimate reclamation
and an all-zero extension page. `StorageCorruptionException.Code` is `CK06003` and its
`PageId` identifies page-scoped damage; engines translate it to the database boundary.
`StorageCorruptionException.Find` searches inner chains and all aggregate branches with an
iterative, cycle-safe walk, so deeply wrapped integrity failures and shared aggregate branches
receive the same engine translation as direct failures.

Invalid UTF-8 in the database name of a verified identity block is `CK06003` on
page zero. A malformed UTF-8 field name in `StorageTuple.FromBytes` raises the
same code without a page location. Tuple field values remain opaque bytes.

### Checksums

A stored page checksum reserves zero for entirely zero pages by mapping a raw CRC of zero to
`0xFFFFFFFF`. This aliases raw CRC values `0` and `0xFFFFFFFF`; the escape is symmetric on
write and verification but is not collision-free. PostgreSQL likewise reduces its page-checksum
space to avoid zero (`src/include/storage/checksum_impl.h:196-199`).

Pages, journal frames, the identity block and the header slots use CRC-32C (Castagnoli,
reflected polynomial `0x82F63B78`, initial value and final XOR `0xFFFFFFFF`) through
`System.Numerics.BitOperations.Crc32C`, eight bytes per step: the CRC32C instruction on x64
(SSE4.2) and ARM64 (the CRC32 extension), a software table elsewhere, all NativeAOT- and
trimming-safe with no package. Each word is read little-endian, so a checksum is the same on
every host. On Windows ARM64 the byte-at-a-time IEEE table spent 27–30 µs on an 8 KiB page,
most of a page touch's CPU cost (#1236). PostgreSQL uses CRC-32C for its WAL records
(`xl_crc`, `src/include/access/xlogrecord.h:49`) and its control file
(`src/include/catalog/pg_control.h:281`), with SSE4.2 and ARMv8 paths
(`src/include/port/pg_crc32c.h:44, 117`). A page checksum folds the page's own four checksum
bytes as zeros (`Crc32C.AppendZeros`) rather than copying the page; `Crc32CTests` pins that
path to the CRC of the page with its field zeroed, the RFC 3720 B.4 vectors and the
`123456789` check value, and every length from 0 to 9,000 bytes at all 8 alignments against
a bitwise reference (run incrementally, one byte at a time, so every prefix costs one pass).

For large inputs the checksum loop interleaves three independent 512-byte blocks. The first
starts with the incoming state and the others with zero. Before the final XOR, appending a
block advances the incoming CRC through 512 zeros and XORs in the zero-seeded block CRC.
Four byte lookups implement that advance. The ordinary loop consumes the remainder. This
hides instruction latency on page images while preserving the checksum and format.

Blob and Documents use the shared `Crc32C` for complete content in chain order. Their
catalogs store the CRC directly, so an empty blob has checksum zero. The
[x64 Linux measurements](#content-checksum-measurements) cover page checksums, content
throughput and verified engine reads.

## File handles, positional I/O, and durability

Storage file opening accepts an `IFileSystem`; omitting it selects the physical
file system. Data, backup, and journal files are opened with `OpenHandle`, which
returns the explicit `IFileSystemFileHandle` contract. To report a failure to create
or open a file as I/O, `StorageFileSystem.OpenHandle` wraps a `FileSystemException`
in an `IOException` with the same message and the original exception as its cause,
and lets other exceptions pass through. The buffer pool and recovery
pass page offsets to its positional reads and writes through `StorageStream`.
Their I/O does not depend on a shared stream cursor; the pool's existing locking,
page layout, and write-ahead ordering remain unchanged.

Durability follows the handle through composition: the storage journal retains
the `StorageStream` durability contract and forwards a durable request to
`IFileSystemFileHandle.Flush(durable: true)`. Capability comes from
`SupportsDurableFlush`, never a runtime stream type. This fixes **#1018**: wrapping
a physical handle cannot silently turn the journal's durable flush into an
ordinary buffered flush. The physical handle implements that request with
`RandomAccess.FlushToDisk`.

The dependency direction keeps the physical implementation as the default behind
the file-system contract:

```mermaid
flowchart LR
    Storage["Database.Storage"] --> Contract["FileSystem — IFileSystemFileHandle"]
    Storage --> Physical["FileSystem.Physical — default"]
    Physical --> Contract
```

**Durability follows the storage.** `Storage.SupportsDurableFlush` requires both
data and journal handles to support durable flushing: checkpointing cannot safely
discard a durable journal before its data pages are durable. Backups are separate
from the commit/checkpoint path. `ConfigureCommitDurability` derives an unset choice
as `Synchronous` for capable storage and `None` otherwise. An explicit `Synchronous`
or `Grouped` choice on unsupported storage fails at engine open, naming the storage
and the setting. Model factories resolve the default before initialization and
recovery; engines validate their explicit options before serving the database.

Low-level durable journal operations still throw `NotSupportedException` on
unsupported handles, rather than silently downgrading the request. Reading existing
journal bytes does not advance `DurableLsn`: only a completed explicit durable flush
does. Reopening live memory or an operating-system cache is not durability evidence.

Constructors accepting an ordinary `Stream` explicitly provide **no durability**,
even if that stream happens to wrap a physical file. Such callers must use the
handle overload to carry the contract. `StorageStream.FromInMemory()` is likewise
non-durable. Tests of recovery ordering use explicit simulated durable handles;
that fixture contract models persistence across their simulated crash rather
than claiming that production memory is durable.

The regression gate observes the durable flag on a recording handle around the
real physical handle used by the composed storage journal. A reopen or simulated
crash assertion alone cannot prove this request: operating-system buffering can
preserve bytes even when no durable flush was issued.

## The buffer pool

Pin-counting with RAII handles (`StoragePageHandle`): a page cannot be evicted while
pinned, dirty pages are written back (checksum-stamped) before eviction, and handles
release their pin on dispose. Contrast with a `Memory<byte>`-pooling design: pages are
*pinned* buffers exposing raw pointers because the slotted-page and header structs
are `unsafe` overlays — the pool guarantees pointer stability for the handle's lifetime.

- **Buffers live on the pinned object heap** (`GC.AllocateArray(..., pinned: true)`),
  not behind `GCHandle`s. A pinned-heap array never moves and stays valid while anything
  references it — the entry, and through it every handle — so no code path can release
  a pin out from under a live pointer. Disposing the pool drops its bookkeeping and
  nothing else; a handle that outlives its pool still points at live memory. (With
  `GCHandle`s, disposing the storage while an iterator held a page freed the pin, after
  which the GC was free to move the buffer under the iterator's pointer.)
- **A handle releases the pin it took.** Disposing a handle unpins its own entry, not
  whatever is resident under the page id, and disposal is idempotent across threads.
- **Content changes only under a pin.** Readers and writers take pins; the pool takes
  no part in content access. The write-back rules below rest on that.

- **Eviction uses a clock (#1541).** Cached hits use concurrent lookup, atomically
  acquire a frame-local pin, recheck the frame's binding and set its reference bit.
  Unpins change only that frame's count. They do not move a shared list or enter the
  mapping monitor in Release. A miss advances the clock over unpinned frames: its first
  revolution clears reference bits; the second can claim an unpinned frame even if
  concurrent readers keep setting its bit. Selection is bounded by twice the resident
  count. An atomic zero-pin reservation excludes new pins before eviction; existing
  pins always win and their buffers cannot be reused. All-pinned exhaustion still
  throws `StorageIOException`. Clock replaces exact LRU because moving one global
  list on every cached hit prevented independent readers from scaling.
  PostgreSQL `src/backend/storage/buffer/freelist.c:238–311` supplies the clock/atomic
  reservation precedent; Cohesion uses a pool-local hand under the mapping monitor,
  without PostgreSQL's global atomic sweep/allocation counters. No code copied.
- **Resident count.** Under the mapping monitor (`_syncRoot`), each resident page has one
  node in `_accessOrder`. Publication, detachment and disposal update the list and the page
  map together. The list length gives the resident count without taking the map's locks.
  Admission adds `_loadingFrames` for reserved buffers that have no mapping. A victim counts
  as resident until its write succeeds and the pool detaches it. A failed load gives up its
  reservation without publishing a node.
- **Buffers and clock nodes are reused.** Each frame owns one pinned 8 KiB array and
  one clock node. Eviction detaches the node and recycles the frame; fresh/overwrite
  pages are zeroed before publication. Cold loads allocate a concurrent-map node;
  a completion record and task are created only on the first waiter for that fault.
  Completions are never reused across faults, so delayed waiters retain their own
  result. Cached pins allocate only their existing handle.
- **Failed loads never poison the cache**: a page that fails checksum verification is
  not cached; its buffer goes straight back to the recycle stack and the exception
  propagates. The same holds for a page whose header claims an overflow area that does
  not fit the 8 KiB buffer (`StorageCorruptionException`): `Page.AsSpan()` and
  `AsBodySpan()` size their spans from that header, nothing writes overflow pages yet,
  and an unstamped page (checksum zero) is never verified, so the header alone would
  otherwise hand the B-tree a writable span past the buffer.
- **Page I/O leaves mapping locks (#1541).** Concurrent lookup is separate from the
  short monitor protecting admission, the clock, recycled frames and pending faults.
  One lazily created per-page fault completion coalesces cold readers. The
  synchronous pin API waits internally and retries
  lookup after completion. The original I/O/checksum exception is rethrown with its
  identity intact for normal readers of that incoming page. Overwrite waiters retry without
  inheriting a read failure; victim write/WAL failures and a loader's thread interrupt
  belong to that loader alone, so waiters retry. A new frame is published only after its read and validation finish.
  A failed dirty-victim write leaves its old mapping and dirty bytes available; a failed
  incoming read recycles its unpublished buffer. Resident plus reserved loading frames
  never exceed Capacity. Independent cold pages can perform I/O concurrently.
  Neo4j `community/io/src/main/java/org/neo4j/io/pagecache/impl/muninn/MuninnPageCursor.java:332–405`
  is the binding-recheck/coalesced-fault precedent. PostgreSQL
  `src/backend/storage/buffer/bufmgr.c:2460–2522,7370–7440` separates mapping ownership
  from buffer I/O completion. No code copied.
- **Per-page physical I/O ordering.** 128 pool-local monitor stripes serialize a page's
  physical reads and writes outside the mapping monitor. Colliding page ids can share
  an I/O stripe; cached hits use neither stripe nor stream. Write-back audits may read
  their own prior physical image reentrantly. The WAL gate, audit, checksums, Length,
  ReadPage, WritePage and device flush never run under the mapping monitor. The
  existing backing handles continue to serialize their own memory-stream array access.
- **Growth is separately serialized.** EnsureLength's extension gate protects the
  grow-only Length/SetLength pair outside the mapping monitor. This prevents a late
  smaller request from truncating a concurrent extension. The backing handle serializes
  growth with its page I/O, so replacement of an in-memory array cannot lose a write
  into the previous array (#1157). Cached pins keep progressing during growth.
- **Flush and maintenance ownership.** FlushAll snapshots dirty identities under the
  monitor, then uses one rented image in 16-page bursts, yielding between bursts.
  FlushSome skips pinned candidates; FlushPage uses the same frame-I/O lease. Eviction
  skips a leased frame, or waits with the monitor released if it is the only candidate.
  A snapshot waits for an already reserved eviction to finish before deciding whether
  its old mapping still needs writing. This preserves WAL-before-data and final device
  flush ordering. Dirtying newer bytes during an older image's write still owes a write.
  The outer flush gate serializes flushes, resize and disposal; ordinary misses never
  take it, so independent misses can progress during a parked flush (#1269).
  Resize/disposal close cold-I/O admission and drain existing reservations with the
  monitor released. Shrink reserves every required unpinned victim before doing I/O
  and publishes its smaller capacity only after eviction finishes. Cached pins on other
  frames remain available throughout. Failure restores unprocessed victims and retains
  the smallest capacity covering surviving residents. Disposal drains I/O before clearing
  bookkeeping; outstanding handles still keep their pinned-heap arrays alive.
  Every completion releases ownership and wakes waiters on success and failure. No
  interrupt can abandon cleanup monitor entry: it retries acquisition, releases all
  bookkeeping, then rethrows the interrupt. Maintenance admission is reopened in a
  finally covering both the drain and subsequent work, including interrupted drains.
  PostgreSQL `src/backend/storage/buffer/bufmgr.c:7290–7345` rechecks buffer validity
  after shared I/O; Neo4j `MuninnPageCursor.java:345–398` retries lookup after its fault
  latch completes. These informed failure ownership; no code copied.
  No public async pin, format change, checkpoint time target or spread checkpoint is added.
- **Write-back writes a private copy.** Every flush checks frame-I/O ownership and
  atomically reserves a zero-pin frame before copying, including in Release where
  cached pins never enter the mapping monitor. A failed reservation skips the page.
  The reservation is released after the copy; writers can then pin and modify the
  live page during physical I/O. A full flush also handles stable read-pinned pages:
  it holds an extra pin and I/O lease while confirming a private copy against D1,
  retrying any copy that crosses a writer boundary. A mutable image qualifies only
  for the serialized owning scope, as an own read does. If dirty images still cannot be copied, the full flush refuses with
  StorageIOException and preserves their journal recovery base. Read pins therefore
  neither strand checkpoints nor allow truncation ahead of the data images.
  Write-back stamps the
  checksum on the copy, and writes the copy: the bytes on the stream always verify. The
  write-ahead
  LSN is read from the copy as well. In storage format 6 a bracket's changes are journaled
  only at commit, so the copy's LSN does not cover an uncommitted change in it; it covers the
  page's full image since the checkpoint (invariant P, "Recovery replay rules"), which is what
  recovery rebuilds the page from, overwriting the uncommitted bytes.
- **Dirty state is a version, not a flag.** `MarkDirty` advances the entry's
  modification version; a write-back records the entry clean only up to the version it
  observed before copying. A change made during the write keeps the page dirty. With a
  boolean, a writer's `MarkDirty` could land between the write and the write-back's
  "clean", the page was later evicted without being written, and the reload either lost
  the change or failed its checksum — the storage concurrency suite reproduces exactly
  that against the old pool.
- **Paced write-back skips pinned pages.** An unpinned page is quiescent, so the page
  writer only ever writes complete images; a pinned dirty page waits for a later pass,
  an eviction, or the checkpoint (which runs with no transaction active).
- **Invariants.** The structural check (`CheckInvariants`) verifies, under the lock,
  that every resident entry has a non-negative pin count, is not on the recycle stack,
  and owns exactly one node of the clock list keyed by its page; that the clock list holds
  nothing else; and that recycled entries are unpinned and detached. It is compiled
  into every configuration. Debug builds also run it wherever the pool's structure
  changes — a pin miss (which may evict and recycle), an explicit eviction, a flush —
  and, on a pin hit, a `TryGet` hit or an unpin, which change one entry's pin count and
  reference state, check just that frame: resident under its page, owning its node of the
  access list, not recycled, with a non-negative pin count (#1240). They add
  per-operation checks too: a handle never releases a pin on an entry that is no longer
  resident, a page is never unpinned more often than it was pinned, and a handle's page
  is never read after the handle was disposed. Release builds skip the per-operation
  checks and ignore an over-release. CI runs the suites in Release, so the explicit
  check, the injected-violation tests and the per-phase checks of the concurrency suites
  run there too; the per-operation checks run in local Debug runs. The walk used to run
  after every pool operation: it is O(resident pages), and 99.7% of its calls in the
  Debug 100,000-row cascade test came from hits and unpins, about 80% of that test's time
  (63–70 s against 13 s, "Measurements").
- **Allocation does not read the page it allocates.** `AllocatePage` clears every byte
  of the page it hands out, so it pins through `PinForOverwrite`, which takes a resident
  entry as it is and gives a non-resident page a zeroed buffer instead of reading and
  verifying the free page's old bytes. Besides the wasted read, verification refused the
  allocation of a free page whose last write a crash tore — recovery repairs torn pages
  from journal images, and an unjournaled checkpoint anchor page has none. The clear zeroes
  the page LSN too, which storage format 6 relies on (invariant A, "Write ordering rules").
  If obtaining the overwrite pin or initializing the page fails, allocation releases any pin
  and returns the reserved id to the free map; repeated refusals when every frame is pinned
  therefore consume no allocated pages (#1269). The unjournaled-write audit runs after
  stream extension but before buffer initialization, and dirty marking runs last, so a
  refusing audit preserves a resident free page's bytes and dirty version.

### Buffer-pool measurements (#1541)

A package-free Release probe on Windows ARM64 / .NET 10.0.13 pins 128 cached pages,
checks each id and endpoint bytes, hashes 512 payload bytes and disposes the handle.
After warm-up, twelve interleaved samples execute 20,000 reads per client. Tiering and
background GC are disabled on both sides. Median throughput changes from 3,089,367.951
to 18,017,265.899 reads/s with three clients and from 2,260,095.482 to 37,148,082.221
with eight. Eight clients exceed three in all twelve final samples. Allocations stay
48 bytes/read; digests stay A4D0DC62FFDC04E0 and 83ED8A8D91A17500 respectively.
A separate EventPipe attribution pass identifies the actual monitor addresses: the
mapping monitor changes from 2,239 waits / 330.193 aggregate ms to zero waits;
the flush gate has zero on both sides. These are combined three/eight-client passes,
including thread warm-ups; overlapping aggregate waits are not elapsed time and CAS
retries are not monitor waits. The host is shared: official full-engine profiling after the existing #1280 / F01.T01
read-only commit optimization and quiet-host acceptance remain for the owner benchmark run. These figures are not rankings.

The same executable also cycles 128 persisted pages through 64 frames, checking and
hashing every payload. One warm-up and twelve 4,096-read samples show median cold-read
cost 1,145.629883 -> 1,532.385254 ns/read and 96 -> 128 bytes/read; all twelve final
time samples exceed the old median. Digest C24E798F959F1000 is unchanged. Frame arrays
and clock nodes are reused; the additional cold allocation is the fault record and
concurrent-map bookkeeping in place of a freshly allocated old LRU node. This reports
the cold-path cost of scalable cached lookup and fault coordination without relaxing
an allocation assertion. The probe verifies the loaded assembly hashes; an initial
stale copied-assembly run was discarded before the final measurements.

The wave-11 review follow-up creates fault completions only for actual waiters.
An isolated Release Windows ARM64 / .NET 10.0.13 regression cycles eight persisted
pages through four recycled frames, with 4,096 warmups and twelve 4,096-read samples.
Every sample changes from 128 to 96 bytes/read; the checked endpoint/id digest stays
614400. This measures allocation only, with tiering disabled, and makes no throughput claim.

### Capacity (#1254)

The pool holds `Storage.DefaultBufferPoolCapacity` pages, 4,096 (32 MiB), unless the
constructor is given another count; every engine exposes the size as a `BufferPoolCapacity`
option in bytes, 32 MiB by default, validated by `Storage.GetBufferPoolPageCount` (a whole
number of 8 KiB pages, at least `MinimumBufferPoolBytes`, 1 MiB) and applied through the
settable `Storage.BufferPoolCapacity` right after the storage is created or opened. Until #1254
every engine ran with a hard-coded 128 pages (1 MiB), which cannot keep a 4 MiB index resident:
the #1236 random-reference benchmark stole and reloaded a page on almost every touch and ran at a
third of the 4,096-page rate ("Measurements").

- **Why 32 MiB.** PostgreSQL's default `shared_buffers` is 128 MB, 16,384 8 KiB buffers
  (`NBuffers = 16384`, `src/backend/utils/init/globals.c:144`), shared by every database of a
  cluster. A Cohesion pool belongs to one database, and a host commonly opens several, so the
  default is a quarter of that: enough to keep the #1236 working set (a 4 MiB index plus the
  table) resident with room for the catalog, small enough that ten open databases cost about
  what one PostgreSQL cluster does.
- **What it costs.** Page buffers are allocated on first load and recycled, never preallocated,
  so a database pays for the pages it has touched, up to the capacity. At capacity the pool
  holds 32 MiB of pinned-heap buffers plus frame metadata, concurrent-map nodes and one
  reusable clock node per frame; the pool also owns 128 I/O stripes. Each concurrent dirty
  eviction rents one private page image, and a flush reuses one image for its whole pass.
  Pending loads reserve frames within the same capacity rather than allocating an
  unbounded second buffer set. An open database costs up to about 33 MiB of pool memory
  at default capacity. The journal has two retained buffers of 64 KiB to 1 MiB
  (up to 2 MiB per database, #1276). In memory the database also holds
  its data and journal. The journal
  is bounded by the checkpoint size ("Checkpoint triggers"), but its buffer is a `MemoryStream`'s,
  which doubles as it grows: when the journal passes 256 MiB the buffer becomes 512 MiB until the
  checkpoint truncates it. Truncating an in-memory stream to zero releases its buffer
  (`StreamFileHandle.SetLength`); before the #1254 review a `MemoryStream` kept it, so an
  in-memory database held up to twice the checkpoint size for its lifetime once its journal first
  reached it.
- **Resizing.** Growing and shrinking first drain in-flight pool I/O. Shrinking evicts clock-selected unpinned
  pages, writing dirty ones back through the write-ahead gate, until the resident set fits; if
  more pages than the new capacity are pinned, the resize throws `StorageIOException` and the
  pool keeps its capacity.
  A shrink also drops recycled entries beyond the space left by resident pages, so retained
  buffers obey the new capacity. If write-back fails after some evictions, the existing
  recovery capacity remains the larger of the requested count and surviving residents;
  surplus recycled buffers are released against that recovered count in `finally`.
  Before this fix (found during #1541), reducing a 16-frame pool to 1 or 4 retained all
  16 pinned-heap buffers, and failure after one eviction retained 16 against a recovered
  capacity of 15. Weak references now observe exactly 1, 4 and 15 surviving buffers,
  respectively, while the original write failure retains its identity. No pinned handle's
  buffer is discarded, and no hot pin/unpin, format or public signature changes.

## The record layer

`SlottedPage` implements the classic slotted layout: records grow forward from the
header, the slot directory grows backward from the page end, deletion marks a slot
(length 0) and `Compact` defragments. All four models share this because their unit of
storage — row, document, KV entry, node/edge record — is "a variable-length byte
sequence addressed by (page, slot)". Records above `SlottedPage.MaxRecordSize` are
rejected at the API boundary; multi-page records ride overflow pages (a later feature —
the flags and page type are reserved).

**No offset taken from a page is trusted.** The page is native memory, so an offset
past its end is a write into whatever the runtime placed next to the buffer — that is
how #1157 killed the process (below). Every `SlottedPage` operation checks the geometry
it is about to use and fails with `StorageCorruptionException` (carrying the page id)
instead of dereferencing it:

- **Writes** (`InsertSlot`, `UpdateSlot`, `Compact`) run on a page their transaction
  owns, so they hold the page to its full invariant: the slot directory fits the body,
  the free-data end lies between the body start and the slot directory, and the slot
  being changed addresses bytes inside the record area.
- **Reads** (`ReadSlot`, `GetSlotLength`, `TryReadSlot`) can run beside the page's single
  writer — a scan takes a pin, not a latch — so they enforce only what holds in every state a
  well-formed page passes through: the slot index lies inside a directory a page can
  hold, and the record lies inside the page body. That is what keeps a read inside the
  buffer. Storage's unlatched readers additionally confirm their private copy against the
  frame's 64-bit restore sequence, advanced by forward writers and rollback (D1, #1365).
  A copy overlapping `UpdateSlot`, a tombstone stamp, a page clear or compaction is retried;
  stable malformed geometry still throws. Protected `ReadRecord` confirms its length/read
  pair together, preventing a concurrent size change from publishing a truncated or padded
  result. A latched structure's pages are still restored under its latch (#1371).
  A reader that walks slots uses `TryReadSlot`,
  which reads the slot count and one snapshot of the slot entry and copies the record from
  that snapshot: a slot deleted or reverted between two separate reads would otherwise fail
  the read ("Reading a record through a reference", below).
- **The slot directory is published in order.** The geometry check above is only sound if
  the entry it checks is one the writer finished. The writer copies a record's bytes, then
  writes its slot entry as one 32-bit release store, then, for a new slot, the slot count as
  a release store; `ReadSlot`, `GetSlotLength` and `TryReadSlot` load the count and the entry
  with acquire loads, the entry as one 32-bit load (the public `SlotCount` stays a plain read,
  for the writer and as a loop bound). A reader therefore never sees a count
  ahead of its entry, half an entry, or an entry ahead of its record's bytes. Until the #1362
  review the entry was two plain 16-bit stores and the count a plain store: on ARM64, where
  stores to different addresses become visible out of order, a SQL scan beside an insert read
  the new count with the entry's offset still zero and reported a healthy page as malformed
  ("slot K addresses bytes 0..934, outside the page body"): 11 of 40 two-second iterations of
  `SqlRecordDecodeIntegrityTests`' race test failed that way in Release on an ARM64 host, and
  0 of 40 with ordered publication. A relocating `UpdateSlot` also marked the entry deleted
  before it copied the record and then rewrote the offset and the length separately, so a
  reader on any hardware could read a live record as deleted; it now appends the record and
  moves the entry in one store, and the old bytes stay intact as dead space for a reader that
  still holds the old entry. `SlottedPageTests` runs a reader beside inserts and relocations;
  against the old code it read the newest insert's slot, or a relocated slot, as deleted
  within milliseconds on the same host. The acquire loads cost about 1 ns per slot read
  (in-process A/B against the plain loads on ARM64, median of five runs), well under the noise
  of a table scan. This is publication order only: it does not latch a page against its writer.
- **Raw relocation needs the whole record.** `SlottedPage.UpdateSlot` appends an
  outgrown record at the free-data end, requiring its whole length rather than just
  its growth. `Storage.UpdateRecord` first tries compaction when that append would
  fail. It validates every live slot, including the replacement target, and checks
  packed capacity before changing bytes. If the replacement fits, it retires the old
  target, packs the other records and publishes the replacement at the same slot.
  An insufficient packed capacity leaves the body and directory unchanged.
- **`Compact` moves records in offset order.** A relocated record can sit above a
  record with a higher slot index; compacting in slot order overwrote it. Overlapping
  records are corruption and fail before any byte moves. `Storage.InsertRecord`
  tries this on its current write page before allocating another page when contiguous
  space is insufficient. Deleted slot identities are retained; new inserts append a
  directory entry. Older partly empty pages are selected through #1288's free-byte hints below.
- **Automatic compaction uses the D1 mutable scope (#1161).** Physical transaction
  ownership excludes competing writers, and the frame's writer scope advances its
  sequence before packing and closes after the replacement or insertion is published.
  Unlatched readers copy and confirm through that scope, so none can accept an image
  taken during the rewrite. This is the existing equivalent exclusion mechanism;
  compaction does not add a second page latch or make raw `SlottedPage` writers safe
  without their caller's synchronization. Borrowed input overlapping the page is
  copied before any move. Rejected plans release their pin and mutable scope.
  First-touch journaling precedes these changes, and the existing dirty-page WAL
  barrier covers the entire packed layout, including stolen writes before commit.
  Paced flushes defer pinned rewrite scopes; an explicit full flush can confirm an
  owning scope's stable intermediate image, which WAL repairs on recovery. The compaction notification runs after the
  replacement slot and its final dirty mark are published, so a throwing notification
  cannot leave a row absent until rollback. Reclaim likewise marks dirty after its
  body, type, owner and slotted header have all changed.
  No format, public signature, diagnostic code or wire change is needed.

  PostgreSQL's `PageRepairFragmentation` requires exclusive cleanup access and checks
  geometry and total live bytes before packing (`src/backend/storage/page/bufpage.c:694–707`,
  `:735–751`, `:777–803`). RavenDB tries aggregate capacity before defragmenting
  (`src/Voron/Data/BTrees/TreePage.cs:536–577`). These informed the exclusion and
  preflight checks; no code was copied. Unlike PostgreSQL's trailing line-pointer
  truncation, Cohesion preserves every slot identity for stored record references.
  Neo4j likewise marks a page dirty after write access so a concurrent flush cannot
  leave later changes clean (`community/io/src/main/java/org/neo4j/io/pagecache/impl/muninn/MuninnWritePageCursor.java:57–64`);
  its read cursor validates the stamp before accepting a read (`MuninnReadPageCursor.java:115–126`).
  The final insertion/update dirty mark remains after the compaction dirty mark for
  this reason, including when an intermediate image was flushed.
  `StorageCompactionTests` covers repeated grow/shrink, deleted space, aliases,
  corrupt and insufficient plans, all three unlatched reader paths, committed and
  aborted recovery with or without eviction, and whole or torn power loss at every
  write of the compaction/flush/commit sequence.
- **Clears span the buffer, not the header.** Freeing and allocating a page clear a
  fixed `Page.Size` (or body) span; `Page.AsSpan()` honors the reserved overflow size in
  the header, and a header is page content that a corrupt page controls. The pool refuses
  to load a page whose overflow header does not fit its buffer (above), so a span taken
  from a pooled page stays inside it.

### Per-owner record chains

Data pages carry an 8-byte **owner tag** in the page header (offset 64, taken from
the reserved area; zero = the shared, untagged space, which is also what pre-tag
files read — no format flag needed). The tag is model-agnostic: storage never
interprets it beyond grouping. `InsertRecord(transaction, ownerId, data)` lands the
record on the owner's current write page (allocating and tagging a new page when
needed), `GetUnitIterator(ownerId)` iterates only the owner's pages, with an optional filter
over each record's first bytes, and
`GetOwnerPages(ownerId)` exposes the chain. This is what turns a model's
"scan one object" from O(storage) into O(object) — the SQL engine passes table
object ids, so a table scan stops decoding the whole database.

- **An owner is a long-lived object, never a transaction.** Each owner has one current
  write page, with a per-owner free-byte map for older pages, so a record shares a page
  only with earlier records of its own owner. An owner per transaction therefore gives every
  transaction a page of its own. The document and blob engines tagged content chunks
  `writer | 1 << 63` until a 180-byte document took a whole 8 KiB page (1.009 pages per
  auto-commit put) and a six-second pace test grew an in-memory data file past 2 GiB on a fast
  runner; they now share one content owner. PostgreSQL keeps its insert target per relation
  and tries the last page before extending, "to avoid one-tuple-per-page syndrome"
  (`src/backend/access/heap/hio.c:571-596`, `RelationGetBufferForTuple`), and RavenDB puts
  small values in the table's shared active section (`src/Voron/Data/Tables/Table.cs:725-747`,
  `Insert`). Owners are tables, key spaces, graph stores and content spaces. Visibility is per
  record, so logical transactions share a page freely as long as their physical brackets do not
  overlap on it: a bracket that touches a page another open bracket holds fails with a
  write-lock error, and the coordinator's apply gate runs a database's brackets one at a time.
  A record that does not fit the current write page searches the owner's free-byte hints
  before extending; a selected older page becomes the next current write page. The
  whole-page `StorageFreeSpaceMap` remains the allocation/generation authority.
- **The directory is in-memory only, page headers are the truth.** The per-owner
  page directory is rebuilt on open by the same header scan that rebuilds the
  free-space map (no extra I/O) and maintained at allocation/free time. A persisted
  directory could drift from reality; headers cannot (the FSM precedent).
- **Free-byte hints are in memory only (#1288).** An indexed maximum heap per owner
  stores one node per data page. A node holds the bytes available for an insertion
  after packing, including the cost of a new internal `PageSlot` entry:
  `Page.Size - Page.HeaderSize - (SlotCount + 1) * sizeof(PageSlot) - liveRecordBytes`.
  Insert subtracts payload plus entry size, delete/purge adds the deleted length,
  and update adds old length minus new length. Compaction does not change aggregate
  capacity. Rollback restores an unmeasured hint for an existing page.
  Whole-page releases, including rolled-back allocations, remove the hint.
  Updating a measured node reorders it without allocating a replacement node. The
  current target remains the fast preference; a heap supplies a fitting older target
  without copying or walking the owner directory. Among older pages it prefers the
  first fitting node in heap traversal order (the root has greatest capacity, with
  lower page id breaking a tie; exclusions can select a lower fitting subtree).
  It fills that target before searching again. A sorted set would allocate nodes on ordinary updates;
  byte buckets could miss a fitting page at their rounding boundary.
- **A hint never grants a write or establishes capacity.** Selection captures the
  allocation generation under owner-lock then free-map-lock order. Both locks close
  before pinning, first-touch registration, a callback or I/O. Registration confirms
  that generation under the transaction lock; a stale selection is excluded from
  this insert, including same-owner reuse. D1 writer ownership then protects the
  physical capacity check and any compaction. Candidates locked by another bracket
  are skipped, and a merely reserved allocation retains its hint for publication.
  A refused capacity is corrected before
  another candidate is tried. No new process-wide atomic or public pin API is added.
- **Open preserves its existing validation boundary.** The existing header scan
  rebuilds data-page membership and seeds capacity bounds from SlotCount/FreeDataEnd
  (header offsets 22/24), retaining potential dead space until the directory is measured.
  An unknown insertion candidate is measured from a D1-confirmed private header and
  slot-directory copy under a read pin, before any write touch. Only a fitting target
  acquires a write lock, pre-image and full-page journal base. There is no
  extra eager full-page scan, persisted map, journal record or format change. Cold
  searches may visit unmeasured full pages once before finding room; measured full
  pages cannot remain false candidates. Raw `OpenPageForWrite` (with or without a
  structure latch) invalidates its data page's hint. A nested typed probe leaves the
  hint unmeasured because the outer writable handle may still change geometry after
  it returns. Rollback invalidates restored hints without decoding damaged pre-images
  during exception cleanup. The next read-pin probe validates them normally. An
  overflowing insert after reopen or rollback therefore creates O(1) pre-images and
  full-page journal images even when it must read N full candidates. A candidate that is
  damaged counts as full, so an insert goes on to another page and does not read it again.
- **Reuse evidence and limits.** `StorageFreeBytesTests` keeps 1,024 live 500-byte
  records and performs 384 insert-before-purge replacements across partly full older
  pages. After each 32 replacements, twelve samples remain at 67 pages after a seed
  of 66; the old allocator grew from 68 through 90 in steps of two. Existing record
  references and all payloads survive. Separate tests cover passed-over contiguous
  space, fragmentation, shrinking updates, reopen, rollback, raw/nested writers and
  generation races. Deleted slot entries still occupy directory bytes and are never
  recycled into another record reference. A permanently anchored page can therefore
  eventually exhaust directory capacity despite free payload bytes; this map accounts
  for that cost rather than promising unlimited slot reuse.

  PostgreSQL treats FSM results as hints, rechecks capacity under the buffer lock,
  reports refusals and searches again (`src/backend/storage/freespace/freespace.c:121–181`,
  `src/backend/access/heap/hio.c:700–760`). RavenDB records sparse sections on delete
  and searches candidates before creating another section
  (`src/Voron/Data/Tables/Table.cs:572–585`, `:783–797`). Neo4j consults reusable IDs
  before advancing its high id (`community/id-generator/src/main/java/org/neo4j/internal/id/indexed/IndexedIdGenerator.java:426–451`);
  its fixed-record allocation does not supply the variable-byte accounting used here.
  These references informed reuse and revalidation; no code was copied.

  **Exact allocation measurement.** The node-reuse guard remains Release-only and
  requires zero bytes over 100,000 update pairs after warming all measured paths.
  Every test host of the Database area disables background GC, because
  [dotnet/runtime#134724](https://github.com/dotnet/runtime/issues/134724) can charge unused
  allocation-context bytes during an allocation-free interval. Storage.Tests verifies the
  actual `ConcurrentGC` flag.
  A full-suite guard failure reported 7,288 bytes despite passing in isolation.
  Controlled empty intervals and the unchanged statement-mark loop reproduce the
  artifact, while real-allocation controls remain visible; Transactions DESIGN records
  the standalone measurements and proposed upstream fix. This changes only the test
  host configuration, keeps runner parallelism uncapped and keeps the zero-byte bound.
  `resources/Database/Directory.Build.props` holds the setting. The projects under `samples/`
  and `fixtures/` keep the runtime's default. A test case that runs in a process of its own
  with a limited heap (`HeapProcess`) keeps it as well: without background GC the collector
  lets new objects fill more of the heap, and a large array can then find no room in it.
- **Owner tags belong to the allocating bracket.** First touch captures a cleared
  `Reclaimed` page with its id. Storage then sets the type, owner and any slot header,
  registers the page in the appropriate directory and publishes the reservation.
  The bracket's pre-image entry keeps the allocation owner, including owner zero,
  even if the image spills or a later delete clears the tag.
- **A failed allocating touch releases its reservation.** If registration fails before
  the bracket records the pre-image, the reserved page still has its reclaimed header
  and has no directory entry. `ReleaseFailedAllocation` drops the pin and returns the id
  without device I/O, under the transaction lock that just released the write lock,
  then the owner and map locks.
- **Chain release (`FreeOwnerPages`) is transactional with commit-deferred
  reuse.** Each page is retyped `Reclaimed` under the transaction. Commit removes
  it from its directory and returns it to the free-space map. Rollback restores
  pre-existing pages and releases only pages allocated by this bracket, so even
  a page both allocated and freed by the bracket is released once. Returning
  an id before restoring its page could let rollback overwrite the next owner's data.
- **One page of a latched structure (#2312).** `Storage.FreePage(transaction, pageId, latch)`
  releases a page the same bracket has unlinked, such as an emptied B+Tree leaf. The caller
  holds the structure's latch exclusively and the bracket enlists it. The page follows the chain
  release: retyped `Reclaimed` under the transaction, returned to the free-space map by the
  commit. Rollback restores it under the latch, so no reader sees a half-restored structure.
- **Bounded owner reclamation (#1443).** `FreeOwnerPages(transaction, ownerId, maximumPages)`
  snapshots only the positive batch bound, from the record directory followed by a separate
  index-page owner directory. It never copies the whole owner's page set for a bounded call.
  B-tree roots and split pages pass their object id to `AllocatePageForWrite`.
  Index pages do not enter row iteration or empty-table probes.
  `GetOwnerIndexPages(ownerId)` exposes a sorted snapshot of this directory so SQL
  retirement admission can measure stranded-tree WAL in O(the retiring owners' index pages).
  Open rebuilds this second directory from the recovered header tags. A tree whose
  build committed before its registration failed still belongs to its owner.
  Each batch's free headers, directory removals and FSM updates use the existing
  commit protocol; interrupted frees undo, durable frees are skipped on reopen. Neither the
  storage format nor the B-tree node layout changes. SQL format 11 gates its required index tags
  and catalog kind-14 intent. The SQL worker supplies the reader horizon and immutable retired
  identity. The worker holds the storage gate for each bounded reclamation bracket and
  releases it before confirming the bracket and retiring the intent.
- **A page on the free list is never write-locked.** Both commit and rollback
  release the bracket's write locks and mark it inactive under the transaction lock.
  In the same hold, Storage takes the owner lock, removes each released page's
  free-byte hint, record and index directory entries and matching current write page,
  then takes the map lock to return the id and advance its free generation.
  Commit uses pending frees. Rollback uses the allocations recorded at first touch.
  A restore that keeps failing takes the storage offline before any id is returned.
  Another transaction can take an id as soon as it is free. Its first touch waits
  for the transaction lock and finds the page unlocked.
  The frees used to run first, under the owner lock
  only, and an allocation that took a page between them failed with "Page N is
  write-locked by transaction T" (the concurrency suite on CI runners). A page
  one transaction releases twice (its last record deleted, then its chain released) is
  freed once: a second free could return it to the list after another allocation took
  it, and hand it to a second owner. A writer captures the page's free generation
  when it learns the id (#1273): current-write-page lookup and bounded owner-release
  snapshots capture both under `_ownerLock`, in owner-lock then free-map-lock order,
  matching both release paths. The generation travels through pinning to registration,
  which rechecks it under the transaction lock before granting a write lock; a page
  already write-locked by this bracket needs no recheck. The page manager combines
  allocation checking and generation capture in one map hold before the pin. A free
  anywhere between lookup and registration invalidates the touch even after reuse,
  including same-owner reuse. A stale insert allocates a fresh page; owner release
  skips it and counts pages released or already pending free in this bracket, also
  checking the owner tag before retyping. An explicit write open reports "not allocated". Refusal releases the pin
  without a lock, pre-image or page record.
  Generations are in memory only and do not change the storage format. Open seeds no
  entries: zero suffices without active brackets. The last bracket's completion clears
  entries under the transaction lock, excluding new begins; entries therefore cover
  only distinct pages freed since the last quiescent point, with dictionary capacity
  bounded by the largest such interval (at most the file's page count).
  Lock order is structure latch, pin with the pool monitor released, then transaction
  lock and free-map lock; the free-map lock is never held across a pin or a wait for
  the transaction lock. Deterministic owner-lookup and pin/free rendezvous tests verify
  active and committed replacements, surviving records, updateability and recovery.
  A non-parallel regression loop repeats both race windows for a minimum duration
  and until every scenario counter reaches its milestone, with a failing timeout.
  Reallocation runs on a separate thread after the freeing commit returns.
  PostgreSQL guards the same edge from the
  allocating side, using a page the FSM reports only if its buffer lock is free
  (`_bt_allocbuf`, `src/backend/access/nbtree/nbtpage.c`).
- **Why release is O(pages), not O(1).** Page logging prices a transactional free at one
  page touch per page: the page's full image when it is its first change since the checkpoint,
  then a committed image of little more than its header (storage format 6; two 8 KiB images per
  page before it). A directory-level O(1) release needs a persisted allocation structure
  (the reserved bitmap-FSM page type) so freeing can be a metadata write; until
  that lands, chains keep releases proportional to the object, which is already
  incomparably better than the previous permanent leak.

### Scanning a copy of each page

`GetUnitScan(ownerId)` lends one record at a time in page and slot order. Each record is
valid until the next `MoveNext` or disposal. A reader that keeps its records uses
`GetUnitIterator`. Both scans begin with the owner's ordered list of page ids. Open
`StorageUnitScan` instances can share this immutable array. Adding or releasing a page
discards the owner's cached array under the directory lock. At most one array per nonempty
scanned owner stays in the directory, one extra 64-bit id per data page.

For each allocated id the scan takes a pin, directly on a resident frame or through
`TryGetPage` on a miss. It counts that pin once, even when a check of the page type and
owner finds the page reassigned. Under the pin it copies the header, slot directory and
body through the last live record to one rented buffer. The directory determines how
far to copy because the read checks bound each slot by the page body independently of
the writer's free space offset. Every copy stays within the page even during a write.

The scan confirms the type, owner and bytes together against the frame sequence. A write
or rollback crossing the copy makes it retry. It drops the pin before inspecting the slots.
It checks each slot as it reaches it, so damage in a later slot still lets the reader finish
earlier ones. An optional prefix filter sees the confirmed bytes of each live slot once.
The scan checks cancellation at each page and at least once per 256 slots.

The records of a page all come from one moment. A subsequent change, rollback or reuse
leaves the rest of that copy intact. A page still ahead in the list can be skipped on
release or reassignment. The model decides which versions it sees and keeps the resources
those versions need alive, including content held on other pages.

### Reading a record through a reference (#1342)

An index entry, a catalog directory reference and a version-ledger entry name a record by
(page, slot), and the record can be reclaimed beneath the reference: the version purge deletes
the slot, a bracket rollback restores a pre-image without it, or the emptied page is freed and
then reallocated, to another owner or as an index node. `Storage.TryReadRecord` is the one place
that tells a reclaimed location from a page that cannot be read. It checks each kind of
reclamation positively and returns `false`; every other failure throws:

| The location | Checked by | Result |
|---|---|---|
| Its page was freed | `StoragePageManager.TryGetPage`, which checks `FreeSpaceMap.IsAllocated` and pins only an allocated page | `false` |
| Its page now holds a non-data page, or (owner overload) another owner's records | the page header's type and owner tag, under the pin | `false` |
| Its slot lies past the slot directory (a rollback reverted it), or is deleted | `SlottedPage.TryReadSlot`, over one snapshot of the slot entry | `false` |
| Its page is changing in place, including rollback | the buffer-pool frame's restore sequence, read before and after | wait for the mutable scope and retry an overlapping copy (D1, #1365) |
| Its page fails its checksum, or its header or slot addresses bytes outside the page | the buffer-pool load; the slotted geometry checks | `StorageCorruptionException` |
| Its page ends inside the stream, or every buffer-pool frame is pinned | the buffer-pool load | `StorageIOException` |
| The device fails the read | the file handle | its `IOException` |

The type check matters as much as the allocation check: a freed data page that comes back as an
index node does not have a slot directory, and reading it as one reports corruption that is not
there. No read failure is classified as reclamation. The allocation check and the pin are not
atomic, so a page freed after the check, and perhaps reallocated, is pinned anyway; it then fails
the type, owner or slot check. Catching the pin's "not allocated" failure and checking the map
again would not do: a page freed and reallocated between the two checks reads as an I/O error,
which a two-second race test (`StorageRecordReclamationTests`) reproduces on every run.
Type, owner, slot and payload are inside one frame-sequence confirmation.
A free/reuse rewrite cannot publish torn geometry or a partly overwritten payload; stable
reclamation still returns false and stable corruption still throws. This extends #1371's
rollback-only confirmation to every in-place writer (D1).

#### The allocation check of a page read

`StorageFreeSpaceMap.IsAllocated` runs before every page read by id, so a B-tree descent makes it
once per level. It takes no lock. The map keeps one bit per page id, set while the page is
allocated, in an array of 64-bit words. Allocation, release, publication and the open scan change a
bit while they hold the map's lock. A reader loads the array reference and one word.

- **What an answer means.** It held at one moment during the call, as it does with a lock: a page
  can be freed, or freed and taken again, before the caller pins it. The checks after the pin (the
  table above) therefore stay as they are. A writer asks with the page's free generation, under the
  lock, and asks again when it registers its write.
- **Growth.** The map copies the words into an array twice as long and publishes that one. A reader
  that still holds the shorter array gets the answer of the moment it was replaced, and `false` for
  an id past its end.
- **A reserved page** (`Reserve` until `Publish`) has no bit and is not on the free list. That is
  what makes it reserved. No separate set records it.
- **Memory.** One bit per page: 16 KiB of words for a 1 GiB file of 8 KiB pages.

`StoragePageManager.GetPageOwner` reads the header tag while the caller holds a data
page's allocation stable. A resident read pins the frame without a handle or a free-space
map lookup. After eviction, `GetPage` checks allocation before loading any bytes. Both
paths refuse page zero, free or reclaimed pages and every other page type except Data.
The version ledger records this owner at write time. Later reads of a stale location use
the owner overload of `TryReadRecord` and recheck the version stamps.

`Storage.TryReadRecordPrefix` reads the first bytes of a record through a reference, into a span of
the caller. It makes the same checks and the same confirmation, and it differs in one thing: it does
not copy the rest of the record. A reader that needs only the header a model puts before its values,
such as the version stamps of a row, allocates nothing for the record. The span can hold the bytes
of an attempt that was not confirmed, so its content counts only when the read returns true.

A scan meets the same reclamation without a reference. `StorageUnitIterator`
can retain an owner snapshot or a pin across `MoveNext` calls. Rollback can
remove slots from an existing page or reclaim a newly allocated page in that
snapshot. The iterator checks the map, pins through `TryGetPage` and confirms
the page type, owner and slot under the frame sequence. It skips reclaimed
pages and pages reassigned to another owner. A read that overlaps an in-place
write is retried. A read failure still reaches the caller.

Until #1342 it read the slot count, the slot's length and the
slot as three separate reads, and a SQL `UPDATE` or `DELETE` that scanned its target table beside
the purge failed with "Cannot read a deleted slot", an out-of-range slot index, or "Page N is not
allocated"; the storage race test fails that way on every run against the old iterator.

`GetUnitIterator(ownerId, prefixLength, filter)` lets the caller refuse a record from its first
bytes, 256 at most (#1524). The iterator copies them to the stack, confirms the copy against the
frame sequence and only then calls the `StorageUnitFilter`, so a filter never decides on a torn
prefix. A refusal is final: the scan moves past the slot, and a write that overlaps a later slot
does not offer it again. An admitted record is copied whole and confirmed like any other. When
that copy overlaps a write the record is offered again, so an admission must have no effect of
its own. A refused record costs no copy and no allocation. The page checksum, the slot checks
and the owner check are the same with and without a filter.

Before #1342 each caller classified the exceptions `ReadRecord` threw, and they disagreed. The SQL
index seek, the key-value lookup and the version ledger caught `StorageException`, so a page that
failed its checksum read as reclaimed: the seek dropped its rows, the key read as missing, and an
undo forgot an aborted writer whose stamps were still on the page, so once the page read again
every snapshot saw the rolled-back write as committed. The Documents and Blob catalogs caught only
the slot exceptions, so a lookup that reached a reference into a metadata page the purge had freed
failed with "Page N is not allocated". The Graph catalog and store already made the positive checks
inline and now call the shared one. PostgreSQL draws the same line in `heap_fetch`: an offset past
the page's line pointers, or a line pointer that is no longer normal, is "not found"
(`src/backend/access/heap/heapam.c:1709-1736`), while an invalid page raises
`ERRCODE_DATA_CORRUPTED` (`src/backend/storage/buffer/bufmgr.c:8889`, `:8913-8919`).

## The journal (write-ahead log)

`StorageJournal` assigns increasing LSNs to lifecycle, checkpoint, page and opaque operation
records. A cycle starts at byte zero and lasts until the next checkpoint restarts the file.
A version 6 frame has this little-endian layout.

```text
i32 body length | u32 cycle | u8 version | i64 LSN | i64 transaction sequence
                | u8 record type | i64 page | payload | u32 CRC-32C
```

The body runs from version through payload. A frame costs 38 bytes plus its payload.
CRC-32C covers **every byte from length through payload**. A sector boundary can fall
after the eight-byte prefix. If the new prefix survives over an old body of equal length,
a body-only checksum would accept the old record under the new cycle number.

The first append to an empty journal and every restart choose a fresh 32-bit number with
`RandomNumberGenerator`. A payload can itself be a journal file, or can contain a deliberately
constructed high-LSN commit with a valid checksum. Reusing the file can place the next scan
exactly at that embedded frame. Its author must be unable to predict the next cycle.
The number is a probabilistic guard against stale bytes, not authentication of the file.

`FrameReader.TryRead` takes the cycle from the first complete verified frame. Every scan stops at
the first invalid length, incomplete frame, failed checksum, foreign cycle or non-increasing LSN.
Even if two cycles draw the same number, genuine older records have lower LSNs. Gaps are legal
because open raises the assignment floor. The indexed recovered view checks the cycle again at
each recorded offset. A spilled pre-image also verifies the length, CRC, version and expected LSN.
Its offset is measured from byte zero. The checkpoint refuses an active physical bracket, so a
restart cannot move a live pre-image.

### Used and filled journal bytes

The append position counts frames. `Length` includes buffered frames. `PendingBytes`, peak,
checkpoint triggers and backpressure use the same accounting, excluding any unused extent.
The medium lock owns the verified scan length, append offset, pending tail cut and filled end.
Opening an existing file counts its full physical length as filled. After the first successful
durable flush, a small write crossing that end first writes one zero block **at the filled end**.
Its size is the current filled length clamped to 64 KiB through 1 MiB. The next force covers both
writes. There is no background work. Writing existing blocks avoids allocating space and updating
the file length at each small commit.

A write at least as large as the block extends the file itself. A full append buffer also drains
directly, so a bulk writer never waits for speculative zeros. An I/O error while reserving space
turns filling off until the next checkpoint. The frame write still runs, and a failure there takes
storage offline.
A clean close that wrote frames attempts to cut the file to the used length. A failed trim leaves
the valid prefix readable. A refused open, an offline close and closing a reader leave the bytes
alone.

### The append buffer (#1252)

Until #1252 every append was a positional write of its own frame into a freshly allocated
array: a one-row statement paid a system call for its begin record, each before image, each
after image and its commit record, about 5 µs for a 38-byte record and 14 µs for an 8 KiB image on
the overlapped handle ("Measurements (#1252)"), and that cost would dominate once #1253 makes
the records small. The journal now works like PostgreSQL's WAL buffers: `XLogInsertRecord`
copies a record into shared buffers (`CopyXLogRecordToWAL`, `src/backend/access/transam/xlog.c:1323`),
`AdvanceXLInsertBuffer` writes the oldest buffer out when an insert needs its space
(`xlog.c:2083-2157`), and `XLogWrite`/`XLogFlush` write the buffers in as few `pg_pwrite` calls
as their layout allows and then fsync (`xlog.c:2382`, `2480-2532`, `2861`), keeping the written
and flushed positions apart (`XLogwrtResult`, `xlog.c:332-336`). Neo4j buffers its transaction
log the same way (`PhysicalFlushableChannel`, `community/io/src/main/java/org/neo4j/io/fs/PhysicalFlushableChannel.java:76-95`,
`218-224`; `TransactionLogFile.force` drains under the lock and forces outside it,
`community/kernel/src/main/java/org/neo4j/wal/files/TransactionLogFile.java:1194-1214`), and
Voron writes each transaction's pages to its journal in one call (`WriteAheadJournal.WriteToJournal`,
`src/Voron/Impl/Journal/WriteAheadJournal.cs:1700-1760`, `JournalWriter.Write`,
`src/Voron/Impl/Journal/JournalWriter.cs:51-57`). Citations are to PostgreSQL `85f55534e80`,
Neo4j `54a7dcf7c25` and RavenDB `83399cb8bc8`.

- **Frames are built in place.** An append reserves its frame at the end of the buffer under the
  append lock, writes the prefix, the body header and the payload there, computes the CRC-32C
  over the body in place, assigns the LSN, and issues no system call. Nothing is allocated per
  frame: a test appends 200 frames after warm-up and allocates under 1 KiB in all (each append
  used to allocate its frame, 8 KiB for a page image). A checkpoint record's active list is
  encoded straight into its frame too. Since #1253 a page record's payload (a full page image,
  a page delta) is encoded into a pooled scratch buffer and copied into its frame; the
  transaction's pre-image of each page it touches is the one allocation left on the write path,
  kept as its encoded runs because rollback and the commit's delta both need it ("The memory
  bound of pre-images").
- **Three positions.** `LastLsn` is the last LSN assigned, `WrittenLsn` the last one that left
  the buffer (the file holds it, or a checkpoint retired it), and `DurableLsn` the last one a
  durable flush confirmed — PostgreSQL's insert, write and flush positions.
- **Size.** The buffer starts at 64 KiB, allocated by the first append (PostgreSQL's smallest
  `wal_buffers`, eight 8 KiB pages, `XLOGChooseNumBuffers`, `xlog.c:5244-5255`), which holds a
  statement's page images; when the records between two drains do not fit, it doubles up to
  1 MiB, the 1/32 of the default 32 MiB pool that PostgreSQL gives its WAL buffers
  (`NBuffers / 32`, `xlog.c:5248`; Neo4j's `db.tx_log.buffer.size` is 512 KiB to 4 MiB,
  `community/configuration/src/main/java/org/neo4j/configuration/GraphDatabaseSettings.java:679-684`).
  It never shrinks: the append and spare/draining buffers retain at most 2 MiB per open
  journal. A full buffer
  is written out in
  one call before the next frame is encoded. A frame larger than 1 MiB (an operation record of
  that size; no page image is) is written directly after the buffered frames, from a pooled array.
- **The drain rule.** The buffer drains to the operating system before:
  - **every commit is acknowledged, in every durability mode.** `Synchronous` and `Grouped` drain
    in the durable flush. `None` drains through the commit record
    (`StorageJournal.EnsureWritten`) without a durable flush. A process crash loses no
    acknowledged commit. A power loss under `None` may lose it. PostgreSQL's `synchronous_commit = off` acknowledges a commit while its
    record is still in the WAL buffers (`RecordTransactionCommit`, `src/backend/access/transam/xact.c:1553-1565`);
    this journal does not. A storage bracket committed with `awaitDurability: false`
    can remain buffered until `ConfirmCommit` or another operation drains its record.
  - **every reader.** `ReadAll`, `ReadSequential` and a live `GetRecoverySummary` scan drain
    under the medium lock. An offline reader sees only the file. Appending invalidates the
    open-time summary before releasing the append lock, so a buffered commit participates
    in the next classification.
  - **the write-ahead gate** lets a page reach the data file: `EnsureDurable(pageLsn)` when the
    storage flushes durably, `EnsureWritten(pageLsn)` under `None`, so the full page image a
    stolen page is rebuilt from is never still in the process when the page is on the file.
  - **a checkpoint restarts the file.** It first drains the old cycle. A drain failure stops
    the restart. The new checkpoint record is written and flushed on its own.
  - **`Flush` and disposal.** A clean close drains; an offline one writes nothing. Disposal marks
    the journal disposed under the append lock, and every append, flush, read and checkpoint
    checks that flag again under the same lock, so a call that raced the close cannot buffer a
    record after the final drain and return an LSN that is never written (#1252 review).
- **`LastLsn` consumers** read an assignment counter, not a file position, and none of them reads
  the file on its strength: the header write's LSN floor is `LastLsn`, and the header write drains
  and flushes through it before it writes the slot; `IsCheckpointDue` and the close's "nothing
  written since open" test compare counters. Code that reads the file reads it through the
  journal's readers, which drain.
- **A failed drain takes the storage offline (#1243's rule).** A drain carries records that pages
  in the buffer pool already describe, full page images included, so it can neither be dropped nor
  retried safely; the failing call throws `StorageOfflineException`, nothing more is written, and
  the reopen's recovery reads what the file holds, as after a failed fsync. PostgreSQL raises
  `PANIC` on any failed WAL write (`xlog.c:2514-2532`). An append can therefore fail with
  `StorageOfflineException` when it has to drain a full buffer.
- **Append and force have separate locks (#1276).** The medium owner swaps the append buffer
  and captures its target LSN under the append lock, then writes and fsyncs with that lock released.
  Appenders fill a replacement buffer during device I/O; two buffers are reused after warm-up,
  each at most 1 MiB (an oversized direct frame uses a pooled array). A full replacement buffer
  waits for the medium outside the append lock. The force publishes only its written/durable
  prefix; queued force callers recheck that prefix so one fsync covers all its waiters.
  This follows Neo4j's prepare-under-lock/force-outside-lock pattern
  (`community/kernel/src/main/java/org/neo4j/wal/files/TransactionLogFile.java:1194-1214`)
  and its panic-before-waking-waiters rule (`TransactionLogFile.java:1164-1173`). PostgreSQL likewise
  rechecks its flushed prefix after acquiring `WALWriteLock` (`src/backend/access/transam/xlog.c:2935-2951`).
  A failed write/fsync latches offline before releasing the medium; no later prefix can be
  acknowledged. Detached frames remain readable for spilled pre-images during and after a
  failed write. The medium lock protects all file offsets. A restart pauses appends
  through the flush of its checkpoint record. Disposal waits
  for the medium, closes appends under the append lock, and drains all remaining frames once.
  A borrowed stream closed while the journal is live is a write/flush failure and latches it
  offline. ObjectDisposedException escapes without latching only during Dispose's final drain,
  when the journal has already closed appends.

**The handle keeps `FileOptions.Asynchronous | FileOptions.RandomAccess`.** The physical file
system opens every handle overlapped with the random-access hint (`PhysicalFileSystemFile.OpenHandle`),
and a synchronous `RandomAccess.Write` on an overlapped Windows handle waits on an event: measured
here at +4–6 µs for a 64-byte or 8 KiB extending write (7.4–9.3 µs against 2.3–4.4 µs for 64 bytes,
13.5–14.1 against 7.2–8.2 µs for 8 KiB), and within the noise from 64 KiB up and under any fsync
(~300 µs on this machine). The buffer turns that per-record cost into a per-drain one: one write
per acknowledged statement instead of four or more. The end-to-end A/B below ("Measurements
(#1252)") puts what is left at up to 5 µs per `None`-mode commit (a one-page bracket at 26–28 µs
against 22–27 µs on a synchronous handle) and at nothing measurable under an fsync. Dropping the
flag would need a per-handle option on the shared `IFileSystemFile.OpenHandle` contract and would
apply equally to the data file, whose 8 KiB page reads and writes pay the same overhead, so it is
recorded as a follow-up for the FileSystem library rather than a journal-only special case.
`RandomAccess` disables read-ahead, which only the open-time recovery scan of the journal would use.

### Write ordering rules (steal / no-force, an image per checkpoint, deltas at commit)

Until storage format 3 every page a transaction touched journaled two full 8 KiB images: a
before-image at its first touch and an after-image at commit. A one-row SQL `INSERT` (its heap
page and one index leaf, in a statement bracket) wrote 33,072 bytes. Format 3 (#1253) journals
a page's full image on first change since the checkpoint and, at commit, only the bytes that changed.

These rules apply to a **physical storage bracket** such as Statement, Undo, SqlCatalog
or IndexPrune. A failed or cancelled statement, a write conflict or an I/O failure can
roll back the bracket itself. There is no savepoint inside it. A crash can also leave
the bracket without a commit record. Both paths release its allocations.

A user `ROLLBACK` after successful statements is different. The coordinator committed
a separate Statement bracket for each of them. Logical undo runs in an Undo bracket
that commits. The earlier allocations stay linked into their structures, including
ordinary B-tree space created by splits. User rollback does not shrink the index.

1. **Rule F: a full page image on the first change since the checkpoint.** A bracket's first
   touch of a page whose LSN is at or below the *redo point* — the LSN of the checkpoint the
   journal starts at ("Checkpoints") — appends a `FullPageImage` of the page as it stands, then
   stamps the pooled page with that record's LSN (and marks it dirty, so the stamp is never lost
   to a clean eviction). A page above the redo point already has its image in the journal
   (invariant P, "Recovery replay rules"); its first touch journals nothing and leaves its LSN
   alone. PostgreSQL makes the same decision per registered buffer: `needs_backup = (page_lsn <=
   RedoRecPtr)` (`XLogRecordAssemble`, `src/backend/access/transam/xloginsert.c:684-699`). Its
   image is taken after the change and carries it; here the image is the page *before* the
   bracket's change, so it is committed content whatever becomes of the bracket.
   For an allocation this image is the unowned `Reclaimed` page, before initialization.
2. **Every first touch keeps a pre-image in memory.** The page as the bracket found it, encoded
   as its non-zero byte runs, with the LSN of the page's last record (its *base LSN*). Rollback
   restores it, and commit diffs against it ("The memory bound of pre-images" bounds them).
3. **The write-ahead gate.** The buffer pool may steal (evict) a dirty page at any time, but
   its write-back first forces the journal durable up to the page's LSN, which is at or above
   the LSN of the page's full image since the checkpoint (invariant P) — so any uncommitted
   content that reaches the data file has a durable image to be rebuilt from. The force drains
   the append buffer through that LSN first (#1252); under `CommitDurability.None` the gate
   drains without a durable flush (`EnsureWritten`). A warm first touch stamps no new LSN, so a
   page stolen in the middle of a bracket usually finds its LSN durable already and costs no
   fsync. A page written outside the journal (a checkpoint anchor page) carries the journal's
   last LSN at the time its page was allocated, so the gate holds for it too ("Checkpoints").
4. **Commit = deltas + commit record + drain + fsync.** For every page the bracket touched,
   commit encodes the byte runs in which the page differs from its pre-image and appends a
   `PageDelta` naming the base LSN, then stamps the page with the delta's LSN. A page whose
   delta passes half a page (a rewritten Blob page, a page a delete cleared) journals a
   `CommittedPageImage` instead when that is hardly longer; a page touched and left unchanged
   journals nothing. Then the commit record, acknowledged only after `EnsureDurable(commitLsn)`,
   which drains the append buffer and flushes durably; under `CommitDurability.None` the commit
   is acknowledged once the drain wrote the record (#1252). Data pages are *not* forced —
   recovery redoes them (no-force).
5. **Rollback restores in memory.** Storage restores each pre-image and base LSN,
   reading spilled images from the journal. Existing pages keep their earlier content
   and can accept later deltas at that base. New pages revert to `Reclaimed`.
   Only after every restore succeeds does Storage unlock the pages and return the
   allocations to the map under the lock order above. The advisory rollback record
   follows latch release. Checkpoints remain excluded through that append, even if it fails.
6. **Invariant A. Allocation zeroes the page LSN.** `AllocatePage` clears the whole
   buffer, sets the id and supplies type `Reclaimed` for a bracket. Zero is at or below
   the redo point, so even a page freed and reallocated in the same checkpoint interval
   gets a fresh full image. First touch journals it and stamps its LSN before the
   requested type, owner tag, slot or tree header and payload are written. A delta
   or committed image carries all those changes together (`StorageRedoTests`,
   "freed and reallocated"). Reuse starts a new chain regardless of the prior owner.
7. **Storage-qualified transaction ownership (#1286).** Every record or page mutation
   validates the bracket's owning Storage by reference before enlisting a latch or taking a pin, lock,
   pre-image or journal record. A foreign bracket throws `StorageTransactionException`
   with `Code = StorageTransactionErrorCode.ForeignStorage`, naming the originating storage and the target.
   Page write locks hold the bracket object itself, so equal
   sequence numbers from different storages never identify the same lock owner.
   Commit and rollback route through the bracket's immutable owner. The lock order at
   first touch is an already-held structure latch and pin, then the transaction monitor;
   the pool monitor is released before that monitor is taken. Completion takes the owner
   directory and free-map locks inside the transaction monitor, and releases page locks
   before returning any ids. These bracket paths acquire no structure latch under
   the transaction monitor. An idle checkpoint instead takes transaction monitor, header,
   pool flush gate, pool monitor and journal, as documented at `Checkpoint`.

   A page touched by an active transaction is
   write-locked to it (conflicts throw rather than wait). Record-level concurrency is
   `Database.Transactions`' job above this layer; a delta computed against a private pre-image
   is only correct because two transactions can never interleave on one page. This division is
   permanent in the MVCC integration design (area DESIGN.md §3.8): storage
   transactions remain the **physical WAL bracket** — the MVCC manager layers
   row-grain snapshots/locks *above* them (paired per statement through
   the index manager's `TransactionSource` resolver), and page locks stop being the user-visible
   conflict surface without ever weakening the invariant that makes page logging correct.
8. **Nothing changes a pooled page outside a bracket's touch.** A change made outside one is in
   no delta and would be lost, or corrupt the page, at the next recovery; on a page not imaged
   since the checkpoint, the next image would even make it committed content. The storage's own
   exceptions are page 0 (never in the pool), allocation's clear (the allocating bracket images
   the page at its touch, invariant A), the checkpoint anchor pages (written only by header
   writes, never replayed onto, "Checkpoints"). The page manager's raw `AllocatePage` and
   `FreePage` are internal (#1270); external allocation uses `AllocatePageForWrite`, and
   releases use transactional record deletion, `FreeOwnerPages` or `Storage.FreePage` with
   commit-deferred reuse.
   The debug consistency check audits the rule on every page, whether or not it was imaged
   since the checkpoint ("The debug consistency check").

### Page records (storage format 6)

| Record | Payload | Recovery applies it |
|---|---|---|
| `FullPageImage` (6) | the page's non-zero byte runs | always, whatever became of its bracket |
| `PageDelta` (7) | base LSN, then the runs that differ from the pre-image | only with its bracket's commit record, on a page rebuilt at exactly the base LSN |
| `CommittedPageImage` (8) | base LSN, then the page's non-zero byte runs | the same as a delta |

A run is
`[u16 offset][u16 length][bytes]`; runs ascend, never overlap, and never cover the page LSN and
checksum (bytes 8-19), which recovery and the write-back stamp themselves. The codec
(`PageImageCodec`) skips equal stretches with a vectorized compare, then grows a run block by
32-byte block until an aligned block compares equal and trims its trailing equal bytes, so a
B-tree insert's directory shift, whose adjacent two-byte offsets often share a high byte, stays
one run; RavenDB's Voron diffs in the same 32-byte blocks (`DiffPages.ComputeDiff`,
`src/Sparrow.Server/Utils/DiffPages.cs:23-105`) and encodes a new page against zeros
(`ComputeNew`, `:107-178`).

- **Two kinds of full image, never confused.** A `FullPageImage` is a *pre-image*: the page
  before the bracket changed it, committed content, safe to restore unconditionally. A
  `CommittedPageImage` is a *post-image*: the page after a committed bracket's changes, and
  applied unconditionally it would redo a bracket whose commit record a crash lost (the commit
  record is appended after every page record). It is therefore a record kind of its own, gated
  like a delta (`StorageRedoTests`, "a committed full image whose commit record was lost").
  It replaces a delta that passes half a page (`CommittedImageThreshold`) unless it is longer by
  more than 64 bytes (`CommittedImageSlack`, the header fields an image carries and a rewrite's
  delta does not); a page a delete cleared then journals a few dozen bytes instead of the 7 KiB
  its delta would carry.
- **Hole elision without a layout contract.** An image is encoded against an all-zero page, so
  every all-zero block is dropped: the free gap of a slotted page (between its records and its
  slot directory) and of a B-tree node (between its entry directory and its entry data). The gap
  starts zero and mostly stays so: allocation clears the page; the storage clears a slotted
  page's body before it reinitializes one (`SlottedPage.Initialize` itself only resets the
  header); `BTreeNode.Initialize` clears the node's body, and a split or a compaction rebuilds the
  node through it; a B-tree entry removal clears the directory slot it vacates (#1253 review). A
  slotted page's `Compact` leaves the old bytes between its new and its previous free-data end
  in the gap until the page is reinitialized. So storage needs no `pd_lower`/`pd_upper`
  contract. PostgreSQL elides the gap between `pd_lower` and `pd_upper`
  of a standard page (`src/backend/access/transam/xloginsert.c:731-756`) and zero-fills it on
  restore (`RestoreBlockImage`, `src/backend/access/transam/xlogreader.c:2213-2224`); a gap that is
  not zero costs bytes here, never correctness. A slotted page holding 3,000 bytes of records
  encodes in under 3,300 (`PageImageCodecTests`), a freshly initialized page as its few header
  fields, and the #1236 benchmark's B-tree leaves, 76% full, average 6,131 bytes of 8,192.
- **Keep the slotted-page residue (#1282).** On 16 pages with 32 records of 240 bytes
  each, deleting eight slots and inserting 512 bytes triggered 16 compactions. Each left
  1,920 bytes of old data before the insert reused 512. Clearing that range at compaction
  saved 1,408 bytes per image after the next checkpoint. With the last eight slots deleted,
  the compaction bracket alone grew 242% and the entire workload saved just one byte.
  That cost rules out clearing even though scattered deletes saved 4.8% overall.

  The table counts framed journal bytes per record operation across the whole workload,
  per insert in the compaction bracket, and payload bytes per `FullPageImage` on the
  first update after the checkpoint. Each pair shows the existing gap and a cleared gap.

  | Deleted slots | Journal B/op | Compaction B/insert | Image B/page | Total journal B |
  |---|---:|---:|---:|---:|
  | Every fourth starting at slot 1 | 525.86 → 500.38 | 6,220.75 → 6,507.69 | 7,865 → 6,456.94 | 370,206 → 352,268 |
  | Slots 24–31 | 395.82 → 395.81 | 582.75 → 1,990.75 | 7,865 → 6,456.94 | 278,654 → 278,653 |

- **No compression (decision).** PostgreSQL's `wal_compression` compresses full-page images only,
  with pglz, LZ4 or zstd, and defaults to `off` (`doc/src/sgml/config.sgml:3668-3699`). The BCL
  offers only Deflate and Brotli. Measured on the #1236 leaves after hole elision (Release, 549
  leaves, three runs per build): Deflate at `CompressionLevel.Fastest` makes a 6,131-byte image
  1,732 bytes (72% smaller) in 100–144 µs, Brotli at quality 1 makes it 1,319 bytes (78% smaller)
  in 26–59 µs. A first touch that journals an image costs 2.3–3.4 µs in steady state (encoding,
  pre-image, append) and its commit 1.3–2.2 µs (the touch rows of "Measurements (#1253)", as
  re-measured in the review), so Brotli would cost 8 to 25 times the cold first touch, 5 to 16
  times the touch and its commit together. The bytes it saves matter only where images dominate the
  journal: under a warm workload deltas do (154 bytes per insert in the #1236 benchmark, 662 per
  SQL statement), and in the cold workload with a checkpoint every 5,000 inserts images are nearly
  all of its 2,888 bytes per insert (the same inserts journal about 150 bytes of deltas when warm).
  Rejected for now; revisit when a cold workload is journal-bandwidth bound or the BCL gains LZ4.
  An encoding of its own would need a format bump, the fence for it.

### The memory bound of pre-images (#1253)

A bracket keeps the pre-image of every page it touches until it completes: rollback restores
from it (rule 5), and since format 3 the commit's deltas are computed against it. Format 2 kept
an 8 KiB copy per page, so a bracket's memory was 8 KiB × the pages it touched, whatever the
pool's size; a `CREATE INDEX` runs in one durable bracket and held a copy of every page it built.
Two measures bound it now:

- **Compact pre-images.** A pre-image is kept as its full image encoding, the page's non-zero
  byte runs. An allocation's pre-image contains just its id and reclaimed type, and
  a page with a large zeroed gap costs only its used bytes. Almost every page an index
  build touches is one it allocated. In `StoragePreImageTests` a bracket that allocates
  ten times a 128-page pool and fills each page halfway peaks below 2% of the 10 MiB of
  full copies, including the table, and spills nothing. A SQL
  `CREATE INDEX` building 3,508 pages over a 1 MiB pool raised the managed heap by 4.4–5.1 MiB
  at its peak, against 31.8–33.4 MiB in format 2 ("Measurements (#1253)"). The Sql suite guards
  it (`SqlCreateIndexMemoryTests`, #1253 review): a file-backed `CREATE INDEX` builds 1,446
  pages, eleven times a 1 MiB pool, in one bracket. It now reads the existing pre-image byte
  accounting inside commit, with every pre-image held, and requires less than 2% of the index's
  fixed page bytes with no spills and release after commit. The former whole-process live-heap
  quarter bound also included runtime/worker state and varied across platforms; it did not
  isolate pre-images. Pool capacity plus compact pre-images account for at most 12% here.
- **The spill past a budget.** Each bracket admits pre-images against `PreImageBudget`,
  half the buffer pool's capacity and at least 16 MiB (16 MiB for the default 32 MiB pool
  and for the 1 MiB minimum). A spill costs a full image in the journal. A generous
  floor lets common brackets keep journaling warm deltas. The #1236 benchmark's 1,000-insert brackets keep up
  to 455 leaf pre-images, about 2.7 MB, and a quarter of a 1 MiB pool (the first budget tried) made
  them journal an image per leaf. Past the budget, a first touch journals the page's full image
  even when rule F does not ask for one,
  stamps the page with it, and keeps only where its frame lies; the commit reads the
  image back to compute its delta, and a rollback reads it back to restore the page. The frame
  is still in the append buffer or already on the journal file, and a checkpoint cannot truncate
  it while the bracket is active. A spill image is an ordinary full page image, so recovery and
  invariant P need nothing new: it is committed content, redundant at worst. The journal is the
  spill area because it already holds the images rule F wrote and needs no file of its own; the
  cost is an image per spilled page (`StoragePreImageTests`: with a 1 MiB budget, a bracket
  rewriting ten times a 128-page pool of 7 KB records never holds more than the budget, and
  commits or rolls back correctly, also after a crash).

**Count spilled locations (#1282).** A probe of 100,000 calls to `RecordSpilledPreImage`
allocated 18,111,120 bytes including table growth, or 181.11 B/entry. The last two arrays
held 156,437 slots in 9,386,272 bytes, or 93.86 B/entry at that occupancy. The previous
charge was zero. On 64-bit .NET each capacity slot costs 60 bytes (56 for the entry,
four for its bucket), plus 52 bytes per table for headers and alignment. Charging capacity
covers the empty slots too. The transaction and storage totals now include those 9,386,272
bytes. Replaced arrays cease to count when the table grows.

The bracket reserves an eighth of the budget for the table. Without a reserve,
charging the table as it grew took the 1,280-page test above to 1,150,760 bytes
on a 1 MiB budget. An eighth leaves room for its 115,912-byte table even if
encoded runs fill their share. The bracket allows for table growth, then keeps the
runs only if their array (24-byte header, rounded up to eight bytes with its payload)
fits alongside the larger of the table and its reserve. A 16 MiB budget thus admits at
most 14 MiB of runs. The table can still grow past the reserve or even the budget. A
million entries need at least 60 MB. A location cannot itself spill, so the bracket
charges the excess and spills every further image once the budget is exhausted.
This keeps large DDL and `INSERT ... SELECT` brackets possible. `StoragePreImageTests`
crosses a 768-byte budget with locations alone, then allocates another page and verifies
that both commit and rollback release the full charge.

Voron bounds the scratch pages of a write transaction with scratch files
(`MaxScratchBufferSize`, 256 MiB, `src/Voron/StorageEnvironmentOptions.cs:272`) because its
transactions are no-steal. A steal pool can use its journal of images for spill.

### No reader sees a rollback's restore half done (#1371)

A rollback restores each page it touched in place, and two kinds of reader read those pages
without the page write lock the bracket holds: a record read (`TryReadRecord` or `ReadRecord`
through a reference, or the `StorageUnitIterator` scan), which pins one page, and a latched
structure's reader (a B-tree cursor), which follows references from page to page under the
structure's latch. Until #1371 the
restore applied the pre-image to the live page: `PageImageCodec.TryApplyImage` cleared the page
outside its LSN and checksum and wrote the pre-image's runs back in page order, with no latch and
nothing a reader could check. Both kinds of reader saw it half done:

- **The index.** Every other writer of a tree took the tree latch its cursors read under; the
  rollback took none. A SQL seek beside a failed multi-row `INSERT` read cleared leaves and
  followed an entry reference of zero to page 0, missed committed keys, or met a root that was no
  node (`Database.Indexing` DESIGN, "A rollback restores the tree under its latch", which has the
  failure rates).
- **The records.** A failed statement's rows go to its table's current write page, which also
  holds the committed rows inserted just before it ("Per-owner record chains"). While that page
  was cleared, a read of a committed row found the page's type zeroed or its slot past the slot
  count, and `TryReadRecord` returned false, which every model reads as "reclaimed": the SQL seek
  and range seek, the key-value lookups, the Documents index reads and the Graph store skipped
  the row without an error. The #1362 decode re-read never ran, because nothing was decoded. The
  first #1371 fix, which latched only the index pages, still lost 56 to 247 committed rows a
  minute from SQL range seeks beside failing inserts and committing updates (#1371 review; every
  such skip was a read that overlapped a restore). `StorageRollbackRestoreReadTests`' race
  reproduces it at the storage level within 8 to 130 ms on every run, and
  `SqlUniqueViolationRollbackRaceTests`' heap-page race (a committer and failing inserts sharing
  the write page, readers seeking the newest keys) failed 3 of 3 runs, two within 0.3 s.

**A record page is restored in one copy that the read confirms against.** `RestorePage` builds
the restored page in a scratch buffer first (the live page's bytes, then the pre-image over them,
including the journal read of a spilled pre-image), and only then copies it over the live page in
one pass. The bytes the pre-image shares with the page keep their value throughout, so committed
records beside the failed bracket's inserts never change at all. The copy is bracketed by the
buffer-pool frame's restore sequence, a sequence lock: the restore makes it odd before the copy and
even again after, and the three pinned record reads (`TryReadRecord`, the unit iterator, and the
protected `ReadRecord` behind the model storages' `ReadEntry` and `ReadRow`) load
it before and after each read (with `Volatile.ReadBarrier` between the read and the second load),
wait while it is odd, and read again when it moved. That covers what the single copy does not: a
committed record the failed bracket rewrote in place, and the failed bracket's own records, which
a scan returns (the models filter them by their stamps) and which the copy zeroes under the
reader. A malformed read that a
restore overlapped is read again rather than reported as corruption. PostgreSQL publishes its
backend status entries with the same protocol (`st_changecount`,
`src/include/utils/backend_status.h:101-116`, `:181-238`); it reads a heap page under a buffer
share lock instead (`src/backend/access/heap/heapam.c:647`, `:1706`), which a pinned reader here
does not take.

- **Each half is needed.** With the read's check disabled, the single copy alone kept every
  committed record readable, but the scan race read the failed bracket's records torn (3 of 3
  runs), and the tests that hold a restore open while a read or a scan starts
  (`StorageRollbackRestoreReadTests`) fail at once. Without the single copy the sequence alone
  would be correct, but a reader would wait out a journal read for a spilled pre-image.
- **Forward writes advance the sequence too (D1, #1365).** Every writable handle opens a
  frame-local mutable epoch before changing live bytes and closes it on disposal, including
  allocation/free clears, `UpdateSlot`, tombstone stamps and LSN stamps. Nested handles from
  the same physical transaction keep the sequence odd until the last closes; nested boundaries
  also invalidate earlier reads. `MarkDirty` does not end the scope: bytes may still change.
  Existing-page first-touch journal I/O precedes the mutable scope. Rollback builds its private
  image, including spilled-image I/O, before opening the short live-copy scope.
- **Writer identity and lifetime.** A private frame gate tracks the physical transaction;
  it does not hold a thread-affine monitor across the handle's lifetime. Disposal remains
  idempotent and may run on another thread. A synchronous read on the writer's own thread sees
  its forward changes; another thread waits. Nested mutable scopes for a page must
  use one thread; cross-thread nesting throws before exposing mutable bytes. A sole
  mutable handle can move to a serialized continuation. Public raw mutable handles
  carry read permission through an AsyncLocal scope bound to the handle and epoch,
  including reads before accessing Page on the continuation. Weak handle references
  prevent a stale context after cross-thread disposal from retaining frames or pools.
  Context transitions count active flows and invalidate read tokens without taking
  locks. A forked reader cannot inherit bypass permission while its writer's context
  remains active; a serialized awaited continuation is the sole active flow.
  Each raw handle registers its current permission token on its pinned frame. Accessing
  Page from a different context gives that handle a new token, revokes the previous
  context's token and invalidates prior read tokens before exposing the memory. A fork
  sharing an active token receives its own token at this handoff; its later awaited
  continuation can read even before another Page access. A raw own-read always requires
  its handle's current token. That token's writer thread can read while an unrelated
  inherited task remains active; a fork on another thread cannot use its parent's token
  concurrently. A physical thread id alone never grants raw read permission.
  Registration adds no field to ordinary read
  handles, and disposal removes it under the writer-release monitor acquisition;
  ordinary read-pin disposal takes no writer monitor. Retired epochs cannot affect a later typed writer.
  Callers must never use a handle or its borrowed memory
  concurrently across threads; moving nested scopes to a continuation is refused.
  Ordinary pins and typed synchronous record operations create no ambient scope.
  Rollback excludes that bypass before advancing
  its sequence, and an own-thread reader captures its token before checking permission. A
  restore starting after permission therefore invalidates the copy. The wait loop rechecks
  permission after a nested restore ends, even with the outer handle still active. Completion
  publishes the transaction's inactive state with a volatile store. A reader or later writer
  retires a completed bracket's epoch even when its handle remains pinned, and late disposal
  cannot close a newer epoch. Only that exceptional lifetime allocates retired-epoch accounting.
  An interrupted raw overwrite wait releases its newly acquired pin and rethrows the same
  failure. Mutable access is valid only while the bracket is active. Normal handle allocation size is
  unchanged; all sequence work is frame-local, with no process-wide per-write atomic counter.
- **Allocation publication.** The map reserves an identity without publishing it. Pinning,
  growth and initialization hold no map monitor. Raw allocation publishes after initialization;
  transaction allocation additionally waits for owner stamping and first-touch ownership.
  Allocation predicates exclude reservations; failure uses the existing free path. A stale
  reader that passed the map before free/reuse still confirms its copy against the frame.
  Exact-EOF short-read speculation was ruled out: `Pin` supplies a zero frame there. Premature
  visibility was confirmed; a partial-page read retains its existing I/O failure.
- **Evidence.** The eight original `StorageInPlaceReadTests` cases all failed before the fix:
  all three read paths returned a synthetic half-written record, four record mutations left
  the old sequence valid, and allocation exposed the reserved identity. Tests observe a real
  frame-wait event or completion, with 30-second hang guards. Additional cases exercise size
  changes, nested handles, completion, cross-thread disposal, token wrap, a copy-to-confirm
  write, rollback after own-read permission and interrupted overwrite cleanup. The complete
  focused set has 23 cases.
  PostgreSQL's change-count reference above informs the ordering/private-copy protocol;
  no code was copied. The writer lifetime implementation is specific to Cohesion.
- **Measured cost.** On .NET 10.0.13 / SDK 10.0.401, Windows ARM64 Release with tiering
  disabled, one warmup and twelve samples per build, a 64-byte owner-scoped `TryReadRecord`
  (200,000 calls/sample) moved from median 77.518 to 80.02475 ns/read. Same-size `Update`
  (100,000 calls/sample in one physical bracket, begin/rollback outside the interval) moved
  from 109.216 to 160.9625 ns/update. Eleven of twelve read samples and all twelve update
  samples exceeded the before median. Allocation stayed 136 bytes/read and 48.003760
  bytes/update; the latter amortizes first touch. The private writer gate and ordered epoch cost 51.7465 ns/update
  in this small in-memory kernel workload. These are descriptive measurements, not timing
  assertions; correctness requires the D1 ordering. Rollback still copies a page twice.

**A latched structure's pages are restored last, under its latch.** `StoragePageLatch` is the
tree latch, owned by the storage so a rollback can take it. A structure whose readers take no
page write lock passes its latch to `OpenPageForWrite(transaction, page, latch)` or
`AllocatePageForWrite(transaction, type, latch)`. The storage refuses the write unless the calling
thread holds the latch exclusively, enlists the latch with the transaction (once per latch) and
marks the page as latched. `RollbackTransaction` restores every other page first, with no latch
held, then takes every enlisted latch exclusively in creation order. It restores
existing latched pages first, removing parents' links before restoring newly allocated
pages to `Reclaimed`. It releases write locks and returns the ids under the latches,
then drops the latches before appending the rollback record. A latch the rolling-back
thread already holds exclusively stays held. A cursor therefore sees the tree
as the failed statement left it or as it was before.

- **Record pages first, outside the latches (#1371 review).** The first version of the fix held
  every enlisted latch for the whole restore, record pages and the journal reads of their spilled
  pre-images included, so a large failed statement held off every reader of the indexes it
  changed for its whole restore. The record pages need no latch, and no reader needs them restored
  together with the index pages for versioned model records: the failed bracket's stamped
  entries are invisible to other snapshots, and committed entries name committed records the
  restore leaves in place. Unversioned physical index entries keep inline payload bytes on
  their latched page; mutable pages referenced by an unversioned entry must share its
  latch to restore atomically (#1809). For a
  failed 20,001-row `INSERT ... SELECT` into a table with two indexes (430 pages touched, 332 of
  them index pages) the latches are now held 0.39 to 1.39 ms, against 0.70 to 3.23 ms for the
  whole restore. `StoragePageLatchTests` checks the order: when the rollback waits for a reader's
  latch, the record page is already restored.
- **Creation order, so no rollback deadlocks another.** Latches are taken in the order they were
  created (`StoragePageLatch.Order`), not the order a transaction enlisted them, so two rollbacks
  that enlisted the same latches never each hold one while waiting for the other
  (`StoragePageLatchTests` holds the first latch while both roll back and checks the second is
  free). A rollback otherwise waits only for the latch's readers and writers, and neither waits
  for anything this rollback holds: a reader holds one latch and waits for nothing else, and a
  writer whose page another bracket write-locks fails instead of waiting.
- **The commit needs no latch.** A commit reads each page to compute its delta and writes only
  the page's LSN field, which no structure reads.
- **The overloads without a latch are unchanged**, and right for pages read under a pin
  (records) or read by nothing until their owner publishes them (a new tree's root page).
- **Physical index rollback retained (#1393, approved).** PostgreSQL and Voron never restore a page a reader can see:
  PostgreSQL leaves an aborted transaction's index entries for later pruning, and Voron writes
  into private page copies that a rollback discards. Moving index pages off physical rollback
  needs a statement-level stamp or a logical statement undo, and a bracket that can commit some
  pages while rolling back others, which this storage does not offer; the `Database.Indexing`
  DESIGN records the approved status quo and its tradeoffs.

### The debug consistency check (#1253)

Format 3's correctness rests on rule 8: nothing changes a pooled page outside a bracket's touch.
A change made outside one is invisible to every later delta, so a full image used to mask it and
format 3 would not. The check is PostgreSQL's `wal_consistency_checking` moved into the writing
process: PostgreSQL logs a full-page image with every record of the chosen resource managers
(`src/backend/access/transam/xloginsert.c:653-654`, `717-720`) and, after replaying the record,
compares the replayed page with it, failing with "inconsistent page found"
(`verifyBackupPageConsistency`, `src/backend/access/transam/xlogrecovery.c:2452-2551`).

`StorageConsistencyCheck` replays every page record the storage journals onto a shadow copy of
the page, exactly as recovery would (the same decoder, the same base-LSN check), and compares the
shadow with the pooled page, outside the LSN and checksum fields:

- after every commit, each page the commit journaled a delta or image for, and each page it
  touched and left unchanged; a commit's shadows take effect only with its commit record, as
  recovery's do;
- after every rollback, each page it restored; a difference there takes the storage offline, and is
  not repeated;
- at every first touch above the redo point, before even a spill can replace the base
  image. The pre-image must equal what recovery rebuilds at the page's LSN.
- at every checkpoint, every shadowed page, before the restart discards the records.

Those compares cover the pages with a record since the redo point. **The audit of rule 8** covers
every other page too (#1253 review). A page at or below the redo point has no shadow, but only a
bracket's touch may change it, and that touch first journals an image and stamps the page above
the redo point. So:

- **a write-back of a dirty page at or below the redo point is refused** (the buffer pool's
  `WriteBackAudit` hook): a checkpoint, a steal or the page writer would otherwise put a change
  no record describes into the data file;
- **the touch that images such a page first compares the pool's copy with the data file's**: the
  image would otherwise journal the change as committed content. The compare also catches a
  change that was never marked dirty.

Before the review only a page imaged since the checkpoint was checked: a byte flipped through a
pinned handle right after a checkpoint went unreported whether a checkpoint wrote it out or the
next bracket's image absorbed it (the review's probes A1 and A2, now `StorageConsistencyCheckTests`
cases). The pages the storage writes outside the journal on purpose — allocation's clear (the
allocating bracket images the page at its touch, invariant A), a new file set's first page, the
checkpoint anchor pages, and test-only raw frees through the internal page-manager API — are reported to
the check and exempt from those two audits until the next checkpoint has written them; page 0
never enters the pool. What remains unchecked is a change never marked dirty to a page that is
neither touched nor written back again: readers see it until the page leaves the pool, and
neither the data file nor the journal ever held it.

The check is off unless `COHESION_STORAGE_CONSISTENCY_CHECKS` is `1` or `true` or a
test calls `EnableConsistencyChecks`. Only an enabled check creates a shadow cache or
tracks journal frames for comparison. A touch at or below the redo point still checks
the data file's copy unless exempt.

**Shadow bound (#1282).** Each check uses at most 128 materialized shadows (1 MiB
of page bytes), including the comparison in progress. Committed shadows leave in
least recently used order. A commit checks each change in the reproducible base's
buffer before stamping the page. Only the commit record makes the result visible.
Up to 127 pending results across all brackets stay pinned outside the eviction list.
The remaining slot lets any bracket check another record. When all pins are taken,
the check reuses this scratch buffer and retains just the pending frame location.
Pending locations stay private until commit and are dropped on rollback. A failed
commit therefore leaves the previous committed chain available for the rollback
compare. No other shadow needs a pin.

The check remembers each tracked page id until `Forget` or checkpoint, including
evicted pages. It can replay up to eight frame locations per page directly from
the journal's buffers or file, checking the frames and each base LSN. This avoids a
full scan per streamed page. Longer chains and pages recovered before the check
started use the journal scan to find commits and replay the page. After a failed
drain the medium can lack committed records that a rollback still needs to compare.
Only the live check continues the scan through the frozen detached and append
buffers. It skips LSNs already read from the medium in case a partial write included
complete frames. A missing image violates invariant P and fails the comparison.

A checkpoint checks every tracked id before truncation. Only the page buffers
have a fixed bound. The page index and write-back exemptions grow with pages,
pending locations with changes awaiting commit, and the general scan temporarily
collects committed transaction ids.

The #1253 review's two memory failures reproduced under a 64 MiB GC heap cap.
With the bound, both `BlobProcessTests` streaming 128 MiB with automatic checkpoints
disabled and Blob.Client streaming 256 MiB over the wire pass with the check enabled.
The earlier audit of pages at or below the redo point reported no differences in
the #1253 review. The seeded crash fuzz ran 60 seeds and 11,415 crash points with it on.

A rollback of a bracket whose commit record is in the journal is refused in every mode since the
#1253 review, not only by the check: recovery would redo what the rollback undid in memory, and
the page's next delta would name a base the journal moved past ("Commit durability modes").

### Failed appends (#1226)

A journal append that fails must not leave the journal or the storage in a state that
outlives the failure. Since #1252 an append writes nothing, so it fails only when it has to
drain a full buffer (or write a frame larger than the buffer) and that write fails, which takes
the storage offline ("The append buffer" above; "A failed durable flush takes the storage
offline" below). The bookkeeping below still holds for every failed append, offline or not:

- **A partial frame is left to recovery.** A write that fails part way can leave the start
  of a frame at the end of the file, and the read scan stops at the first frame that does
  not verify, so a frame written after it would be invisible to recovery. The failed write
  takes the storage offline, so nothing is written behind those bytes; the reopen's read scan
  stops at them and its first write cuts them off (next item). PostgreSQL stops the server on
  any failed WAL write (`ereport(PANIC, "could not write to log file ...")`,
  `src/backend/access/transam/xlog.c:2529-2532`). Until #1252 every append was its own write:
  a failed one cut its partial frame back off and the journal kept appending, refusing appends
  with `JournalException` only when the cut failed too. A buffered journal cannot do that
  safely — the frames a failed drain carried are already described by pages in the buffer pool,
  full page images included — so the cut and the refusal are gone.
- **Appends resume after the last verified frame.** The opening scan sets the append offset.
  When extra bytes follow, the first write of frames cuts the file to that offset **and forces
  the cut before writing** in a durable mode. A crash can leave frame n, a hole, then an intact
  n + 2 from the same cycle. Filling the hole with a different n + 1 could expose n + 2. A
  second crash could keep the replacement and lose the cut unless the cut was forced first.
  This also protects recovery scrubs before the deferred opening checkpoint. Under `None` the
  cut alone suffices for the process-crash guarantee. An opening checkpoint can start a fresh
  cycle immediately. A refused open writes nothing. Live scans (`ReadAll`, `ReadSequential`,
  `GetRecoverySummary`, `ReadRecoveryAnalysis`) neither reposition the writer nor request a cut.
- **A page whose full page image fails is not locked.** A first touch takes the page's
  write lock, then appends the page's full image when rule F asks for one. When that append
  fails the page is still unmodified and the transaction holds no pre-image of it, and commit
  and rollback release page locks by pre-image, so the touch releases the lock itself before the
  failure propagates. Otherwise the page would stay locked to a finished transaction,
  and every later transaction touching it, the retry of a failed undo included, would be
  refused until a restart.
- **A bracket whose begin record fails is not counted.** `BeginTransaction` counts the
  bracket as active before it appends the begin record (under the lock checkpoints
  take), and returns the count when the append fails, since no scope exists for the
  caller to complete. Otherwise every later checkpoint would refuse to run until a
  restart.
- **A rollback ends its bracket even when its rollback record fails.** The record is
  advisory: recovery redoes no change of a bracket without a commit record. Once the pages
  are restored from their pre-images, the bracket's page write locks and its place in
  the active count are released, and the scope is completed in the same step, before
  the append failure propagates; disposing the scope afterwards does not roll it back
  a second time.
- **A page that cannot be restored takes the storage offline.** A restore needs the device when
  the pool evicted the page: it is read back, and the frame it takes may hold a changed page that
  has to be written first. The restore changes the page only once everything it needs is in memory,
  so a failure is repeated safely, up to five times with 100 ms of pauses for a page: a device often
  works again at once, and a pool whose frames are all pinned frees one soon. If the fifth attempt
  fails too, the storage goes offline with `StorageOfflineCause.PageRestore` and the bracket ends.
  A fault of the engine itself, such as a difference the consistency check finds, does the same at
  the first attempt. No caller repeats a rollback, so a bracket left active would keep its page
  write locks and refuse every checkpoint for the life of the process. The structures whose latches
  the bracket enlisted may be restored in part. `StoragePageLatch` therefore refuses every later
  hold of those latches with the storage's error: a statement that waited for an index during the
  rollback fails, where it would otherwise return too few rows and succeed. Recovery redoes no
  change of a bracket without a commit record, so the reopen has the pages as they were.
  `StorageRollbackFailureTests` fails one write, a few and every write of a rollback;
  `SqlStatementRollbackFailureTests` does the same to an `UPDATE` larger than the buffer pool.

### A failed durable flush takes the storage offline (#1243)

A failed fsync leaves the storage unable to know what the media holds: the operating system
may have kept the bytes it was asked to make durable, or dropped them and marked its cache
pages clean, and a second fsync can then report success
for writes that never reached the device. That is PostgreSQL's 2018 "fsyncgate", and PostgreSQL
answers it by never retrying: a WAL fsync failure is `PANIC` (`issue_xlog_fsync`,
`src/backend/access/transam/xlog.c:9877-9937`), a failure inside the commit critical section is
`PANIC` (`RecordTransactionCommit` runs the commit record's insert and `XLogFlush` between
`START_CRIT_SECTION` and `END_CRIT_SECTION`, `src/backend/access/transam/xact.c:1470-1583`), and
with `data_sync_retry` off, its default, a data-file fsync failure is `PANIC` too
(`data_sync_elevel`, `src/backend/storage/file/fd.c:3966-3987`). Recovery from the WAL on the
media then decides what survived.

The storage does the same without stopping the process. When a durable flush of the journal
(`EnsureDurable`, `FlushPendingCommits`, any `Flush(forceDurable: true)`), a write of the
journal's append buffer (a drain, #1252: "The append buffer"), or a durable flush of the data
file (the checkpoint's and the header write's data flush) throws, or a header slot write fails
once it was issued (#1268, "A header write that fails after its slot write was issued" below),
the storage goes **offline**. So it does when a page of a rolled-back bracket cannot be restored
("A page that cannot be restored takes the storage offline", above).
`StorageOfflineException.Cause` (`StorageOfflineCause`) names which
operation failed: `JournalFlush` for any failure to get the journal onto its
file, a drain as much as an fsync, since either leaves the journal's tail on the media unknown
(the storage's own message names the operation: "a write of the journal" or "a durable flush of
the journal"); `DataFlush`; `HeaderWrite`; or `PageRestore`. The engines' coded refusals word it
("a write or flush of the journal", "a durable flush of the data file", "a write of the file
header", "the restore of a rolled-back page"); a
caller that tells the causes apart reads the enum, never the message:

- **The failing call throws `StorageOfflineException`** (`CK06002`), carrying the I/O
  failure as its inner exception. The journal latches the error under its append lock, so no
  append can slip in behind the failed flush; a data-file or header failure, and
  `TakeOffline`, latch the journal too. The journal's latch is the storage's only one: it keeps
  the first error, and `Storage.OfflineError` and `IsOffline` read it, so they report for the
  life of the instance the error `OnOffline` was raised with. A failure that loses a race to it
  (a header slot write or data flush in flight when a drain on another thread fails) throws the
  refusal of that first error, not its own. Before the #1268 review the storage kept a latch of
  its own beside the journal's and read it first, so such a failure replaced the reported error
  after `OnOffline` had run, and an engine's refusals named the header write while the journal's
  refusals and the abandoned lock waits named the drain (`StorageOfflineTests`, "a header write
  failing after a drain took the storage offline keeps the drain's error").
- **Nothing more is written to either file.** Every later journal append, flush, durable
  wait and checkpoint, every page write-back, eviction of a dirty page, file extension and
  `FlushAll` (the buffer pool's write guard), every header write, every new storage
  transaction and every record change throws `StorageOfflineException` (`StorageOfflineException.Refusal`,
  same code and cause). Closing writes nothing: `ShutdownFlush` returns at once. Reads of
  resident and on-disk pages still work; the engines refuse every operation of an offline
  database before it reaches the storage, with the area root's `DatabaseOfflineException`
  (`Database` DESIGN.md, "Error model"; each engine's DESIGN.md, "Storage operations").
- **A commit whose record was appended ends committed in memory.** The journal
  records the commit LSN on the bracket as it buffers the frame, before any
  notification can throw. Any failure after that point takes the storage offline,
  including a failure in a checkpoint notification, the consistency check, an
  inline or deferred confirmation, or a pending free. `UnconfirmedCommit` releases
  any remaining page write locks and removes the bracket from the active set if
  it is still there, so close can finish. Recovery decides the pending frees and
  replays the bracket if the commit record survived. Rolling the pages back in
  memory would contradict a surviving record.
  The exception for this operation carries `StorageOfflineException.CommitRecordWritten`.
  A refusal of a different operation leaves it clear. The engine reports a flagged
  failure as `DatabaseTransactionCommitUnconfirmedException`. This also covers a
  physical statement bracket in `TransactionCoordinator.ApplyStatementAsync` even
  when its logical transaction has no commit record. The conservative report lets
  the caller check the outcome after recovery.
- **Group-commit waiters are released.** Going offline abandons the group-commit gate: every
  commit waiting on it wakes at once instead of waiting out its window for a flush that will
  never come, and its own durability request then gets the offline refusal, unless its LSN was
  already durable before the failure.
  The offline group-flush regression waits for an actual monitor waiter, then verifies a signalled,
  abandoned wait and the offline refusal. Opt-in internal wait records distinguish this from a
  timed-out self-help window; elapsed time is diagnostic and the join has a 30-second hang guard.
- **Offline notification.** The call taking the storage offline raises `Storage.OnOffline`
  exactly once with the error, before returning or throwing. The hook runs outside
  the journal and group-commit locks but can hold the storage's header, transaction
  or pool lock. Every engine ends lock waits through `TransactionCoordinator.AbandonLockWaits`,
  which does no lock-table work on the calling thread. Every path to offline raises
  the hook, including a failed append-buffer drain or header slot write.
- **Only a reopen brings it back.** Disposing an offline storage writes nothing; opening the file
  set again runs recovery over the journal as the media holds it. Every engine lists an offline
  database in `DatabaseEngine.OfflineDatabases`, and `Database.Hosting` reports the application
  unhealthy while one is listed, so an operator, or an orchestrator that restarts an unhealthy
  process, learns of it; a running hosted application reopens it by itself with backoff (owner
  decision 22).

Before #1243 a failed journal fsync surfaced as a plain `IOException` from the commit, and the
next commit's flush could succeed and acknowledge work whose earlier records had been dropped. A
failed data fsync in a header write let a retried checkpoint restart the journal over pages the
operating system may have discarded. `StorageOfflineTests` covers both files, the refusals, the
quiet close and the reopen; every engine has an offline test that fails a journal fsync through
a fault-injecting storage strategy and reopens with and without the unconfirmed record's bytes.

### An engine gives up on a storage (owner decision 25 of 2026-10-06)

The storage takes itself offline only for its own device failures. Its engine takes it offline
too, through the same latch, when it gives up on the database: one of its background workers
kept failing on the database for the engine's window across its minimum of failed passes (owner
decision 42 of 2026-10-07), or the journal reached the engine's hard cap while its checkpoints
kept failing (the root's `DESIGN.md`, "A failure that persists takes its database offline").
`Storage.TakeOffline(StorageOfflineCause, string,
Exception)` is that entry point:

- **Five causes are the engine's.** `CheckpointFailures`, `PageWriteBackFailures`,
  `WriteAheadFlushFailures` and `VersionPurgeFailures` name the worker whose work kept failing;
  `JournalSizeLimit` names the cap. `StorageOfflineException.Cause` reads them like the four
  device causes, and an engine's refusal words them ("its checkpoints kept failing and its engine
  gave up on it"). A device cause passed here is refused with `ArgumentOutOfRangeException`: only
  the storage reports its own device failures, so a cause never claims an fsync that did not fail.
- **The message names the worker; the inner exception is its last failure.** The engine passes
  the reason ("the engine's checkpoint worker 'orders/checkpoint' failed on database 'orders' on
  101 passes in a row over 100 s, at least the engine's window of 100 s"), and the storage's
  `CK06002` message reads "The
  storage is offline: {reason} (last failure: {message}). Its engine stopped retrying, …".
- **Everything else is the offline storage of #1243.** The journal latches the error under its
  lock, the group-commit waiters are released, `OnOffline` is raised once and
  the database's lock waits end. Nothing more is written, including at close. Only a
  reopen, whose recovery reads the journal, brings the file set back. Nothing about the media is unknown here, unlike after a failed fsync, so the reopen's
  recovery replays an intact journal; the latch is the same so that no engine path can write to a
  database it gave up on. A storage already offline returns `false` and keeps its first error.
- **The engine calls it on a thread of its own, never a background worker's.** The latch is
  taken under the journal's append lock after acquiring its medium lock, so the call
  waits for a flush in progress. Called on a worker's thread it would hold back every other
  database the worker serves for as long as one database's fsync hangs, the stall #1268's
  checkpoint lanes isolate; the root engine base queues it to the thread pool instead (owner
  decision 25 review).

Neo4j gives up the same way, through its database's `DatabaseHealth.panic`, once its checkpoint
failed ten times in a row (`community/kernel/src/main/java/org/neo4j/wal/checkpoint/CheckPointScheduler.java:41-75`);
PostgreSQL's checkpointer retries a failing checkpoint every second for as long as it runs
(`src/backend/postmaster/checkpointer.c:286-345`) and stops only when the full device fails a WAL
write (`src/backend/access/transam/xlog.c:2529-2532`). `StorageOfflineTests` covers each engine
cause (offline once, refusals with the cause, nothing written, the first error kept) and the
refusal of a device cause.

### The physical/logical bracket interplay (MVCC layering rules)

Logical readers reserve storage-counter sequences but open no physical bracket and append no
lifecycle records (#1280). The coordinator appends a logical begin only at first apply, before
the physical bracket can stamp versions, and only enrolled writers append logical commit/abort
records or wait for commit durability. A reader promoted after a checkpoint enrolls at that same
point, so recovery can classify its stamps even though the checkpoint never anchored it.
Physical bracket durability and the rules below are unchanged.

The MVCC session binding (area DESIGN.md §3.8, first delivered by the SQL
engine) added three storage-side rules that keep the logical layer sound:

- **One sequence namespace.** `Storage.ReserveTransactionSequence()` +
  `Storage.BeginTransaction(long sequence)` let an engine's transaction manager
  allocate from the storage's own counter and pair each logical transaction with
  a bracket that *adopts the same sequence*. The bracket's commit record then
  proves the logical transaction at recovery — there is no window in which page
  images are committed under one sequence while the logical outcome hangs on
  another, and internally sequenced brackets (catalog self-commits, auto-commit
  record operations) can never collide with manager-assigned sequences. An
  adopted bracket appends **no begin record** — the reserving caller's
  transaction log owns lifecycle records; the bracket contributes page images
  and its commit/rollback record.
- **The sequence floor.** Every header generation persists the storage's high-water
  transaction sequence (the slot's sequence floor, written with every header
  write). On open, sequence assignment resumes above `max(journal-max, floor)`:
  a checkpoint restarts the journal, the only other sequence witness, while
  MVCC row stamps persist in data pages, so a recycled sequence would corrupt
  snapshot visibility.
  Reservations use `Interlocked.Increment`, including internally sequenced brackets;
  adoption raises the same counter with compare/exchange. Reservation takes no transaction
  lock, so manager begin cannot hold its snapshot lock behind a checkpoint (#1269).
  At a checkpoint, physical brackets and logical writer enrollment are excluded through
  truncation: the captured floor bounds every stamp whose journal witness can be discarded.
  Concurrent reservations above it stamp nothing, and later promotion appends a new BEGIN
  and physical records to the retained journal. Non-checkpoint header writes truncate nothing.
- **Checkpoints carry logical writers; the open-time checkpoint is deferrable.**
  `Checkpoint(ReadOnlySpan<long>)` embeds the in-flight *logical* sequences it is given
  in the new checkpoint record and, first, in the header's checkpoint anchor
  before their begin records disappear. `TransactionRecovery.Analyze` combines the anchor
  with the journal summary so an unproven writer still classifies as aborted even if the
  checkpoint record was lost (see "Checkpoints"). The transaction layer passes only its writers: a reader
  stamps nothing. Storage-level brackets must still be quiescent — the
  active-count interlock is unchanged, and logical actives are the caller's to
  supply because storage cannot see above its own layer. Symmetrically,
  `OpenExisting(checkpointOnOpen: false)` lets an engine analyze the recovered
  journal *before* the restart retires the records classification reads.
- **A bracket may defer confirmation.** `Commit(awaitDurability: false)` appends
  the same records and releases page locks. An outer logical commit can confirm its
  statement brackets by confirming a later record in the same ordered journal.
  A self-committing writer can instead release admission and call `ConfirmCommit()`
  before publication ("Commit durability modes"). Recovery redoes any bracket whose
  commit record survived. The write-ahead gate still protects stolen pages.
  Its frees return pages to the allocator once its commit record is appended,
  before the record is durable. A page written outside the journal must not reuse
  one first. A header write makes the
  journal durable through its last record before it writes an anchor page ("Checkpoints").

Until storage format 3 the journal carried two full 8 KiB images per page per bracket, chosen
so that recovery was a pure last-record-wins overwrite. The cost (33 KB per one-row SQL
statement, #1236) made byte-range deltas a measured need; format 3 (#1253) keeps recovery
model-agnostic — deltas are byte runs, not per-model operations — at the price of ordered redo
("Recovery replay rules").

### Recovery replay rules

Recovery is ordered, redo-only replay from the checkpoint the journal starts at
(`StorageRecovery`, storage format 6):

- **A full page image is restored unconditionally**, whatever became of the bracket that
  journaled it. For an allocation the image overwrites even an initialized page stolen
  to disk. Without a commit, the open-time header scan finds `Reclaimed` and adds
  the id to the free map without listing it in either owner directory. This holds
  before, during and after rollback. If the file extension never reached disk,
  the uncommitted image alone does not extend it. A later allocation of the same id
  supplies its own image.
- **A delta or committed image applies only with its bracket's commit record**, and only to a
  page rebuilt at exactly the base LSN it names. A delta of a bracket without a commit record is
  ignored (a crash between a bracket's last delta and its commit record leaves such deltas).
- **Any other LSN is a gap in the page's chain** — a lost record, a page changed outside a
  bracket — and fails the open with `StorageCorruptionException` naming the page and both LSNs,
  rather than rebuilding a page that never existed. So does a committed delta with no image
  before it.
- **Each rebuilt page is written with the LSN of the last record applied to it**, which is the
  base the next bracket's delta names. An engine's open defers its checkpoint and scrubs first
  (`Database.Transactions` DESIGN.md, "Recovery and checkpoint interlock"), so the journal grows
  past the recovered records before it is truncated; the scrub's deltas name the recovered LSNs,
  and a crash during the scrub recovers through the same chain
  (`TransactionCoordinatorScrubCrashTests`).
- **No undo.** Rollback is in memory (rule 5 above), and an uncommitted bracket's stolen bytes on
  disk are overwritten by the page's image and the committed changes after it. That also repairs a
  torn data page — a write a crash left with some of its sixteen sectors new and the rest old —
  because recovery never reads a page that has an image in the journal: every page a checkpoint or
  the steal path wrote since the checkpoint was changed by a bracket, so it has one (invariant P).
  PostgreSQL restores a full-page image whenever its `BKPIMAGE_APPLY` flag is set, whatever the
  page's LSN, and applies a record's own changes only to a page whose LSN is below the record's
  (`XLogReadBufferForRedoExtended`, `src/backend/access/transam/xlogutils.c:395-447`); its images
  are post-images of logged changes and it never undoes a page, so it needs no commit gate. The
  combination here — pre-image images, commit-gated deltas — rests on invariant P, not on that
  precedent.
- **The page LSN on disk no longer decides anything.** Format 2 skipped an image when the page on
  disk verified at exactly the target LSN. A warm first touch stamps no new LSN, so a stolen
  uncommitted write carries the LSN of the last committed record before it, and the LSN on disk does
  not identify its content: recovery rewrites every page that has a record in the journal. That is
  the trade-off against fewer bytes to read ("Measurements (#1253)").
- **A page past the end of the data file** that only images of uncommitted brackets describe is
  not written: its extension never reached the file, so nothing was stolen there. Format 2 skipped
  a before-image past the end for the same reason.

**Invariant P.** *If a page's LSN is above the redo point C, the journal holds a full page image
of the page at an LSN no higher than the page's.* Recovery replays the journal from its first
record, so it rebuilds such a page from that image. C is the rule-F threshold, a conservative
one: every record the journal no longer holds has an LSN at or below C, but C may lie above
records the journal still holds (step 1), which only makes rule F image a page sooner. (Before
the #1253 review P placed the image in (C, page LSN], which a non-checkpoint header write makes
false; recovery never relied on it.) Proof, by induction over every change of C and of a page's
LSN:

1. *Where C is set.* Only a checkpoint and an open set C, and each leaves every page at or below
   it, or rebuilt from an image in the journal.
   - *A checkpoint* runs with no bracket active and flushes every page first, and every LSN a page
     carries came from a record appended before the checkpoint record, whose LSN becomes C. Every
     page is at or below C, and P holds vacuously.
   - *An open* sets C to the highest of three LSNs. The journal's checkpoint record. The LSN floor
     of the newest header generation protects a restart that loses its first frame.
     Without this floor C could fall to zero, leaving pages above it whose next delta would
     have no image to chain onto (`StorageFormatTests`). Every
     header generation persists the floor, a non-checkpoint one too (`Flush`, a non-idle
     shutdown), which truncates nothing: C then lies above images still in the journal, which is
     why P places the image only below the page's LSN. And the LSN of every page recovery did not
     rebuild, read by the open's page scan from a page whose stamped checksum verifies (#1253 review): such a page
     has no record in the journal, yet its LSN can be above the other two when the journal lost
     the records that stamped it — under `CommitDurability.None` the write-ahead gate drains the
     journal without an fsync, so a power loss can keep a stolen page and lose the journal's tail;
     a journal file lost, or restored from an older copy, does the same. The open raises the
     journal's next LSN above that page too, so LSNs never fall below one a page carries
     (`StorageRedoTests`, "a page that outlived its journal records" and "a data file newer than
     its journal"). Every page recovery rebuilt starts at an image in the journal (step 5); every
     other page is at or below C.
2. *Rule F*, or a spill past the pre-image budget, stamps a page with the LSN of an image it
   just appended: P holds.
3. *A commit* stamps only pages its bracket touched, each with a delta's LSN, which is above the
   LSN the page carried after its touch (LSNs only grow, step 1): P's image (from step 2, or from
   before the bracket) is in the journal below it. Only a bracket whose commit record is appended
   stamps for good: once the record is in the journal the bracket ends committed whatever its
   durable wait does, and a commit asking for durability the journal's handle cannot provide is
   refused before anything is journaled (#1018, #1253 review; "Commit durability modes").
4. *A rollback* restores the base LSN the touch left — the image's when step 2 ran, otherwise the
   LSN the page already carried — together with that LSN's content.
5. *Recovery* stamps each page it rebuilt with the LSN of the last record it applied; replay starts
   every such page at its image, so P holds for every rebuilt page.
6. *Allocation* zeroes the LSN (invariant A): at or below C, P holds vacuously.
7. *Checkpoint anchor pages* carry the journal's last LSN, written outside the journal: they are
   never touched by a bracket while they belong to a chain, and freeing one clears it (LSN zero).
8. *Nothing else* stamps a page LSN (rule 8 above); the debug consistency check verifies it on
   every page.

Two consequences follow. Every record recovery applies to a page is preceded, in the journal, by
the page's image, so replay rebuilds a page from the journal alone and never reads the data file
for it. And the write-ahead gate, which makes the journal durable through a page's LSN before the
page is written, has made that image durable before any stolen write of the page reached the file.

**Planning in the verification pass.** One scan verifies each frame before decoding it.
It records the physical sequence floor, the checkpoint LSN, the transaction identities
described below and each page's last applicable LSN and applicable record count. A page
plan starts at an image. For its current writer the plan tracks the unconditional images
and the outcome if all that writer's changes commit. On a change of writer, or at end
of input, the commit set decides which outcome survives. File order decides the last
LSN even for duplicate or decreasing LSNs. A change before the first image costs just
the writer identity. If that writer commits, or a later commit proves a discarded
writer, planning repeats over the verified prefix with the complete commit set.
This preserves both the missing-image error and the rule that any commit admits all
changes of a reused sequence. The replan performs no further CRC or classification work.

**Bounded redo.** A writable open also applies verified page records in file order into
private buffers. Each range spans at most the pool capacity, 4,096 pages or one
sixteenth of the managed heap budget, whichever is smallest. Returned blocks can
remain in the shared array pool while scrub fills the storage buffer pool. On a
64 MiB heap this leaves just 4 MiB for candidate pages and a large Blob journal
uses streaming replay. The first range uses pooled blocks of up to 32 pages.
A second range keeps counts and LSNs and checks the same chains and byte runs
using one scratch page. No candidate
reaches the data file until the entire scan and header coverage check have succeeded.
The plan excludes page zero, protected anchors and uncommitted extensions. For each
remaining page the candidate saw every record, and the plan admits a subset. Equal
counts prove the two histories identical. A missing base, malformed run, unequal count,
non-increasing page-record LSN, invalidated analysis or third range sends the original
journal through ordered, commit-gated replay. This also keeps an invalid uncommitted
payload from causing a refusal.

If the plan has pages to write and the durability policy requires a sync, recovery
syncs the journal once before either replay path writes its first page. A process
crash can leave verified records only in the operating system's cache. The sync
protects those records against a power loss during replay. If it fails, the open
fails with the data file untouched.
This protection assumes the last journal sync succeeded, because after a failed
sync the operating system can discard dirty pages and report success on the next sync.

With matching counts, recovery stamps each final checksum and writes adjacent selected pages
together, stopping at each gap or block boundary. The second range, when present,
reuses those buffers in one sequential replay. Each page's changes depend only on its
own earlier bytes. The journal survives through the data flush and the existing
checkpoint interlock, so an interrupted write can always be rebuilt from the same image.
The general replay retains its bounded least-recently-used cache. Eviction writes a
checksum-stamped page and the next change reads it back and checks its checksum and LSN.

Recovery runs on open, writes directly to the data stream (bypassing the pool — a corrupt page
must be overwritable), and finishes with a checkpoint unless the caller defers it.

Recovery never replays onto the pages of either complete, verified checkpoint anchor chain.
The chain contents are written outside the journal while no transaction can touch them. Any
image of one in the journal is its initialization image or from its earlier life, which ended
with the free that returned the page to the allocator. That free is durable before the chain page is
written — the header write flushes the journal through it first, and the chain page's LSN
makes the write-ahead gate enforce the same order ("Checkpoints") — so the free is committed in
the journal recovery reads, and replaying an image of the page's earlier life would only
overwrite the anchor open has just read (the next open would then refuse the file as
corrupt). Open reads page 0 and both valid chains before recovery and passes their pages to it.
Recovery never replays onto page 0 either: nothing journals it, so an image of it is damage.

### Recovered view (#1744)

Before recovery writes anything, an engine checks the recovered pages: its format markers, its
catalog and its index roots. Every engine does it in one [checked open](#checked-open-2277), at
every open. The checks read the view that this section describes. An open over a data stream whose
`CanWrite` is false shows the same view for as long as the storage is open.

The analysis checks cancellation between frames. Refusal, cancellation and disposal of a view issue
no writes, truncation, checkpoint, backup or sidecar creation. A read failure keeps its
I/O or corruption identity. A write through the view is API misuse and throws a resource-backed
`NotSupportedException`, without a new Database diagnostic.

The header and both valid checkpoint chains are read first. The same verification
pass produces the transaction summary and page plan. The view allocates no writable
redo buffers. Analysis counts applicable records per page. Prefix sums allocate one exact flat long[] grouped
by page, and a streaming pass fills it with locations selected by ShouldApply: a 48-bit offset in
the low bits and a 16-bit frame length in the high bits. Frames exceeding 65,535 bytes or offsets
exceeding 48 bits are refused as CK06003. Every range must fill exactly its planned count; overflow
and underfill also refuse as corruption. No payload, per-record object or growing per-page list
survives. Each requested page is reconstructed in one scratch page in file order, then checksum-stamped.
Replay coalesces consecutive frames for that page only while each gap is at most 4 KiB and the
span is at most 256 KiB; otherwise it reads exactly one frame. Thus scattered replay reads only
the page's frame bytes, while clustered replay amortizes read calls. Replay rechecks the cycle,
body-length bounds, indexed length and decoded page identity; version errors name the page and
absolute frame byte offset without calling the later replay bytes a newer format. It borrows each payload until Apply returns and uses the indexed scan's verified
length, with no per-record length queries. `StorageRecovery.GetPlans`,
`ShouldApply` and `Apply` are shared with physical recovery: protected anchors, page zero, absent
uncommitted extensions, commit selection, images, deltas and base-LSN checks have one implementation.
There is no separate undo algorithm: recovery is already redo-only and overwrites stolen bytes.
The pass that fills the index also applies each record to a 96-byte header per page, with the same
checks. The owner/free-space scan takes the recovered headers from there, so it rebuilds no page
body. Until #2277 it rebuilt every indexed page, which read the journal once more. Unchanged pages
read only the requested header bytes, so a body I/O fault unrelated to any gate cannot introduce a
refusal. The read-only buffer pool caches only pages subsequently read by a gate; its write guard,
all transaction-begin overloads, the data stream and journal append/truncation guards reject
mutation.

Let R be retained applicable page records, D distinct indexed pages, P file pages, T journal
transaction identities, G the number of distinct pages gates read and C the buffer capacity.
Storage's retained page bytes are at most `8192 * (min(G, C) + 1)`; the extra page is the
reconstruction scratch page. The retained record index charges exactly 8R bytes for packed frame
locations, 36 bytes per dictionary capacity slot (8-byte key, 12-byte range and ordinal with 4 bytes
of padding, 8-byte entry metadata and 4-byte bucket), 96 bytes per page for its header, and 160
bytes of conservative object/array headers. With the pre-sized dictionary's capacity slack this is
at most `8 * R + 168 * D + 256` bytes (`RetainedIndexBytes`, an allocation-free getter). Existing
allocator/owner and analysis identity state is unchanged from physical recovery: file-page and
transaction identities and distinct journal page identities, with no retained payloads. Scan
workspace is a returned 256 KiB journal chunk (or one larger frame), one page-header buffer and an
optional 8 KiB page for existing owner-scan checksum verification. Model-decoded catalog metadata
follows the gate-read pages. No journal-size cap refuses an otherwise openable database; there is no
temporary file and no dependence on query spill.

A read-only open is invisible to Storage lifecycle telemetry: no HeaderReadFallback, RecoveryStart,
RecoveryStop, JournalTailLost, open/close counting or current-storages gauge transition. Its pool
reads do not increment page-reads. A checked open reports its recovery, and a refused one reports
that the recovery did not succeed and counts no open. A checksum failure emits PageChecksumFailed
(Error) in both. `DatabaseRecoveryPreflight.AssertRecovered` in the shared engine sources refuses a
check over a storage whose Data.CanWrite is true with a resource-backed internal invariant
exception.

The complete database-open gate inventory (source locations on this implementation) is below.
Paths use `<project>/...` as shorthand for
`resources/Database/Assimalign.Cohesion.Database.<project>/...`.

| Engine / layer | Gates over the recovered view |
|---|---|
| Shared Storage, every set | `Storage/src/Storage.cs` ReadHeader (file format and checkpoint chains); `Storage/src/Journal/StorageJournal.cs` DecodeRecord (verified journal frame format) |
| Shared Indexing | `Indexing/src/BTreeIndexManager.cs` EnsureFormat and `Indexing/src/BTreeIndex.cs` EnsureFormat, reading every registered root |
| Graph | `Graph/src/Internal/Storage/GraphStore.cs` EnsureIndexFormat (entity headers via `Graph/src/Internal/Storage/GraphRecordCodec.cs`, registration version at `Graph/src/Internal/Storage/GraphStore.Indexes.cs`, roots) and `Graph/src/Internal/Catalog/GraphCatalog.cs` EnsureFormat (every catalog record version via `Graph/src/Internal/Catalog/GraphCatalogCodec.cs`) |
| Documents | `Documents/src/Internal/Catalog/DocumentCatalog.cs` EnsureIndexFormat (metadata kind/version headers via `Documents/src/Internal/Catalog/DocumentCatalogCodec.cs` EnsureHeader and EnsureVersion, registrations at `Documents/src/Internal/Catalog/DocumentCatalog.Indexes.cs`, and roots) |
| SQL | `Sql/src/Internal/Engine/Storage/SqlCreation.cs` Check covers catalog record versions via `SqlCatalog.Open`, the format marker, creation state and registered roots via `SqlDatabase.EnsureIndexFormats` |
| KeyValuePair | `KeyValuePair/src/KeyValueDatabase.cs` checks the entry-space marker and primary registration and root. `KeyValueCreation` checks bootstrap state in the same storage. |
| Blob | `Blob/src/BlobDatabase.cs` EnsureFormats, decoding owner-zero records with `Blob/src/Internal/Catalog/BlobCatalogCodec.cs` catalog-version gate |
| Transactions | No model-specific persisted database-open format gate |
| Cache | No persisted database-open format gate; it owns no storage file set |

The view adds **no durable boundary**. Its boundaries are read header/chains, analyze/index journal,
scan recovered headers, gate catalog/registrations/roots, then hand off to the existing
physical-recovery boundaries. Cancellation or a read fault before handoff leaves the original
crash image intact. Acceptance proceeds through physical recovery, logical scrub and checkpoint.
Process-exit fixtures leave committed and stolen uncommitted physical
brackets in every engine. Refusals
compare every file through engine disposal; current-format cases tear journal-covered root stamps
and data pages and assert exact committed bytes after recovery and a second reopen. Storage tests
compare every page of a view with real recovery over mixed histories and protected anchors; the
1,000-history oracle checks intermediate writes in ordered replay and full-file byte parity
for grouped writes. The unread-journal and many-small-record tests assert retained-byte ceilings and
per-page replay byte and call ceilings for contiguous and round-robin layouts; durations never
decide outcomes.
A missing image is checked before the physical redo cache can evict and write another page.

### Checked open (#2277)

`OpenExisting` takes an optional check. A model passes it to accept the recovered pages before
recovery writes them. The open then has three steps over one storage:

1. The journal is verified and analyzed, and the plan is made. Nothing is written.
2. `Data` is the recovered view of the previous section, over the writable file. The buffer pool
   and the journal refuse every change. The header scan runs, then the check.
3. The same plan is written to the file, the pool and the journal accept changes, and `Data` is
   the file again.

The pages that the check has read stay in the pool, because recovery writes the same bytes. The
owners, the free space map and the LSN floor come from step 2 and are not read again.
`StorageRecovery` has a part that plans and a part that writes for this. An ordinary open calls
one after the other.

A check that throws, a canceled token and an I/O failure before step 3 leave every file as it was.
The view stays in place, so the shutdown writes nothing either. A token canceled in step 3 leaves
some pages written, as a stop of the process does, and the next open replays the same journal.

Compared with a read-only open and a second open, this saves the second read of the journal's
checksums and analysis, and the second header scan. The write of the pages and its flushes are
unchanged, and they are most of the time. The transaction summary comes from the first pass in both
cases.

### Checkpoints

The Transactions interlock adds T3-27 bounded admission at half the engine journal limit
and requests a checkpoint even with the ordinary size trigger disabled (#1283, EN-C2). Persistent
worker failures retain the existing offline window while paused. JournalBytesSinceCheckpoint is the public
advisory appended-byte count, excluding the completed checkpoint record. Storage retains
its sharp checkpoint, active-bracket refusal, blocker events and append-locked peak counter.
Engine pauses affect admission rather than storage reads or the durable safety fence; one
huge admitted bracket can still overshoot (#1270). Transactions DESIGN records lock order,
undo/nesting/close exceptions, coded timeout, events and counter semantics. No format changes.

`Checkpoint()` requires every physical bracket to have ended. A live bracket may need the
old cycle's full images to rebuild stolen pages and its deltas need their base. Logical writers
may remain active. The checkpoint records their sequences in the header anchor and again in
the new journal. LSNs continue across the restart.

**The redo point (#1253).** The checkpoint record's LSN becomes the storage's redo point C,
set under the transaction lock with no bracket active, so no bracket sees it move: every page
now carries a lower LSN, the journal holds no record of any page, and each page's next first
touch journals its full image again (rule F, "Write ordering rules"). An open sets C to the
highest of the journal's checkpoint record, the header's LSN floor, and the LSN of any page
recovery did not rebuild ("Recovery replay rules", invariant P).

**What the images cost.** Rule F re-images every page a workload touches once per checkpoint
interval, so image bytes per row are about `image size × distinct pages first touched in the
interval / rows written in it`. A workload that keeps returning to the same pages (a growing
table's last page, a hot index range, the #1236 benchmark's 540 leaves) pays the image once and
then only deltas; a *cold* workload, which touches more distinct pages per interval than it
writes rows to each (random inserts into an index far larger than the pool, with checkpoints
between), pays close to one image per row and gains mainly the hole elision. "Measurements
(#1253)" reports both. PostgreSQL's full-page-write volume scales with checkpoint frequency the
same way (`doc/src/sgml/wal.sgml:737-743`); the size trigger below ("Checkpoint triggers", 256 MiB
by default) rather than the time backstop decides how often a write-heavy storage pays it.

A checkpoint runs in PostgreSQL's order — data flush, then WAL flush of the checkpoint
record, then control file, then WAL recycling (`CreateCheckPoint` in
`src/backend/access/transam/xlog.c`: `CheckPointGuts` at 8016, `XLogFlush` of the checkpoint
record at 8055, the control-file update at 8088-8140, `RemoveOldXlogFiles` at 8200) — with the
header carrying what the journal is about to lose:

1. The anchor's overflow pages of the slot being written (allocated, then written in the
   pool, each carrying the journal's last LSN), then the journal made durable through that
   LSN, then every dirty page, then a durable data flush.
2. A new header generation into the other slot of page 0 — the sequence floor, the LSN floor,
   the anchor — then a durable data flush. Only now is that slot the newest.
3. With appends paused, write the new checkpoint frame alone at offset zero and force it
   before writing any frames after it. For a frame longer than 512 bytes, write and force
   **only its first 512 bytes**, then write the remainder and force again. Only the final
   force confirms the frame. Each successful durable flush counts once.
4. Only now may the file shrink. Keep the existing extent up to twice the used length of
   the finished cycle, with a minimum limit of 64 KiB and room for the entire new frame.
   This bounds space after a large load while keeping a steady workload on already written
   blocks. A trim needs no force of its own. Either file length contains the new cycle.

Physical recovery replays from the front. The header LSN floor is an allocation and redo
boundary, never permission to skip records during replay. A **prefix** of the finished cycle
could therefore roll a page back behind the checkpointed data. With independent old or new
512-byte sectors, writing a later sector first could destroy the tail while leaving that
prefix valid. The first-sector force leaves either the whole old cycle or a new cycle whose
first record may still be incomplete. The final force protects the same boundary before
subsequent appends or a trim. Under `None`, including in-memory storage, restart cuts to zero
before writing the checkpoint. This releases a memory journal's large allocation.

A crash before step 2 completes leaves the previous generation and the untruncated journal,
which together describe everything; a crash after it leaves the new generation, which names
what the restart retires. `StorageFormatTests` cuts power at every write a checkpoint
issues (anchor pages, data pages, the slot, the checkpoint record and trim), each torn
at 0, 1, 7 and 15 sectors, with the inline capacity plus 40 logical writers in flight (an
anchor that needs a chain page), and checks after each that the file opens, the writers are
still named by the journal or the anchor, LSNs keep increasing and the committed data reads
back. `Database.Transactions`' `TransactionCoordinatorCheckpointCrashTests` repeats it through
the transaction coordinator and checks that every in-flight writer's version is scrubbed after
each crash.

**The write-ahead rule for anchor pages (#1251 review).** The anchor's overflow pages are the
only pages written outside the journal, and allocation can hand them a page whose free is
still in a journal tail that is not durable: a bracket committed with
`Commit(awaitDurability: false)` — a statement bracket or an undo batch —
returns its pages to the allocator as soon as its commit record is appended. An anchor page
written over such a page, and made durable, before that commit record is durable destroyed the
page's committed content while the bracket that freed it could still vanish in a crash, with
nothing left to restore either. So once the chain's pages are allocated, the header write reads
the journal's last LSN — every free that returned one of those pages appended its commit
record before it did — stamps each chain page with it, and makes the journal durable through
it before the data flush. The stamp makes the buffer pool's write-ahead gate enforce the same
order on any write-back of a chain page that comes first (an eviction by a concurrent reader,
or the page writer), which the explicit flush alone would not cover. PostgreSQL applies the
rule before every data write (`FlushBuffer` → `XLogFlush(recptr)`,
`src/backend/storage/buffer/bufmgr.c:4567-4585`). `StorageCheckpointAnchorTests` reproduces
the loss with a flush-gated journal — a checkpoint and a non-checkpoint header write each reuse
the page a non-durable bracket freed, and power is lost before the restart or the slot write
— and fails on both without the rule. The flush costs an fsync only when the journal has a
tail that is not yet durable; a checkpoint with any dirty data page flushed it through the
gate before.

**Retired anchors and torn initialization (#1160, #1251).** A header write collects retired
pages and returns them to the in-memory allocator only after the target slot write and its
data flush succeed, when that slot becomes the newest durable generation. A failed header
write leaves them allocated until reopen. `Flush` and non-idle shutdown hold no transaction
lock, so freeing sooner could let a concurrent transaction allocate and commit a page still
protected as the older slot's anchor at recovery; replay would then skip committed user data.
Retirement leaves the page's `CheckpointAnchor` bytes unchanged. An unjournaled
conversion to `Reclaimed` could tear after the header sector and make a harmless obsolete anchor
fail the mandatory free-page checksum check. Open preserves the complete, verified chains of
both header slots in the allocator and excludes them from recovery replay. The newest slot's
chain must verify; the older chain may already have been rewritten by an interrupted header
update and is protected only when it still verifies completely. Only pages typed
`CheckpointAnchor` outside those live chains are reclaimed without trusting their checksum,
including a missing checksum. Ordinary `Free` and `Reclaimed` pages still require whole-page
verification and are never excused merely because their bytes could resemble an anchor tear.

A newly allocated anchor receives a journal full-page image of its initialized anchor header
while still pinned; failure before it joins the chain releases its allocation. Its image LSN
gates every write-back; the final chain write retains the
journal's latest LSN as before. If only the second half of a new anchor write lands, its old
`Free` or `Reclaimed` header cannot identify it as an anchor: recovery restores this image before
the open scan. The image cannot be truncated until the chain and its new header slot are
durable. Subsequent unjournaled rewrites and retirement therefore always leave an anchor type,
or a journal image that repairs the transition. `StorageAnchorReclamationTests` covers the
acknowledged-record/two-1,200-writer-checkpoints/shrink reproduction, out-of-order writes onto
zero and reclaimed pages, both live chains, missing anchor checksums, and torn non-anchor pages.
`StorageAnchorDurabilityTests` forces a concurrent allocation and durable commit during a
shrinking `Flush`, interrupts before the slot write, and verifies the record through recovery
and a later checkpoint. It also checks release after a successful slot flush, retention after
a failed slot flush, and allocation cleanup when the initialization image append fails.

**A header write that fails after its slot write was issued takes the storage offline
(#1268).** A failed write or fsync after the slot write leaves that slot either the previous
generation or, already on the media, the newest one pointing at this generation's chain.
Retrying used to target the same slot at the same generation and rewrite that chain in place,
and a crash during the retry left the newest valid slot pointing at pages that do not verify
(an unopenable file) or at a chain mixing two generations. So no header write may run again in
this process, and without one no checkpoint can restart the journal. #1251 first answered this
by refusing every later header write with `StorageIOException` while everything else went on,
which left the database accepting commits into a journal nothing could truncate: the #1268
reproduction committed 200 rows after the fault and grew the journal from 16,688 to 3,339,088
bytes, and the engines' checkpoint workers died on the refusal. Now the failing header write
takes the storage offline exactly as a failed durable flush does ("A failed durable flush takes
the storage offline"): it throws `StorageOfflineException` (`Cause` is `HeaderWrite`, the slot write's
failure the inner exception), raises `OnOffline`, and every
later write is refused, the close included, until the storage is reopened. When something else
took the storage offline while the slot write was in flight (a drain on another thread), the
header write throws the refusal of that first error instead, which stays the storage's (#1268
review, "The failing call throws" above). The reopen finds a
whole generation either way, and the untruncated journal describes everything before the
failure. `Storage.HeaderFaulted` (internal) still records that the offline state came from a
failure after the slot write. A failure before the slot write is issued leaves the target slot
older than the newest, so its chain may still be rewritten and the retry is allowed, unless it
was a failed durable flush. PostgreSQL stops on a failed control-file write or fsync
(`src/common/controldata_utils.c:245-265`; data-file fsync failures are PANIC unless
`data_sync_retry`, `src/backend/storage/file/fd.c:3984-3987`); Voron never rewrites a header
revision (`HeaderAccessor.cs:186-191`) and marks its environment catastrophically failed on a
failed data-file flush or sync, refusing every later transaction
(`src/Voron/GlobalFlushingBehavior.cs:174-181`, `246-254`; `StorageEnvironmentOptions.cs:302-343`).
Since #1243 a failed *durable flush* of the data file — the one before the slot write, or the one
after it — takes the storage offline too: the write-backs that flush covered may have been
dropped while the pool recorded the pages clean, so even the retry that a failure before the slot
write allows could restart the journal over pages that never reached the media.
`StorageFormatTests` covers the four cases: a failed write before and after the slot write, and a
failed data flush before and after it; the crash tests take a power loss at the slot write either
as itself or as the cause of the offline error (`SimulatedPowerLossException.ShouldBeThrownBy`).

**The LSN floor (#1242).** Every header generation persists the journal's last LSN, and open
raises the journal to `max(last record, floor)` before anything appends. If a torn checkpoint
leaves no complete first frame, the journal alone would restart LSNs at 1 while the
data pages keep theirs. In format 2 the next transaction's after-image of a page could then
carry the LSN the stale page already held, recovery's exact-LSN skip took it for applied, and a
committed update was lost; `StorageFormatTests` reproduced exactly that loss with the floor
disabled. Format 3 rests on the floor differently: it is the redo point after a lost checkpoint
record, without which no page would be imaged again and the next delta of a page would have no
image to chain onto (invariant P, "Recovery replay rules"). The field (`LastCheckpointLsn`)
existed in format 1 but nothing ever wrote it.
Voron seeds its transaction counter the same way, from the journal's last transaction or,
when the journal has none, from the file header (`src/Voron/StorageEnvironment.cs:324`).

The floor bounds only the LSNs a header generation saw. A data page can carry a higher one when
the journal lost the records that stamped it after the page was written — a power loss under
`CommitDurability.None`, whose write-ahead gate drains the journal without an fsync, or a journal
file lost or restored from an older copy. So the open's scan of every page header, which rebuilds
the free-space map, also reads the LSN of each allocated page recovery did not rebuild; when one
is above the redo point and the page's stamped checksum verifies, the open raises the journal's
next LSN above it and moves the redo point to it (#1253 review). Without that, LSNs restarted
below the page's, the page journaled no image (it was above the redo point), its next delta named
a base no record produced, and the next open refused the file set as a chain gap; in format 2 the
same case lost the later commit silently. A page that does not verify moves nothing (it fails its
checksum when it is read), and neither does one whose checksum field reads zero, which no
write-back leaves and nothing verifies (`StorageRedoTests`, "a damaged page's header LSN").

**The checkpoint anchor (#1226 integration review, #1242).** `Checkpoint(ReadOnlySpan<long>)`
writes the logical sequences into the new header generation before restarting the journal.
A torn checkpoint frame can leave no verifiable begin records while the writers' versions
remain in durable data pages. Recovery would then read those versions as committed. With
the anchor, `Storage.CheckpointActiveTransactions` returns the list at the next open and
`TransactionRecovery.Analyze` classifies it like a checkpoint record's list
(`Database.Transactions` DESIGN.md, "Recovery and checkpoint interlock").

- **Writers only.** The transaction coordinator passes the transactions that applied a
  statement (including a rolled-back writer whose undo is deferred): only they can have
  stamped row versions. A reader that becomes a writer after a checkpoint is announced again
  with a begin record before its first statement bracket.
- **No capacity limit.** A slot holds the first 406 sequences itself (after its fields and
  its copy of the identity block); the rest go on a chain of `PageType.CheckpointAnchor` pages
  (1,008 sequences each: generation, slot, count, next page and chain position, then the
  sequences, under the ordinary page checksum, the page LSN set as above). Each slot
  owns its own chain, so writing one slot never touches the pages the other slot's generation
  reads; the chain grows from and shrinks back to the free-space map, and open frees any
  anchor page neither valid generation chains, leaving retired anchor bytes unchanged on disk.
  The anchor used to live in page 0 alone,
  980 sequences readers included, and a checkpoint above that was refused as busy while the
  journal kept growing.
- Every checkpoint replaces the anchor; the non-idle shutdown path and `Flush`, which do not
  truncate, write a new generation that carries the anchor the last checkpoint wrote, so it
  always matches the journal's truncation point. PostgreSQL keeps the equivalent outside its
  WAL too (`pg_control` holds the checkpoint location that survives WAL recycling).

**Except when nothing was written since open.** An opened file set whose journal
position and sequence counter are unchanged at shutdown (no transaction, no
reservation, no checkpoint since recovery finished) closes without writing: the
shutdown checkpoint would only restamp the header's modification time and rewrite
the journal's checkpoint record, and under a deferred open-time checkpoint it would
truncate records the owner never analyzed. Skipping it is crash-equivalent (as if
the process stopped right after recovery, which the next open already handles), and
it also avoids writes when an instance-level recheck refuses an open. Engine format
checks use the recovered view described above (#1744), alone or in a checked open. Its disposal
always skips shutdown writes. A refused clean or crashed file set stays byte-identical;
only an accepted open runs physical redo.

With a background checkpointer (#902) checkpoints race live transactions, so the
emptiness check hardened from "no page write locks" to an **active-transaction count**
taken in `BeginTransaction` under the transaction lock and released exactly once per
commit/rollback: a begun-but-untouched transaction holds no page lock yet has already
appended its begin record, and the whole checkpoint now runs *under* the transaction
lock, so no transaction can slip between the emptiness check and the truncation.
(Lock order is transaction lock → header → flush gate. Mapping snapshots briefly take the
pool monitor; page I/O takes its stripe → journal medium → journal append with that monitor
released. Eviction never takes the flush gate, and frame-lease waits release the monitor.
No path takes these locks in reverse. In particular, never wait for the medium while holding the
append lock. Medium owners briefly acquire the append lock to detach or publish a prefix,
and latch failures before yielding the medium. The offline latch may then take the group-commit
gate; gate owners release it before calling the journal. Offline notifications run outside both
journal locks.) A checkpoint attempted while transactions are active still throws
`StorageTransactionException` — background checkpointers treat that as "busy, retry
next pass".

### Checkpoint triggers (#1254)

Until #1254 every engine checkpointed on a fixed 30-second timer and nothing else, so the
journal — and with it recovery time, disk use, and for an in-memory database memory — grew
with the write rate, without bound. Two triggers now decide when a storage is due, the two
PostgreSQL uses:

- **Size.** `Storage.CheckpointJournalSize` (zero, the storage-level default, disables it)
  is compared with `JournalBytesSinceCheckpoint`, including buffered appends but excluding
  the completed checkpoint's own frame. The journal records that frame's exact length before
  resuming appends, so a concurrent logical writer can never be included in the residue.
  Before the first checkpoint, all verified journal bytes count. `JournalLength` continues to
  report the full physical/buffered length. The
  first append that reaches the size invokes `OnCheckpointNeeded`, outside every storage lock
  and once per checkpoint cycle; an engine sets the signal its checkpoint worker waits on. This
  is PostgreSQL's `XLogWrite` requesting a checkpoint once the WAL written since the last one
  passes its share of `max_wal_size` (`XLogCheckpointNeeded` and
  `RequestCheckpoint(CHECKPOINT_CAUSE_XLOG)`, `src/backend/access/transam/xlog.c:2358-2367`,
  `2579-2584`).
- **Time, as a backstop.** `Storage.IsCheckpointDue(interval)` is also true once `interval` has
  passed since the last checkpoint (or the open) *and* the journal has work
  beyond that checkpoint. Even when the engine defers checkpointing on open,
  a journal ending at its recovered checkpoint sets the idle baseline.
  An idle storage is not checkpointed by time, as PostgreSQL skips a checkpoint when no important
  WAL was written since the last one (`CreateCheckPoint`,
  `src/backend/access/transam/xlog.c:7759-7775`); its timer is `checkpoint_timeout`
  (`CheckpointerMain`, `src/backend/postmaster/checkpointer.c:405-412`). An offline storage is
  never due.

Each engine's checkpoint worker waits on its signal for at most a second, then checkpoints every
database whose storage `IsCheckpointDue(CheckpointInterval)`. The time-only worker had a second
defect the size trigger exposed: under a sustained statement load some statement bracket was
always active, every checkpoint was refused as busy, and the journal grew without bound no
matter how often the worker tried. A data storage's checkpoint therefore runs under the
transaction coordinator's statement apply gate (`Database.Transactions` DESIGN.md, "Recovery
and checkpoint interlock"), between two statements.

One worker visits every database of an engine in turn (each checkpoint then runs on a lane of
its own, so a device that hangs holds back its database only; `Database` DESIGN.md), so it must
not wait for any one database's gate: a long statement there (an index build, an `INSERT ... SELECT`, a large upload
bracket) would stop every other database's checkpoints, and the #1254 review measured a second
database's journal at 130 times a 4 MiB size after six seconds of that. The worker calls
`TransactionCoordinator.TryCheckpoint(TimeSpan.Zero, …)`: when the gate is free it checkpoints at
once; when a statement holds it, the coordinator defers the checkpoint to that statement, which
runs it as it ends, before it releases the gate, and the worker moves on. A bounded wait would
trade the busy database against the others (a short one rarely catches the end of a long
statement, a long one lets the others overshoot); the deferral needs no trade.

**Concurrent-writer attribution (#1283, EN-C1).** Four continuous short-transaction writers,
with a 64 KiB trigger and the Windows process pinned to three CPUs, observed baseline peaks of
85,457 bytes (SQL), 92,296 (Documents), 79,494 (Graph), 110,449 (KeyValuePair), and 89,753 (Blob).
That run did not reproduce the historical 544 MB peak. The always-on five-engine regression now
requires at least two seconds, four completed autonomous checkpoints and 32 writes from every
writer, continuing until those counters move with a 45-second ceiling. It asserts an exact
append-locked journal high-water mark of at most four triggers; rates remain diagnostic only.
Linux affinity is per thread and the test makes no affinity claim there.

Final isolated Release measurements retain the per-engine attribution. These use the same
four writers, 65,536-byte trigger and three-CPU Windows affinity; all peaks remain below 4×.

| Engine | Deferred holders (count) | Busy refusals | Journal peak (bytes) | Peak / 65,536 | 4× bound (bytes) |
|---|---|---|---|---|---|
| SQL | Checkpoint=394,Statement=227 | 0 | 81,713 | 1.247× | 262,144 |
| Documents | Checkpoint=457,Statement=6 | 0 | 65,833 | 1.005× | 262,144 |
| Graph | Checkpoint=56,Statement=10 | 0 | 71,057 | 1.084× | 262,144 |
| KeyValuePair | Checkpoint=439,Statement=227 | 0 | 83,020 | 1.267× | 262,144 |
| Blob | Checkpoint=132,Statement=5 | 0 | 65,873 | 1.005× | 262,144 |

The earlier worker-only arming left an unbounded gap between the size trigger and its first
TryCheckpoint. Releasing interlock holders now pull IsCheckpointDue(TimeSpan.MaxValue), so a
size crossing services the existing deferral before the next admission without waiting for worker
scheduling. Timeout.InfiniteTimeSpan is negative and must never select this size-only predicate. Busy
outside brackets suppress repeat foreground attempts until the worker re-requests or all active
physical brackets complete. Storage.HasActiveTransactions is a lock-free engine-plumbing read:
a checkpoint is refused while true. The releasing interlock still holds admission after ending
its own brackets, so the read covers exactly the remaining ungated blockers, including replacements.
Busy exceptions carry no executable state or bracket references and cannot retain disposed storage.
Uncollected failures also suppress foreground attempts; the worker retains retries, reporting and
its offline policy. The four-trigger assertion stays intact.

Every refused storage checkpoint emits event 19 once per active physical bracket, including
untouched brackets, with its operation class, optional owner, physical sequence and a shared
refusal identity. Unnamed brackets are Raw; sequence-adopting brackets are Adopted. Equal adopted
sequences remain separate physical brackets. The registry reuses
its capacity and is maintained under the existing transaction lock; completion and failed begin
mark the bracket completed and remove entries there, including a failed admission whose trigger
callback already captured a busy refusal. Event 19 snapshots those entries under the lock and emits
them afterwards, so a slow in-process listener cannot hold up bracket begin or completion. Event 20
reports the journal high-water mark since open, maintained for
both buffered and direct frames even with no listener. A final checkpoint after the writers end
collects that mark; autonomous progress is required before that collection.

The coordinator and all remaining normal-operation raw brackets now share
TransactionCheckpointInterlock per storage: SQL catalog writes (including allocation, definitions,
script receipts, renames and TRUNCATE), KeyValuePair catalog writes, and SQL table
reclamation. SQL and KeyValuePair catalog brackets use the same gate as statements.
Blob chunk and catalog writes use ApplyStatementAsync and retain that
route. Transactions event 21 attributes every event-15 deferral to its holder class and optional
owner. A permit given to a waiter that has not run yet is attributed when that admission
publishes its class; it is not reported as an unidentified raw bracket. Maintenance, undo and
checkpoint holders are distinguished from statements. The catalog/reclamation stress parks both
real bracket classes while a statement queues and proves both deferred checkpoints complete.

Reclamation yields before admission for due or worker-signaled work. A post-admission size-due exit
runs the checkpoint at disposal; each committed batch awaits durability after gate release and
before removing its retirement intent. The model remains
sharp, with a soft size trigger and unchanged crash recovery and formats. EN-C2 owns the approved
bounded admission pause near the journal limit (T3-27); EN-C1 adds no pause, fuzzy checkpoint or
segmented journal. PostgreSQL's concurrent-insertion exclusion around checkpoint state capture
is confined to its redo-point work (local src/backend/access/transam/xlog.c:7791-7795); that fuzzy
model is not copied into Cohesion's steal/no-force journal.

**Readers can progress during a checkpoint (#1269).** The #1254 review measured point-read
stalls of 166–267 ms while the checkpoint held the lifecycle, transaction and pool locks.
Readers now reserve sequences without the transaction lock, append no lifecycle records and
end without the log gate; flush write-back and its stream flush run outside the pool monitor.
The checkpoint still excludes statement apply, so writers wait through the sharp checkpoint.
`StorageCheckpointFlushTests` parks write-ahead, page writes and stream flushes and proves cached
pins progress; it also covers dirty versions, recycled snapshots, failed I/O, disposal and
counter-driven contention. `CheckpointLatencyProbeTests` reports nearest-rank p99 for reads overlapping at least five
checkpoints (continuing until overlap is observed) over physical files with a 32 MiB pool.
Timing is reported, never a CI threshold;
the controlled-storage p99 < 10 ms gate remains a #1511/SF10 measurement. PostgreSQL spreads
writes toward `checkpoint_completion_target` in `CheckpointWriteDelay`
(`src/backend/postmaster/checkpointer.c:782-865`); this change only yields between bounded
bursts, without spreading a checkpoint while the apply gate is held.

**The defaults** are engine options (every engine has the same three): `CheckpointJournalSize`
256 MiB, `CheckpointInterval` 5 minutes (was 30 seconds), `BufferPoolCapacity` 32 MiB. The
reference is PostgreSQL's `max_wal_size` of 1 GB (`max_wal_size_mb = 1024`,
`src/backend/access/transam/xlog.c:121`) and `checkpoint_timeout` of 5 minutes, beside its
128 MB `shared_buffers`:

- PostgreSQL's WAL bound is eight times its buffer pool. The engines keep that ratio to their
  32 MiB pool, which gives 256 MiB.
- PostgreSQL's checkpoints are spread (`checkpoint_completion_target`, 0.9) and keep the
  previous cycle's WAL until the next checkpoint completes, so it requests a checkpoint at about
  `max_wal_size / (1 + checkpoint_completion_target)` of WAL (`CalculateCheckpointSegments`,
  `src/backend/access/transam/xlog.c:2245-2275`) and lets the total float up to the full size.
  A sharp checkpoint resets the used length at once. The trigger counts used frame bytes
  independently of the retained file length. Writes that land while the worker wakes, while the
  statement holding the gate finishes, and while the checkpoint runs overshoot it; the engines'
  sustained-write tests require a checkpoint to restart the journal on average before it holds
  four times a 4 MiB size, also while another database of the engine holds its gate, and at the
  default the overshoot is a small fraction ("Measurements"). How far one cycle overshoots is the
  scheduler's, so the tests report the peak without bounding it: in format 3, on three cores
  beside another engine's suite, one late checkpoint took a peak to 4.4 sizes while the journal
  written per truncation stayed between 0.89 and 1.06 sizes (in format 2 a peak reached almost
  ten). It is not a hard bound: a single statement journals all of its bracket before the
  checkpoint can run, so one statement that writes more than the size (`INSERT ... SELECT` or a large upload) overshoots it by that much. The owner default for
  #1270 keeps this soft trigger: bracket caps remain rejected, and splitting a statement
  requires a separate design that preserves statement atomicity.
  The shared index build loop (#1808) groups up to 64 entries per bracket and
  leaves durability to the model. Posting builds use their own loop. Both allow
  checkpoints between brackets and publish the index once.
  Their size overshoot is limited to the admitted chunk; the generic journal-size hard
  bound remains deferred, and #1270 is not fully delivered by this soft trigger.
- Recovery replayed about 20 ms per MB of journal from a warm file cache in format 2 (the #1251
  table below: a 50.2 MB journal in 0.9–1.2 s), so the bound capped a crash recovery at about five
  seconds. Format 3 (#1253) replays 5–8 ms per MB from a file, a journal of small deltas or of
  images alike ("Measurements (#1253)"), so the same bound now caps it nearer two seconds, and the
  same work fills it far more slowly. PostgreSQL's 1 GB allows minutes, and its
  `checkpoint_timeout` is the time bound for slow writers, which Cohesion adopts unchanged.
- An in-memory database (no root path) keeps its journal in memory too, so the size is also a
  memory bound for it: up to 256 MiB beside its data, and briefly up to 512 MiB, because the
  in-memory buffer doubles when the journal passes 256 MiB; the checkpoint's truncation releases
  the buffer ("Capacity").

### Commit durability modes (group commit)

`Storage.CommitDurability` controls how journal records reach stable storage:

- **`Synchronous` (default)** waits for a durable prefix. One flush can cover many commits.
- **`Grouped`:** commit registers its LSN on the internal group-commit gate, wakes
  the engine's flush worker through the `OnCommitPending` hook, and waits. The worker
  calls `Storage.FlushPendingCommits()` — one durable flush covering the highest
  pending LSN — and wakes every covered committer, so concurrent commits share one
  fsync. **Self-help invariant:** a committer not woken within `GroupCommitWindow`
  flushes inline itself; a missing, stalled, or misconfigured worker costs bounded
  latency, never durability. A commit is acknowledged only after its records are
  durable in either mode.
- **`None`:** commits do not flush to durable storage because the backing store
  cannot provide it. The same page images, page deltas, and commit records are
  appended, and a commit is acknowledged only once the journal's append buffer drained
  through its record to the operating system (`EnsureWritten`, #1252), so a process crash
  loses no acknowledged commit; a power loss can. Page write-back keeps ordinary
  journal-before-page ordering through the same drain;
  recovery, checkpoints, explicit flushes, and shutdown perform ordinary flushes
  without advancing the durable LSN or publishing durable group-commit progress.

In `Synchronous` and `Grouped` the durable flush drains the append buffer first, so a group
flush writes every buffered record of every waiting committer in one write and one fsync.

`Synchronous = 0` and `Grouped = 1` retain their shipped enum values; `None = 2` is
additive. The low-level `Storage` property retains its synchronous default for
callers explicitly managing composition. Engine defaults are derived from the
backing handles, and the resolved value is visible through `CommitDurability`.
The policy applies after the commit record exists. `Commit()` waits inline with the
page write locks held. After `Commit(false)`, any thread can call
`StorageTransaction.ConfirmCommit()`, even after the bracket is disposed.
Confirmation uses the bracket's own commit LSN and can be repeated. A durable
prefix covering the record requires no I/O even on a storage that went offline
later. An active or rolled-back bracket has nothing to confirm and raises
`StorageTransactionException`. Any failure after the append, whether in
`Commit` or `ConfirmCommit`, takes the storage offline, reports event 11 for the
bracket and sets `CommitRecordWritten` on the thrown exception.
`Storage.EnsureCommitDurable(lsn)`
can also apply the policy to another record, such as a logical commit. Its offline
refusal leaves that flag clear. MVCC visibility, joins, and constraint enforcement
do not read this setting.

`Storage.ConfirmPendingCommits(byteLimit)` checks the whole journal between deferred
brackets. Under a durable policy it waits through the last LSN when the appended
length exceeds the durably flushed position by at least the limit. A flush confirms
only bytes already written when it began. Opening and restarting the journal start
the confirmed position at zero. A failed wait takes the storage offline and sets
`CommitRecordWritten`. Under None the check returns without draining.

**Waiting without a thread.** `Storage.EnsureCommitDurableAsync` samples the policy once.
Under `None` it drains and under `Grouped` it uses the existing window and gate. Both return
completed waits. Under `Synchronous` it calls `StorageJournal.EnsureDurableAsync`. Once the
record is appended the caller needs its outcome, so confirmation has no cancellation token.

The append lock also guards the waiter list and counts synchronous forces and at most one
asynchronous leader, including a queued handoff. A synchronous caller can still be forcing
when the previous leader returns, so only the last flusher can give up the role or hand it on.
The only nested order is medium
then append. Election releases the append lock before acquiring the medium. Only the medium
lock spans a force. An already durable LSN succeeds even after close or failure. Otherwise the
first caller takes the role and drains and forces inline. Neither case allocates a wait object
or starts a worker. A follower links one object holding its LSN and `ValueTask` source in the
same critical section that found a flusher. It can suspend without occupying a worker.

On return from the medium the leader detaches every covered LSN, regardless of registration
order. If any remain, it retains the role for one pool work item and returns to its client.
The worker first completes any LSN a page gate, synchronous caller or checkpoint has covered,
then forces the remaining batch and repeats until empty. Synchronous callers always go to
the medium themselves, so a saturated pool cannot strand one behind a queued worker.
Completions run outside both locks and continuations are scheduled asynchronously.

The failing flusher receives the original offline error. Other outstanding waits through the
durable LSN succeed. Later waits get the latched offline refusal, or `ObjectDisposedException`
on close. The offline event runs outside the locks and may race the notification of waiters.

**Changing the setting (owner decision 26 of 2026-10-06).** Each model storage's
`Create`/`Open` resolves the setting through `ConfigureCommitDurability` before it initializes
the storage. The Sql and KeyValuePair engines apply the same option again to the initialized
storage in `ConfigureStorage`; that second call never changes the value, so the `None` refusal
below cannot fire on it. The public setter is the low-level path, and it is validated:

- **An undefined value is refused.** `CommitDurability` throws `ArgumentOutOfRangeException`
  (parameter `value`) for anything but the three modes and keeps the setting, as
  `ConfigureCommitDurability` already did (parameter `durability`). `GroupCommitWindow` throws it
  for a negative window or one past `Storage.MaximumGroupCommitWindow` (`int.MaxValue`
  milliseconds, the longest `Monitor.Wait` timeout): a longer window used to fail the waiting
  commit inside the gate after its record was journaled, leaving it unconfirmed. Zero is allowed
  (every grouped commit flushes inline). All five engines refuse a non-positive window, or one
  past `Storage.MaximumGroupCommitWindow`, at engine `Create`, before any file is touched: the
  window is also their flush worker's wake cadence. Before the kernel review the Sql and
  KeyValuePair engines did not check it, so an out-of-range window failed every database create
  or open from this setter, with the parameter name `value`, and left the created file set on
  disk (`SqlEngineGroupCommitWindowTests`, `KeyValueEngineGroupCommitWindowTests`).
- **Between the two durable modes, a change while transactions are active is allowed**, as
  PostgreSQL allows `synchronous_commit` to change at any time (`PGC_USERSET`,
  `src/backend/utils/misc/guc_parameters.dat:2973`): "the behavior for any one transaction is
  determined by the setting in effect when it commits" (`doc/src/sgml/config.sgml:3458-3460`;
  `RecordTransactionCommit` reads it once, `src/backend/access/transam/xact.c:1540-1542`).
  `Synchronous` and `Grouped` flush the data file and the journal alike and differ only in who
  issues a commit's fsync, so every checkpoint stays durable whichever is set, and a committer
  waiting in the gate when the mode leaves `Grouped` still flushes itself within its window. The
  storage could not refuse on the ground of active transactions anyway: a logical transaction's
  statement brackets end between statements, so the storage sees no active transaction while one
  is open.
- **A commit reads one value.** `CommitTransaction` reads the setting once, when the bracket
  starts to commit, and uses it for both the #1018 check and the wait after the commit record;
  a separate `ConfirmCommit` or `EnsureCommitDurable` reads the setting once at the
  start of that call. A change during one wait applies to subsequent calls
  (`StorageCommitDurabilitySettingTests`, `StorageCommitConfirmationTests`).
- **A checkpoint reads one value.** The setter takes the transaction lock, which a checkpoint
  holds from its header write to its journal restart, so a change waits for a running
  checkpoint, and the header's data flushes, its page write-backs and the restart's flush all
  see the same mode. The checkpoint still reads the value once for its truncation and its
  publication to the gate.
- **`None` is fixed once the storage is initialized.** A change into it or out of it throws
  `InvalidOperationException`, also through `ConfigureCommitDurability`; setting the current value
  again is allowed. `None` is PostgreSQL's `fsync = off`, not `synchronous_commit = off`: unlike
  the latter, which "does not create any risk of database inconsistency"
  (`config.sgml:3412-3418`), a checkpoint under `None` restarts the journal without flushing the
  data file durably, so the truncation can reach the media ahead of the pages it stands for.
  - *Entering it* exposes every commit acknowledged durable before the change to that
    truncation, and a logical commit already waiting in the gate under `Grouped` (the
    `TransactionCoordinator` path, whose statement brackets committed without waiting and so
    left the storage free to checkpoint) makes the truncation durable with its own self-help
    fsync while the pages stay volatile. The kernel review reproduced it: after a switch to
    `None` and a checkpoint during that wait, a power loss lost both the waiting commit, which had
    been acknowledged, and an earlier commit acknowledged under `Synchronous`.
  - *Leaving it*, the first durable journal flush does the same to a truncation made under
    `None`.

  PostgreSQL changes `fsync` only through its configuration file (`PGC_SIGHUP`,
  `guc_parameters.dat:1117`; `config.sgml:3375-3376`), warns that turning it off risks
  "unrecoverable data corruption" (`config.sgml:3339-3341`), and forces all modified buffers to
  durable storage before it is turned back on (`config.sgml:3360-3365`). The equivalent here is a
  reopen with the new mode configured before the open; a durable open's recovery checkpoint
  flushes the data file durably before it restarts the journal. With `None` fixed, every
  checkpoint a durable wait can meet flushed the data file durably first, which is what the
  wait's self-help fsync and `TransactionCoordinator.AppendCommitAsync` rely on
  (`StorageCommitDurabilitySettingTests`, the switch-to-`None` case).
- **The setter does not check the backing store.** A durable mode on a journal that cannot flush
  durably is still refused at commit, before anything is journaled (below).

**A bracket whose commit record is in the journal ends committed (#1018, #1253 review).**
Recovery redoes a bracket whenever its commit record reaches the media, so the bracket's pages
must never return to their pre-images in memory once the record is appended: the page's next
delta would name a base the journal has moved past, and the next open would refuse the file set
with a chain gap (in format 2 the same rollback was merely redone by recovery). Two rules hold
it. A commit that awaits durability on a journal whose handle cannot flush durably
(`SupportsDurableFlush` false — engines never reach this, because `ConfigureCommitDurability`
refuses a durable mode on such a store first, but the public `CommitDurability` setter does not
check, and a handle's capability can change under the storage) is refused with
`NotSupportedException` before any page record is journaled: the bracket stays active and the
caller's rollback agrees with recovery. Any failure after the commit record was appended
ends the bracket committed and takes the storage offline before the failure propagates.
This includes a durable handle that throws `NotSupportedException` during the
actual flush and a grouped-commit notification that throws: callers have not published
their cached metadata or record locations, and a retry could reuse stale state (B2 review).
The existing journal latch, `OnOffline` hook and `CommitRecordWritten` exception flag apply
to every such failure. Only reopen may decide the outcome and admit another writer.
PostgreSQL likewise treats errors inside `RecordTransactionCommit`'s critical section as
fatal (`src/backend/access/transam/xact.c:1470-1583`). A rollback of a bracket with a commit
record is refused as a defect in every mode. `StorageRedoTests` covers the pre-record
rollback and the post-record fence in synchronous and grouped modes; the recovered page
then accepts a later commit and recovers again with an intact delta chain.

Storage owns the gate for both inline and deferred confirmation. The engine
contributes the worker loop and the wake signal.

### Paced page write-back

`Storage.WriteBackDirtyPages(maxPages)` writes back a bounded batch of dirty
buffered pages without evicting them — the page-writer worker's pass between
checkpoints, so a checkpoint's `FlushAll` does not spike. Every write-back path (this
one, eviction, `FlushAll`) funnels through the buffer pool's single write-back
routine, so the write-ahead gate (journal durable ≥ page LSN) holds for stolen pages
here exactly as everywhere else.

### What is deliberately unlogged

Page 0 (the file header) carries its identity, recomputable bookkeeping, and the LSN and
sequence floors and checkpoint anchor, which are not recomputable but need no journal: every
checkpoint writes them into a new header generation and makes it durable before it
restarts the journal ("Checkpoints"), and the alternating slots keep a torn write from
destroying the previous generation. Page 0 and later rewrites of checkpoint
anchors follow the header protocol above. Bracket allocations use the ordinary
full image and commit records.

## Empty pages and streaming journal recovery

Deleting the last live record in a data page retypes it as `Reclaimed` inside the
physical bracket and registers a pending free, exactly as an owner-chain release
does. Rollback restores an existing page and its owner membership or returns a
new allocation to the map. Inserts check page type
and owner before reusing a current-write-page hint, including a hint to a page
pending release in the same bracket. Iterators release a pin before skipping a
page that was freed during a scan.

`StorageJournal.ReadSequential` holds the synchronous medium lock and pauses appends for
the lifetime of an enumeration. Each public payload is an owned copy that remains valid after
`MoveNext` and disposal, as are `ReadAll` payloads. Storage recovery and consistency checks use
the internal `ReadSequentialBorrowed`: its pooled payload lasts only until the next `MoveNext`
or disposal. Consumers stay on one thread without awaiting or checkpointing. An append from
that thread throws `InvalidOperationException`. Completion, early disposal, cancellation and
exceptions return the pooled buffer, restore the stream position and release the lock. Both
paths drain before reading; offline readers see only the medium. The borrowed-reader allocation
test measures the minimum of three warmed rounds across 20,000 frames and permits no per-frame
allocation.

**Transaction summary.** `StorageJournal.GetRecoverySummary` supplies an immutable
`StorageJournalSummary` from the same verified prefix, including empty journals and
journals with no applicable pages. It records all commit sequences and the union of
positive non-checkpoint header sequences and positive complete little-endian words
from every checkpoint list. Its maximum covers that union. The physical sequence
floor still uses every header, including a checkpoint's header, and ignores list
entries. The header anchor remains separate. Storage has no dependency on Transactions.
Only Transactions combines these facts with the anchor and decides which writers to scrub.

A read-only recovered open and a writable open with a deferred checkpoint each keep
their own snapshot through format checks and classification. An append, an ordinary
read or a restart invalidates it. A restart clears the snapshot, plan and replay
permission before issuing `SetLength`, including on failure. A subsequent live request
scans borrowed records under the reader's normal drain and offline rules. This covers
the replacement checkpoint after an automatic checkpoint and later scrub appends.
Neither path copies page payloads for classification.

**Verified extent.** A torn frame contributes nothing, including its header. Replay is
bounded by the end of the last verified frame. Only the immediate recovery enumeration
on the same instance can reuse verification, through a single-use token. The pass that indexes a
recovered view hands the token on when it has read to the end, so the write of a checked open
reuses it too. Every unrelated
public or borrowed scan verifies frames afresh. A header fallback checks coverage against
the first verified frame during initialization. The first later append still cuts off
any torn tail. Memory scales with identities and the bounded page cache so recovery can
stream journals larger than available memory.

## #1157: the access violation under concurrent ALTER TABLE

**Symptom.** Concurrent `ALTER TABLE ... ADD/DROP COLUMN` (or `ADD/DROP CONSTRAINT`)
beside `INSERT` writers ended the process with `AccessViolationException` in
`LinkedList.Remove` ← `StorageBufferPool.Touch` ← `Pin` ← `StoragePageManager.GetPage`
← `Storage.CommitTransaction` ← `SqlCatalog.ReplaceTable`. `Pin` and `Touch`
already ran under the pool lock, so the list was not raced: something had overwritten
managed memory.

**How it was found.** A diagnostic build moved every page buffer into native memory
flanked by large no-access reservations, so a write outside a page faults at the
writing instruction instead of corrupting a neighbour. The fault moved to
`SlottedPage.UpdateSlot`, inside a catalog record update. A single-threaded loop of
`ADD COLUMN` / `DROP COLUMN` with no writers at all then crashed between cycle 50 and
100: concurrency only changed the timing.

**Root cause.** `UpdateSlot` relocates a record that outgrows its slot by appending it
at the free-data end, leaving the old bytes behind as dead space — but it checked only
the record's *growth* (`new length - old length`) against the free space. Each ALTER
rewrites the table's catalog record: `DROP COLUMN` shrinks it in place, the next `ADD
COLUMN` grows it and relocates it, so every cycle consumed one record's worth of the
catalog page. Once less than a full record was free — 92 bytes free, a 200-byte
record, 20 bytes of growth — the append ran through the slot directory and 104 bytes
past the end of the page, and the header's free-data end became 8296. The pool
allocated each `BufferEntry` immediately after its 8 KiB buffer (measured: the object
starts 8 bytes after the buffer's last byte, its LRU-node reference about 24 bytes
after), so the overflow overwrote the entry's `Node` reference; the very next `Pin` of
that page — the commit's after-image capture — handed the garbage reference to
`LinkedList.Remove`. The page locking and pin/unpin/recycle lifecycle were intact.

**The fix** removes the cause and the class: relocation requires the whole record in
free space and leaves the page untouched otherwise (the catalog then relocates the
record to another page, as it already did for `SlottedPageException`), and every
slotted-page operation checks the geometry it uses before it dereferences an offset
(the record-layer rules above).

**Found by the same tests, fixed with it.** The storage-level concurrency suite written
for #1157 failed on three further defects, each independent of the ALTER crash:

- *Write-back raced pinned writers* — a torn checksum and a lost dirty bit, so a page
  could be evicted clean and reloaded stale or failing verification ("Page N failed
  checksum verification"). The SQL engine's page writer runs beside its writers, so
  this was reachable in production. Fixed by the private write-back copy, the dirty
  version, and the pinned-page skip (buffer-pool rules above).
- *The free-space map was unsynchronized.* Allocation, commit-time frees and scans'
  allocation checks run on different threads; an unsynchronized allocator can hand one
  page to two transactions, and a `HashSet` read during a write can throw or answer
  wrongly. Every change takes the map's lock. The allocation check that each page read makes
  takes none ("The allocation check of a page read", above).
- *Extending the data stream raced page I/O.* Two allocations extending the stream at
  once could set the shorter length last and cut the other page off. Worse, extension
  ran outside both the pool lock and the gate that serializes the stream's page reads
  and writes (`StorageStream.SetLength` went straight to the inner stream). When an
  in-memory stream grows past its capacity it copies its array into a new one; a
  write-back that landed in the old array after its region was copied was lost while
  the pool recorded the page clean, so a later eviction dropped the change and the
  reload was stale or all zeros. This was the in-memory engines' default path, and the
  SQL engine lost index entries for committed rows under a fast page writer. Extension
  now only grows, through `EnsureLength` under its extension gate, and `StorageStream` routes
  `Length` and `SetLength` through its handle's gate (buffer-pool rules above). File
  handles were not affected by the array copy, but share the grow-only, locked path.

The pinned-object-heap buffers close the remaining lifecycle hazard (a disposed pool
freeing pins under live pointers), and the invariant check keeps the pool's structure
verified under every test.

The review also closed two neighbouring holes in the same class: the pool refuses a
page whose overflow header does not fit its buffer (otherwise `Page.AsSpan()` would size
a span past the buffer from page content), and the SQL catalog refuses a table, index or
registration definition that does not fit one catalog record with a
`SqlCatalogException` before touching storage, where it used to fail half-way through a
relocation with a raw `SlottedPageException`.

**Tests.** `SlottedPageTests` reproduce the overflow deterministically between guard
regions and cover each geometry check; `StorageBufferPoolConcurrencyTests` and
`StorageConcurrencyTests` pin, unpin, evict, write back and commit from several threads
against pools of six and eight pages, verifying contents, checksums, the pool
invariants and a reopen after every phase. `StorageStreamTests` grow an in-memory
stream across eight capacity doublings while another thread writes pages, and
`StorageConcurrencyTests` updates records in place over the production in-memory stream
while inserts extend it and the page writer runs, re-reading every row before each
update and at the end; both failed in each of six runs against the old extension path.
`SqlConcurrentDdlStressTests` (in `Database.Sql`) run the issue's reproducer — in memory
and file backed, columns, constraints and both, several seeds — for two seconds per case
in CI, or as long as `COHESION_SQL_STRESS_SECONDS` says locally (60 or more for the long
mode), and check that every committed row reads back, again after a reopen. Their table
carries a padding CHECK that makes its catalog record about 4.4 KiB, more than half a
page body, so no page can hold two images of it and every successful ADD meets the
state the old relocation overflowed from; each case runs until at least three ADDs
succeeded. Every one of these cases crashes the test host with the old `UpdateSlot`
within seconds, as do the deterministic `ADD/DROP COLUMN` and `ADD/DROP CONSTRAINT`
loops.

**Follow-up resolution (#1161).** Dead bytes are now reclaimed by storage's automatic
compaction under D1's writer exclusion and read confirmation (record layer above).
Catalogs retain their fallback relocation when the packed replacement cannot fit.
Revisiting older partly empty pages is covered by #1288's free-byte hints above.
(The SQL index seek and the version store used to read any `StorageException` from a record
read as reclamation, `StorageCorruptionException` included; #1342 closed that with
`Storage.TryReadRecord`, "Reading a record through a reference" above.)
Overflow pages themselves remain unimplemented. Their reserved body length is checked
by both span accessors and the pool (#1162, "The page model"); caller memory follows the
same throw-on-invalid-geometry rule. Multi-page overflow remains separate work.

## Content checksum measurements

The .NET 11 Release probe used `Crc32C.Compute` on an 8,192-byte page and compared the
byte-at-a-time IEEE table with the shared `Crc32C` on content buffers. The process reported
`Sse42.X64.IsSupported` as true. The JIT emitted `crc32` with a 64-bit operand for each
eight-byte step in `Crc32C.Append`. Each cell gives the median and range (minimum–maximum)
of 19 samples after two warm-ups. Throughput is in MiB/s.

| Platform | 8 KiB page (ns, CRC-32C) | Algorithm for content | 1 KiB | 64 KiB | 4 MiB |
| --- | ---: | --- | ---: | ---: | ---: |
| x64, SSE4.2, Linux | 1,056.36 (1,050.61–1,073.46) | CRC-32C | 8,625.69 (8,469.98–8,665.16) | 7,298.60 (6,937.29–7,338.10) | 4,951.41 (4,554.90–5,341.17) |
| x64, SSE4.2, Linux | — | IEEE CRC-32 | 461.84 (459.53–462.93) | 455.86 (448.42–456.69) | 453.32 (450.40–454.86) |

The engine measurements used fresh in-memory databases, autocommit, one session and
byte-for-byte checks on complete reads. Each build ran in five alternating processes,
each with one warm-up and three measured repetitions. Tiered compilation was disabled
for both the checksum and engine measurements. Times below are medians and ranges in
milliseconds for the combined write and read, excluding setup and disposal of the engine.

| Workload | IEEE wall | CRC-32C wall | IEEE process CPU | CRC-32C process CPU |
| --- | ---: | ---: | ---: | ---: |
| One 64 MiB blob | 815.86 (765.46–893.34) | 550.84 (510.51–606.57) | 827.56 (778.22–896.64) | 557.65 (516.10–611.98) |
| 20,000 documents of 2 KiB each | 1,128.20 (1,043.88–1,204.60) | 925.73 (866.77–1,032.33) | 1,143.48 (1,055.30–1,217.44) | 934.59 (881.57–1,033.65) |

## Measurements (#1251, 2026-10-04)

Release builds on one developer machine (win-arm64, 12 logical cores shared with other
workloads at about 50% load, .NET 10.0.12). Before is the integration branch at `3f379cca`
(storage format 1), after is storage format 2. A probe outside the repository ran each build
in its own process on four reserved cores at high priority, alternating builds three times;
each cell gives the three runs' medians. Storage harnesses use durable in-memory handles
unless noted, so the figures are CPU cost, not I/O.

| Workload | Before | After |
|---|---|---|
| Checksum of an 8 KiB page (table IEEE CRC-32 vs CRC-32C through `BitOperations.Crc32C`), reserved cores; unreserved best case | 19.1 µs; 26.8 µs | 3.8 µs; 1.0 µs |
| Page touch, 500 random pages per bracket, 4,096-page pool: first touch / commit after-image, per page | 24–50 / 25–52 µs | 15–19 / 13–17 µs |
| the same with a 128-page pool (the steal path reloads and writes back pages, each checksummed) | 54–110 / 60–110 µs | 11–12 / 14–20 µs |
| #1236 benchmark: 100,000 index inserts over 10 INT keys, 1,000 per transaction, random references, 128-page pool | 11.6k–14.0k inserts/s | 77.7k–80.6k inserts/s |
| the same, 4,096-page pool | 34.5k–38.4k inserts/s | 109.6k–114.8k inserts/s |
| the same, references in insertion order / ascending in shuffled 200-reference blocks, 128-page pool | 105k–127k / 115k–128k | 135k–146k / 200k–261k |
| the same, 4,096-page pool | 194k–239k / 113k–166k | 348k–408k / 380k–450k |
| Reopen after a crash with a 50.2 MB journal (31 transactions of 100 page touches, 7.8 MB data file), in memory | 968–1,066 ms | 101–138 ms |
| the same over physical files (operating-system cache warm) | 1,943–2,146 ms | 1,064–1,223 ms |

The machine's load moved absolute numbers by up to 2× between alternations (the before page
touch ran at 24 µs in one and 50 µs in another), which is why each build ran three times
in alternation; the ratios held in every alternation. The random-reference row is still
bound by the full 8 KiB before- and after-image each touched leaf costs per bracket (#1236
steps 2 and 3, #1252 and #1253); at the 128-page pool it reaches 55–59% of the insertion-order
rate, at 4,096 pages 27–32%.

**Debug invariant cost (#1240).** The in-process 100,000-row cascade test
(`Database.Sql`'s `SqlCascadeDeleteDepthTests`, Debug, whole test, three builds alternating
twice): format 1 with the walk on every pool access 63–70 s; format 2 with the walk still on
every access 63–67 s; format 2 with the walk only at structural changes 13 s. The walk was about
80% of the test, as the #1240 measurement predicted (77%), and the checksum change alone does not
move this test. The whole Debug suites, one run each: `Database.Sql` (1,048 tests) 3 min 41 s
before, 4 min 6 s with format 2 and the walk on every access, 1 min 2 s after; `Database.Indexing`
(74 tests, two runs each) 25–26 s with the walk on every access, 14 s after.

**The review fixes (#1251 review).** Same machine and probe, base = format 2 as first written
(`bbd42475`), review = with the write-ahead rule for anchor pages, the slot-fault latch, the
identity copy in each slot, the page-0 guards and the torn-tail cut; builds alternating three
times on four reserved cores, each cell the range of the three medians. The machine's load had
changed since the table above, so compare the columns, not the table:

| Workload | Base | Review |
|---|---|---|
| Page touch, 4,096-page pool: first touch / commit after-image, per page | 12.4–16.1 / 9.9–15.2 µs | 14.3–16.0 / 12.8–15.3 µs |
| the same, 128-page pool | 8.3–11.2 / 11.5–12.4 µs | 9.2–10.6 / 12.7–13.5 µs |
| #1236 benchmark, random references, 128 / 4,096-page pool | 93.1k–99.5k / 104.0k–150.0k inserts/s | 100.3k–106.2k / 130.5k–142.7k inserts/s |
| Reopen after a crash with a 50.2 MB journal, in memory / physical files | 90–107 / 1,054–1,089 ms | 99–128 / 853–1,067 ms |
| One-page committed bracket over physical files, durability `None` | 87–99 µs | 66–82 µs |
| Durable journal flushes per checkpoint: idle / after lifecycle records only / after a non-durable free | 1 / 1 / 2 | 1 / 2 / 2 |

Page touch, the index benchmark and recovery move within the noise. The physical-file commit
is faster because the journal no longer asks the file for its length on every append: it
appends at the offset its last append ended, and checks the length only once after a read scan
(the torn-tail cut). The write-ahead rule adds a durable journal flush to a checkpoint only when
the journal holds records past its durable point and no dirty data page's write-back flushed
it first — lifecycle records alone, here; after any page change the gate already flushed it.

## Measurements (#1254, 2026-10-04)

Release builds of this change on the same machine (win-arm64, 12 logical cores, .NET 10), from a
probe outside the repository; three runs of each row, in alternation where two configurations
are compared. The index rows ran on four reserved cores at high priority, each cell the range of
the runs' medians of three; the others ran unpinned.

| Workload | Before (#1254 default or behavior) | After |
|---|---|---|
| #1236 benchmark, random references: 100,000 index inserts over 10 INT keys, 1,000 per transaction, 128-page pool vs the new 4,096-page default | 94k–101k inserts/s | 136k–139k inserts/s |
| the same, references in insertion order / ascending in shuffled 200-reference blocks | 591k–606k / 422k–437k | 545k–581k / 417k–477k |
| Sustained SQL writes over physical files, synchronous durability: two writers, 1,000-row transactions of ~800-byte rows, until 1.5 GiB of journal was written; time-only 30-second trigger vs the 256 MiB / 5-minute defaults | peak journal 1,463–1,536 MiB, 0–1 checkpoints, 25.4k–28.8k rows/s | peak journal 256.4 MiB (1.00 × the size) in every run, 5 checkpoints, 26.2k–31.0k rows/s |
| Recovery of a 257.5 MiB journal (1,000 pages, brackets of 100 page touches), physical files with a warm cache / in memory | — | 5.07–5.12 s (19.7 ms per MiB) / 0.40–0.46 s |
| Managed memory per open SQL database over physical files after ~48 MiB of rows, 1 MiB vs 32 MiB `BufferPoolCapacity` | 1.4–1.5 MiB | 32.8–33.1 MiB |

The random-reference row gains 1.4× from the larger pool: its working set is a 4 MiB index that
the 128-page pool kept evicting. It is still bound by the full before- and after-image each touched
leaf costs per bracket (#1236 steps 2 and 3, #1252 and #1253). Insertion-order inserts touch a few
hot pages either way and run within about 10% of each other (the larger pool slightly slower in
two of three runs); block order is unchanged within the noise. Under sustained load the size
trigger holds the journal at its configured size: the checkpoint worker wakes on the storage's
signal and the checkpoint waits for one statement at the apply gate, so the overshoot past
256 MiB is a few hundred kilobytes. Throughput moves within the noise of the time-only runs, so
checkpointing every 256 MiB costs no measurable write rate here. The time-only trigger let the
journal grow by the write rate, about 50 MB a second, for 30 seconds — and before the
coordinator took the apply gate, a sustained load could starve that checkpoint indefinitely.
Recovery at the bound takes about five seconds, as the 20 ms per MB of the #1251 table predicted.
The memory row is the pool at capacity: 31.0 MiB of the 31.6 MiB difference is the 3,968
additional 8 KiB buffers, and the rest, about 150 bytes per page, is pool bookkeeping and noise.

### After the #1254 review (2026-10-04)

The same machine, Release builds, from probes outside the repository (the review's SQL probe and
the #1254 bench, rebuilt against this change and, for the "before" columns marked so, against the
reviewed commit's binaries).

| Workload | Before | After |
|---|---|---|
| Two in-memory SQL databases in one engine, 4 MiB `CheckpointJournalSize`, four writers on B; A holds its apply gate for about six seconds (the review's probe P7) | B's peak journal 519.1 MiB (130 × the size) in 5.9 s, 2 of 2 runs (the review's measurement); 1.1–1.4 × when A holds nothing | 4.1 MiB (1.0 ×) in 3 of 3 runs; 4.1–4.5 MiB (1.0–1.1 ×) when A holds nothing |
| Sustained SQL writes over physical files, two writers, until 1.5 GiB of journal, at the 256 MiB default | peak 256.4 MiB, 26.2k–31.0k rows/s (the #1254 table above) | peak 256.2 MiB (1.00 ×), 5 checkpoints, 28.2k–29.4k rows/s, 3 of 3 runs |
| 50,000 single-row auto-commit `INSERT`s on one session, in memory: the statement apply path, which now marks its flow (`AsyncLocal`) and looks for a deferred checkpoint, alternating builds | 21.96k–23.28k statements/s (reviewed build) | 21.52k–23.43k statements/s |
| An in-memory SQL database whose journal grew to 260 MiB (size trigger off), then one checkpoint: managed heap before → after | 291.6 → 291.5 MiB (reviewed build) | 291.6 → 29.6 MiB |
| A rollback's undo while every journal write fails for 10 s, then the fault clears (probe P8) | engine `Faulted` for good after the waiting `DROP` completed (the review's measurement) | `DROP` completed 1,759 ms after the fault cleared; engine `Running` |

The deferred checkpoint keeps a second database's journal at its size while another database's
statement holds its gate: the worker no longer waits on that gate, and the held database is
checkpointed by its statement as the statement ends. The single-database bound and the write rate
are unchanged, and the per-statement cost of the reentrancy mark and the deferral check is within
the noise of the statement rate.

## Measurements (#1252, 2026-10-04)

Release builds on the same machine (win-arm64, 12 logical cores, .NET 10.0.12), physical files on
the local volume. Before is the integration branch at `cf3b17b1`, after is this change; a probe
outside the repository ran each configuration in its own process on four reserved cores at high
priority, alternating the builds in three rounds. Each cell is the range of the three rounds'
medians. "Synchronous handle" replaces the journal's handle with one opened without
`FileOptions.Asynchronous`, for the decision in "The append buffer".

| Workload | Before | After |
|---|---|---|
| Journal throughput, 38-byte commit records appended then one flush, physical handle | 206k–215k records/s (7.5–7.8 MiB/s) | 8.9M–9.4M records/s (322–340 MiB/s) |
| the same, synchronous handle | 540k–590k records/s | 7.8M–9.8M records/s |
| Journal throughput, 8 KiB page images, physical handle | 66k–73k records/s (517–569 MiB/s) | 143k–154k records/s (1,124–1,210 MiB/s) |
| the same, synchronous handle | 105k–109k records/s | 127k–156k records/s |
| One-page committed bracket, durability `None` (begin, before image, after image, commit) | 46.3–47.9 µs | 26.3–27.8 µs |
| the same, synchronous handle | 31.3–42.2 µs | 22.2–26.5 µs |
| One-page committed bracket, durability `Synchronous` | 352–447 µs | 381–425 µs |
| SQL single-row `INSERT` per statement (auto-commit, `INT PRIMARY KEY`, 3,000 rows), durability `None` | 137–143 µs | 79–106 µs |
| the same, durability `Synchronous` (1,000 rows) | 465–557 µs | 476–521 µs |
| the same, in memory, durability `None` | 64–78 µs | 58–82 µs |

Every acknowledged commit now costs one write instead of one per record: a `None`-mode statement
on physical files is 27–45% cheaper, and raw append throughput rises 43-fold for small records,
the shape #1253's delta records will have. Under `Synchronous` the fsync (about 300 µs here)
dominates both builds and the difference is within the noise; an in-memory journal neither gains
nor loses, because a write to a `MemoryStream` was already a copy. The synchronous-handle rows
measure the `FileOptions.Asynchronous` cost that remains: up to 5 µs per `None`-mode commit, nothing
under an fsync.

## Measurements (#1253, 2026-10-04)

Release builds on the same machine (win-arm64, 12 logical cores shared with other workloads,
.NET 10). Before is the integration branch at `749f84b4` (storage format 2: a full before- and
after-image per touched page per bracket); after is storage format 3. A probe outside the
repository ran each configuration in its own process on four reserved cores at high priority,
alternating the builds; each cell is the range over six runs (three for the rows marked †).
Storage harnesses use in-memory handles unless noted, so the times are CPU cost; the machine's
other load moved absolute rates by up to 2× between runs, and the journal bytes are exact. The
rows marked ‡ were re-measured in the #1253 review with the performance review's probe: three warm-up
brackets discarded, twenty measured, each cell the range of the medians of four alternating runs.
The first measurement timed four brackets with no warm-up, so tier-0 JIT code made its touch
costs three to four times these, in both builds.

| Workload | Before | After |
|---|---|---|
| Touch, 500 random pages of 1,000 per bracket (6 KB of data each), 4,096-page pool, cold (a checkpoint before each bracket, so every first touch journals an image): first touch / commit per page; journal per page ‡ | 2.25–2.62 / 1.52–1.75 µs; 16,460 B | 2.32–3.42 / 1.28–2.18 µs; 6,104 B |
| the same, warm (every page imaged since the checkpoint) ‡ | 2.26–4.06 / 1.98–3.76 µs; 16,460 B | 1.07–1.63 / 1.24–1.84 µs; 51 B |
| the same, cold / warm, 128-page pool (every bracket steals and reloads) ‡ | 8.2–18.7 / 5.9–16.5 µs; 6.3–7.7 / 5.4–6.9 µs | 6.2–7.9 / 4.5–6.7 µs; 4.3–5.7 / 4.3–5.5 µs |
| #1236 benchmark: 100,000 index inserts over 10 INT keys, 1,000 per transaction, random references, 128 / 4,096-page pool | 105k–161k / 194k–265k inserts/s | 137k–245k / 315k–658k inserts/s |
| the same, references in insertion order | 164k–258k / 511k–928k | 148k–260k / 651k–1,386k |
| the same, ascending in shuffled 200-reference blocks | 215k–380k / 510k–954k | 196k–411k / 483k–1,303k |
| Journal bytes per insert in that benchmark: insertion order / blocks / random | 447 / 912 / 4,491 | 80 / 89 / 154 |
| Cold: 100,000 random inserts of 40-byte keys into an index of 3,654 pages (28× a 128-page pool), one checkpoint mid-run | 41k–65k inserts/s; 14,402 B per insert | 60k–92k inserts/s; 512 B per insert |
| the same, a checkpoint every 5,000 inserts (about 0.5 images per insert) † | 52k–80k; 14,402 B | 71k–86k; 2,888 B |
| SQL one-row auto-commit `INSERT` into a table with an `INT PRIMARY KEY` and a secondary index (three pages), physical files, durability `None`: journal per statement, warm / the first after the open's checkpoint; time per statement | 50,201 / 49,532 B; 139–177 µs | 662 / 13,823 B; 86–138 µs |
| Reopen after a crash with a ~50 MB journal of 100-page brackets changing 64 bytes per page, in memory / physical files (warm cache) | 50.2 MB, 32 brackets: 146–217 / 707–1,232 ms | 50.0 MB, 4,565 brackets (456,500 deltas): 151–316 / 247–333 ms |
| the same work as format 2's 32 brackets (31 brackets) | 48.7 MB: 49–101 / 650–1,191 ms | 0.4 MB: 6–16 / 33–45 ms |
| Reopen after a crash with a ~50 MB journal of first touches (8,000 pages of 7 KB, 100 per bracket) † | 50.2 MB: 77–81 / 840–961 ms | 50.0 MB, 180 brackets: 119–148 / 338–374 ms |
| `CREATE INDEX` over 60,000 rows, 3,508 index pages (27× a 1 MiB pool) in one bracket: managed heap peak above the baseline; allocated; time | 31.8–33.4 MiB; 226 MiB; 602–1,326 ms | 4.4–5.1 MiB; 198 MiB; 493–886 ms |

What the rows show:

- **Warm workloads journal 29–76× less.** A page touched again in the checkpoint interval costs
  its delta: 51 bytes for a one-byte change, 154 bytes per random-reference insert (4,491 before),
  662 bytes for a three-page SQL statement (50,201 before). A warm commit's per-page cost falls by
  about half, and a warm first touch costs an encode of the pre-image (no append, no LSN, no gate
  fsync on a steal), about half of format 2's too.
- **Cold workloads still gain.** A first touch since the checkpoint journals the page's image, so
  the cold touch costs about what format 2's did, and its image is the page's used bytes (6,104 of
  8,192 here). The critic's case — an index far larger than the pool, checkpointed often enough
  that most inserts first-touch their leaf — journals 2,888 bytes per insert against 14,402: images
  are not amortized there, and the gain is the one image instead of two, the elided gap, and no
  after-image.
- **The #1236 random-reference row**, as a fraction of insertion order in the same run, is now
  0.42–0.65 at 4,096 pages (0.26–0.46 before) and 0.68–1.11 at 128 pages (0.52–0.86 before). Its
  remaining cost is the B-tree's own work on up to 455 leaves per transaction and, at 128 pages,
  the steal and reload of every leaf; #1236's "within 2× of ascending" holds at 128 pages and in
  three of six runs at 4,096.
- **Recovery reads less and applies more.** A journal of deltas is far smaller for the same work
  (0.4 MB instead of 48.7 MB), and reopens in 6–45 ms instead of 49–1,191 ms. Byte for byte, a
  journal of small deltas costs more to apply in memory (a 50 MB journal holds 456,500 deltas
  against 3,200 images), and from a file it now reads faster because the read scan reads 256 KiB
  chunks instead of making three reads per frame (`ReadFrames`, then on `StreamJournal`, now on `StorageJournal`): the first version
  of format 3 reopened that journal from a file in 37 s. Recovery always rewrites every page with
  a record in the journal; it no longer skips one already at its target LSN ("Recovery replay
  rules").
- **A large bracket's memory is bounded.** The `CREATE INDEX` build held a full copy of every page
  it allocated (32 MiB of pre-images for a 27 MiB index); it now holds their encodings, a few dozen
  bytes each.

### After the #1253 review (2026-10-05)

Three reviews re-ran the change with their own probes; their journal bytes matched the rows above
exactly wherever the workloads were the same (50,201 → 662 bytes per SQL statement, 16,460 →
6,104 bytes per cold image, 51 per warm delta). What they changed or added:

- **Touch costs** are the steady-state rows marked ‡ above; the first measurement's tier-0 JIT
  time had tripled them.
- **The #1236 ratio at 4,096 pages** was 0.39–0.76 in the performance review's five runs, at or
  above one half in one of them, against three of six here; at 128 pages it was 0.67–0.81, five of
  five. So #1236's "within 2× of ascending" holds at a 128-page pool and is still partial at the
  32 MiB default; the review also measured unique-key inserts in eight configurations, none slower
  than format 2 (+3% to +46% on the median).
- **Recovery from a physical file** replayed format 3's 50 MB journal at 3.7–4.6 ms per MB in the
  performance review (183–231 ms) against about 13 ms per MB for format 2, consistent with the
  5–8 ms per MB above; the engines' `CheckpointJournalSize` documentation now states it.
- **Peak memory of a large bracket** is a suite test: `SqlCreateIndexMemoryTests` ("The memory
  bound of pre-images") builds 1,446 index pages over a 1 MiB pool and keeps 1.1 MiB on the heap
  at the bracket's peak. The performance review measured a 75×-pool `UPDATE` that spilled 5,456
  pre-images, held its counted pre-images at exactly the 16 MiB budget, and ran no slower than
  format 2's.
- **The review's fixes cost nothing measurable on the paths above**: a commit reads one more flag,
  the open's page scan reads one more header field per page (and the whole page only for a page
  above the redo point that recovery did not rebuild), and the consistency check's new audits run
  only when it is on.

## Measurements (#1282)

Release, .NET 11, 64-bit Linux, four shared cores, one test project at a time.
One full Storage run per build with the check enabled took 40 s for 844 passes
before the change and 39 s for 857 passes after it. Both excluded three Windows-only
tests. With checks off the same 857 passed in 39 s. Times exclude builds.
The small-cache test journaled 48 pages in four brackets without a checkpoint.
It peaked at one and three shadows for those respective limits, then compared
all 48 pages at the checkpoint in both cases.

With checks enabled and a 64 MiB heap cap, each Blob case ran once on the
original code and once on the final code for this comparison. The 128 MiB
local round trip ran out of memory in 1.77 s before the change and passed in
4.79 s after it. The 256 MiB wire round trip ran out of memory in 1.93 s and
then passed in 7.33 s. Times include test host startup.

The byte probes used three runs per configuration with identical results. The
slotted-page probe used `TornStorage` and seeded random bytes (1282). Each of 16
owners had one page. Separate brackets filled the pages, deleted a quarter of the
records, inserted one record per page and updated slot zero twice in place. A
checkpoint and one further update per page brought the total to 704 operations.
The probe measured the journal length on each side of truncation, including the
checkpoint frame. It cleared the vacated range through `RecordPageCompacted`
before the insert for the comparison in “Page records”.

The spill probe used `GC.GetAllocatedBytesForCurrentThread` around 100,000
dictionary insertions after 1,000 warm-up entries in a separate transaction.
Measuring each growth separately isolated the retained arrays from the total
allocation in “The memory bound of pre-images”. The charge rose from zero to
9,386,272 bytes with the same 18,111,120 bytes allocated.

## Measurements (#1669)

A physical-file probe measured Release on .NET 11 with four shared cores and a warm
file cache. Each version had five warm-ups and 13 measured opens per workload.
Each open started from the same crash bytes restored outside the timer. Timing
started before opening the handles and ended after
`TransactionRecovery.Analyze(journal, storage.CheckpointActiveTransactions, cancellationToken)`.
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

## Measurements for journal version 6

Release build on .NET 11 with the default thread pool and ordinary process priority, on Linux x64
with four cores. Each SQL client updated random rows in its own part of a table with a million rows,
and each statement had its own durable commit. The engine without and with version 6 ran in turn,
twice, for five seconds per number of clients. No build and no test ran beside them. The rate and
the CPU time of an update stand for both runs, the allocated bytes are their mean. Both include the
client.

| Clients | Updates/s, before | Updates/s, v6 | CPU µs, before | CPU µs, v6 | Bytes, before | Bytes, v6 |
|---:|---:|---:|---:|---:|---:|---:|
| 1 | 2,690 and 2,854 | 4,215 and 4,531 | 276 and 249 | 202 and 182 | 39,754 | 37,557 |
| 2 | 4,978 and 5,208 | 7,653 and 8,868 | 204 and 177 | 221 and 189 | 32,297 | 31,686 |
| 4 | 6,057 and 6,211 | 14,338 and 13,539 | 234 and 220 | 166 and 166 | 31,300 | 31,943 |
| 8 | 6,696 and 8,269 | 20,587 and 20,404 | 237 and 183 | 134 and 131 | 31,890 | 32,420 |
| 16 | 7,149 and 6,726 | 24,569 and 24,181 | 223 and 221 | 125 and 125 | 32,149 | 33,143 |
| 32 | 5,292 and 5,405 | 23,041 and 23,765 | 243 and 243 | 126 and 125 | 33,292 | 33,576 |
| 64 | 5,556 and 6,894 | 20,641 and 20,018 | 255 and 213 | 140 and 140 | 33,180 | 34,813 |

The part with one client comes first and holds the compiler's warm-up. In a later run of version 6
alone, the second and the third five seconds with one client gave 5,209 and 6,100 updates per second
at 113 and 103 µs.

The physical size of the file, sampled every second for eight seconds with a checkpoint at 32 MiB,
stayed at 32.7 MiB in all 24 samples of three runs across 11 checkpoints. Without version 6 the
file moved between 0 and 32.0 MiB.

A run with counters shows how commits share flushes. With 64 clients, 60,940 updates shared 10,469
journal flushes of about 0.36 ms each. With one client, 22,237 updates took 22,237 flushes, and no
commit registered as a waiter.

## Diagnostics

The storage kernel reports through one internal event source named for the assembly,
`Assimalign.Cohesion.Database.Storage` (`src/Internal/EventSource/StorageEventSource.cs`). Every model's storage derives from `Storage`, so the one
source covers the file sets of all five engines. Every event's first payload is `database`, the
storage's `Name`; the buffer pool and the group-commit gate do not know it themselves, so `Storage`
hands it to them (their internal `StorageName`) when `InitializeNew` or `OpenExisting` learns it, and
a pool or gate nothing owns reports an empty name. Exceptions are written as the type's full name
and its `Message`; no record, key, page content or path other than what an exception message
carries is written.

Keywords, for the high-volume families: `Checkpoints = 0x1`, `WriteBack = 0x2`,
`GroupCommit = 0x4`, `BufferPool = 0x8`, `TempSpace = 0x10`. An event without one is written whatever keywords a
session enables.

| Id | Event | Level | Keyword | Payload | Written at |
| --- | --- | --- | --- | --- | --- |
| 1 | `StorageCreated` | Informational | — | `database`, `storageId`, `model` | the end of `InitializeNew` |
| 2 | `RecoveryStart` | Informational | — | `database`, `storageId` | `OpenExisting`, before `StorageRecovery.Run` |
| 3 | `RecoveryStop` | Informational | — | `database`, `status` (`Success`, or `Error` for a recovery that threw), `rebuiltPages`, `maxSequence` (the journal's highest sequence), `redoLsn`, `durationMilliseconds` | `OpenExisting`, once the page scan set the redo point (before the open-time checkpoint, which reports itself) |
| 4 | `JournalTailLost` | Warning | — | `database`, `strayLsn`, `redoLsn` (before the open moved it) | `OpenExisting`: a page outlived the journal records that stamped it (a lost journal tail under `None`, or a journal older than the data file); the open raises the LSN floor and the redo point to it |
| 5 | `CheckpointStart` | Informational | `Checkpoints` | `database`, `activeTransactions` (the logical writers the anchor lists), `journalLength` | `Checkpoint`, after the active-transaction check (a refused checkpoint writes nothing) |
| 6 | `CheckpointStop` | Informational | `Checkpoints` | `database`, `status` (`Success`, or `Error` for a checkpoint that threw), `checkpointLsn`, `durationMilliseconds` | the end of `Checkpoint`, on every path, from a `finally` |
| 19 | `CheckpointBusy` | Verbose | Checkpoints | `database`, `bracketClass`, `owner`, `transactionSequence`, `refusal` | once for each physical bracket blocking a refused checkpoint |
| 20 | `CheckpointJournalPeak` | Verbose | Checkpoints | `database`, `peakLength` | exact journal high-water mark since open, before an admitted checkpoint |
| 21 | `TempSpaceBytes` | Verbose | TempSpace | `deltaBytes`, `currentBytes` | temporary physical-page reservation or release |
| 22 | `TempSpaceRefused` | Verbose | TempSpace | `code` | every temporary quota, floor, unavailable I/O (CK05005) or oversized-record (CK05006) refusal |
| 23 | `TempSpaceUnavailable` | Warning | TempSpace | `code`, `exceptionType` | first temporary unavailability, at startup or first failed use |
| 24 | `TempSpaceDamaged` | Error | TempSpace | `code` | temporary validation failure; a retry of a failed reader raises no damage event/counter |
| 7 | `PagesWrittenBack` | Verbose | `WriteBack` | `database`, `pages`, `durationMilliseconds` | `WriteBackDirtyPages`, when the pass wrote a page |
| 8 | `PendingCommitsFlushed` | Verbose | `GroupCommit` | `database`, `durableLsn` | the gate's `FlushPending` (a flush worker's `FlushPendingCommits`), when it flushed |
| 9 | `GroupCommitWindowMissed` | Verbose | `GroupCommit` | `database`, `lsn`, `windowMilliseconds` | the gate's `AwaitDurable`: the window passed before a group flush covered the commit, so the committer requested the journal flush itself (a no-op when another flush covered it first; a zero window does this on every grouped commit); not for a wait the storage going offline abandoned |
| 10 | `StorageOffline` | Error | — | `database`, `cause` (the `StorageOfflineCause` name), `exceptionType`, `exceptionMessage` (of the failure that took it offline: the I/O error, or the engine worker's last failure) | `RaiseOffline`, once per instance, before `OnOffline` runs; for an engine give-up the root source writes its `DatabaseTakenOffline` too |
| 11 | `StorageCommitUnconfirmed` | Error | — | `database`, `transactionSequence`, `commitLsn`, `exceptionMessage` (the failure that took the storage offline, as event 10 writes it) | `Commit` or `ConfirmCommit` failed after the commit record was appended. The storage goes offline, the bracket ends committed and recovery decides |
| 12 | `ShutdownFlushSkipped` | Warning | — | `database`, `reason` (`Offline: <cause>`) | `ShutdownFlush` of an offline storage, which writes nothing |
| 13 | `BufferPoolExhausted` | Error | — | `database`, `capacity` | the pool's eviction, when every resident page is pinned |
| 14 | `DirtyPageEvicted` | Verbose | `BufferPool` | `database`, `pageId`, `pageLsn` | the pool's eviction of a dirty page, written back on the thread that needed the frame (a pin miss or a shrink) |
| 15 | `BufferPoolResized` | Informational | — | `database`, `oldCapacity`, `newCapacity` | `StorageBufferPool.Resize` (`Storage.BufferPoolCapacity`), when the capacity changed |
| 16 | `PageChecksumFailed` | Error | — | `database`, `pageId` | a pool miss whose page failed `PageChecksum.Verify`; not the other corruption checks of a load (an overflow area past the buffer) |
| 17 | `StorageClosed` | Informational | — | `database`, `durationMilliseconds` | the first `Dispose`/`DisposeAsync` of a storage whose create or open completed |
| 18 | `HeaderReadFallback` | Warning | — | `database`, `slot`, `generation`, `lsnFloor`, `exceptionType`, `exceptionMessage` | every header fallback after a half-page I/O failure, once journal coverage is proved and before replay; never throttled |

**Start/Stop pairs always close.** Recovery and checkpoints are same-flow work, so they are
`Start`/`Stop` activities. A recovery or a checkpoint that throws still writes its stop, with
`status` `Error` and zeros (`rebuiltPages`, `maxSequence`, `redoLsn`; `checkpointLsn`), so the
activity does not stay open on the caller's flow and an empty recovery's zeros are never read as a
failure; the stop's `status` uses the area's names (`Success`, `Error`; neither pair is cancellable),
which Storage spells itself because a child root takes no `DatabaseResultStatus` (the area
[`DESIGN.md`](../../../../docs/resources/Database/DESIGN.md#diagnostics-one-event-source-per-assembly)
holds the convention and the failure rule); the exception is the failure, which the engine reports (a failed open through
the root source's `DatabaseOperationFailed`; a failed checkpoint through its
worker's `WorkerFailed`). The runtime's own sources pair
their stops the same way (`System.Net.Http`'s `RequestStop` after `RequestFailed`). A stop is
written only when its start was, so a listener that attaches in the middle sees neither.

**Cost while nobody listens.** Every write is behind `IsEnabled(level, keyword)`, every
`ToString` (the storage id, the model, the cause) runs inside it, and a duration's first
`Stopwatch` timestamp is taken only when its event is enabled. The group-commit gate's wait
already took a timestamp before this source existed. The pin path's hit branch is unchanged: its
allocation-delta test (`StorageEventSourceTests`) asserts that a hit allocates exactly the
`StoragePageHandle` it returns. BufferPoolExhausted (13) is raised while selecting under the mapping monitor.
DirtyPageEvicted (14) and PageChecksumFailed (16), including synchronous listeners,
run outside that monitor while the page's I/O stripe is owned. BufferPoolResized
(15) is raised after maintenance releases the flush gate. StorageOffline (10) may
run under the transaction lock when a checkpoint or shutdown journal flush fails;
the following OnOffline hook also raises Transactions' LockWaitsAbandoned there.

Counters are maintained whether or not anyone listens. Durable counters move only after device
work; temporary reservations, refusals and damage can be counted before I/O. Nothing is counted
per pin, per record or per statement:

| Counter | Kind | Moves at |
| --- | --- | --- |
| `current-storages` | gauge | +1 when `InitializeNew` or `OpenExisting` completes; −1 on the first close of such a storage, behind an `Interlocked` state (`_disposed` is a plain `bool` two closes can both read false) |
| `current-temp-bytes` | gauge | physical temp-page reservation/release, including buffered unwritten tails |
| `temp-pages-written-per-second` | rate | a completed temporary page write, independent of durable page writes |
| `temp-refusals-per-second` | rate | every temporary quota, floor, oversized-record or unavailable-space refusal |
| `temp-damage-per-second` | rate | temporary validation failures; retries of failed readers do not increment it |
| `checkpoints-per-second` | rate | a completed `Checkpoint` |
| `journal-flushes-per-second` | rate | a completed durable flush of a journal's medium (`StorageJournal.FlushCore`) |
| `page-reads-per-second` | rate | a page the pool read from the data file on a miss |
| `page-writes-per-second` | rate | a page the pool wrote back (eviction, paced write-back, flush, checkpoint) |
| `foreground-page-writes-per-second` | rate | a dirty page an eviction wrote back on the evicting thread |
| `group-commit-self-flushes-per-second` | rate | a grouped commit whose own inline flush, after its window, made the journal durable (`StorageJournal.EnsureDurableReportingFlush` returned true); a committer another flush covered first writes event 9 but is not counted, so N committers sharing one inline fsync count once |
| `pre-images-spilled-per-second` | rate | a pre-image a storage transaction spilled to the journal |

The per-storage diagnostics properties (`SpilledPreImages`, `PeakPreImageBytes`, `HeaderState` and
the others) stay as they were; the counters are their process-wide totals for tools.

## Error model

`StorageException` is the child root for this library. `StorageIOException` (stream and
allocation failures), `SlottedPageException` (record layout violations),
`StorageCorruptionException` (`CK06003`, checksum/header integrity failures, and since #1253 a gap
in a page's chain of journal records found by recovery, naming both LSNs — carries the
`PageId`), `StorageFormatException` (a file set in another on-disk format, coded
`CK06001`, carrying the found and supported versions), `StorageOfflineException` (a
durable flush of the journal or the data file, a write of the journal's append buffer or a
header slot write failed, a commit failed after append, or the engine gave up on the storage
(owner decision 25), and the storage writes nothing more until it is reopened, coded
`CK06002`, carrying the underlying failure and its `Cause`. `Find` locates one in an
inner-exception or aggregate chain, and `CommitRecordWritten` identifies any failure
after the operation's commit record was appended), and `JournalException` (journal
framing violations: a record whose frame would exceed
2 GiB; since #1252 a failed append no longer raises it) all derive from it, so consumers can
catch the family or the specific failure.
Foreign-storage transaction refusals remain `StorageTransactionException` under that child
root and carry `Code = StorageTransactionErrorCode.ForeignStorage`, before latch enlistment,
pins, locks, pre-images or journal changes. Other transaction violations carry `Unspecified`.
The ownership race test runs for a minimum duration and until every coverage counter reaches
its milestone; its five-minute timeout is a hang guard that fails the test, never a coverage window.
Engines translate `StorageOfflineException` into the area root's `DatabaseOfflineException`
with their own code, or into `DatabaseTransactionCommitUnconfirmedException` when
`CommitRecordWritten` is set.
A record reclaimed beneath a reference is not an error: `TryReadRecord` returns `false` for it,
a scan skips it, and both throw only for a page they cannot read, so no caller has to sort
exception types into "reclaimed" and "failed" (#1342; "Reading a record through a reference").

## AOT posture

No reflection, no runtime codegen. Header structs are explicit-layout overlays read
through pointers; encodings are hand-written span code. Checksums use the in-box
`BitOperations.Crc32C` intrinsic, which NativeAOT compiles to the hardware instruction
where the target has it. The page-record codec (#1253) compares blocks with
`Unsafe.ReadUnaligned` over span references and skips equal stretches with the BCL's
vectorized `CommonPrefixLength`, all of which NativeAOT compiles statically; its scratch buffers
come from `ArrayPool<byte>.Shared`. `AllowUnsafeBlocks` is enabled
for the pointer overlays — the unsafe surface is confined to `Units/` and the buffer
pool's pinned buffers. Pinned-object-heap allocation (`GC.AllocateArray(..., pinned:
true)`) is supported by NativeAOT; the pool's per-operation invariant checks are
compiled out of release builds (`[Conditional("DEBUG")]`), while the structural check
they share stays in every build for tests to call.

## Non-goals

- **No model semantics.** Nothing here knows what a row or document is.
- **No distributed I/O.** One storage instance = one file set on one machine.
  Replication, when it is built, rides the journal from above this layer.
- **No encryption yet.** The header reserves nonce/MAC space and `PageFlags.Encrypted`;
  the encryption-at-rest feature (#861) implements it beneath the buffer pool.

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

Async actor completion is published by the dedicated thread after scheduler cleanup, using
the task builder to retain exception/cancellation identity. It does not await the terminal
LongRunning task: asynchronously dispatched completion could otherwise park behind a held pool.
The guard forces an incomplete actor and asynchronous terminal completion (#1285).

Reference consulted: RavenDB test/StressTests/Voron/InvalidReleasesOfScratchPages.cs:39–68 and :71–103 use LongRunning stress drivers. No code was copied.

## Invalid signed page identities (found during #1365)

PageId remains a signed value type because callers also carry absent-reference sentinels.
The free-space map's allocation domain is nonnegative: IsAllocated,
TryGetAllocationGeneration and IsAllocationCurrent return false for a negative identity.
Free rejects it through the existing StorageIOException path for a page never allocated,
before changing the queue, free set or generation table. Previously Free(-1) queued -1 and
made the next Allocate return -1; both -1 and Int64.MinValue also read as allocated.
Clamping to zero would target a different page, and silently ignoring a bad free would hide
an invalid caller operation, so both alternatives are rejected. Valid page identities retain
the same allocator, generation and locking behavior. No new message/code, public signature,
format or version is introduced.

PostgreSQL's page-number domain likewise separates valid identities and its invalid sentinel
(src/include/storage/block.h:19-34, :67-72): unsigned block numbers run from zero through
0xFFFFFFFE and 0xFFFFFFFF is invalid. Cohesion keeps its signed PageId and checks the bound
where allocation is classified or changed. No reference-engine code was copied.

Release on Windows ARM64, .NET 10.0.13 / SDK 10.0.401, tiering disabled: a temporary probe
checks one valid allocated page 1,000,000 times per sample, one warmup and twelve samples per
predicate/build. Result validation and CSV output are outside the interval. Median ns/check:
IsAllocated 8.32465 → 8.41235; TryGetAllocationGeneration 9.15915 → 9.17735;
IsAllocationCurrent 9.12515 → 10.18595. Three, five and zero of the twelve new samples,
respectively, are at or below their base median. Every measured round allocates zero bytes.
These are descriptive guard costs, without a timing assertion or a throughput claim.
The temporary probe/project inclusion is restored after each run. The three regression
cases check negative sentinels and the next real allocation; no test reads source text.

## Confirmed record decoding (D1, #1372)

The public overload
`StorageCorruptionException(PageId pageId, int slotIndex, string message, Exception? inner = null)`
and nullable `SlotIndex` property add structured record context. The existing nullable PageId,
CK06003 code and page-only constructors retain their contracts. The resx context template
contains no code prefix. This is an exception API change only; the frame sequence and file
formats do not change.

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

## Normal-read measurements for #1372

Isolated Release Windows ARM64, .NET 10.0.13 / SDK 10.0.401, tiered compilation disabled.
Each probe uses one warmup and twelve samples; times are descriptive, never test assertions.
Graph FindNode over a fixed committed node/snapshot: 10,000 warmups, 50,000 calls/sample,
median 782.227 -> 756.087 ns, 10/12 after samples at or below the old median; median allocation
960 bytes in both. Version-store visible lookup over a 17-byte version: 10,000 warmups,
200,000 calls/sample, 134.8895 -> 134.89325 ns, 6/12 at or below; 96 bytes in every sample.
Stored ReadCommitted SQL SELECT: 1,000 warmups, 20,000 calls/sample, 5072.35 -> 5074.78 ns,
6/12 at or below; median 4280 bytes in both. KeyValuePair ReadCommitted Get: 1,000 warmups,
20,000 calls/sample, 2532.9375 -> 2521.2125 ns, 7/12 at or below; 3608 bytes throughout.
Blob 64-byte chunk download: 10,000 warmups, 100,000 complete streams/sample,
334.2315 -> 335.1565 ns, 4/12 at or below; 272 bytes throughout. Documents' same chunk method:
333.332 -> 332.887 ns, 6/12 at or below; median 272 bytes in both. The changed success paths
add no process-wide atomic or allocation. One-time sample bookkeeping is listed in the external
summary; no budget or threshold is relaxed. Temporary Compile links/source substitutions restore
in finally, and CSVs are outside the repository in Temp/wave11-1372-probes.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.
`StoragePageLatch()` is public; the parameterless `Create()` factory is removed. Its creation-order rule is unchanged.

## Debugger inspection convention

Storage debugger views filter nonpublic implementation state and expose only reviewed public/protected value reads. StorageStream has an empty projection: inspection does not invoke delegated stream/handle properties. Pool/free-space counts that acquire locks, journal getters that initialize storage, disposed-page guards and pointer-backed SlottedPage reads are omitted. Public identity/value/count reads and existing volatile flags remain observable without page I/O or mutation.

Concrete eligible types carry their own concise display and private nested DebugView at the end of the type; an effective inherited display/proxy pair is reused. Projections are public read-only members of that private view and never reveal private/internal data. Empty views use the constant type name. Debugger attributes and nested infrastructure add no public API, instance fields to existing runtime types, storage/wire format change or successful-path work.

Size-only checkpoint hints (TimeSpan.MaxValue) short-circuit elapsed-time sampling after the
journal-size trigger. Failed physical-bracket registration completes the unreturned transaction;
probe write refusal still precedes construction in all BeginTransaction overloads (#1283, #1744).

GetIndexOwners(afterOwner, maximumOwners) enumerates nonzero index owners in bounded ordered snapshots from the directory already rebuilt by the storage open scan. It returns each owner's lowest allocated index page without loading pages through the buffer pool. A bounded maximum heap selects the requested owners in one directory walk, followed by one result sort. Open-time model orphan discovery uses this directory before admitting sessions. Each snapshot is independent of later directory changes; releases become visible only at commit, as for GetOwnerIndexPageCount.
