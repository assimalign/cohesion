# Assimalign.Cohesion.Database.Indexing — Design

## Intent

Every model needs ordered lookups: SQL secondary indexes, document indexes, graph adjacency, the KV primary structure. Building four bespoke trees would quadruple the hardest code in the platform, so index structures live in the kernel and models bring only their key extraction. The SQL engine is the first real consumer (#912): CREATE/DROP INDEX, write-path maintenance, and planner seeks all compose this package's manager, trees, and cursors.

## Dense vector distances and exact nearest neighbors (#1627)

Indexing owns the metrics and the exact scan so index maintenance and model scans can
use the same ranking function. Types supplies the immutable float32 coordinates and
their component encoding. The exact scan serves as the fallback and the recall oracle
for the page-backed approximate index in #1627.

Let `a` and `b` have the same dimension. Widen each coordinate to binary64 before
subtracting or multiplying. Every intermediate and the returned distance is binary64.
The numeric metric identifiers are reserved for persisted index definitions.

| ID | Metric | Distance |
|---|---|---|
| 1 | L2 | Square root of the sum of squared coordinate differences |
| 2 | Cosine | One minus the dot product divided by the square root of the product of the two sums of squares. Clamp similarity to [−1, 1] before subtraction. Either zero norm gives positive infinity. |
| 3 | Inner product | Negated sum of coordinate products, so a larger dot product is nearer |
| 4 | L1 | Sum of absolute coordinate differences |

Each sum starts with four positive zeros. Coordinate `i` contributes to lane `i % 4`
in increasing coordinate order. Reduce the lanes as `((lane0 + lane1) + lane2) + lane3`.
The cosine dot product and both squared norms follow this rule independently in the
same pass. Hardware acceleration widens four floats to two pairs of doubles and uses
separate multiply and add operations. The scalar path and scalar tail keep exactly
the same lane assignments. A distance visits each coordinate once and allocates zero
managed bytes. The finite binary32 range and the 16,000-coordinate limit keep even
the product of two squared norms within binary64 range. Dimension mismatch raises
`IndexException` (CK02005). The public distance is also the value used for ranking,
including the L2 square root, so rounding ties always use the entry reference.

The definitions follow pgvector's four operators and clamp. Its float accumulators can
overflow on finite coordinates, and its cosine formula returns NaN for a zero norm.
Binary64 and fixed additions preserve a portable ranking. Positive infinity explicitly
places undefined cosine distances last and orders those entries by reference.
[pgvector distance functions](https://github.com/pgvector/pgvector/blob/778dacf20c07caf904557a88705142631818d8cb/src/vector.c)

`ExactVectorSearch.FindNearestAsync` takes an asynchronous stream of (unsigned 64-bit
entry reference, vector) pairs. A synchronous enumeration uses the framework's
`ToAsyncEnumerable()` adapter. The caller supplies the entries visible to its snapshot
and owns the enumerator's storage and any page I/O. The scan consumes each entry once,
measures its actual distance once and retains the best k in a max-heap. It sorts that
heap in place for ascending distance and ascending unsigned reference. An empty stream
returns empty. Zero k skips enumeration, and k above the count returns every entry.
Negative k and unknown metric identifiers raise `ArgumentOutOfRangeException`.
Cancellation passes to the enumerator and is checked before enumeration, between
candidates and at completion. Failure or cancellation disposes the enumerator.

For n candidates the scan uses O(n log(k + 1)) comparisons plus O(min(k, n) log(min(k, n) + 1))
to sort. The heap grows on demand to at most k slots, each containing a 16-byte
`VectorMatch` with the entry reference and distance. A caller can reserve `32L * k` bytes of array payload
for both arrays during a resize, plus fixed overhead for two array headers, the heap
and the async operation. The returned read-only memory shares the final array, whose
payload is at most `16L * k` bytes. Candidate vectors never enter the production heap.
The consumer that supplies the stream budgets its own buffers separately.

## Structure directory (#1808)

The internal IndexStructure NVI base is the maintenance boundary. Its leaves own format
validation, writer purge, bounded pruning and retirement; public structures remain sealed.
IndexStructureDirectory contains identities and base instances, with no B-tree casts or
kind-specific maintenance loops. BTreeIndexManager supplies the B-tree adapter and preserves
its public lookup/registration surface. PostingIndexManager registers PostingStructure in the
same directory as HnswIndexManager and HnswStructure. Format validation visits every adapter before
attaching any tree. A sweep grants 64 leaf pages across the directory in round-robin order.
A separate queue directs the index worker to B+Tree leaves with many dead entries and to
posting and HNSW structures in which a tenth of the entries is dead. Retirement
removes an adapter with constant directory work and leaves detached handles valid under the
model's reader horizon.

## Retired trees (#1808)

A model owns durable catalog publication and proves its reclamation horizon; Indexing owns
physical structure maintenance. Each model assigns each physical tree a distinct page owner.
DROP first unpublishes the definition durably, retaining the old physical tree for pinned
snapshots and detached statement handles. SQL uses its existing kind-14 owner intents and
transaction/statement-epoch fences; Graph and Documents use signed-root registration receipts.
A receipt is committed before freeing the root and is excluded from attachment and pruning.
Recovered liveness is checked before any write; a live definition cannot be overridden by a
receipt. FreeOwnerPages commits bounded batches, and owner-directory emptiness, rather than a
short batch, proves completion. The journal records the page frees before the removal
of the receipt or intent. A crash can leave the intent with no pages, in which case the
next pass removes it. A restart can repeat any stage without attaching a partly freed tree
or freeing a live owner.
SQL keeps its existing 32-page reclamation grant; Graph and Documents share a 64-page grant.
Every pass yields to a due checkpoint, a pending model checkpoint signal and admission pause.
Maintenance already holds its coordinator apply gate; it must not enter that gate recursively.

## Bounded builds (#1808)

The Build shared-source module supplies IndexBuildLoop, IndexEntryRun and PostingBuildInput without
a new public implementation bridge or shipped friend grant. Documents and Graph use the loop for
their vector indexes. The B-trees of SQL and Documents use IndexEntryRun, and those of Graph the
[sorted B-tree build](#sorted-b-tree-build). The full-text indexes of SQL and Documents stage their
[sorted posting build](#sorted-posting-build) in a PostingBuildInput. The loop
retains at most 64 source entries per chunk. The model commits each physical bracket, and the loop
invokes one publication callback after the last chunk. Source enumeration, memory charging and
cancellation occur outside the apply gate; writer reservations and the logical creator remain held
across chunks. The shared IndexBuildBudget meters model-owned reservations without depending on an
engine. Model roots provide event callbacks; Catalog/Storage do not reference engine diagnostics.
SQL charges the arrays of a run against its statement memory budget. Graph session builds retain
their existing budgeted extraction/work preflight before root allocation. Documents charges name
references and bounded metadata, adjacent-key validation, per-document extraction and the arrays of
a run against StatementMemoryBudget (256 MiB for a raw catalog unless the engine supplies its
configured value). Existing budget refusals apply; no diagnostic identity is added. KeyValuePair
only bootstraps an empty primary tree, so it has no row backfill loop.

`IndexEntryRun` collects entries in any order. It copies each key and payload into one byte array.
A 32-byte record holds the reference, writer, offset and lengths, and room for eight bytes of the
key as an unsigned big-endian number. A complemented offset marks an extra step and deleter
immediately before the key. The two arrays grow to half of the model's memory budget, in the
proportion of the entries so far. A full run refuses the next entry. An empty run takes every
entry that the budget allows. Ordinary inserts accept several runs one after the other. Within a
run consecutive entries meet in one leaf. `BulkBuild` needs the whole input in order.

The sort of a run looks at eight bytes of each key in a pass. It skips the bytes that all keys
share, puts the next eight into the records and sorts the records by these numbers, so a
comparison reads no key. Records that are still equal and whose keys go on get a pass of their
own, which starts behind these bytes. A key that ends within them comes before the longer ones.
Equal keys are ordered by reference, writer and step. A key has at most 1,024 bytes, so at most
128 passes nest.

`PostingBuildInput` brings the input of a posting build into that order. It holds documents and
postings in memory while the model's budget admits them. The first refusal hands all of them to one
`StorageTempSorter`, whose keys sort as the two streams require: documents first, then postings by
term and reference. The model's subclass supplies the budget, the temporary space and the error.

SQL reserves the owner with its abandonment intent before allocating the root. Its catalog
publication confirms the preceding root and chunk records. Documents and Graph wait for the root and
its registration together. The commit of the transaction confirms the chunks of a Documents build.
For all three models the [sorted posting build](#sorted-posting-build) uses the publication commit
to confirm the tail. Crash images on either side of publication converge to the corresponding owners
and registrations. Root pages stay fixed through splits. The storage size trigger can overshoot by
the admitted chunk. Online builds and leaf merges are outside this work.

## Sorted B-tree build

`BTreeIndex.BulkBuild` loads a new, empty tree in ascending order of key, entry reference,
writer and step. A `BTreeBuildEntry` supplies these fields, a deleter and a payload. A zero
deleter denotes a live version. A snapshot can still see an ended version until the safe
prune bound passes its deleter. The manager visits registered trees even if no later delete
queues the leaf. A sorted build writes every page once.

`BTreeBulkWriter` fills one leaf in memory. A leaf that has reached 90% of its usable bytes, slots
included, waits with its lower separator for its page. It keeps one unfinished node per level above.
Each advance of the enumerator fills eight leaves and then writes them in one storage transaction,
so the latch and the caller's admission are held for about 64 KiB of pages. The last advance, which
returns false, writes the rest and copies the root's contents into the fixed root page. Until then
the tree reads as empty and no page of the build can be reached from it. The nodes at the right edge
can be underfilled. The dictionary of a [sorted posting build](#sorted-posting-build) uses the same
writer.

The caller sorts the entries, detects duplicates, keeps other writers away and commits the
creation of the index first. The writer copies both key and payload before advancing the
source, so it can reuse their memory. The size checks match `InsertVersionAsync`. An entry
that does not follow its predecessor raises CK06108. A tree that holds entries raises CK06109
at the first advance and again before installation.

The overload that takes an entry bound lets the caller admit and commit the storage transactions.
It yields the count and a write operation for every batch, including the one that installs the root.
This separates reading a sorted merge from holding the apply gate. The caller writes each batch
once and commits before advancing. A short batch can leave its entire input in the unfinished
leaf until further entries arrive.

The eight-leaf batches and installation commit without waiting for the disk, as the posting
build does.
`Storage.ConfirmPendingCommits` waits after a batch only while 16 MiB of the journal is not on the
disk. The commit that publishes the index waits and covers the rest. After a crash before that
commit, or a build that failed or stopped early, the pages belong to an object that no definition
names, and its retirement releases them. BTreeBulkBuildCrashTests cuts the power at every write and
finds either an empty tree or the whole one.

## Full-text posting storage (#1626)

PostingIndex stores the complete set of terms extracted from a document. Its
dictionary reuses the format-4 B+Tree with one physical entry per term. The entry
reference, writer and deleter of each dictionary mapping are zero. Its payload
holds an inline list or the address of a tree of compressed posting pages. A
frequent term pays for its key once. PostgreSQL GIN uses this dictionary/list/tree
shape and variable-byte reference differences. Our postings also need logical
versions, per-document payloads, physical undo and storage-owner reclamation.
[PostgreSQL GIN design](https://github.com/postgres/postgres/blob/master/src/backend/access/gin/README)

### Format 3

Offsets below start at the page body after Storage’s 96-byte header. Fixed-width
integers use little-endian order. Pages have type Index and carry the model’s
exclusively reserved physical owner. The fixed registration root is a metadata
page. Promotion also fixes the term’s external root id. Growth rewrites that root
as a branch, and contraction copies its surviving child over it.

| Body bytes | Metadata page |
| --- | --- |
| 0–3, 4, 5–7 | ASCII `POST`, version 3, reserved zero |
| 8–15 | Signed 64-bit dictionary root page id |
| 16–23, 24–31 | Signed 64-bit physical document-version count and sum of document lengths |
| 32–end | Reserved |

| Payload bytes | Dictionary value |
| --- | --- |
| 0–3, 4 | ASCII `PLST`, version 3 |
| 5, 6, 7 | Kind (0 inline, 1 tree), undo-floor-present flag (0 or 1), reserved zero |
| 8–15 | Signed 64-bit physical posting count |
| 16–end, inline | Ordered posting stream, zero bytes for its growth, then the optional undo floor. Entire payload fits in 1,024 bytes. |
| 16–23, 24–31, tree | Signed 64-bit posting root and term-local free-list head. Zero means an empty free list. The optional undo floor occupies bytes 32–47. |
| Last 16, optional | Undo floor: unsigned 64-bit version ordinal, then the unsigned 64-bit stamp of the newest writer whose undo raised it |

| Body bytes | Posting page |
| --- | --- |
| 0–3, 4, 5 | ASCII `PGST`, version 3, kind (0 leaf, 1 branch, 2 free) |
| 6–7, 8–9, 10–15 | Unsigned 16-bit entry count and used byte length including header, then reserved zero |
| 16–23, 24–31 | Inclusive maximum unsigned reference and version ordinal. A free page uses bytes 16–23 for its next page id. |
| 32–used, leaf | Ordered posting stream |
| 32–used, branch | 24 bytes per child. Unsigned maximum reference, unsigned maximum ordinal and signed child page id, eight bytes each. |

A stream starts at reference zero. Each record stores the unsigned reference
delta, then `(payloadLength << 3) | flags`. Both are unsigned base-128 integers
with the least significant seven bits first and bit 7 indicating continuation.
Bit 2 adds a version ordinal, bit 0 a writer, and bit 1 a deleter followed by its
deletion ordinal, in that field order. Each optional field uses the same integer
encoding. The final bytes are the exact opaque payload. A frozen first version
therefore needs only the reference delta, length descriptor and payload.

The model supplies sorted, distinct, nonempty byte keys of at most 1,024 bytes.
Indexing refuses a longer key before the first write. For a lexeme of 1,025
through 2,047 bytes, the adopting model decides whether to refuse the row or
omit the lexeme, which then never matches. Keeping complete keys preserves
unsigned byte order and exact prefix-range enumeration.

MaxTerms is 355,626, the largest distinct lexeme count a TextVector can hold.
A stripped vector spends its 1,048,575-byte area entirely on lexeme text.
There are 127 non-NUL one-byte spellings and 18,049 two-byte spellings
(127 × 127 ASCII pairs and 1,920 two-byte Unicode scalars). They occupy
36,225 bytes. The remaining 1,012,350 bytes hold 337,450 distinct three-byte
spellings, which can all be ASCII triples. Positions can only reduce the
available space. The vector’s directory is outside this budget. The Release
boundary test inserts 32,768 three-byte terms in one document and checks
snapshot visibility and counters. The full case took 0.164 seconds on the
four-vCPU guest used for the size measurement below.

The 520-byte payload holds 256 two-byte positions
(14 position bits and two weight bits) and eight further bytes. A model can keep
frequency, normalization inputs or flags there. The empty dictionary key holds
one version per document, including documents with zero terms. Its four-byte
signed payload is the nonnegative document length. GetDocumentLength selects the
version at the supplied snapshot. The storage API returns each term's payload to
its caller byte for byte.

### Mutation, visibility and logical undo

InsertAsync and DeleteAsync accept a paired logical context or an explicit
physical bracket and pinned statement snapshot. The caller passes all old terms
to delete, and new terms to insert. An update can call both in one bracket.
One write-latch hold covers the hidden document entry and its counter changes.
Each subsequent term gets its own hold covering its physical dictionary payload
and every page touched in its posting tree. The caller owns bracket resolution
and must roll back the entire bracket on any failure. Large documents release
the read/write latch between terms.

The metadata root identifies the one latch shared by dictionary nodes, posting
pages and counters, including across handle reattachment. A model acquires
logical writer or unique-key locks before entering the structure. Indexing takes
the structure latch before page pins and fail-fast physical page locks. All
document writers claim the metadata page at the start. No operation awaits a
logical lock, durable flush or a second index latch while holding this latch.
Storage restores unlatched pages first, then takes the transaction’s enlisted
latches in creation order and restores all their page pre-images. The initial metadata allocation establishes its latch identity. Creation enlists
the root before publishing it. All later writes and allocations enlist this latch. Reader and rollback consequently
agree on the lifetime of a pointer in an uncommitted dictionary payload. Stamps
alone cannot protect a pointer while its target is restored. The latch alone
cannot tell which logical transactions a snapshot observed.

Each posting carries a writer and an optional deleter. A pinned snapshot sees
its own or a visible writer and requires an absent or invisible deleter. A new
version requires the preceding version’s deletion to be visible to the writer.
A concurrent insertion, an uncommitted deletion by another writer, or a stale
attempt to delete a newer version fails. A reader therefore sees at most one
payload per reference. The first cursor batch copies one result. Continuing batches own up to 64
results and examine up to 256 candidates beyond the seek position. Finding the
seek position can first decode the preceding delta stream of the same bounded leaf. Across a
latch release the cursor retains only copied result bytes, term and logical
(reference, ordinal) continuation. CurrentPayload is valid through the next
move. The caller holds its snapshot pin until enumeration finishes.

GetDocumentLength decodes the four-byte length of the visible marker directly
from its inline stream or pinned leaf. It releases the read latch between
bounded passes over invisible versions. Each pass copies the empty key’s
dictionary value so the dictionary leaf pin can close before the posting-tree
seek. On the Release x86-64 allocation test, 1,000 warmed lookups in a single
external marker leaf allocated 200 bytes per call for both a hit and a miss,
including the dictionary value and Storage page handles. The same lookups
through the cursor’s one-result array and 520-byte payload slab allocated
824 bytes per call. The pin allows at most 224 bytes per direct call and
requires a saving of at least 600 bytes per call against that control.

PostingUndo owns the changed terms, reference, per-term version ordinal, original
writer and deletion identity. Inside the statement apply callback, the model calls
`receipt.Record(coordinator.VersionStore)`. A single binding per index handle
identifies the physical structure by latch equality. Recording copies the document
length and entry count (two little-endian 32-bit integers), then each term's
16-bit encoded length, three 64-bit ordinals or stamps (order, writer, delete
order) and encoded bytes into the ledger key. The private document marker is
included. The envelope supplies the reference, writer sequence and operation.
The binding reconstructs the receipt only during savepoint or transaction undo.
A model
with its own ledger retains successful statement receipts and calls UndoAsync in
reverse order in a fresh physical bracket. Erase matches version and writer. Clear also matches the deleter
and deletion ordinal. A successful undo advances that term’s durable ordinal
floor, including in an empty dictionary value. Erasing or clearing, redoing with
the same writer, and replaying the first receipt cannot undo the later operation.
Ordinals allocate no bytes on an ordinary first version. Physical rollback of an
undo restores the floor with the posting. The term keeps the newest writer
whose undo raised the floor beside it. Only that writer or an older one can
hold a receipt that the floor guards against, so a prune whose bound lies above
the writer drops the floor. A receipt binds to the physical structure latch.
Recovery after loss of the in-memory ledger scrubs aborted writer stamps
through the directory in the caller’s recovery bracket.

### Bounds, maintenance and durability

A list stays inline up to 1,024 bytes, the longest value that the dictionary
takes, and then moves to posting pages. Most words of a text occur in a few
documents up to about a hundred, and a page of its own for such a list stays
almost empty. For 50,000 texts of 50 words from a vocabulary of 100,000 words
the index takes 38 MB. With a limit of 192 bytes it takes 111 MB.

An inline list that grows keeps an eighth of its length free behind the stream.
The next postings change the count and their own bytes in place, and the journal
does not carry the whole entry for each of them. A posting behind the last one is
appended without materializing the list. An entry of which more than half would
be free takes its exact length. A sorted build leaves no room.

Navigation in a tree binary-searches child maxima on (reference, ordinal), then
decodes one bounded leaf. A predecessor check may require a second descent. One
mutation takes O(dictionary height + posting height) page visits per term,
including cascading splits. No call materializes a term’s whole external list.
Leaf splits balance encoded bytes. Branch splits divide child entries. Empty
children are unlinked and chained for term-local reuse. A one-child root can
collapse in place. Nonempty nodes retain their split headroom. EnumerateTerms
reads the dictionary value of each term and skips a term whose physical count is
zero. With includeEmpty it returns the term, and a reader with a work limit
counts it.

A prune returns the pages of a term without postings to the storage, removes its
dictionary entry, and unlinks a dictionary leaf that this empties. The
dictionary therefore holds the words of the current documents and of the
versions a snapshot can still read, and not every word ever indexed. The hidden
key of the document markers follows the same rule. Four things make the removal
safe:

- The physical count includes dead versions and the postings of open writers. It
  is zero only when no snapshot and no writer can find a posting.
- An undo that emptied the term leaves the floor behind. The entry stays until
  the prune bound has passed the floor's writer. Without that wait, a writer that
  rolled back to a savepoint and indexed the word again would start at ordinal
  zero, and the receipt of its first statement could undo the second one.
- One bracket frees the root page and removes the entry, under one write hold of
  the structure latch. A crash leaves both or neither.
- A purge of aborted writers knows no safe bound. It leaves the emptied term to
  the next prune.

A large term keeps the pages of its emptied leaves in its free list until its
last posting is gone. A visit then returns at most 16 of them. Between two
visits the term is still in the dictionary, and a new posting can enter it.

IndexException reports a duplicate physical owner, conflicting document version,
oversize term or payload, invalid term order, excess terms or an undo receipt
bound to another structure. Framework argument guards cover null input, zero
writer or owner, and negative document length. StorageTransactionException
reports a held physical page lock. Cancellation uses OperationCanceledException.
IndexFormatException (CK06101) identifies a refused registration and
IndexCorruptionException (CK06102) identifies damaged data reached after attach.

The open gate checks the metadata version and dictionary root before attaching
any posting registration. A catalog with registrations of both kinds calls each
manager’s static EnsureFormat before attaching either set. Subsequent posting
page reads validate the owner,
magic and version. The same directory dispatches aborted-writer removal and
the shared 64-page prune grant. Each posting grant handles one inline list or
one external leaf plus its search path, dictionary value and affected counters.
The grant that reaches the end of a term also drops its undo floor or returns its
pages, as described above.
Pruning takes the write latch for every visit, including unchanged leaves.
Readers can enter between visits. Each hold covers at most one source leaf’s
decode and the updates it needs. An unchanged page generates no storage bracket
or journal record. The adapter
publishes the next term and logical position after a changed page’s bracket commits. A committed tombstone strictly below the coordinator’s safe
prune horizon is removed. A live writer strictly below that bound becomes zero,
with no stamp bytes. As with B-tree dead-version removal, the caller of
PruneAsync supplies a horizon that protects pinned snapshots and guarantees
that writers below the bound have no outstanding undo receipts. Every entitled
snapshot already sees the frozen writer. If the caller passes an unsafe bound,
a frozen posting’s zero writer no longer matches its insert receipt, so the
erase becomes a no-op and the posting stays.
Purge erases aborted inserts and clears aborted deletions.

GetCounters reads the term’s physical posting count and both metadata counters
under one read hold. Counts include open statement writes and retained dead
versions. Pruning a document marker decrements the count and length sum once.
Pruning a term posting decrements its own dictionary count. A running pass can
therefore have reached one kind of record before the other. The counters always
describe the respective stored records.

Storage journals a full page image on the first change in a checkpoint interval
and writes committed deltas. A crash before the bracket commit marker exposes
the preceding state. Open-time writer scrub distinguishes physical statement
commit from logical commit. The model owns durable definition publication,
retirement receipts and snapshot pins. A detached cursor keeps its handle until
that horizon. Reclamation commits bounded FreeOwnerPages calls until the owner
directory is empty, covering dictionary pages, posting trees, free pages and
metadata. For document-ordered input, the model can still use `IndexBuildLoop`
to commit ordinary inserts in chunks of at most 64 documents. For term-ordered
input it can use the sorted posting build described below.

The B-tree dictionary [prepares its split pages](#splits) before changing a
live node, so a refused split leaves term lookups intact. A posting split
claims the existing ancestor path before narrowing a leaf. A held parent page therefore fails fast while
its committed references remain findable. A later I/O or allocation failure
during non-root split publication can still leave an old bound in place until
rollback. A seek past the narrowed leaf’s maximum can end a scan early on the
rightmost path. If the path has a right neighbor, the old bound can repeatedly
route the same position to that leaf. Each cursor pass releases the read latch
and checks cancellation on re-entry. GetDocumentLength has no cancellation
token and can retry for as long as the failed bracket’s owner delays rollback.
StoragePageLatch uses a nonrecursive ReaderWriterLockSlim, which gives a queued
writer precedence over new readers. Rollback can therefore restore the path between passes.
In this window a physical `PostingCursor` can miss postings visible at its
snapshot. Every posting it returns still passes that snapshot’s writer and
deleter checks. Text query reads observe the failed writer's rollback guard.
The shared rollback latch protects the restore itself. The crash tests exercise
insert, delete, promotion, split, prune, the removal of emptied terms and owner
reclamation at each write with 0, 1 and 16 durable torn sectors. They reopen
both streams and compare visible payloads and physical counts.

### Sorted posting build

`PostingIndex.BulkBuild` takes two caller-ordered streams. The first supplies
each document reference once, in ascending unsigned order, with its nonnegative
length. It includes documents whose analyzer produced no terms. The second
supplies (term bytes, reference, payload) in strict unsigned lexicographic
order by term and then unsigned order by reference. The caller supplies at most
`PostingIndex.MaxTerms` distinct terms per document. Indexing
checks order across batch boundaries, key and payload sizes, and membership in
the document stream. Invalid input raises CK06108. A populated dictionary, a
reattached handle or a second build attempt raises CK06109.

A model packs a page and a slot into a reference, so the references of one page are
neighbors and there is a gap to the next page. `PostingReferenceSet` keeps them in
memory: a group of 16 bytes, a number and 64 bits, for each 64 neighboring
references with a document in ascending order. A binary search finds the group of a
posting. A page of documents takes about 16 bytes, and 200,000 small documents take
160 KB. The set asks the caller's `reserveMemory` for 256 groups at a time. After a
refusal it covers the references up to there. For the references after them, and
without the function, the build seeks every posting's document in the staged marker
tree, which decodes half a leaf on average. References without any gap need no
memory: the first, the last and their count prove membership.

Calling `BulkBuild` validates the arguments. Its first `MoveNext` checks the
target and reserves the handle for this build. A sequence left unenumerated
leaves the handle available. Each successful move consumes at most 64 input records and commits one
storage bracket. The caller can checkpoint or cancel between moves. The writer
copies borrowed input before advancing the source. One unfinished posting slab
and the rightmost directory nodes at each level can stay in memory across a
checkpoint. A retry starts with a new owner and the beginning of both streams.
The writer encodes document lengths under the empty key first, then writes
each term's dictionary entry once. The snapshot owner stamps all records.
Their initial version ordinal, deletion stamp and undo floor are zero.

Completed slabs are written left to right with at most 7,257 bytes of
reference-delta records (90% of the 8,064 available bytes). Each posting branch
holds up to 302 inclusive-maximum child edges. A term whose entire PLST state
fits in 1,024 bytes stays inline. The format-4 B+tree dictionary also targets 90%
of usable node bytes including slots, links adjacent leaves in both directions,
and uses the shortest distinguishing key prefix for each separator. End nodes
at each level can be underfilled. Every finished page uses the existing codecs,
owner and structure latch. Subsequent inserts can use the reserved space or
split, and delete, undo and purge use their usual page paths.

The model records the abandonment intent before or in the same bracket as the
root and keeps exclusive DDL ownership until publication. All input brackets
write detached pages under that owner. The final move, which returns false,
installs the dictionary at its original root and writes both document counters
in one bracket. Batches and installation commit without waiting for the disk.
After releasing the index latch and ending each bracket, the builder calls
`Storage.ConfirmPendingCommits` with a 16 MiB limit. The limit covers all
unsynced bytes on that journal, including earlier builds and other writers.
The caller publishes the registration and clears the abandonment intent in a
waiting commit on the same storage, making the remaining records durable
before readers can use the index.
A crash before catalog publication leaves the intent, even if all pages were
installed. Recovery reclaims the entire owner in bounded grants, including
pages that no root reaches. A crash after publication reopens the complete tree.
Stopping early or receiving an input error follows the same abandonment path.

### Owner-page measurement, 2026-12-26

PostingSizeTests generated 100,000 documents with four weighted positions each
from a 128-term Zipf(1) distribution, seed 1626. Deduplication within each
document gave 369,591 postings. Both structures received identical seven-byte
terms, references and weighted-position bytes through their ordinary insert
paths. The measurement followed a full freeze pass and counted every 8,192-byte
owner page on a four-vCPU Linux x86-64 KVM guest (Intel Xeon, .NET 11 Release).

| Structure | Owner pages | Bytes per posting |
| --- | ---: | ---: |
| Posting dictionary, metadata, document markers and posting trees | 687 | 15.227 |
| One B-tree entry per (term, reference) | 3,545 | 78.575 |

The B-tree occupied 5.160 times as many bytes. Weighted-position payloads,
document-length records and space left by splits limit the saving. Freezing
shortens records on their existing pages. It does not repack a term into a new
tree. Reading ten results allocated 38,256 bytes for the 55,703-posting list
and 38,160 bytes for the 584-posting list. The allocation test allows 40 KiB
and a difference of at most 1 KiB. With 320 references, a middle insert,
delete and seek opened 10, 9 and 2 posting pages including document markers.
With 4,800 references the same operations opened 16, 14 and 3 pages.

### Text query evaluation

`PostingIndex.OpenScan` and `FindTopK` take an explicit pinned snapshot and
a `TextQuery`. Opening a positional or ranked scan asserts that the caller
populated the index with the text writer helper. **The format carries no payload
encoding marker.** A model that needs to persist the encoding identity records
it in its own catalog. Byte patterns can be valid
under several caller conventions. The store continues to round-trip opaque bytes.
Unweighted Boolean membership, including prefix expansion, only reads term
keys and posting visibility, so it also works with opaque payloads.

`PostingTerm.Encode` writes the complete lexeme spelling as raw UTF-8 in
unsigned byte order. `EncodeKey` supplies the same encoding for queries and
deletions. The helper refuses invalid Unicode, embedded NUL, empty keys and
spellings exceeding 1,024 bytes with CK06107. A longer query operand has an
empty posting stream because the dictionary cannot contain a matching key.
Writers pass every encoded term of
the vector and the result of `PostingTerm.GetDocumentLength` to the existing
document insertion API. For each retained position the codec writes one
little-endian 16-bit word, with the position in bits 0–13 and weight D, C, B or
A in bits 14–15. A stripped lexeme has zero bytes. Positions must increase
strictly from 1 through 16,383. All four weight bit patterns are defined.
Explicit vectors retain the earliest 256 distinct positions per lexeme and
analyzed text retains up to 255. The longest encoded vector lexeme uses 512 bytes.
Later occurrences already discarded by the text library cannot satisfy a phrase
in either evaluator. A malformed required list raises index corruption (CK06102).

| Expression | Candidate references and final test |
| --- | --- |
| Empty | The scan ends immediately. |
| Term, including weight mask | One exact dictionary seek supplies the posting stream. A weight filter uses the text matcher's rules for weighted and stripped terms. |
| Prefix | Seek the inclusive UTF-8 prefix and enumerate until the first key outside the byte prefix. Merge the expanded streams by unsigned reference. The positional matcher groups all matching lexemes at the current reference. |
| AND | Seek the cheapest known mandatory operand first, then align the positive children at the largest next reference. Each seek past an exhausted batch uses the target reference directly. |
| OR | Select the smallest next positive reference. Overlapping children share the same candidate. |
| NOT | Test absence against a candidate supplied by an enclosing positive expression. A root NOT or an unanchored OR alternative raises CK06104. Enumerating its complement would require visiting the document universe, including empty documents. |
| Phrase and fixed distance | Use positive children to find candidates. Pass their visible lexemes and retained positions to the text matcher, which applies weights, positional complements, repeated terms, distances and nested phrase endpoints. Gaps retain their original positions. |
| Optional | The left child supplies eligibility. Ranked scans also collect the right child's terms for scoring. |

Each returned match is exact for the visible vector and has `RequiresRecheck`
set to false. A scan shares one stream per distinct key across repeated operands
and intersecting prefixes. It starts at the inclusive `startReference`. After
each candidate it advances strictly, treating the maximum unsigned reference
as the final possible result. A positional candidate materializes only the
query-relevant lexemes at that reference. Neither query mode fetches a document.

The caller keeps its snapshot pinned throughout enumeration and uses the
coordinator's safe horizon for prune. Each term read admits a visible writer and
requires an absent or invisible deleter. This applies separately to old and new
versions across statements, including the document-length marker. A copied
posting remains valid for that snapshot between calls. Subsequent reads descend
by logical reference and version ordinal, so prune may rewrite or recycle a page
without invalidating the continuation. A failed split can temporarily leave a
parent pointing at a narrowed child. Before releasing the write latch after a
failed mutation, the metadata-page owner records its physical transaction in
a guard shared by attached handles. Query reads check the guard under that
latch. While rollback is pending they release the latch, charge a visit and
back off. Once Storage has restored the pages and resolved the bracket, they
retry from the same logical position. Cancellation or a budget stop can end
the wait. A competing writer refused at the metadata claim cannot replace the
guard. This is transient state in memory.

Each distinct prefix defaults to a maximum of 128 populated terms and 1,024
dictionary seeks, including terms that wait for their removal and the
terminating probe. Exceeding either cap raises CK06103 before returning a
partial expansion. The scan-wide visit budget charges dictionary probes,
posting read batches and document marker reads, including passes that find no
visible record. The memory budget accounts for query nodes, expanded keys,
batch arrays, projected positions, matcher and rank workspace and the result
heap. It is a conservative workspace charge. Runtime and storage caches and
caller-owned input objects have separate lifetimes. Either scan-wide limit ends
the operation with `StoppedAtBound`. Streaming then supplies a prefix of the
ordered answer and ranked output covers only candidates scored before stopping.

Each physical step takes the structure read latch for one dictionary probe or
one bounded posting or document-marker pass. Continuing posting batches own
up to 32 results. An invisible-only pass releases the latch before retrying.
Candidate alignment, matching, scoring and caller-visible waits run after the
latch is released. Cancellation is checked during planning, prefix walks,
cursor advances and between candidates.

A term stream that grows its initial one-result buffer for sequential reading
can retain its decoder's byte offset, previous reference and ordinal, and the
encoded bytes consumed from one external leaf. On every refill
it still seeks by logical position and binary-searches the branch maxima. Under
the read latch it compares the saved prefix with the current leaf before using
that offset. An insert, prune or rollback can move a record within the same
page even when its count, maximum and used length match. A changed prefix or
a seek into a different leaf starts decoding at the beginning of that leaf.
Each cold seek decodes at most one slab, with 7,257 record bytes on a freshly
bulk-built page or 8,064 after ordinary edits. Sequential refills of an
unchanged leaf resume with the next delta.

The query budget charges 8,256 bytes per optional continuation, including its
prefix buffer. A scan with less space uses the logical seek alone. A required
reservation for batches, matching or ranking can release all cached prefixes
and use their space for the rest of the scan.

On Windows ARM64 a 200,000-document index with four Zipf(1) positions per
document, 128 terms and seed 1626 occupied 1,344 owner pages (11,010,048 bytes).
The following timings include a complete scan or top-k call after one warmup.
Median and maximum use seven samples. Latch maxima come from a separate pass
with timing enabled between read-latch acquisition and release.

| Query | Returned | Median ms | Maximum ms | Longest read hold ms |
| --- | ---: | ---: | ---: | ---: |
| `q000` | 111,475 | 23.825 | 48.129 | 0.1856 |
| `q000 & q001 & q002` | 4,107 | 26.233 | 28.310 | 0.0595 |
| `q000 <-> q001` | 10,193 | 34.072 | 34.906 | 0.0612 |
| `q01:*` (10 expansions) | 81,858 | 24.811 | 24.963 | 0.0118 |
| `q007`, ranked top 10 | 10 | 7.752 | 8.348 | 0.0089 |

A separate pinned-reader case with concurrent replacements, abort and prune
recorded 220 read holds. Its longest hold was 0.0055 ms.

`FindTopK` visits all candidates within the supplied limits. A bounded heap
keeps the best k `PostingMatch` values and sorts them in place by descending rank
and then ascending unsigned entry reference. Each match carries its recheck flag.
`PostingTopKResult.Matches` holds the sorted array, trimmed to the number of
matches when needed. If `StoppedAtBound` is true, the array covers only the
candidates scored before the visit or memory limit stopped the search.

Physical posting counts include active writes and retained versions.
They are approximate statistics for choosing the leading operand at a snapshot.
Neither text rank uses corpus frequency, total document count or average length.
The visible positions and default weight scales supply the frequency/proximity
and cover-density scores. The document-length marker counts retained positions
and contributes one for each stripped lexeme.

Frequency rank supports log length, document length and rank-plus-one. Its
harmonic-extent flag is a no-op just as in the text library. Cover density
supports harmonic extent distance and rank-plus-one. Unique-word divisors
require a whole-document distinct count absent from the marker. Cover density
applies document length to a double-precision accumulator before rounding to
float, which its public rank function returns. Applying the divisor afterward
could change tie ordering. CK06105 refuses these unsupported normalizations.
The exhaustive heap needs no score upper bound.

PostgreSQL's GIN entry/key scans use ternary consistency to distinguish
candidates from exact hits. This evaluator carries the query-relevant weighted
positions and can resolve every admitted candidate. PostgreSQL's rank functions
identify the per-document inputs and normalization order.
[GIN scan](https://github.com/postgres/postgres/blob/083ac033419f690758508e08c1736089384bbee8/src/backend/access/gin/ginget.c) · [Text ranks](https://github.com/postgres/postgres/blob/083ac033419f690758508e08c1736089384bbee8/src/backend/utils/adt/tsrank.c)

## HNSW on versioned pages (#1627)

`HnswIndexManager` creates and attaches a hierarchical navigable small-world graph in the
same structure directory as a B+Tree or posting index. The model persists the owner, name
and fixed root page. It supplies a pinned statement snapshot for each operation. Dimension
(1–2,000), metric (the four numbered values above), upper-layer degree m (4–16, default 16)
and construction breadth (m–1,024, default 64) are immutable. Argument range guards reject
an invalid definition before allocating pages. Unsupported graph roots raise CK06101. A damaged page or missing edge target raises CK06102 during traversal. The graph can
start empty and requires no training data. The shared core has no model or query-language dependency. Documents adopted
it under #1638. [Graph](../../Assimalign.Cohesion.Database.Graph/docs/DESIGN.md#vector-indexes)
uses this graph for node and relationship search. Its model references identify
element versions and its two metrics are cosine and L2.

### Model format gate and graph format 2

Before publishing a graph, an adopting model must bump the catalog or data-storage
format marker that its older engines check on open. Those engines then refuse the store
before attaching an index. Documents publishes graph registrations from index record
version 6 (#1638). Graph publishes kind-6 registrations behind its catalog format 12 gate.
On open, the adopting model calls `HnswIndexManager.EnsureFormat` on the recovered read-only view
alongside its other root checks. Its marker gate and those checks both precede
writable recovery and graph attachment. An unknown root kind or version
raises CK06101. The check also validates each graph's reference dictionary root. Graph format 1 is refused before attachment. The slot stride, vacancy encoding and side-page header changed in format 2.
Storage continues to use its existing file and journal formats. Ownership is reconstructed
from standard Index page headers. The structure directory maintains its adapters in memory.

`IndexKind.Hnsw` is 3. Each graph page has storage type Index and the graph's exclusive
owner. Offsets in the tables start after the 96-byte Storage header. All fields are
little-endian except the order-preserving dictionary key. A zero address is null.

| Root body offset | Contents |
| --- | --- |
| 0–3, 4 | ASCII HNSW, format byte 2 |
| 5, 6, 7 | Metric byte (1 L2, 2 cosine, 3 negative inner product, 4 L1), m, top level |
| 8–9, 10–11 | Unsigned 16-bit dimension and construction breadth |
| 12–15 | Reserved zero |
| 16–23 | Signed 64-bit page id of the private format-4 B+Tree dictionary |
| 24–27, 28–31 | Unsigned 32-bit entry point and tail of the active insertion chain |
| 32–39 | Signed 64-bit last side page for allocation, zero before the first side allocation |
| 40–47, 48–55 | First HE page with room, first wholly free page (64-bit page ids) |
| 80–83, 84–87 | Frozen dictionary key set flag, latest-incarnation AVL root |
| 96–351 | 32 free-side-record heads, one 64-bit side address per highest level |
| 512–515 | Prune phase, started flag, dead-found flag, highest surviving level |
| 516–535 | Five 32-bit addresses for the next element, expected successor, highest survivor, detached stack and old head with a temporary bridge |
| 536–543 | Frozen 64-bit prune horizon |
| 544 | Bit 0 indicates pending work. Bit 1 records a horizon-protected deletion or tombstone seen during discovery |
| Other bytes after 39 | Reserved zero |

| Element page or slot offset | Contents |
| --- | --- |
| Page 0–1, 2, 3 | ASCII HE, format byte 2, number of slots initialized |
| Page 4 onward | Fixed-size element slots |
| Last 24 bytes of page | Previous and next HE page with room (two 64-bit ids), first vacant slot plus one, occupied count, six reserved bytes |
| Slot 0–7, 8–15, 16–23 | Unsigned 64-bit model reference, writer and deleter |
| Slot 24–31 | Logical tombstone in bit 63, direct side-record address in the low 63 bits. Bit 63 plus address 1 encodes a free slot, whose first byte links to the next vacancy |
| Slot 32–35, 36–39 | Previous and next element in insertion order |
| Slot 40 onward | Where the complete element fits, 2m four-byte navigational addresses followed by d binary32 coordinates. Otherwise the coordinates start at 40 and the base links occupy the side record. The final 12 bytes hold the reference map node. |

| Side page or record offset | Contents |
| --- | --- |
| Page 0–1, 2, 3 | ASCII HA, format byte 2, reserved zero |
| Page 4–5, 6–7 | Unsigned 16-bit end of used record bytes and slot count |
| Page 8–15 | Occupied slot count (16 bits), six reserved bytes |
| Page 16 onward | Eight-byte-aligned records with stable offsets. Two-byte slot offsets grow backwards from the end of the page. |
| Record 0–3, 4, 5–7 | Owning element address (zero when free), highest level (0–31), reserved zero |
| Record 8–11, 12–15, 16–23 | Previous incarnation's element address, reserved zero, unsigned 64-bit delete ordinal. In a free record, bytes 8–23 hold previous and next free addresses |
| Record 24 onward | External base list when present (2m addresses), followed by m addresses for each level from 1 through the highest level |

With 8,192-byte storage pages, the body holds 8,096 bytes. The element slot costs
`52 + 4d + 8m` bytes when the base links fit, or `52 + 4d` otherwise. At m=16
and d=128 the 692-byte slot fits eleven times between the four-byte HE header and
the 24-byte footer. At d=2,000 the page uses `96 + 4 + 52 + 2000 × 4 + 24 = 8,176` bytes. The 32 base links occupy 128
bytes in a shared HA page. Each HA record costs `24 + 4m × highestLevel` bytes plus any
external base list, rounded up to a multiple of eight, and two bytes for its slot offset.
The largest record at m=16 and level 31 uses 2,136 bytes before the slot offset.

The definition fixes the HE slots per page S. The element address is
`1 + (pageId − 1) × S + slot` with a zero-based slot. Division and remainder locate its
vector and links. A side address is `(pageId << 10) | slotIndex`. Its page, offset table,
record size and element backpointer are checked on read. A layer-zero edge reaches an HE
slot directly. Reading an external neighbor list takes one additional side-page pin.
The allocator first takes a vacant side record of the required level, then tries the
current HA page. If it needs another page it checks the graph's whole-page free list first. Exhausting the unsigned 32-bit
element address or the 53-bit side page id raises `IndexException`.

A private format-4 B+Tree maps the eight-byte big-endian model reference to the
four-byte address of its latest incarnation. Zero denotes absence. Its set of keys
freezes when the first graph slot is reclaimed. Subsequent updates to existing keys
overwrite the same four bytes. New keys go into an AVL tree whose nodes occupy the
last 12 bytes of their current HE slots. Each node has two unsigned 32-bit child
addresses and a 32-bit height, with height one at a leaf. The root address and the
switch to the frozen key set are journaled in metadata. An index with fewer than
2³² slots needs at most 45 lookup levels. Logical replacement and undo transplant the
lookup node to the latest version's slot. Erasing a key with two children promotes
its successor. Rotations, link changes and the root share the mutation's latch and
physical bracket. This bounds retained dictionary pages by their high-water count
at first reclamation, even as distinct opaque references continue to arrive.
Keeping every new key in the B+Tree would accumulate split pages with historical
keys whose four-byte payload is zero.
Search follows physical addresses. Mutation and undo consult the dictionary. An inline base-only
element needs a side record only for a repeated reference or to retain the ordinal
of an undone first delete. Without a record a nonzero deleter implies ordinal 1.
Undo preserves that floor so a reissued delete uses ordinal 2. A promoted element
or an element with external base links holds its incarnation fields in its existing
side record. A live element keeps its physical address. Reclamation publishes a vacancy on
its HE page and links that page into the list of pages with room. A vacated HA record
joins its level's doubly linked list. Before returning an HE page, reclaim verifies the other initialized slots carry the
free marker. A damaged last-occupant count raises CK06102 before reuse. When the final
occupant leaves either kind of page, reclaim removes its free-list memberships and places the whole page on the
graph's shared list. An empty page has the marker HF, format byte 2 and a next-page
id at offset 8. The next HE or HA allocation can reinitialize it for either use.
Unlinking a full HA page's free records examines at most one page of slots. All of
these writes, including the pop from the retired stack, share a journal bracket.
A crash restores the stack or the vacancy, with no lost slot between the two.

A graph never shrinks on disk before DROP. Its space requirement follows the
high-water mark of live plus not-yet-purged physical elements, including retired slots
awaiting their reclaim bracket. Packing, the distribution of side-record sizes and the
private dictionary's pre-purge split history affect the page count. A partly used HA
page can contain vacancies of several sizes. Even one live record keeps that page out
of the whole-page pool. Storage can also retain owner-tagged allocations after a
rolled-back physical allocation. A graph reduced to zero entries has a null entry,
top level zero, its fixed root and dictionary, and its reusable pages. DROP continues
to retire the entire owner under the model's reader horizon.

Returning an individual empty page from a live graph is later work under #1627.
Storage would need a journaled operation taking a specific page id and its expected
owner in the caller's bracket. It would validate ownership and allocation, enlist the
root latch for rollback, retype the page, and publish its availability and remove
its owner-directory entry together at commit. Rollback would restore the old page
and ownership. The live graph currently calls no Storage page-release operation.

Physical footprint on 2026-12-11, with m=16, 50,000 distinct references inserted in
descending order and no deletes or replacements. The dedicated-page figures come from full
builds of an unshipped prototype. These historical packed-page measurements used graph format 1. The packing measurement runs the production element, side-page and dictionary
allocators in 64-element brackets. Link scoring and updates to allocated slots do not
allocate pages and were omitted from that measurement. Owner totals include the partially filled
tail pages, the graph metadata page and all 523 dictionary pages. Bytes per element are
`ownerPages × 8192 / 50000` and exclude the journal.

| Layout | Dimensions | Element pages | Side pages | Owner pages | Bytes/element |
| --- | ---: | ---: | ---: | ---: | ---: |
| Dedicated page for side data | 128 | 3,847 | 3,132 | 7,503 | 1,229.29 |
| Packed side records | 128 | 4,546 | 37 | 5,107 | 836.73 |
| Dedicated page for side data | 2,000 | 50,000 | 3,132 | 53,656 | 8,791.00 |
| Packed side records | 2,000 | 50,000 | 988 | 51,512 | 8,439.73 |

### Insertion and search

The format fixes the SplitMix64 increment and finalizer. Apply the permutation to the
unsigned reference, count its trailing zero base-m digits and cap the result at 31.
This gives promotion probability approximately 1/m at each level and deterministic
levels across replay, including for a replacement with the same reference. Journal recovery
restores the actual links. Repeating inserts in the same order reproduces the level choices
without storing a random generator state.

The first element becomes the entry point. A new highest level replaces it after
linking. Insertion descends greedily above its assigned level, then searches each shared
level at construction breadth. For each new outgoing list it considers candidates in
distance order, breaking ties by unsigned reference and then physical address. It selects
neighbors in different directions before filling unused slots with the closest rejected
candidates. When a reciprocal list overflows, it scores and diversifies the existing
neighbors plus the proposed neighbor with the same rule. The base allows 2m navigational
neighbors and each upper layer allows m. Two additional links record insertion order.
A chain neighbor can also qualify by distance. The visited table scores it only once
per layer. Evicting a navigational link preserves a path to every element.

Forward selection copies each candidate vector once when it needs a diversity comparison.
It keeps the accepted coordinates for the rest of that selection. Reciprocal lists are
already sorted by distance, reference and address. The proposed edge has the distance just
measured in the forward direction. In a full list of C neighbors plus this proposal,
filling free slots with the closest rejected candidates discards exactly the farthest
rejected candidate, or the farthest candidate when all are diverse. Insertion checks
candidates from the far end. A candidate is rejected if an earlier accepted neighbor is
strictly closer than its distance to the source. Earlier candidates' decisions are
resolved on demand and recorded in two bit masks. Within a reciprocal list each requested
row is read and each requested source distance evaluated once. If the proposal itself is
discarded the operation needs no write pin. Every changed list still enlists the root
latch and writes through the same physical bracket.

Cosine search computes the query's squared norm once. Insert reuses it and the squared
norms of coordinates held in the insertion workspace. The internal prepared-distance path
in `VectorDistance` retains the exact kernel's four binary64 lane sums and final addition
order. AVX evaluates four coordinates together when the dimension is a multiple of four.
Other dimensions and instruction sets use the existing distance kernel.

Search uses a sorted array of pending and expanded candidates. An upper layer takes
at most m greedy expansions. The base takes at most ef_search expansions, with up to
2m + 2 edges examined per expansion. Distance comes from `VectorDistance`, including for
neighbor selection. The result heap considers every newly measured visible element in the
base layer. `HnswIndex.Search` and `ExactVectorSearch.FindNearestAsync` both return
`ReadOnlyMemory<VectorMatch>` in ascending binary64 distance and then ascending
unsigned reference order. Empty graphs and k=0 return empty.
Dimension mismatch raises CK02005 even on an empty graph or with k=0. Negative k or
ef_search outside 1–4,096 raises `ArgumentOutOfRangeException`. The default ef_search
is 200. At most min(k, ef_search) results are returned. With fewer visible elements,
the caller receives the visible ones encountered. A breadth covering the entire physical
graph visits every element via the level-zero chain.

The reference uses separate element and neighbor tuples addressed by block and offset,
a metapage entry point, exponentially distributed levels, upper-layer descent and an
ef-bounded candidate list at the target layer. Its base degree is twice m. The referenced version caps
float32 dimensions at 2,000, m at 100 and both breadth settings at 1,000, with a default
query breadth of 40. At pgvector commit `778dacf20c07caf904557a88705142631818d8cb`,
vacuum removes dead heap TIDs, repairs the entry point and affected neighbor lists,
then marks the abandoned tuples reusable. The scan skips empty TID lists. Repair
prevents new scans from finding incoming links to those tuples. Before reuse, vacuum
also synchronizes with scans that may have already loaded an old link. Cohesion uses the same base and upper navigational
degrees, two additional insertion-order links and a bounded visited table. Visibility
comes from Cohesion writer and deleter stamps.
[pgvector tuples and limits](https://github.com/pgvector/pgvector/blob/778dacf20c07caf904557a88705142631818d8cb/src/hnsw.h)
[Insertion and layer search](https://github.com/pgvector/pgvector/blob/778dacf20c07caf904557a88705142631818d8cb/src/hnswutils.c)
[Scan](https://github.com/pgvector/pgvector/blob/778dacf20c07caf904557a88705142631818d8cb/src/hnswscan.c)
[Deletion](https://github.com/pgvector/pgvector/blob/778dacf20c07caf904557a88705142631818d8cb/src/hnswvacuum.c)

### Visibility, logical undo and crash recovery

The model acquires logical writer ownership before calling the index. Each operation
takes the physical root's shared latch for search or exclusive latch for mutation, then
pins pages. A writer claims the metadata page first. Storage's fail-fast page write
ownership lasts until physical bracket resolution. Insertion initializes the new slot
before publishing pointers, links the chain and graph, updates the entry point, then writes
the latest-version mapping. All writes and subsequent allocations enlist the same latch.
A reader arriving during linking waits. After the latch is released it can traverse a
complete uncommitted element, but returns it only if its writer is visible and its
deleter is absent or invisible. A tombstone can route a search until maintenance detaches it.
Its bit always excludes it from results. Storage takes the enlisted latch before restoring page pre-images on rollback,
so readers see restored links and slot boundaries together. A physical rollback
restores the links before returning newly allocated pages to Storage.

As with postings, insert needs an absent latest version or a deletion visible to its
writer. Delete needs a live latest version whose creator is visible. A stale snapshot,
duplicate live reference or competing logical writer raises `IndexException`. A competing
physical bracket can instead fail with `StorageTransactionException` on the metadata claim.
Update performs delete and insert in the same bracket. An older pinned snapshot can see
the old vector while the writer sees its replacement.

Insert, delete and logical undo borrow the caller's physical bracket. If a call
fails after changing pages, the caller must promptly roll back the whole bracket.
Between the method releasing the root latch and rollback acquiring it, a search
or scan step can follow links left by the failed statement. Snapshot stamps
govern which elements it returns, but give no guarantee of pre-statement
reachability in that interval. Storage holds the enlisted root latch throughout
restoration of the graph pages, as it does for the [B+Tree](#a-rollback-restores-the-tree-under-its-latch-1371).

For each successful statement, enlist the receipt with `HnswUndo.Record` inside the
coordinator apply callback, or retain it in the model's ledger. Recording encodes
the signed 64-bit element id and unsigned 64-bit deletion ordinal in little-endian
order. The stable index binding uses the physical root latch for equality.
It combines the key with the ledger reference, operation and writer to reconstruct
the original receipt for stamp-checked undo. Roll back committed
statements in reverse order in a fresh bracket under writer ownership. Undo-insert marks
the precise element dead and restores its predecessor as the latest incarnation. The
tombstone retains its writer until the safe horizon passes that transaction. This protects
the identity in a savepoint receipt if the same writer reinserts the same reference and
later replays the first receipt. The model's horizon also guarantees that undo for a
deleter strictly below the bound has finished. A deletion equal to the bound stays
intact. Undoing a more recent deletion clears its stamp before maintenance can select it.
Undo-delete clears the matching writer's deletion on the original element only when the
delete ordinal matches. Repeating the same receipt is harmless, even after a later delete
by the same writer. A receipt belongs to its physical root latch. Equivalence after
logical undo means the same visible references, vectors and distances for each entitled
snapshot. Physical navigation may include an extra tombstone. Approximate answers can
consequently differ at limited breadth.

Storage redoes committed statement deltas against their page images. Loss before the
physical commit marker restores the old graph. A committed insert has a complete connected
slot, dictionary entry and reachable chain. After physical recovery, the model attaches
the live registrations and calls the directory's `PurgeWritersAsync` for unproven logical
writers before admitting readers. Recovery walks the attached element chain under a
write latch using constant traversal state and the caller’s recovery bracket. The
newest-to-oldest walk discards aborted inserts, restores preceding mappings, clears
aborted deletions and releases the writer identity of an aborted savepoint tombstone.
Repeating recovery is idempotent. Aborted inserts are invisible immediately. The next
bounded prune pass repairs their incoming links and recycles their slots.

### Maintenance, work and caller memory

The structure directory gives one graph grant at most 16 source elements in one phase. A grant
also ends after four elements whose links it searched for anew, since writers wait for it.
Its database-wide limit of 64 grants therefore bounds a call to at most 1,024 source
elements, even when the graph owns every grant. Cancellation is checked between elements
and during repair search. Each changed phase and each partially processed grant commits
its graph updates and continuation together. The metadata stores the phase, frozen safe
bound, next element, expected successor, highest survivor and head of the detached stack.
Prune owns this bracket and disposes it before releasing the physical root write
latch. Storage restores a failed grant's graph pages under the same uninterrupted
write hold, excluding searches and scan steps throughout rollback.

A logical delete or discarded insertion sets the pending bit in the same bracket as
its stamp. A clean idle graph answers a grant with a single metadata read and leaves
the journal unchanged. A pending pass records whether it encounters any deletion or
savepoint tombstone still protected by its frozen horizon. Completion retains pending
work in that case, so a later horizon can reclaim it. Otherwise it atomically clears
the bit. Rolling back a writer or a maintenance grant restores these flags with the
rest of its metadata.

1. **Repair.** Discovery walks the chain to identify whether the frozen bound has any
   eligible slots and to choose a highest surviving element. A committed deletion qualifies
   when its nonzero deleter is strictly below the bound. Recovery tombstones with writer
   zero qualify immediately. For each affected level of a surviving source, the next walk
   searches from that source and the highest survivor with width and expansion limit
   ef_construction. Dead candidates and the source itself are excluded from selection.
   The search uses insertion's ordered diversity selection and nearest fill. A savepoint
   tombstone whose writer still owns receipts keeps its slot and backbone position. Repair
   clears its navigational lists and excludes it from candidate selection at every level.
   The pass also clears reclaimable sources' lists and removes obsolete previous-version
   pointers. The insertion-order backbone preserves reachability throughout these writes.
   A final walk splices each reclaimable slot out of both directions of the backbone, clears
   its latest mapping when appropriate and pushes it onto the durable retirement stack.
   At the end of repair, surviving elements have no edges into the retirement stack.
   If the old head was detached and a non-tombstone survives, its temporary base edge
   still reaches the chosen survivor.
2. **Entry point.** A dead head gives way to the highest surviving non-tombstone
   element, including when the old head's writer still owns its savepoint receipt.
   A graph containing only protected undo tombstones keeps a physical entry on its
   backbone and returns empty. Such tombstones can still be expanded through backbone
   links until their writers cross the horizon. When the last backbone slot is detached,
   its bracket clears the entry, tail and top level before recycling the retirement stack.
3. **Reclaim.** Pop a detached slot, release its side record and release its element
   slot in the same bracket. Its navigation, incarnation, backbone, head and dictionary
   references have already been removed. The stack points only to allocated records.
   The reclaimed count advances once per popped element. A call that only repairs links
   can return zero before the pass is complete.

At every committed boundary the entry reaches every snapshot-visible survivor, every
published edge names an allocated slot, and snapshot visibility checks still apply. While repair
is incomplete, search can expand an eligible dead slot. After entry replacement the
retired stack is unreachable from the graph. A crash before a commit restores the
previous continuation and page images. A durable commit replays the changes on both
sides of each splice along with the continuation. Reclaiming each deletion as soon as
its stamp qualifies would allow incoming edges to resolve to a different occupant.

**A walk goes on while writers change the graph.** The elements that it removes are fixed when it
begins, because every running writer stamps with a sequence at or above the frozen bound. What
could break the proof of repair is a new edge to one of them, and an insert makes none. It still
searches through dead elements, and drops them from the candidates before it chooses neighbors.
It stores no previous version that the walk removes. During detachment it first seeds the graph
from the active chain. The new element stands behind the walk, which then needs no visit to it,
and it becomes the best survivor when it has the highest level. A delete marks work for the next
walk. Only recovery and the undo of the best survivor send the walk back to its start. Detached
elements stay on the retirement stack then.

pgvector removes dead heap TIDs, repairs graph connectivity, then marks element and
neighbor tuples reusable. Before its last pass it waits on the scan lock. Tuple versions
help iterative scans detect reuse across search calls. Cohesion uses durable bounded
walks and its existing root latch. [pgvector vacuum](https://github.com/pgvector/pgvector/blob/778dacf20c07caf904557a88705142631818d8cb/src/hnswvacuum.c)

A search holds the root's read latch across upper descent and base exploration. The
purge's write latch excludes it through repair and reuse. Its returned reference and
distance pairs contain no physical addresses. An iterative scan releases the latch
between traversal steps and validates the identity of retained frontier entries
before following their links, as described under Filtered iterative scans.

At DROP the model unpublishes the graph, records the durable retirement intent and
waits for its reader horizon. Bounded `FreeOwnerPages` calls release the owner's pages,
including graph-local free pages, until the storage owner directory reports zero.

A layer search retains a sorted beam of at most w candidates and expands at most e
of them. At the base, D = 2m + 2 physical neighbors can appear at each expansion,
including the two insertion-order links. At an upper layer D = m. One seed and e
expansions visit at most `V = 1 + D × e` distinct element addresses in a layer.
The caller pays for a 32w-byte candidate array and an 8T-byte visited hash table,
where T is the next power of two at least 2V. The bound test pins the candidate size.
Addresses are deduplicated within each layer. The reported query visits count each
evaluation across layers, including a repeated address first seen on another layer.

Upper greedy descent uses w=1, e=m. At the base w=e=ef_search. Search at m=16,
ef_search=200 therefore allows 6,801 base addresses and allocates 137,472 bytes of
array payload there (6,400 for the beam and 131,072 for 16,384 visited slots).
At ef_search=100 the corresponding limits are 3,401 addresses and 68,736 bytes.
Each upper layer adds at most 8,224 bytes. The result heap
retains at most q=min(k, ef_search) pairs, including the returned array of at most
16q bytes. During a resize, the old and new arrays together occupy at most 32q bytes.
Their cumulative allocation over all resizes is less than 48q bytes for q>0.
There are at most 32 layers. Their expected number grows logarithmically with
random-looking references, and a chosen sequence of references still obeys the cap.

Insertion searches linked layers at w=e=ef_construction. With the default m and
construction breadth the beam and visited arrays cost 67,584 bytes at the base and
34,816 bytes at each connected upper layer. For navigational capacity C (2m at the
base, m above), forward diversity selection makes at most wC inter-element comparisons.
Each of at most C reciprocal updates considers the old list plus one new candidate.
Scoring the candidates and comparing them for diversity costs at most
`(C + 1) × (1 + C)` distances per full list. Each membership decision depends only on
earlier candidates, giving at most C + 1 recursive frames. One insertion workspace is
sized for the largest layer, C = 2m. It retains `4(C + 2)d` bytes of coordinates,
`8(C + 1)` bytes of cosine norms, 8C bytes of addresses and 32C bytes of candidates.
At m=16 this totals 18,952 bytes at 128 dimensions and 273,544 bytes at 2,000 dimensions,
plus headers and fixed fields. Forward selection uses C integers and C addresses on the
stack. The workspace is released with the insert. Latest-version lookup and publication add
B+Tree descent and at most a split path proportional to dictionary height.

Array and object headers, handles and stack frames are additional. Little-endian
distance evaluation uses spans, and big-endian evaluation decodes at most two vectors
at a time. The caller accounts separately for inputs, dictionary splits, Storage’s
buffer pool, pre-images and journal admission. Search releases every pin before
returning.

HNSW bulk build uses repeated bounded inserts with `IndexBuildLoop`. The model records an abandonment intent for the
unpublished owner first, commits at most 64 source elements per physical bracket and
publishes only after all chunks succeed. The abandonment intent covers rollback of the
unpublished structure, so the builder can discard each insert receipt. The build workspace
grant covers the chunk and one insertion’s scratch. Ordinary transactional edits enlist
receipts and charge the transaction ledger for their packed bytes. Cancellation before and between elements
abandons the unpublished owner for horizon-safe retirement. Searches and builds check
cancellation between expansions, and searches also check during latch acquisition.

### Filtered iterative scans

A model opens a scan with a pinned statement snapshot, a query vector and an
ef_search breadth (default 200). Opening descends the upper layers from the entry
point, then explores the base layer for one breadth-limited step. The scan ranks
visible candidates by distance and unsigned entry reference. The model reads
batches, applies its predicate and stops when enough references pass. Draining
ranked pairs needs no page access. When the caller asks for more and the ranked
step is exhausted, the scan can expand another step from its retained frontier.
The read latch covers one traversal step. Inserts, deletes and maintenance can
acquire the write latch between steps and while the caller filters a batch.

| Public surface | Why the model needs it |
| --- | --- |
| `HnswIndex.OpenScan(snapshot, query, maxVisits, maxMemoryBytes, efSearch, cancellationToken)` | Opens a scan with a step breadth and lifetime resource limits. |
| `HnswScan` | Owns the traversal state across caller-filtered batches. |
| `HnswScan.ReadBatchAsync(maxCount, cancellationToken)` | Returns up to maxCount matches in owned `ReadOnlyMemory<VectorMatch>` and resumes traversal when more candidates are needed. |
| `HnswScan.StoppedAtBound` | Distinguishes a truncated traversal from exhaustion of the reachable graph. |
| `HnswScan.DisposeAsync()` | Releases retained state when the caller stops early. |

The concatenated output has strict (distance, unsigned reference) order. A later
step can discover a visible pair that sorts before one already returned. The scan
drops that pair, even when the predicate would pass it. Such a drop can cost recall.
Within the lifetime bounds, a traversal free of strict-order drops returns every
reachable visible element once on a stable graph. An empty batch ends enumeration.
The caller holds the snapshot pin until disposal and serializes reads and disposal.
As with the B+Tree cursor, the snapshot owner collects its targets before writing.
Stamps distinguish transactions, so the owner's own subsequent statements have no
separate visibility boundary.
Each read observes the opening token and its own token. Canceled reads dispose the
scan. Batches own their pairs and survive later reads and disposal.

The lifetime visit budget defaults to 20,000. Each distance evaluation costs one visit. Each distinct
address scored within an upper layer counts once there. Scoring it again on a
different layer counts again, as in Search. The base visited table persists across
steps. A score for a new occupant discovered through a fresh edge is also charged.
Above level zero, descent retains the best candidate and takes at most m expansions
per layer. At level zero each step takes at most ef_search frontier candidates and
inspects at most 2m + 2 links per expansion. The priority queue keeps unexpanded
candidates across steps. The visible queue supplies up to ef_search ranks per step.
On exhaustion or a resource limit the caller can still drain the discovered ranks.
If a very small budget stops descent before the base layer, the scan can return
visible candidates already measured on its last upper layer.

Array payload defaults to a 2 MiB budget. Let L be the smallest of the visit cap,
the byte budget divided by 64 (rounded down), and the owner's page count at opening
times the number of element slots per page. An empty graph reserves zero.
A candidate occupies 32 bytes for its address, reference, writer, distance and
flags. An open-addressed lookup table uses 2L four-byte indices, and each of
the two heaps uses L four-byte indices into the candidate array. These four
arrays consume 48L bytes once. The remaining 16L cover the combined pair payload
of caller-owned batches, including slots allocated for strict-order drops. The
upper-layer traversal reuses the same arrays. Array and object headers, the
snapshot and query, bounded stack scratch and Storage's buffer pool are additional.
The reservation stays fixed if the graph grows after opening. A scan can stop at
its reserved capacity even when the caller supplied a larger byte or visit limit.

A retained address can change occupants while the latch is released. All graph
handles attached to the same physical root share a weak registry of its scans,
keyed by the root latch. Allocating a slot notifies active scans under the write
latch before it publishes the new occupant. Each scan marks that address invalid
in its bounded traversal state. A resumed expansion checks the mark and the
current slot's reference and writer under the read latch. Reclamation without
reuse and rollback to a vacant slot also invalidate the remembered position.
A rollback can also return the whole element page to Storage (#2143). A resumed
expansion checks the free-space map before it pins the page. A page that is
unallocated, that now belongs to another owner, or that this graph took back as
a free page, a side page or a reference-dictionary page is a vacancy, and the
queued candidate is skipped. A page still registered to this graph whose owner
tag or body is wrong remains `IndexCorruptionException`.
The mark covers reuse with the same reference and writer, including retries of
a rolled-back statement. Comparing reference and writer alone would accept such
a retry with its predecessor's distance. This method costs one notification per
active scan on allocation and needs no persistent per-slot generation or format
change. Ordinary Search retains no physical positions after it releases its latch.

Detaching a backbone vertex notifies active scans of the two neighbors whose links
changed. A scan queues an already expanded neighbor once to read its repaired links
again. If it had observed the removed vertex, it also looks up the current tail at
its next step. This gives the scan a starting point even when every candidate it had
seen was removed. Re-expanding a repaired link source costs one additional lifetime
visit, reuses its cached distance and produces no duplicate output. Scan diagnostics
track these additional visits separately from distance evaluations. The benchmark
uses the distance count that ordinary Search reports. A rolled-back splice can
occasion an extra bounded revisit to the restored topology.

Indexing diagnostics and tests read the internal `HnswScan.LateDrops` counter,
alongside steps and visits. Filtering and disposal need no public access to
these counters.

pgvector also retains discarded candidates for resumption and drops late nearer
candidates in strict order. Its relaxed mode permits order inversions. Its
`hnsw.max_scan_tuples` (default 20,000) and `hnsw.scan_mem_multiplier` (default
1 times `work_mem`) apply when resuming, and buffered candidates can still be
returned after a threshold is reached. [pgvector settings](https://github.com/pgvector/pgvector/blob/778dacf20c07caf904557a88705142631818d8cb/src/hnsw.c),
[scan](https://github.com/pgvector/pgvector/blob/778dacf20c07caf904557a88705142631818d8cb/src/hnswscan.c)
and [search layer](https://github.com/pgvector/pgvector/blob/778dacf20c07caf904557a88705142631818d8cb/src/hnswutils.c)

### Clustered recall and physical recovery measurements, 2026-12-11

These measurements used graph format 1 on Linux x86-64, .NET 11.0 Release, seed 1627.
The first points from eight synthetic clusters
formed the index, with 128 float32 coordinates each. The remaining draws from the same
clusters supplied held-out queries. Each query used the identical query vector for graph
search and an independent `ExactVectorSearch` scan over every visible input. Recall@10 is
the fraction of the ten exact reference/distance pairs returned, averaged across queries.
Build time includes the bounded physical commits and periodic checkpoints of the simulated
durable storage. Query time covers graph search only. The large fixture gives the buffer
pool room for its working set.

At 50,000 indexed points with m=16 and ef_construction=64, each breadth searches
the same graph, using the same 200 queries. The visit count includes all levels. The two
timings show the cost before and after optimizing insertion and distance evaluation. For each metric the
SHA-256 digest of all 5,107 owner page addresses and bodies matched the earlier build.

| Metric | ef_search | Recall@10 in both builds | Visits/query in both | Build s, before → after | Search ms/query, before → after |
| --- | ---: | ---: | ---: | ---: | ---: |
| L2 | 40 | 0.7280 | 1,194.16 | 177.973 → 55.537 | 0.764 → 0.486 |
| L2 | 64 | 0.8600 | 1,724.51 | 177.973 → 55.537 | 0.930 → 0.694 |
| L2 | 100 | 0.9195 | 2,385.28 | 177.973 → 55.537 | 1.370 → 0.954 |
| L2 | 200 | 0.9840 | 3,712.76 | 177.973 → 55.537 | 2.550 → 1.474 |
| L2 | 400 | 0.9985 | 5,292.78 | 177.973 → 55.537 | 3.515 → 2.500 |
| Cosine | 40 | 0.7190 | 1,193.06 | 299.193 → 56.724 | 0.802 → 0.509 |
| Cosine | 64 | 0.8425 | 1,719.35 | 299.193 → 56.724 | 1.098 → 0.713 |
| Cosine | 100 | 0.9165 | 2,378.39 | 299.193 → 56.724 | 1.552 → 1.146 |
| Cosine | 200 | 0.9755 | 3,702.86 | 299.193 → 56.724 | 2.605 → 1.514 |
| Cosine | 400 | 0.9945 | 5,282.93 | 299.193 → 56.724 | 3.886 → 2.531 |

The default breadth of 200 was chosen from this measured curve. It is the first tested
breadth where both metrics exceed 0.95. The same default applies across metrics, dimensions
and callers. The explicit long-running tests assert recall of at least 0.95 by calling the
public search with its default. Set `COHESION_HNSW_LONG_RECALL=1` to run them.

An exhaustive count of base navigational links on this L2 graph found an average of
64.22 incoming links for exact neighbors
found at breadth 100 and 24.88 for those missed. Every missed neighbor had at least
one incoming navigational link. Starting the same base search from the 16 closest
upper-layer seeds raised L2 recall from 0.9195 to 0.9255. Retaining rejected candidates
solely by distance after the diversity pass gave 0.9195, while discarding all of them
gave 0.9135. These measurements describe the graph and held-out queries for this seed.

A separate PostgreSQL control used the same 50,000 float32 vectors, 200 queries and
exact reference IDs. Stock pgvector 0.8.7 built one serial HNSW index per metric with
`CREATE INDEX` in PostgreSQL 19.0 through PGlite 0.6.3 (WebAssembly). EXPLAIN showed
an HNSW index scan for both metrics. Its builds took 33.351 s for L2 and 31.533 s for cosine.
With m=16, ef_construction=64 and ef_search=100 it returned 1,837/2,000 L2 matches
(0.9185) and 1,848/2,000 cosine matches (0.9240). The seed fixes the corpus. The
reference assigns its own random levels at build time.

The format-1 measurements used the same five search widths on 512 indexed points and 32
held-out queries at m=16 and ef_construction=64. The table shows ef_search=64. In the
half-deletion test, purge marked every even reference as a permanent tombstone. At ef_search=200 the
same 32 queries also reached recall 1.0000 and expanded 3,329 tombstones.

| Metric | Visible | Recall@10 | Visits/query | Tombstone expansions over 32 queries | Build (s) | Search (ms/query) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| L2 | 512 | 1.0000 | 220.50 | 0 | 0.091 | 0.057 |
| Cosine | 512 | 1.0000 | 222.81 | 0 | 0.125 | 0.060 |
| InnerProduct | 512 | 1.0000 | 222.72 | 0 | 0.263 | 0.057 |
| L1 | 512 | 1.0000 | 219.16 | 0 | 0.275 | 0.106 |
| L2 | 256 | 1.0000 | 220.50 | 1,105 | 0.102 | 0.057 |

At m=4, ef_construction=12 and ef_search=8 the bound test recorded the following counts.

| Indexed | Operation | Layers | Expansions | Peak visited in one layer | Distances before → after |
| ---: | --- | ---: | ---: | ---: | ---: |
| 256 | insert | 7 | 32 | 16 | 265 → 121 |
| 256 | search | 7 | 18 | 16 | 39 → 39 |
| 4096 | insert | 7 | 24 | 47 | 249 → 131 |
| 4096 | search | 7 | 18 | 16 | 48 → 48 |

Before optimization, an EventPipe CPU trace of cosine inserts 8,193–10,240 attributed
5,412 of 6,848 insert samples (79.0%) to reciprocal pruning, 17.1% to layer search
and 2.8% to forward selection. A separate instrumented build measured inserts
3,585–4,096 on the same seeded data. The times below include instrumentation and
are independent of the 50,000-vector build timings above.

| Metric | Layer search ms, before → after | Forward selection ms | Reciprocal updates ms | Forward vector read pins | Reciprocal distance evaluations |
| --- | ---: | ---: | ---: | ---: | ---: |
| L2 | 379.76 → 167.02 | 129.80 → 28.07 | 1,922.16 → 398.80 | 292,564 → 35,079 | 4,435,884 → 1,975,949 |
| Cosine | 343.93 → 181.20 | 114.30 → 31.05 | 1,793.87 → 441.38 | 292,636 → 35,098 | 4,434,767 → 1,988,802 |

Each old forward pair evaluation took two page pins under the insertion's root latch.
Forward comparisons now read each candidate row once. In the cosine sample, copied
reciprocal rows fell from 567,712 to 440,146 and operand norm accumulations from
9,793,522 to 791,432. The 12,250 adjacency writes each required one write pin and
rollback latch enlistment in both builds. They produced 2,738 first-touch pre-images,
with 5,789 side-page read pins and 571 side-page write pins across all insert stages.
The elapsed time inside adjacency writes fell from 46.49 to 20.74 ms. The L2 sample
had 12,294 adjacency writes and 2,737 such pre-images. Both samples appended 37 side
records to existing pages. The root latch was acquired once per insertion in each build.

Across the complete builds, L2 distance evaluations fell from 733,264,716 to 465,224,321
with 68,003,501 visits and 3,710,972 expansions in both. Cosine distance evaluations
fell from 731,031,657 to 463,477,529 with 67,861,664 visits and 3,706,206 expansions.

Four concurrent logical writers added 64 vertices under a pinned reader. A physical walk
reached the seed and every committed vertex. With a four-frame pool and one durable
sector of the torn write, recovery matched a clean visible-set rebuild after 21 insert
and 10 delete cuts. The inserting transaction updated a packed external base list,
reciprocal lists, the insertion chain, the entry point and the reference dictionary.
The delete test forced the side-record ordinal to data before stamping the element.
A physically committed update with a lost logical ledger recovered its original vector
after scrubbing the aborted writer twice.

### Deletion, churn and filtered recall measurements, 2026-12-12

All three experiments use L2, 128 dimensions, seed 1627, m=16, ef_construction=64
and 200 held-out queries. Each recall score counts exact reference/distance matches
out of 2,000 opportunities. The oracle scans only the surviving or predicate-passing
points, as appropriate. These results are specific to the eight-cluster corpus.

The physical checks cover four 512-point graphs (L2, cosine, inner product and L1)
and two 50,000-point graphs (L2 and cosine). Each hash includes the address and body
of every owner page, including metadata and the B-tree reference dictionary. The input
references descend, so a dictionary split packs the incoming record first in the left
leaf. The 512-point builds use 55 pages and the 50,000-point builds use 5,107.

The half-deletion experiment starts with 50,000 indexed points and deletes every even
reference. A separate build of graph format 1 at `b5b8157c` ran its tombstone-only
prune over the same 25,000 deletions. The table counts visits at all layers and
tombstone expansions across all 200 queries at ef_search=200.

| Graph after purge | Recall@10 | Visits/query | Tombstone expansions |
| --- | ---: | ---: | ---: |
| Format 1 | 0.9790 | 3,712.76 | 20,699 |
| Format 2 | 0.9840 | 2,565.49 | 0 |

The churn workload maintains 50,000 live points for twenty rounds. Each round
deletes one interleaved cohort of 5,000, completes purge and inserts 5,000 new
references. Every original point has been replaced by round ten. The fresh
comparison builds the same final set in the survivors' original insertion order.
The page guard compares the peak count at round boundaries with 1.5 times
the fresh owner page count. Both graphs use ef_search=200.

| Final set | Recall@10 | Visits/query | Owner pages |
| --- | ---: | ---: | ---: |
| After twenty rounds | 0.9690 | 3,500.86 | 5,108 |
| Fresh build | 0.9755 | 3,719.20 | 5,107 |

Every round ended at 5,108 owner pages, or 1.00020 times the fresh build.
The absolute recall difference at the final set was 0.0065.

The filtering workload uses `reference % divisor == 0` on an undeleted graph of
50,000 points. Divisors 2, 10 and 100 admit 25,000, 5,000 and 500 references.
The plain caller filters its ten Search results. The scan caller reads batches
of up to 64 and stops at the tenth passing reference. Both use ef_search=200.
Scan steps include opening and every resumed base search. Visits count actual
distance evaluations on all layers, including an address scored again on a
different layer. The drop percentage divides strict-order drops by drops plus
pairs delivered in batches, including the remainder of the caller's last batch.

| Passing | Plain returned/10 | Plain recall@10 | Plain visits/query | Scan returned/10 | Scan recall@10 | Scan visits/query | Steps/query | Drops/query | Drop % | Latch median/max (ms) |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 50% | 4.900 | 0.4900 | 3,712.76 | 10.000 | 0.9730 | 3,712.76 | 1.00 | 0.00 | 0.00% | 2.866 / 7.161 |
| 10% | 0.975 | 0.0975 | 3,712.76 | 10.000 | 0.9430 | 3,712.76 | 1.00 | 0.00 | 0.00% | 2.731 / 5.329 |
| 1% | 0.085 | 0.0085 | 3,712.76 | 10.000 | 0.9645 | 7,823.70 | 5.68 | 26.50 | 2.47% | 0.726 / 61.867 |

The 50% predicate met both targets at 1.00 times the plain search visits.
At 10%, 114 of the 2,000 exact matches were missed. Every query found ten passing
references in its opening step. The caller consequently requested no further
exploration, and there were zero strict-order drops. Opening breadth 200 gave
recall 0.9430 against the 0.95 target.

At 1% selectivity, the earlier base-only eager scan returned ten passing references
per query. The saved implementation measured 0.5595 recall at 2,000 visits and
0.9980 at 20,000. Both budgets were spent at opening. The table below varies the
lifetime visit cap on the incremental scan at fixed breadth 200.

| Visit cap | Returned/10 | Recall@10 | Visits/query | Steps/query | Drops/query | Drop % | Latch median/max (ms) |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 2,000 | 10.000 | 0.5705 | 2,000.00 | 1.00 | 0.00 | 0.00% | 1.212 / 2.232 |
| 5,000 | 10.000 | 0.9200 | 5,000.00 | 2.00 | 10.51 | 0.99% | 1.799 / 6.439 |
| 10,000 | 10.000 | 0.9645 | 7,823.70 | 5.68 | 26.50 | 2.47% | 0.710 / 14.596 |
| 20,000 | 10.000 | 0.9645 | 7,823.70 | 5.68 | 26.50 | 2.47% | 0.726 / 61.867 |

The 10,000 and 20,000 caps gave the same recall and visits on these queries.
Latch times use all traversal steps from the 200 queries for each row, from just
after read-latch acquisition to immediately before release. They exclude wait
time and reading already ranked pairs. The maximum is the largest observed
hold on this machine.

## Undo binding identity (#1726)

Each B-tree undo adapter compares and hashes by the shared latch of its storage and fixed root
page. Two bindings of the same type agree even across managers. A record-location binding and a
row-number binding never compare equal because their ledger keys have different encodings.

## Latest live-entry lookup (#1118)

On a unique tree, `FindLiveReferenceAsync` and `FindLiveEntryAsync` acquire the exclusive lock on
`LockResource.Entry(tableObjectId, key.Hash())` before the read latch when the manager supplies
locks. The transaction keeps the lock to completion. Both return null on a miss and throw
`InvalidOperationException` on a nonunique tree. `FindLiveReferenceAsync` returns only the
reference. `FindLiveEntryAsync` returns a `BTreeEntry` with its own copy of the payload. SQL
needs that copy when a secondary arbiter carries the clustering key of a row.

The key lock stabilizes which row owns the key. A replacement can change that row's version and
payload under the row lock alone. A caller that needs the latest committed bytes must hold the row
lock and recheck the version. In particular, a secondary entry can contain the primary key used
to find the row.

## Byte-comparable keys

`IndexKey` compares by unsigned lexicographic byte order — the single comparison rule every structure (and every future on-disk page compare) uses. Type order is preserved at *encoding* time: integers are big-endian with the sign bit flipped (`FromInt64`), so numeric order and byte order coincide; composite keys concatenate component encodings. String collation encoding is deliberately **not** defined here — it belongs to the shared type system (`Database.Types`), which owns collation identity; `IndexKey.From(DatabaseKeyWriter)` is the bridge for typed and composite keys.

This is the same design center as FoundationDB tuples and MySQL/InnoDB memcmp-able keys: one dumb, fast comparator at the bottom, all type intelligence pushed to encoding.

`IndexKey.FromString(value, collation)` delegates to the shared writer. `Binary`,
`CaseInsensitive`, and `CaseAccentInsensitive` produce deterministic transformed
UTF-8 keys. Equivalent spellings have identical bytes, equality, content hashes,
and unique-lock identities; original spelling never breaks a collation tie.
The owning model resolves index collation and seek eligibility. The B+Tree itself
continues to compare raw bytes.

## The B+Tree implementation

The page refusal fixture recomputes valid storage format 7 checksums after rewriting
node bodies (#1160). It uses the public BCL CRC-32C primitive in test code, so format tests
reach the B-tree format fence without disabling page integrity checks or granting access
to storage internals.

All newly allocated root and split pages carry their object's identity in the storage header
(#1443). Storage sets the tag after first touch, so recovery applies it only on commit.
The storage owner directory for index pages is separate from its row directory. SQL's deferred
table reclamation uses these tags to free complete retired trees, including trees committed
before registration failed. Once the reader horizon passes and the identity is unreachable,
no traversal or tree-wide latch is needed. SQL format 11 requires this tagging, with no
upgrade reader. Standalone DROP INDEX removes the registration and reclaims
its own physical owner after the model's reader horizon.

`BTreeIndexManager.Create(options)` composes B+Trees over `PageType.Index` pages —
one node per page, a sorted offset directory with entry data growing from the body
end, key capacity capped (`BTreeIndex.MaxKeyLength` = 1,024 bytes) so a node always holds several
entries and splits stay correct. This public constant on the existing concrete type is the
single write-key limit used by Indexing and model preflight validation, including SQL.
It counts encoded components, NULL markers and collation transforms; entry-reference and
version tiebreakers are separate. Both insertion paths accept 1,024 bytes and reject 1,025.

- **Every page mutation rides the owning storage transaction** through the storage
  layer's `OpenPageForWrite`/`AllocatePageForWrite` — a full page image on a page's first
  change since BEGIN, byte-range deltas at commit (#1253), and an
  in-memory pre-image for rollback. That is the whole crash story: a crash mid-split reverts
  to the consistent pre-transaction tree; committed splits replay from the journal
  (the crash suites prove both). `BTreeIndexManagerOptions.TransactionSource`, a
  per-engine delegate, is how the engine pairs logical transaction contexts with their
  storage transactions ("Resolving the storage transaction", below).
- **MVCC entries, tombstone deletes.** Leaf entries carry writer and deleter
  sequence stamps. Snapshot reads require a visible writer and an absent or invisible
  deleter. A stored version scan returns both stamps. A delete stamps an entry and never
  removes it, so old snapshots keep seeing it. An aborted deleter's stamp reverts physically
  with its page image. The sweep and the queue remove safe dead entries and unlink empty leaves.
  A unique insert also prunes its key's history (#1195).
- **Uniqueness checks the latest state.** Two transactions that began before each other's commits
  could both pass a snapshot check. Inserts and deletes on unique trees first lock the key. A live
  entry anywhere in its run means the key is occupied, even during a replacement under a row lock.
- **A key can be free while a snapshot still shows it.** Another transaction deleted the entry after
  a transaction took its snapshot. An insert is correct in the latest state then, but a transaction
  that goes on reading through that snapshot would see two entries of one unique key. Such a caller
  passes its snapshot as `heldSnapshot`. The check then refuses the insert with
  `IndexUniqueViolationException` and names the transaction that deleted the entry in `Deleter`. It
  looks at the whole run of the key first, so a live entry is the plain violation (`Deleter` is
  `None`). The check walks the run in any case, and only a deleted entry costs one more comparison.
  Pruning keeps every entry that a snapshot in use shows, so the entry is there. A caller whose next
  statement reads through a new snapshot passes none.
- **Concurrency (MVP): a tree-level reader/writer latch.** Writers exclusive;
  cursors copy bounded batches under the read latch, so no
  latch is held across awaits and readers never see a torn structure. The latch is
  the storage's `StoragePageLatch`, and every page write passes it to the storage,
  so a storage transaction's rollback restores the tree's pages under it too
  (#1371, "A rollback restores the tree under its latch", below). Lock
  coupling / latch-per-node is a measured-need follow-up. The argument that the
  entry order below keeps this protocol correct is under "Concurrency and
  recovery".
- **The root page never moves.** A root split copies the root's contents to a new
  page and rewrites the root in place as an internal node over that page and the
  new sibling (SQLite's balance-deeper). The root id a catalog registered when the
  tree was created therefore stays valid: a rolled-back split reverts the root
  page from its pre-image like any other page, and a crash between a committed
  split and the catalog's next persistence point loses nothing. (A moving root
  left the in-memory root pointing at an unallocated page after a statement
  bracket rolled a root split back, and a persisted registration one checkpoint
  stale.) The fixed root is also where the tree's page format is checked (below).
- **Directory persistence belongs to the catalog.** The manager keeps an in-memory
  directory and exports `BTreeIndexRegistration`s (`BTreeIndexManager.ExportRegistrations`); the model
  catalog persists them and re-attaches on open (`ExistingIndexes`). Since the
  root page stays put, a registration changes only through index DDL; the
  catalogs' re-export at their persistence points remains as a backstop and
  normally finds nothing to write. A drop detaches the tree from the directory. The engine
  releases its pages after the last snapshot that can see it ends.

### Incremental, cancellable cursors (#1542)

`OpenCursor` filters entries through the caller's snapshot. `OpenVersionCursor` returns every
version still stored in the range, including ended versions, writes and deletions by running
transactions and effects awaiting undo. It takes no snapshot. Cleanup can remove a version
that no snapshot can see, so the scan may or may not find it.

An index builder can copy each row's stamps so older snapshots can read through the new index.
A commit check can find a version its own transaction ended. The caller must hold a lock
that excludes other writers from the scanned range for the entire enumeration, such as the
table's exclusive lock for a build. The tree read latch protects only one batch.

Both cursors copy their bounds without reading a page. A bound includes or excludes all
versions of its key. Results follow key, reference, writer and step order, reversed as a
whole for a reverse scan. Each `MoveNextAsync` completes synchronously. It checks the opening
and move tokens even for a buffered result. A refill takes the tree read latch, descends once
and follows `NextLeaf` or `PrevLeaf`. It consumes the first leaf under the pin acquired during
descent. Every pin and the latch are released before a result reaches the caller.

- The first nonempty batch holds one result. This bounds Graph's incident-type probe. A
  look ahead checks the next key, even across a leaf boundary, so a point range can finish
  with one descent.
- The second batch stops at 64 results or at the end of the leaf that takes its
  keys and payloads to 32 KiB. A short read pays for the descriptors it needs.
- Subsequent batches finish the leaf that takes them to 64 results or 32 KiB.
  They can start or finish partway through a leaf at a range bound. Up to 63 results can
  precede the final leaf. That leaf contributes less than 8 KiB, so the batch owns less
  than 40 KiB of key and payload bytes. A leaf holds at most 288 entries, even with empty
  keys. The descriptor array has at most 351 slots.
- Invisible entries count toward the work limit. The first two batches and a test override
  yield at 256 examined entries. A whole-leaf batch checks the same threshold at the end
  of each leaf, so it examines at most 255 plus one leaf. This also bounds a sparse scan
  that finds only a few results. Each nonempty leaf contributes at least one examination
  except for an exhausted starting leaf and a possible one-key look ahead. An empty leaf
  ends the hold. Cancellation is checked at each page and each examination.

For a bounded scan the far key of a leaf can prove that the entire remaining fragment is
in range. Otherwise a lower-bound search finds the stop slot, with the appropriate key
inclusivity. The one-result probe can decide from the first two keys. The shared sizing pass
keeps selected offsets on the stack. For a snapshot it checks each consecutive run of a
writer once per leaf and each nonzero deleter separately. For a stored version scan it
accepts every entry. One exact array per contributing leaf holds each selected key immediately
followed by its payload, in scan order. Reusable 24-byte descriptors hold the array, slice
offsets, lengths and entry references. The byte arrays are never pooled or overwritten.
Keeping a slice retains that leaf's selected bytes.

With `versions: true`, a snapshot cursor keeps a separate reusable array of writer and step
pairs. `CurrentVersion` throws when the caller omits the option. Callers can collect versions
with their targets, lock the rows and check the versions again. A stored version cursor always
provides `CurrentVersion` and keeps the deleters in a second reusable array. `CurrentDeleter`
gives the ending transaction or `TransactionSequence.None` for a live version. It throws on
every snapshot cursor.

After a batch drains, the next descent starts strictly after (before for reverse) the last
examined (key, reference, writer, step) identity, even when versions were omitted or the last entry
was invisible. A visible continuation shares its key with the leaf array.
A dead run copies at most one invisible key per hold. An exhausted starting leaf leads
straight to its neighbor under the latch. When undo leaves a chain empty, the first empty
leaf can advance by a copied ancestor separator, inclusive forward and exclusive reverse.
An empty leaf after progress ends the batch at the last examined identity. The separator
remains a valid bound after its source entry disappears. A split, prune or rollback can
move entries or recycle a page between holds. No physical position survives a hold.
Entries erased before the next refill are skipped. Insertions beyond the position in scan
order can be returned. Entries at or behind it cannot repeat. A scan with b batches and
height h costs O(b h + visited leaf pages).

Latch identity belongs to the physical tree, not its replaceable manager. An Indexing-owned
weak registry keys latches by storage instance and fixed root page, retaining them for the
storage's lifetime, including failed DDL and root-page reuse. Reattachment format checks,
surviving cursors, replacement writers and physical rollback therefore use the same latch.
No public member or shipped-assembly visibility grant is needed. A deterministic page-clear
probe verifies the failed-apply/reattach/rewrite interleaving. Seeded differential tests mutate
at every batch boundary with batch sizes 1, 2 and 64, both directions and all bound inclusivity
combinations. Tests include 600 versions with repeated references and 610 steps of one writer.

The latch order is transaction/key locks, tree latch, then storage page pin/pool monitor.
A cursor takes no transaction lock and never awaits under its latch. The token overload of
`StoragePageLatch` observes cancellation while waiting for a writer. A failed move releases
the batch and disposes the cursor. Disposal is idempotent and drops the bounds, snapshot,
continuation and descriptors. Current values are invalid before the first move, after
exhaustion and after disposal. Retained `CurrentKey` and `CurrentPayload` slices remain valid.
A cursor supports one reader. Concurrent moves and disposal are unsupported.

For `OpenCursor`, the caller retains the snapshot pin for the entire enumeration. The cursor
does not create a second kernel transaction or extend a statement's lifetime. Pruning respects
that same horizon before removing snapshot-visible entries. Physical page rollback remains
the owner-selected default (#1393): continuation is by logical identity, with no statement stamps,
logical-only page rollback, new interface or visibility grant.

Entries carry the transaction stamp, so the snapshot owner must not mutate the scanned index while
enumerating. SQL UPDATE/DELETE already collect all targets before apply, retaining Halloween
protection. KV GET/EXISTS/SCAN, Documents index reads/unique probes, and Graph property, label and
adjacency scans perform no index mutation during enumeration; their writes apply afterward.
Future consumers must preserve this rule.

The deterministic million-key regression opens without page visits, consumes ten results in both
directions, and bounds page visits and examined entries independently of the selected range size.
Allocation uses the minimum of three rounds comparing 10,000-key and million-key ranges. Tests
also cover duplicate runs, writer ties, erased continuations, empty leaves, old snapshots,
rollback-restored roots, cancellation while blocked/buffered/scanning, corruption, early disposal,
and a nonparallel split/commit/purge race that requires overlap counters. Official SF10 digest
verification remains the external hardening gate, not a local benchmark claim.

### Type shape: sealed types, no interfaces (#1258)

The B+Tree public types follow the
[Database type-shape rules](../../../../.claude/rules/database-area.md#type-shape).

- **`BTreeIndex`** (was `IIndex` over an internal class) and **`BTreeCursor`** (was
  `IIndexCursor`, returned by `BTreeIndex.OpenCursor`) are sealed public types with internal
  constructors, moved out of `Internal/`. Every per-entry call is direct.
- **`BTreeIndexManager`** is one sealed type for the manager and the registry: it absorbed the
  static factory of the same name (`Create`, `FormatVersion`, `EnsureFormat`), the
  `IIndexManager` and `IIndexRegistry` interfaces and their internal implementation, so a
  catalog calls `ExportRegistrations()` without casting.
- **`BTreeRecordVersionIndex`** derives from the Transactions `RecordVersionIndex` base (the
  shared undo binding, below). It has no public constructor: the Sql and KeyValuePair executors
  that bind their indexes build it with `BTreeRecordVersionIndex.Create(index)` (rule 1, owner
  decision 27 of 2026-10-06), which refuses a null index.

### Resolving the storage transaction

An index mutation takes the logical `TransactionContext` and must write its pages inside the
storage transaction the engine paired with it — the statement bracket the coordinator owns.
`BTreeIndexManagerOptions.TransactionSource` is a delegate,
`Func<TransactionContext, StorageTransaction>`, that the engine supplies; each engine passes a
method over `TransactionCoordinator.TryGetStorageTransaction` that throws in its own vocabulary
when no bracket is paired:

| Engine | Resolver | Throws when no bracket exists |
|---|---|---|
| Sql | `SqlDatabase.ResolveStatementBracket` | `DatabaseException` "Transaction {seq} has no statement bracket applying on this database." |
| KeyValuePair | `KeyValueDatabase.ResolveStatementBracket` | the same `DatabaseException` |
| Documents | `DocumentCatalog.ResolveStatementBracket` | `InvalidOperationException` "Index mutation requires a shared statement bracket." |
| Graph | `GraphStore.ResolveStatementBracket` | `InvalidOperationException` "Graph index mutation requires a shared statement bracket." |

A delegate rather than a type keeps each engine's exception: `DatabaseException` lives in the
area root, which this child root may never reference, and the coordinator is not injected into
Indexing. Until #1258 the seam was the `IStorageTransactionSource` interface, and each engine
carried a private wrapper class implementing it; the wrappers became the methods above,
with the same messages. The test harness passes its own pairing table's lookup.

### Entry order: `(key, entry reference, writer, step)` (#1194)

`BTreeEntryOrder` compares the key as unsigned bytes, then the reference, writer and step as
unsigned integers. A duplicate identity raises `IndexException`. Deleter and payload take no
part in ordering. Stamping a deleter or clearing it leaves the entry in place.

A reference has at most one live entry under a key and at most one visible to a given snapshot.
The writer's sequence records when the transaction began. It does not determine commit order.
Transaction 5 can replace a row after transaction 9 commits. Its live entry then precedes the
dead entry by 9. Visibility requires a visible writer and a zero or invisible deleter. In a
version chain the writer of each successor deletes its predecessor. A snapshot that sees this
writer sees both effects together, including every step of its own transaction.

SQL, Documents, Graph and KeyValuePair use a record location as the reference. Each version
has its own slot and step zero. The writer distinguishes a reused slot from a dead entry still
waiting for pruning. A physical dictionary entry has writer, step and deleter zero.

### Rows in a tree

A row number is an unsigned 64-bit reference assigned once by the caller at insertion. It stays
with the row through updates and key changes. The primary tree can hold the whole row as its
payload. A secondary tree can hold the primary key. Both entries carry the version of the row
that created them. A row number, writer and step identify a row version across the table.

`BTreeEntryVersion.Next(writer)` starts at zero for a different writer and increments the step
with checked arithmetic for the same writer. The caller supplies that step to every tree it
changes. When a column goes from a to b to a, the two a entries need distinct steps and the tree
under a cannot tell what happened under b. A change of key deletes the old mapping and inserts
the next version at the new key with the same row number.

The caller holds the row lock for writes and latest-state row reads. Inserts and deletes on
unique trees also take the key lock. Acquire required locks before entering a statement apply
gate and retain them to transaction end. Snapshot reads keep their snapshot pin. A statement
that collects targets before locking compares the collected versions under the row locks.

`ReplaceAsync` keeps the key occupied by the same row through commit or rollback. It needs no
key lock or uniqueness check. One write latch covers the descent to the new identity, the
backward search for the live version and both changes. A lower writer can put the new position
before the end of the run. The leaf links lead to that end and back without a second descent.
A missing live version or duplicate identity raises `IndexException` before the first write.

A fitting replacement changes the old eight-byte deleter, the new entry and the directory,
including its count and data start. Otherwise the leaf first reclaims orphaned bytes, then
tries the same safe pruning threshold as a full insert, even on a nonunique tree. The live
version still has a zero deleter during pruning. If the leaf still lacks room, the split stages
both versions in their final order. A separate source leaf stays pinned for write until the
insert succeeds. The prune queue gets the same hint as for a delete. The operation returns
the replaced version so the caller can record its deletion followed by the new creation.

`TryReadVisible` reads the visible entry for a unique key or for a key and row number.
`TryReadLive` reads the latest live entry for a key and row number under the caller's row lock.
Both return an owned copy of just the payload, together with the reference and version.
For a key and row number, `TryFindVisible` and `TryFindLive` return just the writer and step.
`BTreeEntryUndo` appends the creating writer and step to the encoded key of each effect.
The ledger copies those bytes at registration. Undo erases exactly the new entry and then
clears the deleter of the old entry if the stamp still matches. Missing entries are harmless.

### Separators keep the tiebreaker they need (suffix truncation)

A leaf split builds its separator from the last entry that stays left and the
first entry on the right in the final order. Either may be the incoming entry.
`BuildSeparator` keeps only the attributes needed to separate these two entries.

| The two entries differ in | The separator keeps | Tiebreaker bits |
|---|---|---|
| their keys | the right key's bytes up to and including the first byte that differs | 0 |
| their references only | the key and the right entry's reference | 1 |
| their writers | the key, the reference and the right entry's writer | 2 |
| only their steps | all four attributes of the right entry | 3 |

An attribute the separator does not keep reads as minus infinity, so the separator
`s` satisfies `lastLeft < s <= firstRight`: a strict upper bound of everything left
of it and a lower bound of its child. PostgreSQL keeps the mirror-image bound, a
non-strict upper bound for the left page built from lastleft's TID
(`nbtutils.c:771-778`, `:783-798`); this tree keeps the right-hand bound its
separators require. Attribute truncation follows `_bt_truncate` and
`_bt_keep_natts` (`nbtutils.c:692-760`, `:837-898`). PostgreSQL truncates whole
attributes only, and its README notes that truncating inside a variable-length
attribute "would be straightforward" (`README:839-856`): an `IndexKey` is one
unsigned byte string whose earlier bytes always decide, the "prefix property"
Bayer and Unterauer's simple prefix B-tree needs, so the key is truncated by byte.
Separators are strictly ordered on their level. Every split checks that order.

The separator comparison uses the average internal entry including its directory slot
(Release, 2026-10-02).

| Workload | Baseline (format 1) | Full key + reference + writer always | Tiebreaker truncation only (PostgreSQL) | Tiebreaker and key bytes (shipped) |
|---|---|---|---|---|
| 100,000 distinct INT keys, random order | fan-out 187, 17 B, height 3 | 112.6, 33 B, 3 | 187, 17 B, 3 | 186, 17 B, 3 |
| 100,000 rows over 997 INT keys | 182.3, 17 B, 3 | 109.8, 33 B, 3 | 182.3, 24.3 B, 3 | 182.3, 24.3 B, 3 |
| 100,000 rows over 10 INT keys | 272.7, 17 B, 3 | 164.0, 33 B, 3 | 164.0, 25 B, 3 | 164.0, 25 B, 3 |
| 50,000 distinct 64-byte keys, random order | 82.8, 76 B, 3 | 49.1, 92 B, 3 | 82.8, 76 B, 3 | 166.8, 20 B, 3 |
| 5,000 equal 1,024-byte keys | 4.0, 1,036 B, 6 | 4.0, 1,052 B, 6 | 4.0, 1,044 B, 6 | 4.0, 1,044 B, 6 |

Keeping the tiebreaker everywhere would cost 40% of the fan-out of every index with
short distinct keys; truncating it costs nothing there, and only separators inside
a duplicate run pay the 8-byte reference (the 10-key row). Byte truncation doubles
the fan-out of long distinct keys. Heights are equal at these sizes; at 10 million
INT keys (about 56,000 leaves) a fan-out of 187 needs three internal levels and one
of 113 still three, but long keys and larger trees reach the next level sooner
without truncation.

### Lookups descend to their entry

Every descent takes, at each internal node, the child of the last separator not
greater than the search position (`FindChildSlot`) — PostgreSQL's `_bt_binsrch` over
pivots, with `_bt_compare` reading truncated attributes as minus infinity
(`nbtsearch.c:346-420`, `:795-860`). A search names as much of the identity as it
knows:

| Operation | Search position | Work |
|---|---|---|
| Insert and build path | `(key, reference, writer, step)` | one descent |
| Erase or clear a named version | `(key, reference, writer, step)` | one descent and an exact comparison |
| Delete and clear by deleter alone | after the reference | one descent and a backward search by stamp |
| Live or snapshot row lookup | after the key or reference | one descent and a backward search |
| Replace | full new identity | one descent and a search for the live version |
| Equality and inclusive range seek | `(key, -inf)` | one descent, then the range's entries |
| Exclusive range start | `(key, +inf)` | one descent, then the range's entries |
| Unique insert and its check (#1239) | full identity | one descent and a check around the insertion leaf |

A full name lands on the only leaf that can hold it. A missing entry on an exact undo ends the
search. A partial name can land on a leaf beside the run. `AfterReference` uses the next unsigned
reference with writer and step absent, or `(key, +inf)` for the largest reference. A backward
walk starts just below that bound and follows previous links, including through leaves emptied
by undo. It stops at the first matching stamp or a different key or reference. Often the last
entry matches, but a search can examine the whole run.

**Delete matches by stamps (#1370).** Delete tombstones
the reference's live entry (deleter stamp zero), whoever wrote it. The caller's write
locks decide the record version the reference names, and the caller has checked that
version's stamps under them, so the live entry's writer is decided, committed or the
caller itself, and the entry is that version's. KeyValuePair's key lock and the
Documents and Graph database writer lock exclude every other writer of the version
outright. Sql takes no row lock on a version it creates, so its row lock does not
exclude a version's creator: a Sql statement deletes rows it found through its
snapshot, whose writers are committed or itself, and rows a cascade found below them,
whose writers the parent-row lock of its referential protocol decides. The one case
that lock misses, a parent version a committed transaction has since replaced, fails
the statement before any row found below that version is deleted: the cascade's
snapshot check, or the phase-two latest-version check on the stale version, which
precedes its descendants in the pre-order deletion set.

The unique check must prove no live version exists anywhere in the key's retained
history. Insert descends by full identity once, checks that leaf's matching entries
and any adjoining leaves containing the key, removes safely dead entries, and reuses the
adjusted insertion slot (#1195, #1239). A standalone latest-live lookup starts after
its key under a read latch. A snapshot pin can retain a long history, so the
uniqueness proof remains proportional to that retained history; it checks cancellation
per entry. With no old reader, opportunistic removal bounds repeated hot-key updates.

The unique insert holds the key lock then the tree write latch. Pruning joins
the caller's statement bracket, so a refused or canceled statement restores all of it.
Splits use the cached child slots to prepare the ancestor changes. The incoming
entry goes into the selected half before publication, without another root descent.
The split policy is described below. PostgreSQL's cached insertion
state is the reference (`src/backend/access/nbtree/nbtinsert.c:118-124`, `:170`, `:213`,
`:258-264`); Cohesion's full-identity descent checks both sides of its insertion leaf
because reference, writer and step are part of its order.

**Measured hot-key work (#1195).** A 20,000-autocommit-update SQL workload with
background maintenance disabled examines 687.9258 / 101,108.4766 entry-directory slots
per update in the first/last 256 updates before the fix (146.9759× growth), versus
27.9688 / 28.0195 after (1.0018×). The guard requires positive counts and less than
2× growth, plus the final value. This replaces the issue's timing guard with deterministic
physical work. Disabling opportunistic removal fails at 127.4697× growth; restoration passes.

### Applying a set of changes

A caller collects changes for one tree in a `BTreeChangeSet`. The set copies the keys and
payloads into a byte array. A 40-byte change holds a key prefix, reference, offsets, lengths,
step and deleted writer. A delete uses the step for its result. A separate negative payload
length distinguishes a marked physical mapping with writer zero from a miss. Neither result
field affects the order of deletes. `Clear` keeps the buffers and `AllocatedBytes` includes
their spare capacity.

Change numbers follow input order. `NumberAt(position)` returns the change number at a
zero-based sorted position. Ascending input needs no sort. Otherwise the first lookup or
application sorts four-byte change numbers by the first eight key bytes as a big-endian
unsigned integer, then by full key and entry position on ties. Short prefixes end in zeros.
All inserts have the same writer.

The caller holds the row locks. For a unique tree it takes key locks before entering the
apply gate, since waiting there blocks every writer. `ApplyAsync` requests an exclusive lock
once per distinct key of its range in key order before taking the latch. Locks already held
by the transaction are granted again. Cancellation or deadlock during locking leaves every
page untouched.

Start at position zero and keep the set unchanged between calls. In each storage bracket,
call `ApplyAsync` with the current position and a positive count. It applies at least that
many changes if available and finishes the last group. A group contains one key in a unique
tree, or one key and reference otherwise. A start within a group is invalid. The returned
position starts the next range. At `Count` the loop is done and a further call does nothing.
A key can thus change hands within a single unique range, and a delete cannot encounter a
version inserted in an earlier range.

The effect is all deletes followed by all inserts. Two positions in the same sorted order
track the next delete and the next insert. Each visit descends from the root to the earlier
position. The first separator to the right looking up the path bounds the visit, including
its reference, writer and step when present. A root leaf and the rightmost path have no upper
bound. The writer opens the leaf for modification only when it finds a change to make.
It finishes the leaf's deletes and checks the prune queue once before inserting. If a fence
separates a new entry from a pending delete of its reference, or of its key on a unique tree,
the delete goes first. A delete can therefore never find an insert from the same set.

A delete whose live version may lie on a preceding leaf uses the ordinary backward search.
A unique run that may cross a leaf edge uses the ordinary check in both directions. A live
entry takes precedence over a conflict with a fixed snapshot, and safe dead versions below
the prune bound are removed. An insert without room uses the single insert's pruning,
compaction and [split](#splits). The writer then resumes at the remaining change numbers.
It releases all pins and the write latch between visits and checks cancellation. Each descent
reads fresh separators and links even if another writer split or freed a page during the pause.

After each successful call, record undo in the same bracket for positions from the start
up to but excluding the returned position. Use `NumberAt` to look up `GetKey`,
`GetEntryReference` and `GetDeletedVersion` by input number. Skip deletes that missed.
For replacements, record deletions before creations. `BTreeEntryUndo` includes the writer and
step in its ledger key so that repeated writes to a row stay distinct. Commit that bracket
before advancing. Recording future ranges would describe effects the bracket never made.
A key, reference and writer alone can also match a row from an earlier statement.

A uniqueness error identifies the first refused key in key order. Roll back the current
bracket on failure, including cancellation. Earlier committed brackets stand. The caller
can retry the same range, or use single calls to diagnose a failure in row order.

### Splits

**Acquire the entire write path before changing a live node.** A writer takes any
required key lock before the tree write latch. It opens the leaf for write and,
if present, its next neighbor, whose back link will change. Using the descent's
child slots, it opens parents from the bottom up. At each full parent it computes
the byte midpoint and promotes the same separator the split will use. Its actual
encoded size decides whether the next parent has room. The first parent with room
ends the walk. Storage page locks fail on conflict, and the writer keeps the pins
until publication finishes. It never waits for another tree latch or a key lock
while holding this latch.

The writer allocates one sibling per split level, leaf first. If the root splits,
it allocates one more page for the root's lower half. The fixed root is already
open for write. The writer packs the upper halves into the new pages and stages
each lower half in a page-sized buffer. It includes the incoming entry or grown
payload in the staged layout. Scratch space, pins and first touches are bounded
by tree height. Storage accounts for the pre-images under its usual budget.

After the final cancellation check, the first parent with room accepts the
separator, or the staged root replaces the fixed root. The writer copies the
remaining staged bodies into their pinned pages and fixes the neighbor's back
link under the same latch. No page acquisition or cancellation check interrupts
publication. A refused allocation, conflict or cancellation therefore leaves
both the original descent and the bidirectional leaf chain intact. Readers can
use the same paths while the failed bracket awaits rollback.

The writer claims every existing page on the split path before allocating
the first sibling, so a write conflict leaves no new pages behind. On failure
the writer disposes the page handles it holds. When the physical bracket rolls
back, Storage restores the parent links, reclaims the new split pages and
returns their ids under the tree latch. A split in a committed statement stays
linked if the user later rolls back the logical transaction.

- **Locality follows entry references within a duplicate run.** Ascending references
  append at the end of the run. Out-of-order references can touch many leaves. Storage
  takes a pre-image on the first write to each page in a transaction and records its
  changed bytes at commit. A run larger than the buffer pool can also require repeated
  page reads. SQL row locations grow within a page and follow the free-space map when
  the table takes another page.
- **A split attaches its new node by position.** The insert's descent records the
  child slot it took at every level, and the new right half goes directly after the
  node that split, so the child order always equals the leaf chain. (With unique
  separators the slot always agrees with the separator's value; the order check
  confirms it.)
- **Internal nodes split by bytes.** Internal entries range from 11 bytes (a
  separator truncated to one key byte) to 1,054 bytes (a 1,024-byte key with all
  three tiebreakers). The promoted separator is the
  first at which the entries before it would exceed half the node, so both halves
  keep room for the largest separator.
- **A leaf splits in its final order.** `SplitEntries` reads the incoming entry at
  its sorted slot. A physical payload change skips the displaced entry. A row
  replacement keeps the old entry and stages its deleter. Every other position
  reads directly from the original leaf. The cut, the separator check and the two
  staged copies use that same order. Orphaned data has no slot and contributes no
  bytes. The cut itself determines which side receives the incoming entry.
- **An append leaves the entire page on the left.** The last leaf of the tree qualifies
  when the incoming slot follows every existing entry. On another leaf, equality with
  the first key then proves every key is the incoming key. `IsEndOfRun` checks that
  the nearest upper ancestor separator has a strictly greater key. An equal-key fence
  permits more duplicates to the right. An interior insertion or physical payload change uses
  the byte midpoint. This follows the rightmost and single-value strategies in
  PostgreSQL's `nbtsplitloc.c:287-292,971,987-1033`.
- **Both halves fit.** `ChooseLeafSplit` grows the lighter half from its end, counting
  the entry data and directory slot. The last item goes to the lighter side, minimizing
  the absolute difference. On a tie the side containing the insertion takes the extra
  item. This keeps the boundary between the same existing entries for equal-size rows.
  Equivalently, the cut is the nearest boundary to the byte midpoint. For an 8,032-byte
  budget and a maximum 4,016-byte footprint, the total is at most 12,048. The nearest
  cut misses the midpoint by at most half an entry, so neither half exceeds
  6,024 + 2,008 = 8,032 bytes. The same proof applies to all 8,064 physical bytes,
  including a leaf filled past the admission budget. With at most 4,016 stored bytes per
  entry, the larger half takes at most (8,064 + 4,016) / 2 + 2,008 = 8,048 bytes.
  A split requires more than one leaf's room after compaction so neither half is empty.
- **Order and room are checked in every build.** A leaf split fails unless its separator
  falls strictly after the last entry kept left and at or before the first entry
  on the right. Every separator written into a parent must be strictly between
  its neighbours. Each entry needs room in the half that takes it. The checks run
  before publication, including on the selected half of a split parent. A violation
  raises `IndexException` while the live nodes still contain their original entries.

### Update workloads after sequential loads

A full sequential load gives later inserts little headroom. Adding a second reference to
each key can split a freshly packed leaf even if the new reference is small. The table
counts leaves for 5,000 keys and then 5,000 more references, without pruning. Key sizes
include the encoding. `BTreeShapeTests` uses seed 1196 for the load and 1197 for shuffled
updates.

| Key bytes / entries per leaf | Load order | Load leaves | After random updates | After ascending updates |
|---|---|---|---|---|
| 1,024 / 7 | ascending | 715 | 2,034 | 2,143 |
| 500 / 15 | ascending | 334 | 972 | 1,000 |
| 52 / 100 | ascending | 50 | 100 | 100 |
| 1,024 / 7 | random | 978 | 2,092 | 2,297 |
| 500 / 15 | random | 478 | 997 | 1,106 |
| 52 / 100 | random | 70 | 139 | 139 |

For 5,000 ordered 1,024-byte keys the load uses 715 leaves at 91.228% fill. Ascending
distinct keys give height three and a single duplicate run gives height six. A mixed
leaf with a higher key keeps splitting at the midpoint. A single-value run bounded
by a higher fence packs seven entries on each completed leaf. Across seeds 1196, 77
and 42, shuffled distinct keys use 2,951 leaves and shuffled pairs use 3,028.

### Page format 4 and the format gate

The node layout of every index page (offsets relative to the page body, after the
storage layer's 96-byte page header):

| Offset | Field |
|---|---|
| 0 | `u16` magic `"BT"` (`0x5442`) |
| 2 | `u8` page format version, `4` |
| 3 | `u8` kind: 1 leaf, 2 internal |
| 4 | `u16` entry count |
| 6 | `u16` data start: entry data grows down from the body end |
| 8 / 16 | `i64` next / previous leaf (`-1` for none) |
| 24 | `i64` leftmost child (internal nodes) |
| 32 | `u16` directory of entry offsets, in entry order |

A leaf entry stores `[u16 key length | hasStep << 14 | hasPayload << 15][key]` followed by
`[u64 reference][u64 writer][u64 deleter][u32 step]?[u16 payload length]?[payload]?`.
A zero step takes no bytes. A nonzero step moves the payload length and bytes forward by four.
An empty payload has no length field. All four flag combinations can share one page.

An internal entry stores `[u16 key length | tiebreaker << 14][key][u64 reference]?`
followed by `[u64 writer]?[u32 step]?[i64 child]`. The high two bits count the retained
tiebreakers. Missing attributes read as minus infinity, including a missing step before step
zero. Plus infinity exists only in search keys.

The tree that a separator and its children form, for a key `'k'` whose run spans
three leaves with a key fence, a reference fence and a writer fence.

```mermaid
flowchart TD
    Root["internal root: 'c' · ('k', ref 40) · ('k', ref 40, writer 12)"]
    L1["leaf: ('a', 5, w3) … ('b', 9, w3)"]
    L2["leaf: ('c', 1, w4) … ('k', 31, w7)"]
    L3["leaf: ('k', 40, w3) ('k', 40, w9)"]
    L4["leaf: ('k', 40, w12) ('k', 77, w2) …"]
    Root -->|"leftmost"| L1
    Root -->|"'c', no tiebreaker"| L2
    Root -->|"('k', 40), reference"| L3
    Root -->|"('k', 40, 12), writer"| L4
    L1 -->|"next leaf"| L2
    L2 -->|"next leaf"| L3
    L3 -->|"next leaf"| L4
```

The root holds three separators. `'c'` keeps one key byte and no tiebreaker,
because the entries either side of it differ in their keys; `('k', ref 40)` keeps the
reference, because its neighbours share the key `'k'`; `('k', ref 40, writer 12)`
keeps the writer, because its neighbours are two versions of the same reference.
Each separator points at the leaf whose entries start at or after it, and the leaves
link left to right.

**This package owns the format and checks it once per tree, at attach** —
PostgreSQL's metapage test (`btm_magic` and `btm_version`, `nbtpage.c:155-168`;
`BTREE_MAGIC`/`BTREE_VERSION`, `nbtree.h:150-151`) moved onto the root page, which
never moves and from which one engine wrote the whole tree. `BTreeIndexManager.Create`
reads every registered root before it attaches any tree, and a root in any other
format refuses the attach with `IndexFormatException`, whose message starts with
`CK06101` and names the index, the format found and the one supported ("uses
B-tree page format 3, but this engine supports only format 4", with the export,
drop and recreate remedy and #1152), or says the root is no B-tree page at all.
`BTreeIndexManager.EnsureFormat(storage, registrations)` makes the same check alone,
writing nothing, for a model whose open recovers its record space before it attaches
its trees. Every node read after attach also checks the magic and version, like
PostgreSQL's `_bt_checkpage` (`nbtpage.c:782-811`); a page that fails is damage, and
the operation fails with `IndexCorruptionException` (`CK06102`, PostgreSQL's
`ERRCODE_INDEX_CORRUPTED`). There is no upgrade path (owner decision of 2026-10-02;
upgrades are #1152). How each model surfaces the refusal:

| Model | Where its open checks | Error |
|---|---|---|
| SQL | SQL checks the kind-8 marker for the current format 57 and the tree roots in the recovered view, before the first write. | `SqlDataStorageFormatException` reports CS06041 for a version mismatch and includes CK06101 for an incompatible tree. |
| Key-value | The entry-space marker requires version 5. Attachment checks the primary tree before recovery. | `DatabaseException` reports CV06107 for a version mismatch and CK06101 for an incompatible tree. |
| Document | `DocumentCatalog.EnsureIndexFormat`, before the recovery scrub; the attach check again in the catalog's open | "Database 'x' cannot be opened. CK06101: …" |
| Graph | `GraphStore.EnsureIndexFormat`, before the recovery scrub; the attach check again in the store's open | the same |

When both the model marker and B-tree page stamp are old, refusal order is stable for clean
and abruptly stopped images: SQL reports CS06041, KeyValuePair CV06107, Documents CD06105,
and Graph CK06101. SQL/KeyValuePair check their catalog marker first; Documents checks catalog
headers before roots; Graph checks entity/registration and root formats before catalog v12.
Graph carries CK06101 in `DatabaseException.Diagnostics`. FormatOrderIntegrationTests in
each model repeats the open and compares every file byte (#1809, #1644).

Engines use Storage's recovered view for format checks (#1744). It applies the same commit
selection, page-image decoder and LSN-chain checks as physical recovery. Metadata, registrations and
roots pass before replay writes anything, and the open that has checked the pages then writes them
(#2277). Refusal preserves every file, including a dirty journal. Torn pages are reconstructed
before checking the tree format. Each engine has process-exit refusal and current-format recovery
tests.

**Model markers protect against incompatible readers.** SQL engines requiring marker 4
and key-value engines accepting at most entry-space marker 1 refuse the current files
before attaching a tree. Documents and Graph engines that lack the #1194 page checks
cannot reliably reject these databases and must never open them.

### Leaf payloads (#1809)

`MaxPayloadLength(keyLength)` gives the maximum for every tree. The 8,192-byte page
has a 96-byte storage header and a 32-byte node header. Admission leaves a further
32-byte margin and limits one entry to half of the resulting 8,032 bytes. The 4,016
bytes include a two-byte directory slot, a two-byte key length, 24 bytes of reference
and stamps, up to four step bytes and a two-byte payload length. Key and payload together
may occupy 3,982 bytes, of which the key may take at most 1,024. Two largest entries
fit after compaction. A leaf with one entry can always take one more after compaction.
SQL included values and inline posting lists each have their own 1,024-byte limit.

`InsertAsync` and `InsertVersionAsync` copy inputs before returning. A payload is opaque
and participates in neither comparisons nor separators. A cursor copies selected payloads
with the keys, even for a consumer that reads only references. The cursor owns one
bounded batch independently of statement budgets. Consumers that keep slices beyond
a batch must account for the shared arrays.

ReplacePayloadAsync targets the last mapping in key and reference order inside a caller-owned
physical bracket. Missing mappings return false. A nonzero writer, step or deleter is refused
with IndexException and the resource-backed message “Payload replacement requires a live
physical entry with zero writer and deleter stamps.” No new diagnostic identity is allocated.
A physical entry has writer and step zero. Its replacement becomes visible at latch
release. Rollback reverts it and a snapshot does not pin its payload. Referenced mutable
pages must share its latch to restore atomically. Inline payload bytes already live on
the latched page.
An identical replacement opens the page write handle before comparing and skips MarkDirty
when equal, so another bracket's page lock still fails with StorageTransactionException.
Opening the handle costs a page pin, mutable scope, write lock and pre-image on
first touch. It can journal a full-page image and advance the page LSN after checkpoint,
or spill the pre-image; skipping MarkDirty does not promise zero WAL. An unchanged body
needs no commit delta. An equal-length replacement overwrites only the payload in place,
with no compaction or split. A different length first tests
`needed <= FreeSpace + OrphanedLeafBytes + old`, including the old directory slot.
If the replacement requires a [split](#splits), the old entry stays on the live
leaf until the replacement and its complete separator path are ready. When the
replacement fits without a split, compaction is staged before removal. Removal,
any compacted-body copy and insertion use one write handle with no allocation,
entry-access callback or cancellation check after removal. In either case the
caller rolls back its bracket on failure.

Compaction packs one page on the stack and copies the completed body back. The free
space for insertion already reserves a directory slot. Removing an entry returns its
slot immediately and orphans only the data bytes. The compacted size counts every
surviving slot exactly once. A length-changing replacement can reclaim both the old
body and its slot. Equal-length replacements and fitting inserts touch only the
necessary bytes. A repacked page can require a nearly full-page journal delta.

For 1,024-byte keys with 1,024-byte payloads each footprint is 2,078 bytes. Three of
these and 41 short entries of 44 bytes occupy 8,038 bytes. Inserting a fourth large
entry first splits the sequence into 2 and 43 entries. Growing a leading 1,052-byte
entry alongside three large and 17 short entries gives 2 and 19. Each needs just one
separator and two leaves.

`BTreePayloadCrashTests` reopens images with stolen pages and durable WAL, after commit,
after a committed flush and after checkpoint. For both 1,024-byte payloads and the
largest payload for a 1,024-byte key it interrupts every write of replacement and
recursive splits with 0, 1 and 16 durable torn sectors. The durable commit marker
selects the expected image. Recovery purges unproven writers and restores tombstones.
Physical rollback restores even a grown root and returns the sibling pages under the
tree latch. The format gate and all model markers apply independently of payload size.

### Reading and replacing rows in memory

The keys are eight-byte integers. A load inserts one million rows of 98 bytes or 200,000
rows of 1,008 bytes in order or shuffled with seed 7. Each of five rounds replaces 200,000
random rows, 1,000 per transaction. Committed earlier rounds can be pruned. Each writer
uses step zero because it changes a given row at most once. A checkpoint follows each round.

Times are nanoseconds per operation with allocated bytes from the same observation.
The table takes the best of three alternating Release runs on a shared machine, with
tiered compilation and ReadyToRun disabled. Later updates use rounds two through five.
Reads after round five use 200,000 random keys. Undo erases the creation and clears the
prior version's deleter for 20,000 updates. Each read and undo repeats three times per run.

| Operation | 98 ordered | 98 random | 1,008 ordered | 1,008 random |
| --- | ---: | ---: | ---: | ---: |
| Pages after load | 17,036 | 24,402 | 28,716 | 39,487 |
| First replacement round | 18,473 / 14,820 | 11,754 / 7,047 | 25,096 / 19,881 | 16,402 / 7,741 |
| Later replacements | 10,341 / 6,849 | 10,508 / 7,555 | 11,733 / 6,759 | 12,375 / 7,336 |
| Pages after five rounds | 34,067 | 28,225 | 57,428 | 47,582 |
| TryReadVisible | 1,820 / 304 | 1,742 / 304 | 2,085 / 1,208 | 2,213 / 1,208 |
| TryFindVisible | 1,772 / 176 | 1,634 / 176 | 1,390 / 176 | 1,587 / 176 |
| Undo of a replacement | 8,441 / 5,752 | 9,336 / 5,957 | 9,021 / 7,372 | 10,330 / 7,143 |

The two read paths allocate the same page handles. The row read also allocates an exact
payload array, 128 bytes or 1,032 bytes including the array header and alignment. Ordered
loads fill leaves. The first update of a full page often has to split it.

In a separate instrumented run the best later rounds spent 19 to 20% of their time on the descent
and live search, 44 to 50% opening the leaf for write and 26 to 28% committing the storage bracket.
Opening the page accounted for 95 to 96% of the allocations. On first touch the bracket saves
a rollback image. The rest includes entry changes, pruning, splits and loop overhead.

### In-memory cursor measurements

The snapshot scans use eight-byte integer keys and one live version per key. The load uses
one million rows with zero or 98 payload bytes and 200,000 with 1,008 bytes. Random input uses
seed 7. The heap iterator reads records of the payload size plus 24 bytes. Page counts include
the whole storage before the heap load. Rows per page divide the input count by that page count.

The table gives nanoseconds / allocated bytes per row for scans and per request for
lookups and ranges. Load gives nanoseconds per row. These are minima from three runs
alternating engines on a shared machine. Each run measures the load once and each
read five times, in Release with tiered compilation and ReadyToRun disabled.

| Operation | 98 ordered | 98 random | Empty ordered | 1,008 ordered | 1,008 random |
| --- | ---: | ---: | ---: | ---: | ---: |
| Load | 2,070 | 12,059 | 1,318 | 8,754 | 24,169 |
| Pages | 17,036 | 24,402 | 4,489 | 28,716 | 39,487 |
| Rows per page | 58.7 | 41.0 | 222.8 | 7.0 | 5.1 |
| Heap scan | 63 / 153 | 63 / 153 | 31 / 48 | 329 / 1,064 | 338 / 1,064 |
| Forward | 62 / 108 | 86 / 110 | 22 / 9 | 318 / 1,030 | 458 / 1,034 |
| Backward | 61 / 108 | 86 / 110 | 23 / 9 | 322 / 1,030 | 430 / 1,034 |
| One by cursor | 1,719 / 729 | 1,741 / 729 | 1,297 / 624 | 2,083 / 1,639 | 2,372 / 1,641 |
| TryFindVisible | 1,400 / 176 | 1,382 / 176 | 980 / 176 | 1,284 / 176 | 1,360 / 176 |
| 10 keys | 3,332 / 2,132 | 3,538 / 2,147 | 2,737 / 1,114 | 6,096 / 11,486 | 8,136 / 11,599 |
| 50 keys | 6,341 / 7,972 | 7,488 / 8,271 | 3,850 / 2,562 | 20,741 / 55,032 | 26,475 / 54,928 |
| 500 keys | 36,799 / 62,490 | 46,642 / 62,830 | 16,058 / 15,229 | 164,585 / 519,347 | 238,380 / 521,174 |

### Concurrency and recovery

- **The tree latch protects a cursor batch or one write visit.** Each change,
  including payload replacement, undo, build and purge, holds the tree's
  write latch from its descent until its page change is done. A
  cursor holds the read latch only while it copies one bounded batch. The unique key lock
  is acquired before the latch, never while holding it, so the order key lock → tree
  latch → storage page lock stays acyclic. The row lock comes before the latch too.
  Each exact undo holds the latch through the comparison and change of its target.
  Backward walks and structural changes to the leaf links use the same latch. A reader
  therefore sees both parts of a replacement or neither. Physical
  page writes of different transactions never interleave on a leaf: engines apply
  statements one bracket at a time through the transaction coordinator's apply gate,
  and a storage page write lock held by another bracket fails fast
  (`StorageTransactionException`) instead of waiting, so no wait-for cycle can form
  with the tree latch.
- **Recovery replays pages, so it is order-agnostic.** The journal carries each page's
  full image once per checkpoint interval and the bytes each committed bracket changed
  (#1253). A crash mid-split leaves the pre-transaction tree, because no
  change of an uncommitted bracket is redone, and committed inserts, deletes and splits
  replay byte for byte in journal order. The open-time purge removes and restores
  entries in place, preserving leaf order. A separator remains a valid bound after
  its source entries disappear, as PostgreSQL's pivot tuples may hold values of tuples
  VACUUM has since removed (`README:34-38`).
- **Rollback and undo find the exact entry.** A statement's physical rollback
  restores its bracket's in-memory page pre-images. Logical undo after a multi-statement
  ROLLBACK erases by full identity and checks the deleter before clearing a tombstone.
  A row-number effect names the exact step. Record-location undo can search backward
  by deleter. A missing entry or mismatched stamp makes a repeated undo harmless.

### A rollback restores the tree under its latch (#1371)

`Storage.RollbackTransaction` applies each pre-image in place. A reader must never see
a cleared page, a partly restored directory or a restored parent pointing at a child
that still belongs to the failed split. `BTreeIndex` supplies its `StoragePageLatch` to
`OpenPageForWrite` and `AllocatePageForWrite`. Storage requires exclusive ownership
and enlists the latch in the bracket. Rollback restores unlatched pages first. It then
acquires the enlisted latches exclusively in creation order, restores all latched pages
and releases the latches before appending the rollback record.

A cursor sees the entire failed tree or the restored tree in each batch. Per-page write
locks prevent another bracket from changing those pages during the restore. Logical
continuation lets the next batch descend through either tree. `BTreeRollbackLatchTests`
checks that rollback waits for readers and that racing cursors read exactly the committed
entries. `SqlUniqueViolationRollbackRaceTests` exercises the same boundary with a failed
multi-row insert and concurrent seeks.

**A rollback also returns the pages its bracket allocated (#2143).** Under the same
latch hold, after the existing pages and the parents' links are restored, Storage restores
each page the bracket allocated to its reserved image and returns its id. The id can be
handed out again at once, to another owner or to this structure in another role. A B+Tree
can also free a committed leaf or internal page under its exclusive latch. **A reader must
discard B+Tree page positions when it releases the latch.** A tree's registered root stays
fixed. Posting and HNSW structures recycle their own committed pages while they are live.
A replacement reuses the storage for its ancestor slots under the write latch. It clears
the path before every descent. No operation follows an old path after a rollback.
Readers keep the following state between latch holds.

| Reader | Keeps between latch holds | After a returned page |
| --- | --- | --- |
| B+Tree range cursor | Last examined key, reference, writer and step or a copied separator fence | Descends from the root each batch |
| B+Tree sweep | A copy of the separator fence | Descends from the root for each leaf |
| B+Tree queue | Owner, name and full entry identity or separator | Finds the tree and descends from the root |
| Queued walk of a posting index | Owner, name, a term and a logical (reference, ordinal) position | Finds the structure and reads the dictionary value under the latch each step |
| Queued walk of an HNSW index | Owner and name | Finds the structure, whose metadata page says where the walk is |
| HNSW scan | Element addresses of queued candidates | Checks the map, the owner and the page role before it expands a retained candidate |
| HNSW undo receipt | The element address of a committed statement | A failed statement discards its ledger suffix, so no receipt names a returned page |
| HNSW prune pass | Element addresses in the metadata page | Written in the bracket they describe and read again under the write latch |
| Posting cursor and query term | A logical (reference, ordinal) position | Reads the dictionary value under the latch each batch |
| Posting leaf continuation | The leaf id and its decoded byte prefix | The decoder state is a function of the prefix alone, so equal bytes resume correctly on any page |
| Posting bulk build | The rightmost branch and the previous leaf, across chunk brackets | A failed chunk ends the build. It is never resumed |
| Sorted B-tree build | The rightmost node of each level and the previous leaf's id, across batches | A failed batch ends the build. It is never resumed |

A handle is a reader too. `BTreeIndex`, `PostingIndex` and `HnswIndex` keep the root
their creating bracket allocated. When that bracket rolls back, the caller must discard
the handle and its directory entry: Graph and Documents reopen their handles from the
restored registrations, SQL drops the unpublished directory entry, and Key-Value fails
the open.

- **No new wait cycle.** A rollback waits only for the latch's readers (a cursor holds
  one latch, briefly, and waits for nothing else while it holds it) and its writers
  (each waits for no other latch, and a page another bracket holds fails the write
  instead of waiting). Two rollbacks that enlisted the same latches in different orders
  take them in creation order, so neither holds one while it waits for the other
  (`StoragePageLatchTests`). A rollback on a thread that holds an enlisted latch
  exclusively skips it; one that holds it shared would not be able to take it, and no
  caller rolls back inside a cursor.
- **A rollback that cannot restore the pages leaves nothing to read.** The storage goes offline,
  and the latches the bracket enlisted refuse every later hold with the storage's error
  (`Database.Storage` DESIGN.md, "A page that cannot be restored takes the storage offline"). A
  cursor or a text query that waited for the rollback throws `StorageOfflineException`.
- **The root allocation is outside the latch.** `CreateRoot` runs before the tree, and
  so its latch, exists. Nothing reads the root until the tree is published, and the
  build that follows in the same bracket enlists the latch, so the rollback still holds
  it for the root.
- **The cost is on the rollback path.** A page write adds a thread-ownership check of
  the latch, a scan of the transaction's enlisted latches (one per tree it wrote) and an
  insert of the page id into the transaction's set of latched pages; the rollback takes
  one latch per tree and waits for readers already inside. Measured
  in one process on a shared machine (Release, four runs of seven interleaved rounds of
  two million calls), re-opening a page the transaction already holds cost 89.9–151.5 ns
  per call without a latch and 89.4–173.8 ns with one (round medians per run): inside the
  run-to-run spread, on a path a B-tree insert takes a few times per entry.

**Decision #1393 (owner approved 2026-10-19): keep physical index-page rollback.**
PostgreSQL never does. nbtree changes a page only under that page's buffer
content lock (`_bt_doinsert`, `src/backend/access/nbtree/nbtinsert.c:105`; readers
take a share lock on each page they read, `README:63-68`), and an aborted inserter's
tuples stay where they are: they are invisible because the heap tuple's inserting
transaction aborted, and they are marked `LP_DEAD` when a scan or a unique check finds
them dead (`_bt_killitems`, `nbtutils.c:191`; `_bt_check_unique`, `nbtinsert.c:411`,
`:677-704`), then removed by simple or bottom-up deletion or VACUUM
(`_bt_delitems_delete_check`, `nbtpage.c:1523`; `btvacuumpage`, `nbtree.c:1415`). An
abort writes nothing to the index. RavenDB's Voron does not restore pages either: a
write transaction changes private copies (`LowLevelTransaction.ModifyPage`,
`src/Voron/Impl/LowLevelTransaction.cs:533-573`) and a rollback frees them
(`Rollback`, `:1433-1465`), so readers never see an uncommitted page. Here the bracket
rollback is what makes a failed statement vanish from a transaction that continues: an
entry carries the transaction's sequence, not the statement's, so an entry left behind
by a failed statement would read as the transaction's own write, and the unique check
would count it as live. Dropping the physical rollback for index pages needs either a
statement-level stamp (PostgreSQL's subtransaction ids) or a logical statement undo
through the tree (the `EraseAsync` the transaction rollback already uses, under the
latch), and a bracket that commits its index pages while it rolls back its heap pages,
which the storage cannot do: a bracket commits or rolls back whole. Both are larger
than #1371, which closes the race inside the existing design. The accepted status quo
keeps failed statements invisible to their continuing transaction, preserves the existing
atomic heap/index WAL replay and recovery scrub, and accepts page pre-images plus tree-latch
acquisition/restoration cost. PostgreSQL's alternative avoids index undo writes but requires
heap/statement visibility machinery; Voron's alternative avoids shared-page restore races but
requires private-page ownership and publication throughout storage. Neither is adopted, so
there is no phased conversion. The latch cost is measured above; delta WAL already reduces
write amplification. The heap pages the same rollback restores are read under a pin, without a
latch, and the first version of this fix left them as they were: SQL range seeks beside
failing inserts and committing updates missed committed rows 56 to 247 times a minute,
each a row read that found its page half restored and skipped the row (#1371 review).
The storage now restores every page in one copy that a row read confirms against and
repeats when a restore overlapped it, so no row read sees a restore half done either
(`Database.Storage` DESIGN, "No reader sees a rollback's restore half done").

### Measurements (2026-10-02)

Release builds on one developer machine (12 logical cores, shared with other
workloads); the index harness storage has a 64-page buffer pool unless noted.
Before is the integration branch at `d987d7f1`. Rows marked *pinned* ran each
build in its own process on four reserved cores at high priority, alternating
builds, and report the median over every round.

| Workload | Before | After |
|---|---|---|
| `DeleteAsync` of 300 random entries of one key, 2,500-entry run (median) | 136.8 µs | 2.8 µs |
| the same, 40,000-entry run | 7,576 µs | 95.3 µs |
| the same with a 4,096-page pool, 2,500 / 40,000 entries | 14.8 / 304.7 µs | 1.5 / 40.7 µs |
| A 400-entry block from the middle of a 2,500- and a 40,000-entry run of one tree, per operation: delete | 12.1 / 6,163 µs | 4.9 / 5.7 µs |
| the same: erase | 19.9 / 6,414 µs | 1.2 / 1.3 µs |
| the same: clear-deleter | 20.9 / 6,644 µs | 1.5 / 1.2 µs |
| Delete of a reference's live version behind V dead versions of it (a reused slot), with 2,000 other references under the key, 4,096-page pool, median of nine deletes each in its own transaction (first write to the leaf included): V = 10 / 100 / 1,000 / 4,000 | 95–134 / 96–108 / 134–150 / 290–395 µs | 26 / 26 / 26 / 26 µs (five runs; single runs 25.6–42.3 µs) |
| the same: clear-deleter of the newest version's tombstone | 94–135 / 96–108 / 152–154 / 303–408 µs | 26 / 26 / 26 / 26 µs (single runs 25.3–42.7 µs) |
| SQL `ON DELETE CASCADE`, 2,000 / 8,000 / 16,000 children, separate databases | 264 / 734 / 6,176 ms; pinned rerun 134–145 / 378–496 / 2,997–3,089 ms | 83 / 476 / 426 ms; pinned rerun 36–52 / 199–281 / 222–304 ms |
| the same, 32,000 / 64,000 children | — | 966 / 1,582 ms |
| SQL cascade of 4,000 and of 16,000 children in one table, per child | 39.1 / 391.0 µs | 23.0 / 22.5 µs |
| Unique-index insert and seek, 100,000 INT keys in random order (median of three) | 10,883 inserts/s, 29,061 seeks/s | 10,818 / 28,969 (−0.6%, −0.3%) |
| the same, pinned, 18 rounds | 18,241 inserts/s, 52,135 seeks/s | 17,451 / 50,397 (−4.3%, −3.3%) |
| Unique-index insert and seek, 300,000 INT keys in ascending order, pinned, 18 rounds | 639,637 inserts/s, 1,983,214 seeks/s | 638,314 / 1,981,246 (−0.2%, −0.1%) |
| Inserts into duplicate runs: 100,000 rows over 10 INT keys, 1,000 per transaction, the engines' default 128-page pool; references in insertion order / ascending in shuffled 200-reference blocks / random | 203k–392k / 504k–524k / 411k–525k inserts/s; 816 leaves, 50% full | 198k–384k / 229k–247k / 22k–23k inserts/s; 816 / 590 / 540 leaves, 50% / 69% / 76% full |
| the same with a 4,096-page pool | 490k–503k / 387k–516k / 418k–537k inserts/s | 322k–610k / 239k–339k / 55k–58k inserts/s |
| SQL hot row: `UPDATE t SET v = v + 1 WHERE id = 2` 20,000 times under the primary key's unique index, per update in updates 1–2,500 / 7,501–10,000 / 10,001–12,500 / 17,501–20,000 | 0.55 / 1.07 / 4.19 / 8.29 ms | 0.40 / 0.97 / 3.67 / 5.98 ms |
| `SqlCascadeDeleteDepthTests`' 100,000-row self-referencing cascade (Debug, whole test, builds alternating) | 41 s, 41 s | 41 s, 42 s (unchanged) |

**CRC-32C (#1251, 2026-10-04).** Most of the per-leaf before-image cost
above was the storage layer's byte-at-a-time CRC over each 8 KiB image and page. With
CRC-32C through `BitOperations.Crc32C` the duplicate-run rows, re-measured on reserved cores
with both builds alternating (`Database.Storage` DESIGN.md, "Measurements"), read: random
references 11.6k–14.0k → 77.7k–80.6k inserts/s at the 128-page pool and 34.5k–38.4k →
109.6k–114.8k at 4,096 pages; insertion order 105k–127k → 135k–146k and 194k–239k →
348k–408k; shuffled blocks 115k–128k → 200k–261k and 113k–166k → 380k–450k. The full
before- and after-image per leaf per transaction remains (#1252, #1253).

**Page deltas (#1253, 2026-10-04).** A leaf is journaled as a full image once per
checkpoint interval, on its first change since the checkpoint, and each commit journals only the
bytes it changed. The duplicate-run rows, measured the same way (`Database.Storage` DESIGN.md,
"Measurements (#1253)", six alternating runs, the machine's other load moving rates by up to
2×), read: random references 105k–161k → 137k–245k inserts/s at the 128-page pool and 194k–265k
→ 315k–658k at 4,096 pages; insertion order 164k–258k → 148k–260k and 511k–928k → 651k–1,386k;
shuffled blocks 215k–380k → 196k–411k and 510k–954k → 483k–1,303k. The journal bytes per insert
fall from 447 / 912 / 4,491 (insertion, blocks, random) to 80 / 89 / 154. Random references now
run at 0.42–0.65 of insertion order at 4,096 pages (0.26–0.46 before) and 0.68–1.11 at 128 pages
(0.52–0.86). An index 28 times a 128-page pool, taking 100,000 random inserts with a checkpoint
every 5,000 (so most inserts first-touch their leaf since the checkpoint), journals 2,888 bytes
per insert instead of 14,402. The review's independent probe (five alternating runs, its own
code) reproduced the journal bytes and put random references at 0.67–0.81 of insertion order at
128 pages and 0.39–0.76 at 4,096, at or above one half in one run of five: #1236's "within 2× of
ascending" holds at a 128-page pool and is still partial at the 4,096-page (32 MiB) default.

The issue's own measurements of the same baseline (#1194: 124 µs and 7.2 ms per
delete; 76 ms, 442 ms and 4,526 ms per cascade) were taken on the same kind of
build; the rows above vary with the machine's other load by up to 2×, which is why
the former timing guards compared ratios (replaced by physical-work counters in #1285). The random-delete rows still grow with the run
because the storage layer journaled an 8 KiB before-image the first time a
transaction wrote a page (25–50 µs; since #1253 a pre-image in memory and a delta at commit), and
random deletes in a longer run touch more distinct leaves; the block rows hold the leaves touched constant and show the
descent itself does not grow. That before-image is also what the versions rows'
flat 26 µs is: one first write per delete. With the entry order but a reference's
versions read oldest first (#1194's first commit, `f2f9a7f2`), the same versions
deletes cost 27 / 37 / 139–141 / 289–371 µs, linear in V. The duplicate-run insert rows
are the cost described under "Splits"; the hot-row row records the historical unique-check
limit fixed by #1195 above. The 100,000-row chain has one entry per key, so #1194 does not
change its asymptotics. #1285 replaces the timing decisions with physical entry-directory reads:

- `BTreeEntryTimingTests` retains its historical name, but compares physical reads for delete,
  erase and clear-deleter in 40,000-entry and 2,500-entry runs of the same tree. Allowed growth
  remains 4×. Delete and clear-deleter with 2,048 versus 16 versions retain the 2.5× work bound.
- `SqlCascadeFanOutTests` compares four 4,000-child cascades with one 16,000-child cascade in
  the same tree, retaining the 2× work bound. It also verifies the deleted children and the
  surviving bystander. The restored Debug path performs 47.3359 versus 47.2959 reads per child,
  growth 0.9992. The duplicate-run mutant performs 4,044.3091 versus 16,044.2848 reads
  per child, growth 3.9671, and fails. No elapsed duration participates in any of these guards.

`BTreeIndex.EntryAccessed` is an internal, null-by-default observer invoked on every entry-directory
read, including sequential leaf walks. Tests isolate and restore it; the ordinary path has no
counter and no process-wide atomic. This observes physical work rather than counting calls to
an algorithm that a mutant could replace without increasing the count.
## Transactional binding

`InsertAsync`, `ReplaceAsync` and `DeleteAsync` take a `TransactionContext`. Index entries
and the data they reference follow the same MVCC rules. Recovery reads index changes and data
changes from the same journal. Insert enforces uniqueness against the latest state under the
key lock. Replace holds the key occupied and relies on the caller's row lock.

### The maintenance surfaces (model-engine consumers)

Build and undo use a physical bracket (`StorageTransaction`).

- **`InsertVersionAsync(bracket, key, reference, writer, deleter, step, payload)`** preserves
  the original version and stamps of each stored entry during an offline build. Readers
  see the same data through the new index as through a row scan. Short forms use step zero.
  The builder detects live duplicates under the object's exclusive lock. The tree checks
  each entry's full identity and refuses an identity already present.
  SQL's builder (#1444) uses the existing incremental `OpenCursor` after all inserts and
  before publication, comparing adjacent latest-state live keys. It keeps the table Exclusive
  lock through that walk; no new probe API or per-key transaction locks are needed. Cursor
  batches and one previous owned key bound duplicate-detection workspace independently of
  table size. Tombstoned entries are preserved for snapshot readers and skipped by this walk.
- **`EraseAsync` / `ClearDeleterAsync`** — the logical-undo pair: physically
  remove an aborted writer's insert; clear an aborted writer's tombstone. Both
  verify the recorded stamp before acting, so replays and stale ledgers no-op.
  Erase and versioned clear-deleter descend to a full identity. A record-location
  clear without a writer starts after the reference and reads backward. Physical removal
  drops only the directory slot; the entry bytes stay orphaned in the node until a
  rebuild reclaims them (bounded space for a rare path). An insert that finds a leaf
  full rebuilds it in place when the orphaned bytes are what stands between it and
  room, and splits only otherwise — an undo can empty a full leaf, and a split
  there would have no entries to divide.
- **`BTreeIndexManager.PurgeWritersAsync(bracket, writers)`** — the open-time
  recovery walk removes every entry of an unproven writer, including its self-deleted
  steps. On surviving entries it clears deleters from the same set. The walk is idempotent
  across the crash window. A recovered snapshot uses the remaining stamps directly.
- **`OpenCursor(TransactionSnapshot, range)`** — reads through an explicit
  snapshot, so a statement-scoped reader (per-statement snapshots under
  ReadCommitted) sees exactly the same visibility through the index as through
  its row scan.
- **`TryFindVisible(TransactionSnapshot, key)`** — the lookup of one key through an
  explicit snapshot (see "Lookup of one key and estimate of a range").
- **`IndexKey.Hash()`** — publishes the FNV-1a key-lock identity so a writer
  that must never wait inside a serialized apply scope can pre-acquire the
  unique-key lock in its own lock phase and rely on the lock manager's
  same-owner re-grant when the tree acquires it again internally.
- **`BTreeIndexManager.EnsureFormat(storage, registrations)`** — the attach-time
  page format check on its own (#1194), for an open that must refuse a database
  before its recovery writes to it.

### Shared record-version undo binding (#918)

Both bindings implement `Database.Transactions.RecordVersionIndex`. A
`BTreeRecordVersionIndex` uses the encoded key and a record location. Creation implies step
zero. The creator of a deleted record can be unknown, so undo searches for the deleter.

`BTreeEntryUndo` appends the eight-byte writer and four-byte step to the encoded key, both
little-endian. The ledger copies these bytes during registration, so the temporary buffer
returns to its pool immediately. The ledger compares the entire key when it protects an earlier
tombstone at a savepoint. The two effects of a replacement undo in reverse order, erasing the
new entry and then restoring the previous one. A rolled-back step can be reused.

Open-time purge removes every entry of an unproven writer even when that same transaction
deleted it. It clears unproven deleters on surviving entries. Pruning tests the deleter against
the safe bound independently of the entry's step.

## Entry references are opaque `ulong`s

The index maps keys to entry references the owning storage layer understands (page address, row id, node id). Making the reference generic (`BTreeIndex<TReference>`) would infect every cursor and page layout with a type parameter for zero runtime benefit — models already own both sides of the mapping. The tree compares references as unsigned integers to break ties between equal keys and never interprets them otherwise.

## Error model

`IndexException` is the package's own exception root and inherits `Exception`
directly, not the area's `DatabaseException` — this package is a child root the
area root rolls up (2026-07-13 inversion), so it must stay independently
consumable. `IndexUniqueViolationException : IndexException` is the typed
unique-violation surface; its `Deleter` tells a taken key from one that is free but still in the
caller's snapshot. `IndexFormatException : IndexException` is the typed
page-format refusal at attach (`CK06101`, with the index, its object, its root
page and the format found). `IndexCorruptionException : IndexException` is the
typed damage surface (`CK06102`, with the index, the page and the format the page
claims): a page reached inside an attached tree that is not a node of the current
format, PostgreSQL's `ERRCODE_INDEX_CORRUPTED` from `_bt_checkpage`, and the
counterpart of the storage child root's `StorageCorruptionException`. Each code
is a constant on its exception type (`ErrorCode`) and leads its message. An insert
whose `(key, reference, writer, step)` identity is already present is a caller defect and
fails with a plain `IndexException` before it changes anything. Model engines that
expose index failures on the area's error surface translate at their own boundary
and keep the code and the original exception as the inner exception. The format
refusal, the damage failure and the split invariants are also Error events of this
package's event source before they are thrown (see Diagnostics); a unique violation
and a duplicate identity are the caller's and write none.

## Relationship to `Database.Storage`

`Database.Storage` provides the *physical* substrate through `StoragePageManager` — index pages (`PageType.Index`) are allocated, pinned, and flushed like any other page and live in the same storage files. This project is the *logical* layer: structures, keys, cursors, uniqueness, and the node page format inside each index page's body. The B+Tree implementation binds the two. (An earlier string-based `IStorageIndexManager` stub in `Database.Storage` was removed during the #157 alignment — it duplicated this project's index manager (then `IIndexManager`, now `BTreeIndexManager`) at the wrong layer with no design behind it.)

## Diagnostics

The index raises its own events through one internal event source, named for the assembly:
`Assimalign.Cohesion.Database.Indexing` (`src/Internal/EventSource/IndexEventSource.cs`). Model secondary indexes use BTreeIndex. PostingIndex uses the same source for its
physical structure and dictionary. HnswIndex uses the same lifecycle, format and damage events. The `database` payload is the name of the storage whose pages hold the tree: the manager
reads it from `BTreeIndexManagerOptions.Storage`, and a tree from the storage it was attached
over, inside the enabled check. Payloads name an index by its owning object's id and its name and
a page by its id; no key, entry reference or other indexed value is ever written (event-source.md
rule 11; #1343 D8). `objectId` is written as a `long`, as every other unsigned identifier of the
area is (`transactionSequence`, `pageId`). The conventions every Database source shares are in the
area's [`DESIGN.md`](../../../../docs/resources/Database/DESIGN.md#diagnostics-one-event-source-per-assembly).

The keywords are `Splits = 0x1` and `Pruning = 0x2`. Other events check `EventKeywords.None`.

| Id | Event | Level | Keyword | Payload | Written by |
| --- | --- | --- | --- | --- | --- |
| 1 | `IndexCreated` | Verbose | — | `database`, `objectId`, `index`, `kind` | `BTreeIndexManager.CreateIndexAsync`, posting and HNSW creation after registration |
| 2 | `IndexDropped` | Verbose | — | `database`, `objectId`, `index` | B+Tree, posting and HNSW detachment |
| 3 | `IndexFormatRefused` | Error | — | `database`, `objectId`, `index`, `rootPageId`, `foundFormat` | each structure’s attach-time format check, before `IndexFormatException` (`CK06101`) |
| 4 | `IndexCorruptionDetected` | Error | — | `database`, `index`, `pageId`, `formatVersion` (what the page claims) | any operation that encounters a damaged attached tree or graph page, before `IndexCorruptionException` (`CK06102`); once per failing operation |
| 5 | `IndexInvariantViolated` | Error | — | `database`, `index`, `pageId`, `detail` (the `IndexException` message, which names pages and positions, never keys) | B-tree split checks: a leaf or internal node too small to split, a leaf out of order, a separator position out of range, a separator that would misorder its parent |
| 6 | `PageSplit` | Verbose | Splits | `database`, `index`, `pageId`, `leaf`, `entries` (before the split) | `SplitLeaf` and `SplitInternal`, and posting leaf and branch splits |
| 7 | `RootGrown` | Verbose | Splits | `database`, `index`, `rootPageId` | In-place root growth in an HNSW or posting dictionary, a standalone B-tree or a term posting tree |
| 8 | `WritersPurged` | Informational | — | `database`, `writers`, `entriesRemoved`, `durationMilliseconds` | `BTreeIndexManager.PurgeWritersAsync` with at least one writer: open-time recovery's scrub of unproven writers. Informational, as Graph's and Documents' `IndexRecoveryStart`/`Stop` are: it is Sql's and KeyValuePair's only record of index recovery on open, written once per open, never per operation |
| 9 | `LeavesPruned` | Verbose | Pruning | `database`, `leavesVisited`, `entriesRemoved`, `pagesFreed`, `leavesWaiting`, `durationMilliseconds` | `BTreePruneQueue.Run` when it visits a leaf |

The queue reads the clock only when a listener requests event 9. The page count includes
internal pages freed with the leaves. The steps through posting and HNSW indexes write no event.

A split is written as it happens, inside the statement's storage bracket: a split whose parent
insertion then fails an invariant writes `PageSplit` and then `IndexInvariantViolated`, and the
bracket's rollback takes both changes back. A root leaf's first split writes `PageSplit` for the
root page and then `RootGrown`. `WritersPurged` is timed only while a listener takes it.

**Events written under the tree latch.** `PageSplit`, `RootGrown`, `IndexInvariantViolated` and
`IndexCorruptionDetected` are written while the tree's write latch (a `ReaderWriterLockSlim`
without recursion) is held, so a listener's synchronous work runs there, as was decided for the
storage buffer pool's events. A listener must not call back into the same index.

No counters: a tree has no transition its storage does not already count (page reads and writes
are the storage source's), and a split rate would be a process-global counter on the insert path
(#1343 D6). The split and invariant checks add one `IsEnabled` test to a split, which already
writes two or three pages; no event is written on a lookup, a cursor or an insert that fits.

## Non-goals

- Full-text adoption in SQL, Documents and Graph remains future work. Model integration owns analyzer selection, input sorting, logical writer coordination and catalog publication. Spatial implementations can share the maintenance directory.
- No online index rebuild in the contract yet — DDL-blocking builds first.
- No merging of partly filled leaves or reduction of a tree's height.
- Planners own cost estimation and catalog statistics. PostingIndex exposes physical counts for #1626.
- No in-place upgrade of index pages from an older page format (#1152).

The crash suites link Storage's canonical `CrashSimulationStream`, `CrashPoint` and
`SimulatedPowerLossException` fixtures (#1270), including sector-selective torn writes;
there is no independent Indexing copy to drift from the durability model.

## AOT posture

Pure contracts and span-based value objects. No reflection. The event source writes only
strings, integers and booleans, which bind to the trim-safe `WriteEvent` overloads; a NativeAOT
application receives its events only with `<EventSourceSupport>true</EventSourceSupport>`, and
nothing depends on delivery. The assembly grants `InternalsVisibleTo` to its own test assembly
only, for the event source's tests (`src/Properties/AssemblyInfo.cs`).

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

Reference consulted: RavenDB test/StressTests/Voron/InvalidReleasesOfScratchPages.cs:39–68 and :71–103 use LongRunning stress drivers. No code was copied.

## Bounded dead-version removal (#1195)

`ValueTask<long> BTreeIndexManager.PruneAsync(TransactionSequence pruneBound,
CancellationToken cancellationToken = default)` removes entries only when the deleter is
nonzero and strictly below a proven safe snapshot bound. Callers serialize catalog changes
and physical statement rollback with the coordinator's apply gate. The coordinator supplies
the horizon; Indexing does not inspect transaction commit state or model pages.

The version purge worker sweeps at most 64 leaf pages across the directory per full pass.
It saves a directory position and a copy of the separator above the last leaf it visited.
A drop swaps the last registration into the vacated position. Each visit descends from the
root, so a split, rollback or returned page cannot invalidate the continuation (#2143).
An empty leaf consumes one page of the budget. A failed visit leaves the continuation in place.

### B+Tree leaf queue (#2312)

Each database supplies its trees with one `BTreeIndexManagerOptions.PruneQueue`. A standalone
manager can omit it. A delete reports a leaf whose dead entries occupy a quarter of the usable
page or whose last live entry it removed. Measuring scans the leaf. The delete checks at every
seventeenth position, when it completes a dead run, or when the deleted entry by itself
occupies a quarter of the page. It skips a leaf already
waiting. Undo reports an emptied leaf. Recovery reports leaves as it removes unproven writes.
A visit can report the leaf again and examines its right neighbor. The sweep finds dead ranges
even after a crash or when the queue has reached its capacity of 4,096 leaves.

The queue keeps the owner, index name, newest deleter and a search position. An entry position
includes the step. A neighbor's position can be its separator fence. The page id suppresses
duplicate reports. Under the apply gate the worker finds the live tree again
and descends from its root. A retired tree costs a lookup. A pinned leaf waits until the
bound passes its newest reported deleter. Other leaves can go ahead.

The first report to an empty queue wakes the index maintenance worker. Publishing the open
databases also wakes it. A run takes the gate at most 16 times for at most 16 leaves each.
A checkpoint pause preserves the queue. A busy page ends the run and puts the leaf at the
back without another signal. Other failures discard that hint and reach the worker. They cost
space and leave the database online. While leaves wait the worker checks again after 25 ms.
If snapshots pin all the work the delay doubles up to 800 ms.

### Queued walks of full-text and vector indexes

The 64 steps of a full purge pass are shared by every index of the database, and a pass runs once
a minute. A step takes one posting leaf or at most 16 vectors, and a vector index needs three walks.
The pass alone would need more than a day for 100,000 terms and at least five hours for 100,000
vectors. A search meets the dead entries until then.

**A posting or HNSW index waits as a whole.** Its dead entries lie anywhere: a deleted text has a
posting under each of its words, and the links to a deleted vector are in its neighbors. The
queue counts what dies in each index, in memory. The index waits once the dead entries are a tenth
of all, so a walk reads at most ten entries for each one that it removes. For a full-text index
an entry is a document. For a vector index it is an element, and an undone insert counts, because
it leaves one. The pages of a vector index do not say how many elements it has. The first walk
after the open counts them, and until then the places on the pages stand for them.

**Each walk removes what had died when it began.** It takes the bound of its first step. An index
leaves the queue once a walk has ended whose bound is above the newest deleter that was counted
when the index began to wait. The entries that died later and are below that bound are gone too.
The others count for the next walk.

**A posting index has two walks, a vector index has one.** The queue keeps its own place in a
posting index. The purge pass keeps another, so neither moves the other, and the queue goes on
where it was when a model attaches the index again after a failed statement. The place in a vector
index is in its metadata page, with the bound. The queue and the purge pass move it together, and
a crash continues there. A walk that the purge pass began with an older bound does not end the wait.

**Writes do not hold a walk up.** A walk of a posting index looks each term up again, and one of a
vector index goes on beside inserts and deletes, as described under Maintenance, work and caller
memory.

**Leaves and walks take turns.** Every second hold of the gate continues a walk with 16 steps of a
full-text index or one step of a vector index. That step visits at most 16 vectors and ends after
four searches for new links, because writers of the index wait for it. As for leaves, the commits
do not wait for a flush. A busy page or a checkpoint keeps the index in the queue. Another failure
and a dropped index remove it.

**A restart forgets the counts.** What was dead before waits for the purge pass, or for the
deletes after it to reach a tenth.

PostgreSQL's autovacuum visits every index of a table once a fifth of its rows is dead
(`autovacuum_vacuum_scale_factor`, 0.2 by default). Cohesion counts for each index and starts
earlier, because its searches meet the dead entries until the walk is done.

### Releasing a leaf

Both paths hold the tree's exclusive latch. One storage bracket removes eligible entries from
one leaf, joins the neighbors of an empty leaf and removes the child from its parent. The
preceding child takes its range, or the next child if it was first. `Storage.FreePage` returns
the leaf and every ancestor left without children. The root and the last leaf stay. Deleting a
child leaves unused bytes in the parent. A split that needs that space repacks the parent
before inserting its separator. A failed edit rolls back under the latch.

The bracket commits without waiting for a flush. Journal order protects later uses of the
pages. After each hold the queue asks Storage to confirm pending commits at 16 MiB.

PostgreSQL recycles a deleted page only once no scan can still hold a link to it
(`src/backend/access/nbtree/README`, "Placing deleted pages in the FSM"). A reader here keeps no
page position across the latch (#2143), so the commit returns the pages at once.

The page-at-a-time maintenance pattern follows PostgreSQL's `btvacuumpage`
(`src/backend/access/nbtree/nbtree.c:1403-1415`); its deletion delegates eligibility to the
table access method (`nbtpage.c:1523-1536`). Cohesion instead proves eligibility from its
coordinator's stamp horizon. No code copied.

`BTreeIndexManagerOptions.PruneBound` supplies the safe horizon for inserts. A unique insert
uses one bound for its key check and its leaf. A full leaf gives up eligible entries if they
occupy at least an eighth of the page and removing them makes room for the insert. Otherwise
the tree splits. Without a bound, inserts keep all history. A standalone caller can still
prune with a proven bound. Read cursors and latest-live probes hold only a read latch.
A uniqueness check can walk a snapshot's retained run and checks cancellation at each entry.

Tests cover a held snapshot across 1,000 updates, including a snapshot whose minimum comes
from an older active writer; after it ends, the next pass leaves only the live physical entry.
Other guards cover exact horizon equality, cancellation/rollback/resume, more than 64 leaves,
100 separate indexes with drop/create during the continuation, and one descent per unique
insert through recursive internal/root splits with 5,000 maximum-length keys. Existing #1196
shape tests cover both appends and byte midpoints. `DescentStarted` is an internal null
observer on descents, including the single descent in a cursor batch.

### Unique insertion measurement (2026-10-22)

Windows ARM64, .NET 10.0.13 / SDK 10.0.401, Release with tiering disabled, shared machine.
Temporary probe: one warmup followed by twelve samples in each build, 100,000 shuffled INT keys
(seed 1194), 1,000 inserts per transaction, fresh real harness storage with its 64-page pool.
Key preparation and the complete sorted-result verification are outside the insertion interval;
logical begin/commit and physical durability are inside. Total managed allocation is sampled
across the interval; the harness has no background maintenance. The optional prune provider is
absent in this standalone insertion probe. Probe source/project additions were restored afterward.

| Build | Median inserts/s | Median allocated bytes/insert |
| --- | ---: | ---: |
| Wave-11 base `cf3739b7b` | 240,309.4877 | 3,466.6690 |
| Single descent | 243,814.6389 | 3,350.8712 |

Nine of twelve new samples exceed the base median; median throughput is 1.4586% higher and
allocation falls by 115.7978 bytes/insert. All twelve exceed the recorded pre-#1194 random
baseline of 18,241 inserts/s. The historical machine/runtime differ, so that absolute comparison
is an acceptance observation, not a causal speedup claim. The controlled local comparison
supports no insertion regression; permanent regression assertions use deterministic descent
and physical-work counts, never a duration ratio.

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

`BTreeIndex.TryFindVisible(TransactionSnapshot, ReadOnlySpan<byte> key, out ulong entryReference)`
answers the question of a directory: where is the version of this key that a snapshot sees? It
takes one descent and reads the entries of the key from the last to the first. It copies no key and
opens no cursor, so it allocates its page handles only. A cursor over the same key allocates its
bounds, a batch and an enumeration state, and finds the same entry. When undo has emptied the leaf
of the descent, or the entries of the key start on the leaf before, the walk goes on to the left.
One hold of the latch covers all entries of the key and takes no cancellation token: a key has as
many as its versions that wait for pruning, and each costs a comparison of its key and its stamps.

The overload with `out bool hasOthers` also tells whether the snapshot sees a second entry of the
key. A unique index has one live entry of a key, but that does not limit what a snapshot sees:

- A snapshot can be older than the index. The build compares the live rows only, and it also enters
  the versions that older snapshots still see. Two of those versions can share a key.
- A transaction with a fixed snapshot can insert a key that another transaction deleted after the
  snapshot was taken, when it passes no `heldSnapshot`. It then sees the deleted row and its own.
  SQL and Documents pass it, so there the insert is refused.

A caller that wants every row of the key needs the answer; with `false`, one entry is all there is.
The lookup reads the entries before the one it found only where a second one is possible. It stops
at once when the index is unique, the entry has no deleter, the entry is not the snapshot owner's
own write, and the snapshot sees the transaction that created the index. The writer of such an entry
either acquired the key lock at insertion or replaced the preceding version under the row lock.
Each waited for its predecessor to finish. A snapshot that sees the live writer therefore sees
the earlier deletions as well. The search can stop at that live entry. When it sorts
last this takes one entry, even in a long run. Otherwise the search must still pass
the dead entries that sort after it. The index keeps the creator's sequence for this
test. An index attached on open predates every snapshot in the new session.

For a key and reference, `TryFindVisible` and `TryFindLive` return a `BTreeEntryVersion`.
`TryReadVisible` and `TryReadLive` return the reference, version and a copy of the selected
payload. The visible read also accepts a unique key alone. One read latch covers the descent
and the backward walk. Every visit borrows the page body for the search and releases its pin
before the next visit. On resident pages the version lookup allocates nothing. The read copies
the payload while the leaf is pinned. A caller that needs both the version and the bytes uses
one read or keeps the row locked across the two lookups.

`BTreeIndex.EstimateRange(IndexKeyRange)` answers how large a range is when `CountRange` would read
too many leaves. The two bounds share a pin on every common page. The separators beside the
lower bound can establish that both bounds take the same child. On a shared leaf the next two
entries can settle a short range. Otherwise the upper bound has its own binary search.
The nodes on the paths tell how many children lie between them. The estimate samples up to
eight evenly spaced children to learn how full they are. A full node has twice the entries of
one that was just split, and changes to the oldest keys of a range fill only its first leaves.
The estimate reads at most ten pages on each level, whatever the size of the range. It includes
the entries that wait for pruning. It is exact when at most eight nodes of each level lie
between the two paths.

`BTreeIndex.TrySampleKey(double, out IndexKey)` copies the key of one entry near a place in the
order of the index, from 0 for the first entry to 1 for the last one. It is one descent that takes
all children of a node for equally large. The index keeps no statistics of its keys, and a write
would have to maintain them. A planner samples a few places instead, cuts each key behind its
leading columns, and asks `EstimateRange` how many entries begin that way. The index knows bytes
and no columns, so the caller finds the end of a column. An entry that waits for pruning can be
sampled as well. Pruning frees the leaves that it empties except the last one, so an empty leaf
is rare; the answer is then false, and the caller goes on with the other places.

All three hold the tree latch for reading, as every other read does, and change neither the page
format nor any page.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.

## Debugger inspection convention

Index debugger views filter nonpublic traversal and page state. BTreeIndex exposes its existing Name, Kind and IsUnique values; IndexKey exposes Length. Cursor positioning guards, entry/key construction and pointer-backed node/search-key state are omitted. The ref-struct views retain no stack-only instance or span; internal-only views can be empty.

Concrete eligible types carry their own concise display and private nested DebugView at the end of the type; an effective inherited display/proxy pair is reused. Projections are public read-only members of that private view and never reveal private/internal data. Empty views use the constant type name. Debugger attributes and nested infrastructure add no public API, instance fields to existing runtime types, storage/wire format change or successful-path work.

Owner enumeration uses Storage.GetIndexOwners in bounded independent batches from the recovered header directory; model open does not read every allocated page again. Directory adapters perform retirement in memory only, without I/O or model callbacks under the directory monitor. IndexRetirement.MustYield checks size and admission only; each caller adds its interval and pending engine checkpoint signal.

Documents retains existing name references, a bounded source/posting workspace and one document's extracted keys. UNIQUE checks adjacent built keys. Failed or cancelled builds retain an unpublished owner until the safe horizon, and ordinary Documents writes use a separate non-durable apply helper with their original state-machine shape. Journal figures describe per-checkpoint peaks and are checked against the trigger plus the largest measured single-chunk delta. For Documents, Graph and SQL the journal includes publication metadata. SQL also counts creator lifecycle records.
