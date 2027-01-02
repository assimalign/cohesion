# Assimalign.Cohesion.Database.Storage — Overview

The physical storage kernel of the Cohesion Data Platform: fixed-size pages, a buffer
pool with pin-counted caching, slotted-page record layout, a free-space map, and the
journal (write-ahead log) that provides durability. Every database model (SQL,
Documents, Graph, Blob, KeyValuePair) composes this project for its on-disk
representation. Each engine keeps its layout in `src/Internal/Storage/`.

## Scope

- **Temporary storage** for queries and for the undo of large transactions: statement and engine
  quotas, free-space admission, private checked run pages, stable external sorting with a streaming
  final merge, and hash partitions. Temporary I/O failures refuse the statement without taking
  durable databases offline.

- **Pages** — 8 KiB `Page` unit with a 96-byte header (id, LSN, CRC-32C checksum, type,
  flags, slot bookkeeping), `SlottedPage` variable-length record layout and its internal `PageSlot`
  directory entries.
- **Buffer pool** — an internal pin/unpin cache over a `StorageStream`;
  checksum stamped on write-back, verified on load. 4,096 pages (32 MiB) by default,
  resizable through `Storage.BufferPoolCapacity`; engines expose it as an option (#1254).
  Clock replacement and frame-local cached pins avoid the global mapping monitor on
  Release hits. Coalesced cold reads, dirty eviction, growth and raw stored-page reads
  run outside that monitor; frame ownership, checksum validation and WAL-before-data
  ordering remain enforced (#1541). The pin API remains synchronous.
  Shrinking releases surplus recycled buffers as well as evicting residents, including
  after a partially failed shrink; retained memory follows the resulting capacity.
- **Page management** — the sealed `StoragePageManager` (allocation/free/retrieval/flush);
  the sealed `StorageFreeSpaceMap` allocation tracking, rebuilt from page headers on open,
  and internal per-owner free-byte hints for refilling older partially empty record pages.
  Owner-tagged data/index pages can be reclaimed in bounded transactional batches; reuse
  begins only after commit, and recovery rebuilds the owner directories alongside the FSM.
- **Records** — `Storage` abstract base with insert/read/update/delete over slotted
  pages, storage transactions (`StorageTransaction`), and `StorageUnitIterator` full scans.
  Every in-place write advances a frame-local sequence: unlatched record reads copy, confirm
  and retry an overlapping forward write or rollback. Allocation identities stay unpublished
  until initialization and transaction ownership are ready (D1, #1365). A structure whose readers
  take no page write lock (a B-tree) writes its pages under its `StoragePageLatch`, and a
  rollback restores them last, under that latch (#1371).
- **Journal** — `StorageJournal` write-ahead logging with begin/commit/rollback
  markers and CRC-32C-protected frames. A page is journaled as a full image once per
  checkpoint interval, on its first change since the checkpoint, and each commit journals only
  the bytes it changed (a page delta, or a committed full image past half a page); recovery is
  ordered redo from the checkpoint, each delta applied on the LSN it names (storage format 7,
  #1253). A debug consistency check (`COHESION_STORAGE_CONSISTENCY_CHECKS=1`) replays every
  record onto a shadow page and compares it with the buffer pool, and refuses any page changed
  outside a storage transaction, imaged since the checkpoint or not. Appends go
  to a user-space buffer, frames built in place, which drains to the operating system in one
  write before every commit is acknowledged (every durability mode), every reader, the
  write-ahead gate and checkpoint publication (#1252, PostgreSQL's WAL buffers).
- **Offline on a failed journal write, fsync, header write or page restore**: a durable flush of
  the journal or the data file (#1243), a write of the journal's buffer (#1252), a header slot
  write that fails once issued (#1268), or a page of a rolled-back transaction that cannot be
  restored takes the storage offline (`StorageOfflineException`,
  `CK06002`): nothing more is written to either file, closing included, until the file set
  is reopened and its recovery
  decides every unconfirmed commit (PostgreSQL's PANIC on a failed WAL fsync).
  `StorageOfflineException.Cause` (`StorageOfflineCause`: `JournalFlush`, `DataFlush`,
  `HeaderWrite`, `PageRestore`) names what failed, and the first failure is kept for the life of
  the instance.
  Storage raises `OnOffline` once with that failure so the engine can end the database's
  lock waits immediately. `CommitRecordWritten` marks a commit that may survive.
- **Checkpoint publication** captures the active writers in one journal record.
  The worker copies dirty pages and forces them while statements run, then writes
  the alternate header slot. The journal can reuse a piece only after the slot
  has published a redo point in a later piece. Recovery follows logical offsets
  from the selected record through each piece in sequence.
- **Checkpoint triggers** — `CheckpointJournalSize` asks for a checkpoint when appends since BEGIN
  reach a size (`OnCheckpointNeeded`), and `IsCheckpointDue(interval)` adds a time backstop
  that skips idle journals; engines default to 256 MiB and 5 minutes (#1254).
- **File header** — page 0: an identity block written at creation and two alternating,
  separately checksummed header slots (LSN and sequence floors, redo coordinates, and a
  copy of the identity block), so a torn header write cannot make a file set unopenable.
  After a half-page read error, open uses the other slot and warns only if it verifies
  and the journal covers it. Otherwise open rethrows the read failure.
  Page 0 is never a data page: the page manager refuses to pin or free it. Storage format 7;
  any other format is refused with `StorageFormatException` (`CK06001`), with no upgrade
  path (#1152).
- **File set** — each storage instance owns three streams: data (`.dat`), journal
  (`.log`), and backup (`.bak`), wrapped by the sealed `StorageStream` adapter. Its existing
  public constructors and file factories retain their signatures and ownership contracts.

## Dependencies

`Assimalign.Cohesion.FileSystem` and `.FileSystem.Physical` provide file handles.
Consumers include `Database.Transactions` (WAL binding), `Database.Indexing` (index pages),
and the Storage components inside each `Database.{Model}` engine assembly.

## Usage

Each engine derives an internal type from `Storage`. The SQL engine, for example,
binds `SqlStorage` to `StorageModel.Sql`. Its factories pass the data, journal
and backup streams to the base constructor and call `InitializeNew` or `OpenExisting`.

See [DESIGN.md](DESIGN.md) for the architecture and the decisions behind it.

## Large streamed records

Model packages can chain records larger than a page while retaining the shared
kernel. Deleting a record releases its page transactionally once its last live
slot disappears. `StorageJournal.ReadSequential` streams records with owned payloads;
startup storage recovery uses an internal borrowed reader without retaining WAL payloads.
`ReadAll` returns a materialized snapshot. See [DESIGN.md](DESIGN.md) for replay and reclamation.

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

## Signed page-identity validation

Negative PageId sentinels are never allocated pages. The free map returns false for their
allocation checks and refuses an attempted free without changing allocator state. This closes
the negative-free/next-negative-allocation defect found during #1365, without changing valid
page allocation, public signatures or storage format 7. DESIGN records the reproduction and
measured check cost.

## Confirmed unlatched reads (D1, #1365)

A writable page handle brackets all mutations, including changes after `MarkDirty`.
Nested handles keep the frame unstable until the last closes; a synchronous writer reads its
own changes while other threads wait. Completion ends the mutable lifetime even when a pin
outlives its transaction, and its eventual disposal cannot release a later writer. Rollback
still builds a private image before the short live-page copy. The 64-bit frame sequence and
reserved allocation identities are memory-only: storage format 7, public signatures, error
codes and the wire protocol do not change.

## Automatic record-page compaction (#1161)

An insert compacts its current write page before allocating another page when dead bytes
can satisfy the request. A growing update packs around the replaced record when that
replacement fits in the page's aggregate capacity. Repeated grow/shrink cycles retain
their page and slot references. Compaction validates the whole plan before mutation,
preserves borrowed input, and retains deleted slot identities. Existing physical writer
ownership and D1's mutable frame scope protect the rewrite; readers retry and WAL covers
both committed and aborted layouts, including torn stolen writes. Older partly empty
pages are revisited by #1288's free-byte map. Formats and public APIs are unchanged.

## Refilling older record pages (#1288)

Inserts prefer the current page, then select an older page with sufficient packed capacity
before extending the file. Deletes/purge and shrinking updates make their space discoverable;
fragmented candidates compact under D1 writer ownership. Hints use one reusable heap node per
page and include slot-directory cost. Selection rechecks the allocation generation, so a free
and same-owner reuse cannot grant a stale writer the replacement page. All hint locks close
before pinning or I/O.

The map is memory only. Open's existing header scan and rollback seed unmeasured hints, which
an owned insertion probe validates lazily; raw writable handles invalidate them, and nested
probes leave them unmeasured until an outer writer can no longer change the layout. There is
no new eager open-time scan or corruption boundary, format, diagnostic code, public API or
wire change. Deleted slot identities remain reserved; directory exhaustion can still require
another page. DESIGN records deterministic space-growth evidence and reference-engine citations.

Storage's exact allocation tests use a guarded test-host configuration with background GC
disabled to exclude the upstream runtime's allocation-context accounting artifact. The
node-update bound remains zero, a deliberate allocating mutant still fails, and runner
parallelism stays uncapped. Product GC configuration is supplied by its consumer.


## Confirmed decode failures (#1372)

Storage's D1 seqlock confirms private record copies before models decode them. Malformed
copies report the corruption code with page and slot. The internal catalog preserves the
decoding cause. The engine reports the common corruption exception. The shared version store rejects records shorter than its
16-byte stamp header and retains failed undo/prune work for retry. StorageCorruptionException
adds a record-scoped constructor and nullable SlotIndex. Formats and wire frames are unchanged.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.
`StoragePageLatch()` is public; the parameterless `Create()` factory is removed. Its creation-order rule is unchanged.

## Debugger inspection convention

Storage debugger views filter nonpublic implementation state and expose only reviewed public/protected value reads. StorageStream has an empty projection: inspection does not invoke delegated stream/handle properties. Pool/free-space counts that acquire locks, journal getters that initialize storage, disposed-page guards and pointer-backed SlottedPage reads are omitted. Public identity/value/count reads and existing volatile flags remain observable without page I/O or mutation.

Concrete eligible types carry their own concise display and private nested DebugView at the end of the type; an effective inherited display/proxy pair is reused. Projections are public read-only members of that private view and never reveal private/internal data. Empty views use the constant type name. Debugger attributes and nested infrastructure add no public API, instance fields to existing runtime types, storage/wire format change or successful-path work.
