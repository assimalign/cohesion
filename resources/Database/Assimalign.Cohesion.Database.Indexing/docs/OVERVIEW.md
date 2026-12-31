# Assimalign.Cohesion.Database.Indexing — Overview

Shared index infrastructure for every Cohesion database engine: order-preserving byte-comparable keys, index and cursor contracts, and per-database index management. B+Trees, compressed posting indexes and HNSW graphs share storage, recovery and maintenance.

## Scope

- `IndexKey` / `IndexKeyRange` — byte-comparable key encoding (implemented, tested) and range scans
- `BTreeIndex` — point/range operations bound to a transaction context (sealed)
- `BTreeChangeSet` collects inserts and deletes for one tree. `BTreeIndex.ApplyAsync` applies
  a sorted range through its last group and returns the next position. `NumberAt` maps each
  position to the input number for reading keys, references and marked versions.
  [Applying a set of changes](DESIGN.md#applying-a-set-of-changes)
- `BTreeCursor` — incremental forward/reverse scans with bounded owned key/payload batches and cancellation (sealed)
- `BTreeIndexManager` / `IndexDefinition` — create/drop/open per logical database, and the
  registrations a catalog persists (sealed; `BTreeIndexManager.Create`)
- `BTreeIndex.BulkBuild` loads a new, unpublished tree from sorted `BTreeBuildEntry` values.
  Each carries a key, reference, version, deleter and payload. The build writes eight full
  leaves per batch. Exhausting the sequence installs the tree. The caller publishes it with
  a waiting commit. [Sorted B-tree build](DESIGN.md#sorted-b-tree-build)
- `PostingIndexManager` — full-text structure registration in the shared maintenance directory
- `PostingIndex` / `PostingCursor` — whole-document updates, physical ranking counters, term ranges and snapshot reads of one term in reference order
- `PostingIndex.BulkBuild` fills a new, unpublished index from sorted document lengths and term/reference postings. Work begins on the first move of the single-use sequence. Each yielded batch has committed at most 64 inputs. Exhausting the sequence installs the complete dictionary and counters. An optional function grants the memory that checks a posting's document without a page read. The model must confirm the remaining build records with a waiting commit on the same storage before exposing the index. Early disposal leaves the owner covered by its abandonment intent. [Sorted posting build](DESIGN.md#sorted-posting-build)
- `PostingIndex.OpenScan` streams visible matches in entry-reference order. `FindTopK` returns a `PostingTopKResult` with an array of `PostingMatch` values and a `StoppedAtBound` flag. Frequency/proximity or cover-density rank determines the order, with ties broken by unsigned reference. Both searches accept visit and memory limits. Positional matching and ranking require an index populated with `PostingTerm.Encode`. [Text query evaluation](DESIGN.md#text-query-evaluation)
- `IndexKind` — BTree (default), Hash (reserved), Posting and Hnsw
- `VectorDistance.Measure` computes L2, cosine, negative inner product and L1 on `DatabaseVector` values. Four fixed binary64 lanes give scalar and hardware-accelerated scans the same reduction order.
- `HnswIndexManager` and `HnswIndex` create and search stamped page-backed graphs. A graph fixes its dimension (up to 2,000), metric, degree and construction breadth at creation. The default search breadth of 200 gave recall@10 of 0.9840 for L2 and 0.9755 for cosine on 50,000 clustered 128-dimensional vectors. Purge repairs links and recycles dead slots, side records and empty pages within the graph. DROP releases the owner's pages. An adopting model gates graph format 2 through its catalog format marker. [Layout and maintenance](DESIGN.md#hnsw-on-versioned-pages-1627)
- `HnswIndex.OpenScan` opens a bounded scan at one pinned snapshot. Opening uses upper-layer descent and one base-layer search at the requested breadth (default 200). Read batches from `HnswScan`, apply the predicate and stop when enough references pass. Asking for more can resume the base search. The latch is released between steps. Strict ordering by distance and unsigned reference can discard nearer elements discovered later. `StoppedAtBound` reports truncated exploration. [Scan contract and memory budget](DESIGN.md#filtered-iterative-scans)
- `ExactVectorSearch.FindNearestAsync` ranks visible entries supplied by a caller, breaking distance ties by unsigned entry reference. It retains up to k matches and serves as a fallback and a recall oracle for HNSW. The exact scan, `HnswIndex.Search` and `HnswScan.ReadBatchAsync` all return matches in `ReadOnlyMemory<VectorMatch>`.

## Dependencies

- `Assimalign.Cohesion.Database.Types` (byte-comparable keys and dense vectors)
- `Assimalign.Cohesion.Database.Types.Text` (query trees, positional matching and document-local scoring)
- `Assimalign.Cohesion.Database.Storage` (pages the structures are built on)
- `Assimalign.Cohesion.Database.Transactions` (mutations ride the owning transaction)

This package is a **child root** of the Database area: the area root
(`Assimalign.Cohesion.Database`) rolls it up — never the reverse — so the index
infrastructure stays independently consumable. Index errors raise the package's
own `IndexException` root (inherits `Exception`, not `DatabaseException`); model
engines translate at their boundary.

The package owns B-tree page format 4 (`BTreeIndexManager.FormatVersion`). Entries sort by
key, entry reference, writer and step. The encoded key length determines the payload limit
through `BTreeIndex.MaxPayloadLength`. Attaching any other format fails with
`IndexFormatException` (`CK06101`). Each model surfaces that refusal on open. See
[DESIGN.md](DESIGN.md), "Page format 4 and the format gate". A damaged page fails the
operation with `IndexCorruptionException` (`CK06102`).

## B-tree scans

`BTreeIndex.OpenCursor` reads through a pinned snapshot. With `versions: true`, it also returns
the writer and step. `BTreeIndex.OpenVersionCursor` reads every stored version in key, reference,
writer and step order, including ended versions, running transactions' changes and entries
awaiting undo. It exposes both `CurrentVersion` and `CurrentDeleter`. Cleanup can remove versions
that no snapshot can see.

Index builders and commit checks may use this scan while holding the lock that excludes other
writers throughout enumeration. For a full table build this can be the exclusive table lock.
The cursor takes the tree read latch only while copying a batch.

## Consumers

SQL secondary indexes, document indexes, graph adjacency lookups, and the KeyValuePair primary structure are all built on these contracts.

**The SQL engine is the first live consumer** (`Assimalign.Cohesion.Database.Sql`, #912):
`CREATE [UNIQUE] INDEX` / `DROP INDEX` compose `BTreeIndexManager` over each
database's data file set, INSERT/UPDATE/DELETE maintain entries with the same
MVCC stamps as the row versions they reference, the planner drives seek cursors
with statement snapshots, and the internal SQL catalog persists the manager's registrations
(plus the schema-level index descriptions) for re-attachment on open. The
maintenance surfaces this consumer added — the stamp-preserving build path, the
physical undo pair, the aborted-writer purge walk, and the snapshot cursor
overload — are documented in [DESIGN.md](DESIGN.md).

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

## Dead-version maintenance (#1195, #1239)

`BTreeIndexManager.PruneAsync(bound, token)` removes safe committed tombstones in batches of
at most 64 leaves. It resumes after cancellation or after exhausting its budget.
The owning coordinator runs this sweep under the apply gate. A `BTreePruneQueue` shared by
the database's indexes also directs the index worker to leaves with many dead entries, and to
full-text and vector indexes in which a tenth of the entries is dead.
Both paths unlink empty leaves and free empty ancestors. The root and last leaf stay.
`BTreeIndexManagerOptions.PruneBound` lets a unique insert prune its key's history and a full
leaf make room for an insert. Read cursors stay read-only. Physical page rollback follows
the approved #1393 design. [DESIGN.md](DESIGN.md) records the alternatives and measurements.

## Bounded range counts (#1522)

BTreeIndex.CountRange(TransactionSnapshot, IndexKeyRange, int entryLimit = 512,
int pageLimit = 32, CancellationToken = default) returns BTreeRangeCount: Count,
IsComplete, EntriesExamined and PagesVisited. The caller keeps its statement snapshot pinned.
A shared tree hold protects descent and leaf walking; no key or page escapes. Physical entry work
includes invisible versions and the stopping key; page visits include descent and empty leaves.
Both limits must be positive. Cancellation preserves its token and releases all ownership.
An incomplete result is a visible-entry lower bound, never an exact statistic or extrapolation.
It writes no pages, adds no format/version state, and uses no process-global counter or atomic.
D3's transient probes use this surface; estimates and SQL-specific cost heuristics belong to SQL.

## Lookup of one key and estimate of a range (#1535)

BTreeIndex.TryFindVisible(TransactionSnapshot, key, out entryReference) finds the entry of one key
that a snapshot sees in one descent, without a cursor. An overload also tells whether the snapshot
sees another entry of the key. That is possible in a unique index too: for a snapshot older than
the index, and for a transaction that inserted a key it still sees as another row.
BTreeIndex.EstimateRange(IndexKeyRange) estimates the entries of a range from at most ten pages on
each level of the tree, for ranges that CountRange cannot count within its page limit. The caller
keeps its snapshot pinned for a lookup. BTreeIndex.TrySampleKey(double place, out IndexKey key)
copies the key of one entry near a place between the first entry (0) and the last one (1). With
EstimateRange over the first part of a few such keys a planner learns how many entries share one
value of the leading columns.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.

## Debugger inspection convention

Index debugger views filter nonpublic traversal and page state. BTreeIndex exposes its existing Name, Kind and IsUnique values; IndexKey exposes Length. Cursor positioning guards, entry/key construction and pointer-backed node/search-key state are omitted. The ref-struct views retain no stack-only instance or span; internal-only views can be empty.

Concrete eligible types carry their own concise display and private nested DebugView at the end of the type; an effective inherited display/proxy pair is reused. Projections are public read-only members of that private view and never reveal private/internal data. Empty views use the constant type name. Debugger attributes and nested infrastructure add no public API, instance fields to existing runtime types, storage/wire format change or successful-path work.
