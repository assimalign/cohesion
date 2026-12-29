# Graph engine design

Graph treats CLR arrays such as `int[]` and `string[]` like other `IList` values
in GQL parameters and function calls. Lists can nest inside lists and maps.
Scalar validation rejects GUIDs with `CG03003`, including GUIDs in typed lists
and maps. Empty `Guid[]` and `List<Guid>` parameters are empty GQL lists.
The codec reserves `byte[]` for binary data. Stored properties and
index keys accept scalars only. A list expression can supply an individual
scalar property through a subscript.

Graph accepts `DatabaseVector` and `GraphPoint` in expressions, parameters, results and
stored properties. Graph uses the shared vector codec and a point with a shared
`DatabaseCoordinate` plus SRID and optional Z. The shared geometry API represents XY
only. Closed types and property type constraints admit VECTOR and POINT. Exact property
indexes refuse either kind during build, write or key lookup with `CG03003` (also in
`ArgumentException.Data["Code"]` at the store boundary). Text indexes skip nonstrings.
SQL arrays, arbitrary geometry and geography remain unsupported.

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

The existing Graph event source reports each successful tightening exactly once:

| ID | Event | Level | Payload |
|---|---|---|---|
| 19 | EngineRootPermissionsTightened | Warning | path, oldMode (octal), newMode (0700) |

## Point indexes

Catalog format 12 assigns method 4 to a named point index on one label or type and
one property. The physical kind-3 definition has revision 4, the index name in
the label field and an empty property key. Its object ID identifies one B-tree
generation with a kind-4 root registration. Graph entities use format 8 and B-trees use format 3.
Invalid bounds fail decoding with CG06006. SHOW INDEXES gives POINT and
NULL for analyzer, dimension and similarity. It omits the extent.

The engine references `Database.Types.Spatial`. It translates the GQL options
into catalog coordinates, computes member keys for Storage through a callback,
and opens ordinary B-tree cursors for query ranges. Catalog and Storage
remain independent of the parser and the spatial library.

### Key and extent

Each matching version of a node or relationship with a GraphPoint value owns
one entry. The 20-byte key concatenates a four-byte nonnegative SRID, an
unsigned eight-byte [Spatial cell](../../Assimalign.Cohesion.Database.Types.Spatial/docs/DESIGN.md#cell-index)
and an unsigned eight-byte element identity, all big-endian. The suffix
separates duplicate positions even through leaf splits. The entry reference
packs the version's page and slot. The key uses horizontal coordinates only.
The prefix separates 0, 7203 and 9157 on the plane and 4326 and 4979 on the
cube. The latter share one geographic projection with unit radius.

Graph fixes cell format 1 and level 30. Each planar axis has 1,073,741,824
cells. With the default extent [−1,000,000, 1,000,000] on each axis a cell
spans 0.00186264514923095703125 units per side. The optional Cartesian extent
applies to all planar SRIDs. Clamp each coordinate before `CellAt`, and clamp
both ends of a query rectangle independently. Clamping is monotone. A matching
point therefore stays in the projected interval even when the whole interval
lies beyond a boundary. The stored property remains unchanged. Geographic
coordinates use six cube faces with common rays at the antimeridian and poles.

### Planning and covers

An earlier binding wins first. The ordinary planner compares exact seeks,
label and type scans by the existing estimates, with exact seeks winning ties
and a seek by a value of the row keeping its place. A usable trigram can
replace the winning label scan. A point seek then replaces a remaining
single label or type scan at that position with the same estimate, provided
the pattern requires that owner. When the winning scan has no usable point
index, the planner tries the other single label and type scans of the path,
cheapest first, up to twice the estimate of the winner. A label and a type
often have nearly as many entries, so a small difference must not hide the
index. The limit bounds what the start of the path loses when a region holds
every point. A winning union of labels keeps its place. Consider positive
top-level AND conjuncts in source order and choose the ordinally first point
index on a matching property. No intersection or scoring is involved. The
bounds must be available before the path is expanded. Execution evaluates
them for each input binding.

* Equality seeks the single `CellAt` leaf, with identity bounds zero through
  UInt64.MaxValue. Signed zero and horizontal duplicates remain candidates.
* A planar box uses the envelope of its clamped diagonal. Distance uses an
  enclosing square widened by one binary64 step on the radius and outwards
  on each endpoint before clipping. A collapsed rectangle needs one leaf.
* Geographic distance uses `Cover` on the centre with an angular buffer.
  For 4326 divide metres by 6,378,140. For 4979 a hit must have absolute
  height difference at most r. Thus the magnitude of its mean sphere radius
  is at least `abs(6378140 + centreHeight) − r/2`. Subtract a rounding
  allowance of `1e-14 × (6378140 + abs(centreHeight) + r)` before dividing.
  A nonpositive or unusable lower bound selects a scan.
* For a geographic box take the midpoint along the eastward longitude interval
  and the latitude midpoint. Half the sum of the longitude span and latitude
  span in radians bounds the central angle to every point. A route along a
  meridian then a parallel proves this even across 180° or at a pole.
  Increment the angle before `Cover`, which adds its own angular rounding guard.

Spatial coarsens conservatively within 16 cells. Only leaves are stored, so
the disjoint inclusive `LeafRange` intervals suffice. The singleton ancestors
added by the general `Ranges` API cannot match. Each interval has the query
SRID prefix and the complete range of identity suffixes. A full-domain cover
or a spherical angle at least π/2 uses the original scan. Unusable operands or
an unavailable tree also retain ordinary evaluation. NULL, negative distance
bounds, mixed box SRIDs and reversed non-wrapping axes yield no candidates.
An absent SRID range is empty. OR, NOT, lower bounds on distance, unbound
operands, post-selection filters and ordering alone supply no point seek.

Read entry references under the statement snapshot. Replace pending identities
with the statement's current versions, sort by identity and expand the usual
edge orientations. The complete WHERE applies to each resulting binding.
It checks unmodified coordinates, including Z for the 3D references, and
distinguishes strict and inclusive comparisons. Cell overlap never proves a hit.

The planner checks literal and direct parameter kinds in both spatial calls
and uses the same test when binding the seek. A non-point in either position
of `point.distance` or any position of `point.withinBBox` at run time yields
NULL, including values read from variables and computed expressions. This keeps
a scan over mixed properties consistent with the tree that omits non-points.
A non-point equality operand can still match an ordinary property, so it
requires a scan. Nonnumeric distance bounds retain ordinary comparison rules.

### Maintenance, recovery and grants

Under the writer reservation, create the catalog rule and discover tokens.
Read label or type postings at the build snapshot and precharge each visit
and each qualifying insertion. Stage keys with the original creator and
version reference. The exact-index build creates a registered root, sorts the
entries, loads the tree in checkpoint-admitted batches of eight leaves and
publishes the physical definition last. A registration alone supplies no
query or maintenance access. Both definitions require logical commit for
other transactions to see them.

Writes resolve the generation by physical owner and the matching snapshot
before using its catalog name. Every replacement deletes the old entry and
inserts the new entry independently, including label, property and SRID
changes. Missing and non-point properties contribute nothing. Delete and
detach delete tombstone the same entries. The statement bracket, version
undo, savepoints and aborted-writer scrub are the exact tree's. Snapshot
writers maintain both pinned and current generations. Drop by name or
owner tombstones both definitions. The safe horizon protects old readers.
Negative retirement receipts, bounded page reclamation and recovery of
abandoned owners use the ordinary B-tree path. Storage can retain pages
allocated by an aborted bracket under their original owner.

A seek reserves 16 KiB for covering and cursor workspace, charges one unit
per visible posting and pending element examined, and charges retained identities before growing the
sort buffer. Backfill also reserves the entry buffer and the pages of a batch.
Maintenance charges each changed entry and reserves 256 bytes for key and
undo state. CG05004 and CG05020 fail the statement atomically. Ordinary
queries without point indexes allocate no point planning or covering state.

## Vector indexes

Catalog format 12 assigns method 3 to kind 4. One definition names a single label or
relationship type, a property, the dimension and the metric. The same owner and
property can occur under several index names. A separate kind-3 physical definition
has revision 3, the name in the label field, an empty key and a fresh unsigned owner
ID for each generation. Both records participate in logical commit. Graph uses
[the shared HNSW graph](../../Assimalign.Cohesion.Database.Indexing/docs/DESIGN.md#model-format-gate-and-graph-format-2)
with its reference dictionary and no change to entity format 8.

### Membership and undo

The unsigned reference encodes the page and slot of one element version. The catalog
callback checks the stable label or type ID and reads the property from that record.
Only a DatabaseVector of the declared dimension qualifies. Cosine skips zero norm.
Other values and missing properties contribute nothing. A replacement removes the
old reference and inserts the new one even for a change to an unrelated property.
Each side qualifies independently. This covers SET, REMOVE, label changes, delete
and detach delete for both nodes and relationships.

The shared statement bracket changes the element, token and adjacency entries and
each affected vector graph. After each InsertAsync or DeleteAsync Graph records the
HnswUndo receipt with the coordinator's version store before proceeding. Statement
failure, savepoint rollback and transaction rollback restore element and index
visibility together. Physical navigation links can survive a logical rollback.
The shared maintenance directory handles these tombstones and uses the coordinator's
prune bound to protect versions a live snapshot can read.

### Build and recovery

A database writer reservation covers discovery, backfill, publication and logical
commit. Concurrent writers queue, refresh their writer view and maintain the newly
published generation. Readers keep their snapshots. Under checkpoint admission
a private HnswIndexManager creates the graph and writes a negative kind-6 root
registration. Graph streams the label or type postings at the build snapshot and
inserts at most 64 qualifying versions per admitted storage transaction. One owner
receipt covers all those transactions. No reader can resolve that generation yet.

Publication changes the signed root to positive and writes the physical definition
in one bracket. The next use of a tree attaches the positive vector registration to
the maintenance directory of the other indexes. A snapshot predating the definition
gets CG01026. Failed or cancelled builds retire committed owners. Storage can retain
pages allocated in an aborted bracket under their original owner. Graph makes no
allocation repairs.

Open checks the entity and registration formats and the positive tree, posting and
vector roots, including the vector reference dictionary. The catalog gate requires
format 12 (CG06019) on the recovered pages, before recovery writes any of them.
The catalog decoder reports invalid dimension or metric bytes with CG06006.
On open this diagnostic accompanies CK06003 and CG06018. Recovery scrubs uncommitted
creators and restores uncommitted deletions, including vector entries through
PurgeWritersAsync. Abandoned registrations and generations with no remaining
visible definition enter normal owner retirement. Dropping the index or its
label or relationship type tombstones both definitions. Pinned readers can still resolve the
old generation after drop and name reuse. Snapshot writers maintain the union of
their pinned generations and the current generations.

### Scan and exact completion

One statement snapshot governs planning, definition lookup, HnswScan, element
reads and exact completion, including the issuing transaction's own writes.
Graph consumes up to 64 ordered matches at a time with ReadBatchAsync. Its
candidate filter rechecks membership, tests pattern labels or type and evaluates
the inner WHERE against the referenced element before counting a hit. Rejected
candidates leave the scan open for more matches. When endpoints have labels, the
relationship needs one matching orientation to qualify. The selected relationship
then expands to all matching orientations. An outer WHERE runs on the resulting page. The executor keeps the best k by descending Float64 score and
ascending element ID, reading through score ties because slot order differs from
ID order. Cosine distance d maps to `1 - d / 2` and L2 distance d to
`1 / (1 + d²)`. Both exact functions use the same VectorDistance kernels.

The visit ceiling is 20,000. A bound reached with an incomplete page or unresolved
tie triggers a fresh exact ranking of the qualifying token stream. A short exhausted
scan also takes this path because a strictly ordered scan can omit late discoveries.
The exact path clears the heap and applies the same predicate and score ordering.
It retains k entries and shares the statement's remaining grant. EXPLAIN cannot
predict whether completion will be needed.

### Work and memory grants

Build and maintenance charge membership checks and one work unit per indexed
component in addition to ordinary token and element work. They reserve 1.5 MiB
for insertion workspace. Build also reserves the definition and 64 entries of
128 + 4d bytes for dimension d. Incremental edits reserve 512 bytes per undo
receipt. A nonempty search precharges the visit ceiling per input row, then
charges candidates and any exact traversal, including each ranked component.
The scan reserves 2 MiB. The page and query reserve 1,024 + 96k + 4d bytes
in addition to row, filter and cursor charges.

GraphVectorBudgetTests measures these boundaries with eight two-component nodes,
one cosine index, replacement of all eight vectors and a page of eight. The grants
shown succeed. One less work unit (CG05004) or byte (CG05020) fails atomically.

| Operation | Minimum work units | Minimum bytes |
| --- | ---: | ---: |
| Build | 34 | 1,590,566 |
| Replace | 56 | 1,597,122 |
| Search | 20,008 | 2,099,784 |

At dimension 2,000 with identical nonzero vectors, the default 1,000,000 units
admit 499 nodes for build, 249 for replacement and 489 for a search requesting
501 hits with exact completion. The first refused counts are 500, 250 and 490
respectively. Data shape, predicates and page size affect these boundaries.

## Full-text indexes

A full-text index has one versioned kind-4 catalog definition under its first label or
relationship type. Secondary owner IDs route to the same name. A lookup rechecks the
visible definition and all its IDs, including after a name is reused. Before dropping
a label or relationship type, the schema executor checks all its visible indexes.
A shared full-text index blocks the drop (CG03003) until the caller drops the index.
An index with a single owner retires with that owner.

Discovery of labels, types and keys has the same schema-write
authority as exact indexes, including in a CLOSED graph. Data writes still enforce the
graph type. The [dialect](../../Assimalign.Cohesion.Database.Graph.Language/docs/DIALECT.md#full-text-indexes-and-search)
describes the syntax and the expanded SHOW INDEXES rows.

### Membership, postings and undo

A full-text index covers string properties. A property holding any other value
contributes nothing. Graph does not store list property values. An element qualifies
when it matches any of the definition's stable owner IDs and has at least one indexed
string property. Even if analysis yields no terms, the element has a document-length
entry. A nonmember has no entry.

Graph uses the shared version-1 simple or English analyzer without accent folding.
For two or more properties the normalized lexeme begins with the one-byte field number
1 through 127 in declaration order. Query operands, including prefixes, get the same
byte. The executor expands a phrase as a whole per field and combines alternatives
with OR. Boolean children keep their own alternatives, so a conjunction can span
properties. A single property uses the untagged encoding. See
[the posting contract](../../Assimalign.Cohesion.Database.Indexing/docs/DESIGN.md)
for payloads, positions, length and ranking.

Each unsigned posting reference packs the record page and slot of one element
version. A replacement deletes that reference and its length and indexes the new
version, even when the indexed properties are unchanged. The old and new records are
tested independently for membership. SET, REMOVE, label changes, delete and detach
delete use the same maintenance path. Relationship maintenance shares the bracket
that changes adjacency and the relationship-type posting. Each posting operation
records its PostingUndo receipt in the coordinator's version store before the next
operation. Statement failure, savepoint rollback and transaction rollback restore
postings alongside the other physical mutations. The analyzer callback keeps catalog
lookups out of the storage layer.

### Build, recovery and retirement

A database writer reservation spans discovery, backfill and logical commit. Other
writers queue, refresh their writer view when admitted and maintain the new index.
Readers can still run. A fresh physical owner identifies a generation independently
of its name. The build stages length markers in reference order and encoded postings
in term and reference order. A private PostingIndexManager creates a root under a
negative kind-5 registration in one durable bracket. Each advance of PostingIndex.BulkBuild takes checkpoint
admission and processes at most 64 input records per storage transaction. The writer
keeps the reservation while admission waits between transactions.

Publication flips the registration root positive and inserts the kind-3 physical
definition in one durable bracket. Its commit confirms the preceding build records,
including the final dictionary installation. Revision 2 identifies a posting index, the label
slot holds its catalog name and the key is empty. The creator stamp of the definition
and catalog controls first use. A root alone cannot make an index searchable.
At open Graph checks the entity, registration, B-tree and posting formats and then
catalog format 12 on the recovered pages, before recovery writes any of them.
Positive posting registrations attach to the same maintenance directory as the
B-trees. Recovery scrubs uncommitted creators and restores uncommitted deletions.
A failed publication, cancellation or interrupted build leaves committed owners
eligible for retirement. Storage can retain pages allocated by an aborted bracket
under their original owner. Graph only reclaims owners for which it can establish
retirement. It never tries to repair Storage allocation accounting.

DROP tombstones the catalog and physical definitions. The posting tree stays attached while an older
statement or transaction can use it. Writers maintain the union of the latest and pinned physical
generations. Each generation supplies its own analyzer and property list. The coordinator's safe
prune bound determines when maintenance can detach a tree. A round releases it in batches of up to
64 pages and deletes its receipt last. Open can resume from any step. `GraphFullTextRecoveryTests`
compares two successive reopens of journal and page images from creation, publication, maintenance,
drop and retirement with a fresh build.

### Planning, ordering and limits

GraphSearchPlan retains the index family, expression, target binding, score alias
and inner limit. The planner resolves the expression against earlier bindings before
introducing pattern variables. Its one statement snapshot controls name lookup,
physical generation, OpenScan, FindTopK, record reads and relationship endpoints.
CG01026 covers absent, wrong-kind and too-new definitions. SEARCH uses the shared
rank with default weights and no normalization. It counts exact visible hits before
reserving the ranking heap. A physical-reference tie can differ from an element-ID
tie, so the executor ranks every hit and orders by decreasing score and increasing
element ID before applying an inner limit. WHERE and subsequent clauses operate on
that page. With H hits this takes O(H) retained hit space and O(H log H) ordering
work even for small pages.

Builds charge owner and key discovery, candidate visits, an analysis high-water
mark, 192 KiB for build workspace, 64 bytes per length marker and 192 bytes plus
encoded key and payload per posting. One page of the build workspace covers source cursors
until they close and the bulk writer starts. The build keeps the references of the elements in
4 KiB steps, about 16 bytes for each record page, while the statement's memory has them
left. A refusal of these makes the build slower and does not fail it.
Maintenance charges each analyzed value,
including old versions, and its lexemes and positions. Work includes Unicode scalar
visits and term and marker processing. Search charges query scalars, field expansion,
each visible match on both passes and relationship endpoint reads. Each posting pass
owns the remaining statement grant temporarily. A stopped scan or ranking pass
fails without returning a partial page. The query and result records have separate
retained charges. Ordinary graphs without a full-text index retain their existing
allocation pins.

GraphFullTextBudgetTests grows a graph one `(:N {k:i,p:'red'})` at a time. The
single-field index is dropped after each successful build. Each successful replacement
is rolled back before adding the next node. Search consumes all rows with key and
score. These are the first refused sizes under explicit request limits. The other
limit stays at the default of 1,000,000 units or 256 MiB.

| Operation | Work grant | First CG05004 | Memory grant in bytes | First CG05020 |
| --- | ---: | ---: | ---: | ---: |
| Build on N.p | 80 | 12 | 217,088 | 39 |
| Replace red with blue | 120 | 9 | 65,536 | 15 |
| Search for red | 32 | 15 | 17,408 | 2 |

With the default 1,000,000 work units and 256 MiB, the first refusals below use CG05004.
The single-property fixture pads each value and the query with trailing spaces to the
specified character count. Each test executes both adjacent sizes and checks rollback.

| Operation | Value length | Query length | Last success | First refusal |
| --- | ---: | ---: | ---: | ---: |
| CREATE FULLTEXT INDEX on N.p containing red | 3,996 | — | 249 | 250 |
| SET n.p from red to blue | 3,996 each | — | 125 | 126 |
| SEARCH red returning key and score | 3,996 | 999,750 | 125 | 126 |

## Trigram text indexes (#1644, IX-R1)

CREATE TEXT INDEX [name] [IF NOT EXISTS] FOR (n:Label) ON (n.property) shares schema
autocommit, ordinal names and token discovery with exact indexes. GraphIndexMetadata.Kind
and the kind-4 payload byte (0 exact, 1 text, 2 full-text, 3 vector, 4 point) identify the method. Malformed bytes use
CG06006. The recovered read-only gate checks the catalog version even when all records
are in the journal. The catalog definition slot holds a shared
boxed index description in memory, preserving ordinary CatalogRecord size. Physical kind-3 index
definitions reuse their existing revision word as the immutable discriminator (0 exact,
1 text, 2 full-text, 3 vector, 4 point) in entity format 8. The read-only gate validates the physical definition revision
(0 exact, 1 text, 2 full-text, 3 vector, 4 point), the catalog kind byte and signed registration-root discriminators before
AnalyzeAndScrub can append to the journal. Exact and text indexes on one pair have separate tree ids.

CREATE TEXT INDEX and DROP INDEX wait for journal admission outside catalog/directory monitors;
metadata and data reads remain available (#1283). A backfill already admitted when J/2 is crossed
drains its current batch of at most eight leaves. Later batches wait outside the apply gate until
a checkpoint completes. The admitted batch can exceed J by its bounded work; J is not a per-bracket byte cap. No further physical bracket is admitted
during the pause. Ordinary posting maintenance waits and resumes once; a held-checkpoint
reclamation pass yields through the coordinator's non-waiting IndexPrune admission.

Tokens are rolling triples of Unicode scalar values without case folding or normalization;
three 21-bit scalars occupy 63 bits, preceded by their code-point count. Values shorter than three code points write no tokens: no seek can read them. Distinct tokens are written once per
node version. Keys are (token,node id); entry references locate the stored version and B-tree
creator/deleter stamps use the existing no-payload insertion, cursor, undo and recovery API.
An update tombstones every prior token and inserts the new version's tokens; deletes and
label removal do the same. Backfill uses each node version's original creator stamp under
the database writer lock, so it serves later readers without exposing pre-build snapshots.
Concurrent writers wait through logical publication and then maintain the new tree.
A Snapshot writer maintains both current trees and trees still visible to its older snapshot,
including a dropped/replaced exact or text tree. A pinned exact tree still refuses a point or
vector value (CG03003). It therefore sees its own new versions through the old
plan while future readers use the replacement. Both commit and rollback are exercised.

Planning considers string equality and positive conjunctive CONTAINS, ENDS WITH and STARTS
WITH on required labels. A per-clause ordinal variable/property table collects text predicates
once, keeping selection linear in predicates plus index definitions. Exact seeks retain their normal preference. Text seeks enumerate
one trigram's range of the pattern and mandatorily recheck the stored string, label and
identity; "Choosing the trigram" below says which. Estimates use label cardinality alone,
without counting any trigram. Text access only replaces
the label scan at the node and label chosen without text indexes, after exact seeks and
relationship anchors compete; it never takes another node's anchor or tie. Each visible anchor
posting costs one work unit, as a visible label posting does. Recheck preserves position,
multiplicity, order and ordinal case-sensitive semantics. Snapshot and statement-overlay
versions use the same predicate. Parameter values bind anew for every execution; the anchor
keeps the bound pattern and execution rechecks its eligibility before cursor open. Fewer
than three code points uses a plain label scan with no stored or overlay prefilter. Parameters
retain strict planning validation; in-process lone-surrogate literals retain evaluation-time
CG02013 when a row evaluates them. A seek and a label scan raise the same errors, because an
error in a WHERE counts only for a row that all other conditions accept (DIALECT, "WHERE
expressions"). Supplementary pairs count once; combining marks remain separate. EXPLAIN exposes
TextIndexSeek/LabelScan, parameter and execution-decision flags, the anchor rule with the number
of distinct trigrams it may count, and recheck. There is no scoring or SEARCH surface.

**Choosing the trigram.** The postings of a trigram are sorted by node identity, and every
trigram of the pattern leads to every match. A seek can therefore leave one trigram and go on
with another behind the last identity it read, with the same rows in the same order. The
private `TextPostings` of `GraphStore` starts with the pattern's first trigram. After 16
postings it counts what is left of a sample of the pattern's trigrams and goes on with the one
that has the fewest left:

- The sample holds the distinct trigrams at up to 16 evenly spaced positions, always with the
  first and the last. Counting for a long pattern costs no more than for one of 18 code points.
- A count is `BTreeIndex.CountRange` over what is left of one trigram. It stops at the fewest
  postings found so far, at four times the postings read and at 65,536 postings. A posting that
  the snapshot does not see uses up the limit as well, and a page bound covers empty leaves. A
  count that stops early is not used.
- When no other trigram has fewer left, the seek goes on with the same one. It counts again each
  time it has read four times as many postings. A complete count is at most four times what was
  read, so at most one more round follows it.
- The cursor of the chosen trigram replaces the current one, so a seek holds one cursor batch at
  a time and reserves 8 KiB, rising to 16 KiB on the second result.

What a seek has read pays for its counting: an entry counts in about 15 ns and a posting read
with its node takes about 2 microseconds, so the 16 counts of a round cost less than the reads
before it. A search with a `LIMIT` that is reached within 16 postings and one with a rare first
trigram cost what they would without the choice. Counting charges no work. The replacement has
fewer postings left than the trigram it replaces, so a seek never reads more postings than the
pattern's first trigram has, and a statement fits every grant that a seek of the first trigram
fits.

Merging the postings of the two rarest trigrams before a node is read was measured and is not
done. It needs a second cursor batch, which can refuse a statement that a label scan of the same
memory grant answers, and it saved no time. The measurement: 20,000 English paragraphs of 408
characters on average, one text index, 31 patterns of 3 to 47 characters, warm cache.

| Access | Work units | Time |
| --- | ---: | ---: |
| Label scan | 620,000 | 2,012 ms |
| Seek of the first trigram | 148,856 | 365 ms |
| Seek with this choice | 50,605 | 188 ms |
| This choice, merged with the second-rarest trigram | 50,617 | 194 ms |

Extraction consumes one work unit per code point. Before retaining a distinct token it reserves 256
bytes covering set capacity, key/change arrays and transaction undo; its set header reserves 128
bytes. These are the charges of a write. A text build charges two units per node, one for the label
scan and one for its text, whatever the length: collecting a text's trigrams is memory work, and the
build charges that memory as it grows. Exact builds also charge two units. They validate keys in the
original label-scan order, then precharge every buffered insertion before allocating pages; a point
or vector value of the last node therefore retains CG03003 ahead of insertion-work refusal.
An update pays one label visit plus L_old+L_new per text index, even for an unrelated-property
change, because the stored version moves. With one p property and default grants, measured
text/exact first refusals are 82,545/141,133 rows for five-code-point SET (memory),
12,346 work / 130,817 memory for an unrelated SET over 40-code-point values, and
500,001 rows for either build over 20-code-point values (work). DIALECT records the adjacent
boundaries and row shapes. Text maintenance is therefore an exception to the 100,000-row envelope.
Bounded cursor batches share the same
statement grant. Existing defaults are 1,000,000 work units and 256 MiB; CG05004/CG05020
failures roll back all metadata, tokens and data. Typed node creates/deletes lazily start
the same default statement grant when text indexes exist; raw GraphStore callers retain
their existing caller-owned accounting contract. Multi-node DELETE keeps all posting/undo
charges on the statement owner until completion, rather than releasing them per node. The
16 MiB an element may take (CG02009) bounds each value. The codec refuses a string whose UTF-16
length alone exceeds that cap before allocating its UTF-8 encoding. The work grant bounds a value
sooner: more than a million code points exceed the default grant (CG05004) before posting insertion.
GraphTextIndexTests records the 1 KiB unique-trigram page/entry cost and indexes a value of
524,288 characters. The codec shares its private,
strict UTF-8 encoding instance, as the catalog codec does, to avoid per-record encoding objects
while preserving invalid-input refusal and the original ordinary-write allocation ceilings.

`GraphRecordCodec.Decode` reads a record in place (`GraphRecordReader`), so it allocates only what
the entity keeps. The labels, types and property names of a database repeat in every record. The
store keeps the last 256 short ones that it read (`GraphRecordNames`) and gives the same string to
all records, and a statement's memory is charged for a shared string once. Every length and count
is checked against the bytes that are left, so a damaged record is refused as corrupt and never
read past its end.

Maintenance retires an index only when all definition versions are absent or have creator and
deleter stamps below the safe prune bound. An orphan id must also be below that bound. The engine
reserves ids after their creator, so restoring the directory before a failed physical undo cannot
retire an active creator's tree.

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
commits. Open queues the registered trees and maintenance repeats any lost work.

The negative root keeps the original root identity and prevents attachment of a partly freed tree.
Before freeing pages, maintenance checks definition liveness with either root sign. A negative root
on a live definition fails with CK06003. Open rejects receipts on fixed owners or recovered live
definitions. Read-only lifecycle analysis anticipates the scrub clearing an abandoned DROP's deleter
and preserves every file on refusal. `GraphStore` checks again after `AnalyzeAndScrub`, before
attaching a manager or writing orphan receipts. The engine fences failed recovery from shutdown
writes.

A membership set prevents duplicate work. The two queues preserve arrival order across rounds. The
registry lock covers root reads, registration replacement and manager reconstruction. Detaching
trees requires one rebuild at the end of the batch, even on failure. The lock order is apply gate,
registry, then directory. A rebuild never waits for apply admission under the registry lock. A
full pass finishes independent index pruning and relationship-type counts before reporting a release
failure.

A failed statement can have made trees whose pages its rollback freed, and a full-text or vector
build publishes a tree that the set in memory does not have. `GraphStore` marks its trees as
unread then, under the apply gate, so no other writer uses them before that. The next use of a
tree, by a reader, a writer, an undo or a purge, first reads every registration and root again.
The failed statement itself reads nothing and reports its own error.

That read can fail, for example when the page cache cannot write out a page to make room. The
trees then stay unread: each use repeats the read and fails with its error until it succeeds, for
healthy indexes too, and a rollback waits for the version purge to repeat its undo. Nothing saves
a registration from an unread set, because it would write every registration a second time and
the database would not open again.

Tree ids exclude data owners 0, 1 and 2. At open, bounded reads of Storage's recovered index-owner
directory find owners without a definition or registration. These receive receipts and follow the
same safe bound. Fixed label, type and adjacency trees are excluded. An orphan receipt identifies an
owned page even when the root is gone. This covers allocations from canceled or failed builds after
logical scrub. `IndexOwnerPagesReclaimed` counts reclaimed exact and text pages separately from the
version count in the version purge event.

Crash boundaries are label discovery, kind-4 catalog publication, property discovery, durable root/registration creation, every batch of a backfill, the installation of the tree, final tree-definition publication, node/posting replacement or deletion,
logical commit record before flush confirmation and confirmed commit; drop has catalog and
physical-definition tombstones plus logical commit. Reclamation boundaries are the committed
negative-root receipt, owner-page retyping before commit, confirmed page-batch commit,
receipt deletion before commit and confirmed deletion. A large partial-batch image proves
reopen works after the root is freed while owner pages remain. Fault-injecting storage
captures each image and two reopens assert exact metadata,
values and predicate results. Partial physical brackets restore their pages or receipt changes;
abandoned logical creators and deleters scrub through the existing coordinator/index recovery.

Separate child-process exits retain corrupt receipt or revision images alongside an uncommitted
DROP or node update. The regressions verify unchanged files on refusal, protection at store
attachment and purge, and readable live trees and unrelated nodes after receipt repair.

Reference behavior consulted without copying code, under C:/Source/repos/neo4j/neo4j:
community/lucene-index/src/main/java/org/neo4j/kernel/api/impl/index/lucene/v10/
Lucene10TrigramTokenStream.java:28-74 uses code points and short-value tokens;
community/lucene-index/src/main/java/org/neo4j/kernel/api/impl/schema/trigram/
TrigramIndexReader.java:65-67 requires the store filter. Cohesion deliberately scans short
patterns as specified by the owner. The new internal helpers keep Storage's dependency
boundary and the concrete-first Database rule; no public interface or assembly reference is
added. Existing CG02009, CG05004, CG05020, CG06006 and CG06019 keep their conditions.

## Shared index substrate (#1808)

Index builds charge the session’s configured work and retained-memory grants before root allocation.

Text, exact and point builds sort their entries and load the tree from the leaves up
([Sorted B-tree build](../../Assimalign.Cohesion.Database.Indexing/docs/DESIGN.md#sorted-b-tree-build)).
Vector builds use `IndexBuildLoop` with durable chunks of 64 entries. The writer reservation and
logical creator span the root bracket, the batches and final definition publication. A root or
registration can outlive an abandoned build. The worker retires that orphan below the safe horizon.
The bracket of the root and the chunks of a vector build use a separate durable apply helper, so
ordinary writes keep the signature, the state machine and the allocation guards of theirs.

A text's trigrams lie all over the tree. Inserted text by text, nearly every entry would change
another page. `GraphTextIndexEntries` therefore collects the whole index first: a table from each
distinct trigram to its nodes. The label scan returns nodes in ascending id, so every list is in key
order, and only the distinct trigrams need a sort. The table takes 4 to 5 bytes per entry in place
of a key of its own, in segments of 16 KiB, so it never copies them to grow. Exact and point builds
sort their buffered keys. Every charge of work and memory comes before the root is allocated, so a
refused build writes no page.

Each batch enters the storage gate once, for about 64 KiB of pages, and checkpoints run between
batches. A batch is no statement of the transaction and leaves nothing to undo, because no reader or
writer can reach its pages. It commits without waiting. The build waits for the disk while 16 MiB of
the journal is outstanding, and the statement's commit covers the rest. The tree stays empty until
its last step installs it, and the definition follows in its own bracket.

Measured on four cores with English paragraphs of 408 characters on average, a 32 MiB buffer pool
and the default grants, storage on disk:

| Paragraphs | Text index build | Memory charged | Size on disk |
| ---: | ---: | ---: | ---: |
| 2,000 | 0.6 s | 4.8 MiB | 50 MB |
| 20,000 | 3.5 s | 29.4 MiB | 497 MB |
| 200,000 | 26 s | 255.3 MiB | 2,769 MB |

The first release batch runs under the coordinator's index pruning gate. Each follow-up takes the
same gate for reclamation alone. The shared page helper assumes the caller holds it. Graph uses
catalog format 12, record format 8 and B-tree format 3. Build events 16 and 17 identify the database
and physical object. Event 17 includes the outcome. Event 18 reports a committed page count. Events
22 to 24 track the release of that object. The events contain no indexed values.

With 8 nodes of 1,022 distinct trigrams each (8,176 entries) and a 64 KiB checkpoint trigger, the
journal peaked at 119,748 bytes over the six batches of a build, against 379,742 bytes for inserts
of the same entries in one bracket. With a 256 KiB trigger the build peaked at 297,894 bytes. A peak
is the trigger plus at most one batch.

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

Graph holds a database-wide writer grant through admission, so only one writer can reach the
kernel pause at a time. After recording each wait, the blocked probe cancels that statement,
finishes its cleanup and holds that writer outside the engine until checkpoint recovery. All
four real writers therefore reach admission in each episode; this probe does not claim four
simultaneous kernel waiters. The disabled comparison uses the same load and never cancels
because it records no admission waits. Production cancellation and writer locking are unchanged.

## Graph types (#1806)

Graph-type marker, node and edge publication and tombstones reuse the catalog SaveAsync/DeleteAsync
helpers. Each physical write enters the data coordinator's checkpoint interlock; its release
services a deferred checkpoint before another write is admitted (#1283).

The schema executor builds immutable catalog declarations from the parsed command.
The catalog keeps read-only collections in ordinal order. Identifying labels, relationship
types, implied labels and property names compare ordinally and case-sensitively. Properties
are optional unless marked NOT NULL. Empty element and graph types are permitted. Names in
each collection must be distinct. An identifying label cannot imply itself. An edge endpoint is
a label string, and an empty string means any node. A label endpoint need not name a node type.
A node type endpoint, written with a marker or a variable, must name a node type of the complete
resulting type, allowing ADD/ALTER fragments (CG03011). The record keeps only the label: writes
compare labels, and SHOW renders both forms as `(:Label)`. Whichever form declared it, an endpoint
whose label names a node type is a reference to that node type. An implied label cannot be any node
type's identifying label (CG03011), matching Neo4j's labelIdentifyingAndImplied check in
GraphType.scala:114-127 in the local clone cited below.

SHOW CURRENT GRAPH TYPE returns no row for an absent type. A declared empty type has a row
and a mode. SET replaces the whole type. ADD introduces new element names
and refuses existing names. ALTER replaces complete declarations of existing elements and cannot
introduce names. Unmentioned elements survive ADD/ALTER. Selective DROP requires existing names.
It refuses to drop a node type while a remaining edge type names its label at an endpoint
(CG03011); node and referencing edge types can be dropped together.
Empty ADD, ALTER and DROP fragments preserve
the current state, including absence, without validating or rewriting unaffected members. All
mutations preserve independent named constraints and property metadata, follow schema admission
and budgets, and run through schema autocommit. They refuse explicit transactions
with CG04025. Admitted failures follow the
ordinary transaction-abort policy. CG03011 identifies invalid element operations or references.
Missing-name diagnostics quote at most 256 UTF-16 code units without splitting a surrogate pair.
The catalog [checks ownership](#catalog-definition-ownership) before the statement
discovers tokens. Changing the mode alone does not affect ownership.
Independent property-type constraints must agree with
the node declaration on the same label/property; both publication orders refuse conflicts with
CG03009. This deliberately departs from Neo4j's assertNoConflictingGraphTypeDependence
(`community/kernel/src/main/java/org/neo4j/kernel/impl/newapi/Operations.java:2442-2462`, local
clone `54a7dcf7c25`): Neo4j refuses any designated independent constraint on a label with graph-type-dependent
constraints, regardless of property or type, with IncompatibleGraphTypeDependenceException (22NB2).
An independent rule must agree with any declared type and pass the ownership check.
Dropping an element preserves those independent rules. DROP LABEL and
DROP RELATIONSHIP TYPE refuse a token still declared by the current type with the existing
CG03003 in-use condition, including identifying and implied labels without any member nodes.
Token DROP uses keyed kind-8 relationship and kind-7 identifying-label lookups; only implied-label
dependencies scan kind 7, and neither label lookup scans edge declarations. A label that only edge
endpoints name is not declared by the type, so its token can be dropped while no node carries it.
The endpoint still requires the label, and the next node that carries it brings the token back.

A node carrying an identifying label must carry every implied label and satisfy its property
types and NOT NULL rules. Missing implied labels are refused, never synthesized. Multiple matching
node types all apply. Open semantics keep additional labels, types and properties writable. Validation uses ValidateNodeAsync for typed creates and staged INSERT,
MERGE, SET and REMOVE. MERGE defers required properties and implied labels until its
final working copy, permitting ON CREATE to complete them. Removing an identifying label removes
that membership. A closed node must retain at least one membership; deleting a node is permitted. Missing implied labels use CG03012; property
type and NOT NULL violations retain CG03003. Snapshot writes
compare the selected node-type record against latest visibility, including an absent old rule;
a stale writer reports CG04007. The existing database writer lock serializes DDL and data through
commit or rollback. Edge properties and endpoints are enforced on writes. An any-node endpoint
matches every node, and a label endpoint requires the node to carry the label. Selected edge
declarations compare their
physical references at snapshot and latest visibility, as node types do. Staged relationship
creation passes the already loaded endpoint nodes into validation. Typed creation checks endpoints before properties and rechecks them in the internal store callback
against latest endpoint reads. Relationship property writes check properties without rereading
endpoints. A matching MERGE validates only its writes. Label additions do no edge work. For removals under an open type,
one statement-local map selects declarations by endpoint label and source/outgoing or
target/incoming direction. An any-node endpoint has no label and never enters the map.
Each selected type receives one stale check per statement; each seek consumes one work unit, even
when empty. Validation reads only that node/direction/type range and its corresponding created-edge
incident list, then checks final endpoint labels. Each REMOVE stage first checks the current-type marker
without a memory or work charge. Without a current type it allocates no map or
write-index slot and lists or decodes no edge declarations. An open typed statement builds its deterministically
charged map on the first removal under the writer lock. Only selected labels retain per-node removal
state and its memory grant. Untyped removals preserve base memory; untyped and unrelated removals
preserve ordinary write work. Index probes test overlay entries rather than the shared slot's presence.
Untyped edges add no
endpoint read or expansion work. Missing endpoint membership is CG03013, distinct from CG03010
for existing data during schema validation; property violations retain CG03003. Independent
relationship constraints and edge declarations must agree in both publication orders (CG03009).

A type starts OPEN. Closing it requires an existing type, including a set empty type. Reopening
reads only CURRENT and preserves absence. SET, ADD, ALTER and DROP preserve the current
mode unless the statement specifies a mode. Dropping the last element leaves an empty type.
A fieldless subclass of GraphTypeDeclaration carries CLOSED.
A text body with an explicit mode publishes both changes under one schema writer lock.

In CLOSED mode every node needs an identifying label. Each remaining label and each property
must be allowed by at least one matching node declaration. Each relationship needs its own edge
declaration and may carry only that declaration's properties. The existing implied-label,
property and endpoint rules still apply. Data writes reuse existing database-wide property tokens
and validate independent owner metadata. They create no catalog records, including redundant
per-owner property discoveries. Explicit label, relationship type, index and constraint DDL still
use ordinary schema admission. Tokens alone grant no membership. DELETE and DETACH DELETE
remove entities and preserve the invariant on surviving elements.

A close holds the database writer lock through commit. The executor visits the store's retained
label and relationship-type directories and seeks postings for undeclared names. An empty or
historical range is harmless. A node directory scan finds unlabeled nodes and checks each visible
node's complete label and property union. Declared edge postings supply individual relationships
and their two latest endpoints. Self-loops reuse the source lookup. The first violating member
returns CG03010 with its identity and failed rule. Work includes token names, posting visits,
members, endpoint reads and the rules they check. The memory grant covers declaration and token
directories, the cursors, and one member with its endpoints at a time. CG05004 or CG05020 stops
publication, so the previous mode and declarations remain available.

A committed closed type has a reverse lookup from endpoint labels to declared incident types
and directions, including their relationship token IDs. Schema changes prepare it while holding
the writer lock and charge a keyed token read for each edge declaration. The next writer uses
the publishing transaction's terminal state to select the committed lookup. Recovery reconstructs
it from the recovered marker and visible edge declarations. When present, each element create or update checks the
physical reference of kind 6 CURRENT at its statement snapshot and at latest visibility. A writer
whose snapshot predates closing gets CG04007 even for a write with no matching kind 7 or 8
record. A semantic change to a CLOSED declaration also replaces CURRENT, so one marker
check pins the reverse lookup for every removed label. A writer already holding the lock must finish before the close begins its proof.
With no closed type the lookup is null, so these checks add no catalog reads, work units or
memory grants. MATCH and property-name warning resolution use their existing snapshots.

Closed element creation and updates consume a work unit for CURRENT, each supplied label or relationship
type and each property token checked. The catalog routes directly by name. Node checks reserve
128 bytes plus 16 per supplied label for matching declarations. CURRENT and selected node or edge
declarations reserve 512 bytes plus 32 per physical record byte for each candidate decoded.
Typed creates validate and store the same private input with ordinal keys. The label copy reserves
32 bytes plus 8 per label, and a supplied property map reserves 128 bytes plus 96 per entry.
Typed deletes, DELETE and DETACH DELETE skip CURRENT and use the same catalog reads and work units in both modes.
Label removal selects the incident types through the
reverse lookup pinned by CURRENT and checks only the corresponding incident ranges. A data write
never lists all element declarations or scans the graph to enforce closedness.

Before publication, structural comparison by identifying label selects only new or strengthened
node declarations for owner-posting validation under latest visibility and the writer lock.
Unchanged declarations, removed elements, nullable-property relaxations, removed property rules
and removed implied labels scan no members under open semantics. A proposed closed type that
loses a declaration, implied label or property must pass the same complete proof as a close.
This includes selective DROP. Two matching declarations can still cover the same label or key.
Other changes retain the existing owner-posting selection. Changing a scalar type requires
validation after [numeric store assignment](#numeric-store-assignment).
New or strengthened edge declarations stream relationship-type postings and validate endpoints
and properties; unchanged or relaxed declarations scan no edges.
An endpoint strengthens when it changes from any node to a label or to another label. A change
to any node relaxes it. Skipping these scans preserves deployment availability
when previously validated typed owners have grown beyond the work budget, and avoids holding
the writer lock over unaffected postings. Every node write continues to enforce the published
rule. A violation stops at the first invalid node or edge
with CG03010 and leaves the previous type in force. Empty owners decode no unrelated nodes.
The catalog checks [ownership](#catalog-definition-ownership) before publication.
Compatibility checks read constraints only for new or changed node and edge types. Each compared key consumes one
work unit, and both publication orders reserve the kind-7/8 decode grant before decoding. Forward checks
also reserve kind-3/5 candidate and decode buffers. Descriptor work and selected postings consume CG05004's engine work budget; descriptor containers
and bounded posting cursors consume CG05020's memory grant. Each decoded node's labels and
property payload have a temporary value grant, released before advancing to the next member.
Loading previous type definitions
reserves candidate-directory capacity before copying keys and conservatively charges 32 times
each candidate's encoded length plus 512 bytes before decoding its strings, objects, collection
and mutation buffers. Invisible versions are charged too. Publication reuses this first load
and its found references; each physical graph-type candidate is decoded and granted once per mutation.
Debug assertions require ReadCommitted autocommit publication with the writer lock held.
The executor charges for parsed elements and their names, then checks record sizes before
allocating mutation maps and result arrays. The resulting descriptors charge for names,
implied labels and properties before retention. Each element must fit one catalog
record (CG02009). The codec measures strict UTF-8 lengths before allocating an exact-sized payload
buffer, so an oversized declaration does not first allocate its encoded bytes. Catalog
definitions and graph-type variants share one object slot. Allocation measurements disable
tiered compilation to keep background work out of the samples. The label index sorts by
identity, so the fixture selects a database in which Counter sorts before Temporary.
Ordinary INSERT/SET/DELETE minima are 35,512/62,600/48,552 bytes per statement.
Typed-label minima are 36,808/63,880/48,552 bytes. Exact index minima are
39,224/68,096/52,256 bytes, or 40,728/69,632/53,096 with an unrelated text index.
Each ceiling allows exactly 128 bytes above the measured minimum. The regression
controls inject 129 bytes or 1 KiB. Closed-type INSERT and SET use exact equality
at 38,024 and 65,128 bytes. The untyped MATCH (a:U) REMOVE a:Extra guard uses 61,824 bytes
plus the same 128 bytes, with injected 129-byte and 1-KiB regression controls.
Typed, indexed and untyped label-removal measurement children reserve and verify a no-GC window so pool trimming cannot
discard a single minimum sample; production execution retains its normal GC policy.
Typed writes have their
own allocation guard and injected control. Child measurement processes use the testhost's
runtime root and assert the matching architecture, including under --arch x64.

The Graph recovery fixture measures the same ordinary INSERT both synchronously and while a
second session holds the writer lock with a SET. Each of 500 measured INSERTs must return
incomplete before the holder commits and affect one entity after it resumes. The synchronous
counter is thread-local. The suspended measurement uses the precise process-wide allocation
counter across the wait and subtracts the holder's synchronous commit work on the calling
thread. The observed minima are 35,512 and 38,040 bytes respectively, each with 128 bytes
of headroom.

Publication reserves 512 bytes for the singleton type route and
1 KiB before discovering each new label, relationship type or property token, covering catalog
directory and transaction-version entries. Each token lookup and selective DROP name consumes work; duplicate or
existing tokens need no new-token memory grant. Property-token reservation runs inside catalog
discovery after its final existence check, following the actual insertion decision.
There is no graph-wide data materialization. Successful publication
discovers label, relationship type and property tokens in the same logical transaction.
Dropping an element preserves those tokens. Failed operations roll all new tokens back. The defaults remain 1,000,000
work units and 256 MiB retained memory. Every grant unwinds on success, cancellation or failure.

The catalog checks the record version before interpreting the payload.
The storage adapter captures an owner-zero record before deletion and notifies the catalog only
after deletion succeeds, including when the last slot frees its page and clears the owner tag.
Equal entity/catalog version numbers therefore cannot misclassify an entity rollback as a catalog mutation.
The private fixed GUID 672bf6e9-3491-4306-a153-2a0f4c0370ed routes kinds 6 through 9; it is never
a graph token identity. Membership remains label-derived and graph entity format stays 6.
Only changed or removed kind-7/8 records are tombstoned; only new or changed declarations are
inserted through the existing physical apply brackets in one logical transaction. Structural
comparison covers every encoded field. Changing mode or editing closed declarations also replaces the kind-6 marker.
Unchanged element records retain their physical identity and version chain. Under OPEN, an unrelated ADD
causes no false CG04007 conflict for node-property writes or label additions. OPEN label removals compare
only latest edge types that name a removed identifying label in the matching direction. Added
or changed selected edge rules conflict; a dropped edge rule is no longer selected by a label removal.
Node and relationship writes still conflict on removed declarations they select. Typed-label validation decodes each
candidate once and pins the same immutable declaration for both visibility checks and enforcement.
The publication
boundaries are token discovery, old-record tombstones, marker, each node, each edge, and the
logical commit. Recovery scrubs every abandoned creator and restores its deleters; committed
replacement publishes the complete type. The marker and all changed declarations share this commit. Crash-image tests interrupt after tombstones, marker and each element publication,
and check exact state on two successive reopens; the fault-injecting storage also supplies
images at the logical commit record before flush confirmation and after confirmed replacement
and selective DROP. The read-only format check refuses any catalog version other than 12 with
CG06019 before writing, including when only the journal contains the version.

GraphTypeTests and GraphTypeDdlTests cover schema statements, node and edge writes,
rollback state and lease release. GraphTypeTextRecoveryTests interrupts same-name text edge ALTER
at tombstones, edge publication and logical commit, checks exact state twice after reopen, and
cancels edge validation. GraphTypeWireTests verifies node and edge refusals and continued session
use over InMemory and TCP. Catalog-format tests pin v12 for every record kind and byte-preserving
version refusal. The NativeAOT sample exercises graph type statements, canonical SHOW,
and node and edge enforcement.
Local Neo4j shapes consulted without copying code: GraphType.scala:277-343 under
`C:/Source/repos/neo4j/neo4j/community/cypher/front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/`
defines identifying and additional labels, property types and endpoint references.

| Code | Graph-type condition |
| --- | --- |
| CG03003 | A node or edge write violates a property-type or NOT NULL rule, or a declared token is still in use |
| CG03009 | A node or edge declaration conflicts with an independent property-type constraint |
| CG03010 | Existing data violates a proposed graph type or the requirements for closing it |
| CG03011 | ADD/ALTER/DROP names or edge node-type references are invalid, or identifying/implied labels overlap, or a close has no current type |
| CG03012 | A node write omits a required implied label |
| CG03013 | A relationship or endpoint-label write violates declared source/target membership |
| CG03014 | A closed data write needs a new token, lacks a declared node or edge type, or leaves a label or property outside its matching declarations |
| CG03015 | Unknown full-text analyzer |
| CG03016 | Verify found a missing database, an unfinished creation or files that prevent opening the database. |
| CG03017 | Verify found a pending named script or a callback returned statements |
| CG03018 | A named script controls a transaction or savepoint, a callback returned no list or a null or blank entry, or a statement left a transaction open |
| CG03019 | A named Graph script already ran with different text. Register the new statement under a new name |
| CG04025 | A schema mutation is attempted inside an explicit transaction |
| CG05004 / CG05020 | Schema work / retained-memory budget is exhausted |
| CG06019 | A catalog record version differs from v12 |

## Refused opens preserve every file (#1744)

The strategy opens the three files once. Every open is
[checked](../../Assimalign.Cohesion.Database.Storage/docs/DESIGN.md#checked-open-2277): Storage
plans the recovery, shows the recovered pages, and calls `GraphDatabase.EnsureFormats` before it
writes any of them. One storage serves the check and the database, so the journal is replayed once.
A torn page is rebuilt from the journal before the check reads it. An open that has started ignores
its cancellation token: a handshake that runs out of time must not send the next client back to the
start of a long recovery.

A refused open releases the three files and changes none of them, committed and uncommitted crash
records included. It reports a recovery that started and did not succeed, and counts no open. The
Storage DESIGN records the replay rules, the retained-byte bound and the inventory of the checks.

GraphStore.EnsureIndexFormat and GraphCatalog.EnsureFormat read graph headers, physical index
definition revisions, signed index registrations and roots, and catalog v12 records including
index-kind bytes. Receipt checks use read-only lifecycle classification to determine recovered
liveness.
The graph entity/registration and B-tree gates precede the catalog gate. An image with both
catalog v3 and B-tree page format 2 therefore reports only CK06101 in `Diagnostics`
before CG06019 could be reached. Clean and abruptly stopped images retain every byte;
repeated opens preserve that order (FormatOrderIntegrationTests, #1809, #1644).

## Unknown entity properties (#1249, #1738, GQ-D3)

Read-only planning reports structured warning CG01023 for a statically named property unknown
across stored entity discoveries and label and relationship-type metadata. MATCH property-map keys and entity field accesses
in predicates, projections, ordering, lexical collections and correlated subplans share the
statement's token resolver. Composite operands and NEXT segments share it too: one warning per
ordinal property name, using the first validated occurrence's expression span when present. Pattern keys have no AST span.
Known names on another owner, map fields and dynamic subscripts do not warn. Every property-access
AST form resolves ORDER BY aliases before classifying its receiver. Writing statements skip property
analysis, including correlated EXISTS and pattern comprehensions. Results, explicit transactions and ordinary execution are preserved;
EXPLAIN performs the same admission and reports the same warnings without execution.

The catalog maintains a property-name directory alongside its existing version directory, loaded
from catalog records and updated on publication, undo and version purge. Resolution checks snapshot-visible
writer stamps in memory, without decoding catalog records or scanning labels, types or entities.
Entity records currently embed string keys; there is no separate property-token identity to consult.
Properties written on a label or relationship type register a key under that definition.
Unlabeled writes use a private identity for discovery. Removing a value retains its key
across reopen.
Resolution and warning admission share one cached result per ordinal name across the statement.
Known-only caches are borrowed during planning and returned on success or failure; diagnostic lists
remain owned by their results. Only misses allocate diagnostic state and formatted messages.
Resolver and ordinary planner object sizes stay fixed. Isolated Release scalar/aggregate dispatch remains
17,130.368 / 58,094.944 B/query, matching the base; read-path allocation guards remain in force.
The typed DatabaseResult.Diagnostics carrier and wire Diagnostics messages already
carry warnings; no public API, assembly reference, disk format or wire change is required.

This follows the readOnly and entity-kind checks in the local Neo4j reference
`C:/Source/repos/neo4j/neo4j/community/cypher/cypher-planner/src/main/scala/org/neo4j/cypher/internal/compiler/planner/CheckForUnresolvedTokens.scala:53-59,78-85`.
GqlUnknownPropertyWarningTests, the profile execution corpus and GraphWireDiagnosticTests cover
in-process, typed AST, InMemory and TCP behavior, including continued authenticated-session use.

| Code | Severity | Condition |
| --- | --- | --- |
| CG01023 | Warning | Statically named entity property is unknown database-wide in a read-only statement |

The shared eleven-stage schedule includes four late index/memory adapter failures after real
undo brackets have committed. Each requires a separate physical-progress observation before
adapter failure, followed by exact target, outer and root recovery. The Transactions design
records the covered cells and transport-specific exclusions. Matched MERGE conformance runs
in-process and on both transports, requires memory-ledger growth and its removal by undo, and
checks an unchanged journal plus zero physical brackets and durability waits.

## Named savepoint integration (#1726, XT-4)

The GQL session dispatches SAVEPOINT name, RELEASE [SAVEPOINT] name and ROLLBACK TO
[SAVEPOINT] name through protected root controls before opening autocommit work. Names and
duplicate/descendant lifetime belong to the root transaction; row/index/lock undo remains in
the existing model adapters. The enclosing transaction stays open and can commit after undo.
Ordinary failed statements and invalid named controls preserve this model's full-abort rule.
Only whole ROLLBACK recovers those failures; ROLLBACK TO preserves CG04007. This is the recorded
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

## Savepoint conformance (#1726, XT-5)

SavepointMatrixTests applies the shared undo-failure schedule to real Graph mutations,
checks retry/outer/root recovery and exact committed contents, and reopens live crash images
captured during undo before source cleanup. The Transactions design records the complete
cross-model matrix and the existing reader, lock, cancellation and lifecycle suites.

## Anonymous savepoint adapters (#1726, XT-3)

Catalog undo removes the exact undone metadata reference, including definition, child-name and
schema-name directory routes. GraphStore records what a publication adds to its memory, only for
marked writers: a new definition id, and the label or type tokens the store did not know. A write
that adds neither records nothing here, because the element trees undo their own entries. Undo
removes the same again. It is idempotent across failed undo brackets and whole-transaction abort,
and never materializes the full graph. IndexUndo equality/hash use the immutable store identity and
physical index generation. Shared record/index undo restores postings and constraints with these
directories before marker-scoped locks are released.
Marked entity/definition publication and its directory before-image are recorded inside the
admitted apply, before the physical bracket commits. A host rollback claiming the end after apply
therefore sees the complete ordered ledger; no late marked directory entry can outlive or reorder
that undo. Unmarked writers publish only after successful bracket commit, so a refused commit
cannot leave label/type tokens or definitions for rolled-back pages. Scope registration
publishes immutable dictionary snapshots under the existing catalog monitor; the existing writer
lookup moves to the publication decision without adding a lock or lookup to unmarked writes.
Only marker registration/release copies these snapshots; the last release restores null.

Markers remain memory-only. Storage uses format 5. This requires no model record, catalog, index or wire
format changes. Named controls and language/session admission are provided by XT-4. The engine tests
exercise real writes before/after a marker, undo, write-again and copied live crash images with
and without the root commit. A deterministic after-apply hook races a claimed host rollback;
pinned Snapshot and fresh READ COMMITTED readers must progress within physical undo.

## Database-wide schema names and named constraints (#1738, GQ-D1)

Index and constraint names share one database-wide, ordinal case-sensitive namespace. A name
lookup uses a version-aware name directory; it never scans every label. The database writer
lock serializes reservations through commit or rollback. A stale Snapshot writer reports the
existing CG04007 conflict; a current duplicate reports CG03008. Label/type names retain their
separate namespaces. Equivalent type or existence constraints on one property refuse with
CG03009, as do incompatible constraints and graph-type declarations. This follows Neo4j's global name
checks and equivalent-rule refusal in
`C:/Source/repos/neo4j/neo4j/community/kernel/src/main/java/org/neo4j/kernel/impl/newapi/Operations.java:2318-2349`.

Subject to [ownership](#catalog-definition-ownership), a constraint and a graph-type declaration
can require the same type. A conflicting type
reports CG03009 before the executor scans the owner's data, even for an empty owner.

A constraint record stores the parent GUID, name, owner, property key and optional type. A null
type denotes existence (a non-null property is required); a type rule permits absent/null values.
CREATE CONSTRAINT streams the owner's label or relationship-type postings, including self-loops,
under the writer lock and latest visibility. It retains only members that need new values,
stops at the first violation with CG03010 and visits no nodes for an empty type.
INSERT, SET, REMOVE and MERGE check the named constraints on every owner. DELETE can remove
constrained entities. Property violations carry CG03003 in the diagnostics. The message
omits the code until the wire boundary.

Creating a constraint registers a missing property key in the same transaction. Failure
rolls back both records. Dropping a constraint leaves the key and the other constraints
in place. A constraint has its own owner.
SHOW PROPERTY KEYS derives DATA_TYPE and IS_REQUIRED from the visible constraints.
SHOW CONSTRAINTS lists their names.
SHOW INDEXES orders indexes by label then name. DROP INDEX writes both physical and catalog
tombstones. Dropping an absent named object reports CG01021. Oversized encoded constraint
metadata reports CG02009.

The [catalog format](#catalog-on-disk-format) identifies each constraint and its owner.
The open checks it on the recovered pages, before recovery writes any of them.

Constraint-free property reads skip constraint-list allocation. The NativeAOT sample checks
named creation, discovery, enforcement and independent drops. CREATE INDEX checks the shared
name before building. Crash images cover committed and abandoned constraint creation and
drop, independent identities and named-index drop. An empty catalog has no versioned records.

| Code | Condition |
| --- | --- |
| CG01021 | Named index or constraint to drop is absent |
| CG01022 | Schema property references another FOR variable |
| CG03008 | Shared database-wide schema name is taken |
| CG03009 | Duplicate constraint kind or incompatible property type rules |
| CG03010 | Existing data violates a new named constraint |
| CG04025 | Schema DDL inside an explicit transaction (Cohesion policy) |
| CG06019 | Unsupported catalog record format; only v12 is admitted |

## Schema text coordination (#1738, GQ-D2; #1249)

GqlSchemaCommand is a standalone semantic AST. The parser bypasses the graph-query capability
scan for recognized DDL, so ON never becomes an unknown function. GraphDatabaseSession routes
valid row requests to GraphSchemaExecutor; invalid hand-built combinations and path requests use the
existing CG05001 admission refusal. Schema commands normalize parameter-map keys through the
same contract as SHOW, although the grammar takes no parameter operands. Ordinary queries
retain the existing planner/executor path and operation layout.

For index creation the session checks the target and options against `GqlSchemaCommand.Method`.
GraphSchemaExecutor maps that method to the corresponding `GraphIndexKind` when it writes the catalog.
For DROP INDEX it resolves the stored kind by name. The catalog and storage layers remain
independent of the language enum.

The executor admits a single statement. It refuses an explicit transaction with CG04025
before taking the writer lock. The failed statement aborts that transaction and preserves
the code in Diagnostics. The lock serializes the complete autocommit transaction.
Constraint validation and definition drops stream owner postings. Empty owners decode
no unrelated nodes. A refusal stops at the first violating entity. Index backfill also
uses the owning label's postings. Deterministic storage visit counters pin these bounds.

Index creation saves a missing label and untyped property metadata in the operation that owns
the logical and physical index. Text constraint creation similarly saves its missing owner
before calling the shared independently named constraint core. A catalog conflict, oversized
record/key, cancellation or failed validation rolls all discovery back. Successful rule drops
retain discovered tokens. Conditional name/equivalence checks run after writer-snapshot refresh,
before discovery, including requests queued behind committing or rolling-back reservations.
Catalog-level staging tests preserve the lower layer's stale-snapshot and lock-handoff coverage;
public-schema tests now assert the explicit-transaction refusal.

Every admitted schema write starts and validates its statement budget inside the operation,
after the explicit-transaction refusal and before writer-lock acquisition. The request can
lower the engine ceilings through GraphQueryLimits. Validation and definition-drop
scans charge the same owner-posting work and cursor-memory callbacks as ordinary statements.
Index backfill reserves growing entry-buffer capacity and owned keys before retaining them,
stores only source references and keys, and charges both scans and tree insertions. Callbacks charge work and
memory to the schema operation. All memory grants unwind with the
schema operation; CG05004/CG05020 exhaustion rolls back rules, name reservations, physical
index writes and discovered tokens through the normal failed-statement path. Invalid limits
retain CG08021. No diagnostic identity or persisted format changes.

Defaults (including generated-name hashing, scalar aliases, conditional matching, affected counts,
definition syntax and SHOW CONSTRAINTS ordering) are specified in Graph.Language DIALECT.
Generated identifiers depend only on semantic names/types and have no runtime hash randomization.
No persisted format, wire capability, EventSource or public interface changes are required.

Local Neo4j references, consulted without copying code:
`community/cypher/front-end/parser/v25/parser/src/main/antlr4/org/neo4j/cypher/internal/parser/v25/Cypher25Parser.g4:1205-1232`
defines optional names, conditionals and single-owner schema patterns;
`community/kernel/src/main/java/org/neo4j/kernel/impl/coreapi/schema/SchemaImpl.java:610-630,907-925`
creates label/type/property tokens through the same transaction as the rule;
`community/kernel/src/main/java/org/neo4j/kernel/impl/api/KernelTransactionImplementation.java:2093-2123`
forbids data/schema write-state mixing, a narrower policy than Cohesion's explicit-transaction refusal.
The deterministic naming algorithm is Cohesion's own; it follows the reference's optional-name
behavior without claiming byte-identical Neo4j names.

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
The isolation loop waits for positive-work completions under its hang guard. A slow healthy producer with extra
WAL wakes covers the early no-op exit under concurrent engine load.
The index maintenance lane processes queued B+Tree leaves in SQL, Key-Value, Documents and
Graph. Blob has no B+Tree lane. Grouped-commit resilience uses worker flush and self-help
events. Hung-checkpoint progress uses a 30-second hang guard instead of a short
throughput window. Slow-cadence, producer and observer regressions cover runner pauses.
No public type, visibility grant, project reference or storage format changed. Storage exposes
its pending-commit and dirty-page scheduling hints without exposing buffer-pool frames.

## Runtime child-root diagnostics (#1247, #1364)

The process-recovery verifier uses Blob's linked test-only `CrashReopen` source for its actual
open after fixture termination (#1713). Only native sharing/lock failures (0x80070020/0x80070021,
or EWOULDBLOCK/EAGAIN errno 11 on Linux and 35 on macOS),
including coded storage wrappers, retry. A successful open decides readiness; 25 ms pacing and
a 30-second hang guard bound the wait and name the file and last error on timeout. The engine
returns `CK06008` immediately for a sharing violation.

An autocommit statement whose commit succeeded reports success even if releasing its
ReadCommitted snapshot pin fails during disposal (an OutOfMemoryException still propagates).
Cleanup still releases the session hold;
the coordinator owns any remaining pin until shutdown. Event 13, `StatementCleanupFailed`
(Warning; database, exceptionType), records the cleanup failure without changing the durable
outcome or inviting a duplicate retry.

A CommitAsync or RollbackAsync that the closing coordinator refuses before claiming its
end reports DatabaseException with structured CG09019 and ObjectDisposedException as
its cause. The transaction ends without committing; database disposal aborts its context.
An ODE from a protocol read/write faults the server session without any further error write,
including the generic pump's best-effort Internal response. A non-transport ODE during result
streaming aborts an explicit transaction and reports CG09019 while keeping the authenticated
session ready.

Runtime storage failures, including wrapped I/O, use structured `CG06006` Diagnostics and
plain embedded messages, matching open. Begin and
operations share the translator. Attached-index damage leads with `CK06003`, retaining the
index cause and `CK06102` plus `CG06006`; other index failures use `CG06006`.

## Create and open failures

Under the [shared failure rules](../../Assimalign.Cohesion.Database/docs/DESIGN.md#create-and-open-failures),
a failed file, storage or index operation raises `DatabaseException` with `CG06006`. The message
names the operation to retry once the condition is resolved. If storage goes offline, create
reports the same storage failure and open raises `DatabaseOfflineException` with `CG06012`.
This holds whether or not a commit record was written.

`CG06006` also covers malformed catalog records and I/O failures inside catalog or
index-registration wrappers.
Any failure during construction takes the acquired storage offline before disposal.
This preserves the journal without checkpointing an unfinished creation or partial recovery.
If taking the storage offline fails, the engine leaves it open.

## Storage corruption (#1160)

The [root corruption rules](../../Assimalign.Cohesion.Database/docs/DESIGN.md#storage-corruption-1160)
preserve the original cause and page context. A reclaimed slot reads as absent.
On create or open, a storage corruption report also carries `CG06018` for unrecoverable files. Graph
sends the cause diagnostics after the transaction diagnostic. Source offsets belong only
to the original failed statement.

## Wire contract ownership

`Assimalign.Cohesion.Database.Graph.Protocol` owns this model's wire messages, codecs, family singleton and transferred value shapes (13 public types). Both engine and remote client reference that one assembly. Its public namespace and RootNamespace equal its project name. Engine requests, planning, catalog, storage and server lifecycle stay in `Assimalign.Cohesion.Database.Graph`. This extraction preserves wire bytes and validation; moved public types intentionally change namespace and assembly identity with no forwarders.


## Model component boundaries

The engine's catalog and storage components are internal. Both `src/Internal/Catalog/`
and `src/Internal/Storage/` use the `Assimalign.Cohesion.Database.Graph.Internal` namespace.
Schema metadata and the index enums live in `src/Internal/Catalog/ValueObjects/`.

The engine owns storage strategies, entry codecs and catalog-aware persistence in
`src/Internal/Engine/Storage/`. Record spaces and physical location packing belong to
the storage layer in `src/Internal/Storage/`.

The architecture test checks engine → catalog → storage → shared kernel by resolving symbols
against the compiler's actual sources and references, including partial and generated types.
It treats the public schema definitions as part of the catalog layer.
Storage can reference shared Storage, Transactions, Indexing and the platform reference pack.
The catalog can also reference the Database root and Types. Generated resources and assembly
metadata are shared infrastructure.

## String comparison and collation (#1025)

Full-text analysis affects only the indexed tokens and query operands. Ordinary string property predicates use case-sensitive .NET
ordinal (UTF-16 code-unit) comparison; property index keys encode the same order.
Labels, edge types, property keys, and query variable bindings retain ordinal,
case-sensitive identity. Administrative database lookup remains
ordinal-ignore-case. SQL database defaults and `COLLATE` overrides do not apply
to GQL or graph storage. Configurable graph collation is deferred; no case or
accent folding is applied to stored labels or property values.

## Composition and frozen contracts

The fifth database engine follows Documents' parser/planner/executor composition and Blob's
engine-owned lifecycle. `GraphDatabaseEngine` is the public factory and engine; the engine, its
database (`GraphDatabase`), session, transaction, server and builder are public sealed types, the
first five leaves of the area root's bases ([Concrete types](#concrete-types-concrete-types-plan-phase-4-1260)),
while the planner, executor, server session and storage strategy are internal. Its dependencies
are the area root, Connections and the Graph.Language package and its own Catalog and Storage components. Storage uses
shared Storage, Transactions and Indexing rather than another pager, journal or lock manager.

| Component or package | Responsibility |
| --- | --- |
| `Database.Graph` | Engine, sessions, typed operations, planning, scalar/path execution, and graph protocol server |
| `Database.Graph.Client` | NuGet-only scalar and path client over the shared connection pool; references Graph.Protocol and Database.Client |
| `Database.Graph.Language` | ISO GQL subset, AST and syntax/capability diagnostics |
| `Internal/Catalog/` in Database.Graph | Snapshot-visible labels, types, property keys, index metadata, ownership and named script records |
| `Storage/` in Database.Graph | Record encoding, kernel adapter, adjacency and property B+Trees |

The engine references the area root, transport abstraction and its model packages; the protocol
and security contracts arrive through the area's root composition. These are dependency edges:

```mermaid
flowchart LR
    Engine["Database.Graph"] --> Root["Database"]
    Engine --> Connections["Connections"]
    Engine --> Language["Graph.Language"]
    Engine --> Catalog["Graph Catalog component"]
    Engine --> Storage["Graph Storage component"]
    Client["Graph.Client"] --> Wire["Graph.Protocol"]
    Engine --> Wire
    Client --> SharedClient["Database.Client"]
```

`GraphDatabase` takes an explicit `GraphDatabaseSession` for each data operation. Every entry point
checks the session's database identity; sharing an engine or database name is insufficient.
Administrative database lifecycle belongs to the engine. GQL statements operate on the
session's database and cannot select another server, database or graph.

## Physical records and adjacency

Each logical database owns `graph.dat`, `graph.log` and `graph.bak`, in the directory
`<RootPath>/<storage name>` when it is file-backed (see "Database names and directories" below).
All records start with the
shared 16-byte little-endian writer/deleter transaction stamp. The graph payload's byte 16 is the
kind, byte 17 is format version 8, bytes 18–25 are a nonzero unsigned 64-bit identity and bytes
26–33 hold the entity's increasing revision or the kind-3 method (0 exact, 1 text,
2 full-text, 3 vector, 4 point). Formats 1 through 7 are refused before logical recovery scrub,
with CG06017 and the remedy to recreate the database; no upgrade path exists. Graph
identities are reserved from the shared storage sequence allocator, so rollback does not recycle
an identity. Database-local IDs must always be paired with the correct session.

| Page owner / kind | Payload after the stamp |
| --- | --- |
| Owner 0, catalog | Catalog record version, discriminant and encoded definition |
| Owner 2, kind 1 | Common graph header, label count and (string, catalog GUID) pairs, then scalar property map |
| Owner 2, kind 2 | Common graph header, source ID, target ID, catalog type GUID, type string, scalar property map |
| Owner 2, kinds 1 and 2, overflow | The same layout with bit 0x80 set in the kind, a chain index in the place of each part that left, then the chain pointers and their count |
| Owner 2⁶³, kinds 1 and 2 | Header of the version that wrote the chain, remaining byte count, next location and immutable payload |
| Owner 3, kind 3 | Common graph header, indexed label and property key or the name of a full-text, vector or point index and an empty key |
| Owners `UInt64.MaxValue - 4` and `- 5` | Index pages of the node and relationship directories: the identity in big-endian order leads to the packed location |
| Owner 1, kinds 4, 5 and 6 | Zero stamps, kind/version, tree object ID and signed root page. A negative root marks construction or retirement. Each registration uses 34 bytes |

Counts and fixed integers are little-endian. Strings use BinaryWriter's UTF-8 encoding with a
7-bit encoded byte-length prefix. Property maps are ordered by ordinal key and preserve scalar
type tags. The exact tag table and index tuple encodings live in
[Graph storage design](DESIGN.md#storage-component), which
is the format reference for another reader. Properties support null, Boolean, string, integral,
decimal, finite floating point, point and vector values. The large parts of an entity use the
overflow chains described in the storage component.

The adjacency B+Tree keys (node ID, direction, catalog type GUID, relationship ID), pointing
to the relationship's packed record location (page ID << 16) | slot. A relationship has outgoing
and incoming entries, including a self-loop. The engine resolves a simple type by catalog name;
Boolean type expressions select the visible catalog IDs they accept. Wildcard/untyped hops read
all types. Statement-local selections are cached per pattern and invalidated by INSERT type
discovery. Fixed and quantified hops reverse direction when expanding left of the anchor.
The overlay indexes newly created edges by the same node/direction/type tuple, so irrelevant
pending edges add no physical candidates. Self-loops appear once for both-direction reads.
Dropping a relationship type checks only that catalog ID's outgoing ranges and stops at the first
in-use edge; existing schema handoff tests cover the refusal and concurrent deletion paths.

The diagram shows the references stored by the adjacency and property trees; relationship records
carry endpoint identities referring to node records.

```mermaid
flowchart LR
    Adj["Adjacency B+Tree: node, direction, type ID, relationship"] --> Rel["Stamped relationship record"]
    Rel --> Src["Source node record"]
    Rel --> Dst["Target node record"]
    Prop["Property B+Tree: scalar, node ID"] --> Src
    Reg["Persisted tree registrations"] --> Adj
    Reg --> Prop
```

A filtered incident lookup costs O(b log E + r) index work for b bounded batches across selected type/direction ranges
and r retained entries in them, decoding k visible references; deterministic identity ordering adds O(k log k) CPU work. Direct
traversal uses these same selections and ordering with O(Vvisited) visited state. A label scan seeks MVCC postings keyed by (catalog label GUID, node identity), decoding only
visible matching references in identity order. Its index work is O(b log P + r) for b bounded batches and retained
postings r in the selected label range; unrelated nodes add no record decodes. A property equality anchor
instead seeks its shared B+Tree in `O(b log N + candidates)` for b bounded batches after locating index metadata, then sorts its matches.
Index numeric keys normalize
integral, decimal and finite floating point values through double conversion. Full scalar comparisons
filter index candidates using exact reduced numeric fractions across all numeric types, including
floating operands, so key collisions cannot change equality or lose adjacent large integers.
All node creation, replacement and deletion paths maintain property indexes. The sealed
GraphStore exposes UpdateNodeAsync and UpdateRelationshipAsync; GraphDatabase adds no public
update verb. Its GQL SET/REMOVE stages use a statement-local working copy, so rows observe earlier
rows and items evaluate left to right, while publishing one replacement per updated entity at
statement completion. Later scans, index seeks, traversals and endpoint functions consult that
working copy. Every binding is refreshed after an update stage, including nested lists/maps/paths;
updated entities retain read-only label and property collections when returned to callers.
Refresh traverses shared composites once per stage, memoized by reference identity, copying only
branches containing touched identities and retaining unchanged lists and maps. Refreshed maps
remain `ReadOnlyDictionary`. Scalar evaluation resolves entity leaves through the current working
copy, preserving left-to-right reads without rebuilding composites per row or assignment.
INSERT reserves stable identities from storage, stages the complete entities, then inserts their
final working copies once, nodes before relationships. A cascade discards pending relationship
updates just as explicit relationship deletion does; the affected count includes explicit targets.

Each persisted replacement tombstones the old record and moves every label posting and property-index entry or
both direction-specific adjacency entries (also for a self-loop) and its relationship-type posting to the new location in one physical bracket.
The replacement moves the entry of its identity directory in the same bracket. Older snapshots
retain the old records and index entries; rollback removes replacements and restores old stamps.
Purge reclaims only versions no snapshot can see, and pruning removes their entries.
The process fixture checks
committed updates and an in-flight indexed-name update through index seeks and label scans.

SET NULL removes a property; INSERT still stores explicit NULL. Map replacement removes absent
keys and map merge preserves them. Labels and keys reuse INSERT catalog discovery and resulting
property-set validation. Type-exact no-ops write no version and count zero. The mutation count is
created entities plus distinct entities changed at any point, counting an entity created then
updated once. Restoring an original value later still counts and publishes that entity, preserving
Snapshot first-updater-wins conflicts. An entity whose assignments were all no-ops skips
replacement. Row-returning mutations carry the same count over
the existing ResultComplete frame. EXPLAIN
describes update stages and their targets without executing them.

Autocommit runs at ReadCommitted and pins its statement snapshot. Every mutation entry point,
including typed creates/deletes and catalog/schema writes, retakes a ReadCommitted snapshot after
taking the writer lock. A GQL write takes its plan again for that snapshot, a kept one when it fits,
so queued increments serialize.
Both plans use the same parameter values, even if the caller changes a list during the wait.
Refresh replaces only the statement view. The earlier pin still protects the newer view from
pruning without another transaction begin or rollback in the journal. Explicit Snapshot writers
retain first-updater-wins. Relationship insertion
checks latest endpoint existence, so a concurrent endpoint property replacement does not abort it.

Behavior references (consulted, no code copied), relative to C:/Source/repos/neo4j/neo4j:
`community/cypher/interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/pipes/SetOperation.scala:103-108`
removes NULL properties; `community/kernel/src/main/java/org/neo4j/kernel/impl/newapi/Operations.java:3116-3119`
requires both the same value type and equal value for a no-op;
`community/kernel/src/main/java/org/neo4j/kernel/impl/api/state/EntityStateImpl.java:68-75`
retains assigned values in transaction state, including a restored original value.

### Database names and directories

A file-backed database's directory is `<RootPath>/<storage name>`, where the storage name is the
invariant lower case of the database's name (#1392). Database names compare ignoring case, so every
spelling reaches that one directory on every OS: on Linux an open of `SALES` finds `sales`, a create
of `SALES` after `sales` is refused as existing, and a drop of `SALES` drops `sales`.

- **The directory** is computed from the name by `DatabaseFileNames`, the function every
  model shares (see §3.3 of the area design).
- **One name rule on every OS.** 1 to 128 ASCII letters, digits, `_`, `-` and `.`, no leading,
  trailing or doubled dot, and no Windows device name before the first dot.
- **Enumeration** takes each directory under the root that is a lower-case valid name holding
  `graph.dat`, so it skips a case-variant directory made outside the engine. Such a directory is
  outside the contract: on Windows and macOS the file system resolves an open's lower-case path to
  it.
- **A database is its data file.** An open needs `graph.dat` too, so a directory without it, left
  by an interrupted create or drop, receives a coded `DatabaseNotFoundException`. Only a
  declared create can retry in an empty directory. An explicit drop removes the directory.
  `TryGetDatabase` returns false when a name breaks the rule.
- **The reported name** is the spelling the storage header kept from the database's create,
  whatever spelling opened or listed it.
- **In memory** the engine's `DatabaseMemoryFiles` keys the `graph` file set by the same storage
  name.

`GraphDatabaseNameTests` pins each case in memory and on disk, asserting the exact directory names
it leaves with ordinal comparison, so the tests prove the mapping on Windows, whose file system
folds case, as on Linux.

After startup version negotiation, a disposed engine or engine-wide failure gets
`Unavailable` first. The server then checks the shared `DatabaseFileNames` rule before
authentication. An invalid name gets `DatabaseNotFound` with the same reason as
`AddDatabase` and the SDK.

### Interrupted creation (#1421)

A missing journal or backup beside an established data file gives `CG06018` in
`DatabaseException.Diagnostics`. A complete header proves the sidecars existed at creation.
Their absence can mean an interrupted drop or lost acknowledged commits. The engine never
silently recreates a sidecar, even beside an empty closed database. Preserve ambiguous
files and restore a complete backup. This follows Neo4j's
missing-log refusal (community/configuration/src/main/java/org/neo4j/configuration/GraphDatabaseSettings.java:697-698;
community/kernel/src/main/java/org/neo4j/kernel/recovery/Recovery.java:1146-1153).
Before any header slot verifies, only a declared create can start over, subject to
the [shared restart rule](../../Assimalign.Cohesion.Database/docs/DESIGN.md#interrupted-create).
An empty directory or only empty sidecars give `CG06018` on ordinary open or create.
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

## Transactions, atomicity and recovery

One `TransactionCoordinator` per database owns MVCC, logical undo, journal durability, lock
management and physical statement brackets. A conservative database writer lock serializes writers
through their logical commit or rollback; readers use snapshots. Metadata and affected graph
records are checked against the latest committed view after lock acquisition, so a stale writer
cannot create an orphan endpoint or bypass a newer schema constraint. A property key that another
transaction added to the same label or type restricts nothing and does not abort the writer. Adding
the same key in both transactions is a write conflict. The engine's latest
snapshot excludes committed contexts still tracked between lock release and untracking
(#1665), mirroring Documents' filter (db1a2e3bf) while preserving caller-owned writes and
excluding every other tracked context; node/relationship metadata conflicts, label/type
in-use checks and property-metadata validation all use it. Catalog/store latest snapshots
already filter to active contexts for property-key deletion, metadata/record conflicts
and index creation/population/deletion. PostgreSQL likewise ends transaction visibility
before lock release (`src/backend/access/transam/xact.c:2425-2430`).

Node creation and label/key metadata participate in the same logical transaction. Relationship
creation writes its record and both adjacency entries in one physical bracket. Deleting a node
with `DETACH DELETE` tombstones its incident relationships, adjacency and property entries with
the node atomically. Plain GQL `DELETE` refuses a still-connected node. `DELETE r,a` first deletes
explicitly selected relationships, then checks the nodes. The frozen typed `DeleteNodeAsync`
contract explicitly cascades and is implemented that way. Any statement failure rolls back the
owning logical transaction. An autocommit statement's transaction is its own; an explicit session
transaction is aborted as a whole and stays aborted until the caller rolls it back, as
[Failed statements in explicit transactions](#failed-statements-in-explicit-transactions-1188)
describes.

Snapshot and ReadCommitted isolation are supported. ReadCommitted captures and pins a statement
snapshot, so metadata and each hop of a traversal share a visibility horizon. Serializable is
rejected rather than silently weakened. Explicit transactions use the session API or ISO text
`START TRANSACTION`, `COMMIT` and `ROLLBACK` over Execute (#1540, D5). Text START uses Snapshot.
`BEGIN [TRANSACTION]` aliases START TRANSACTION (#1725); reserved `Transaction` byte 9 is still rejected with
`ProtocolViolation`. Results materialize before
the statement transaction is released, so result iteration cannot race record reclamation.
Statement pins use `TransactionCoordinator.BeginSnapshotPinAsync` (#1351), retaining their
manager registration, fixed snapshot and existing rollback/disposal release paths. Pins remain
in the current-transactions gauge but move none of the begin, commit or rollback rates and
emit no Verbose kernel lifecycle events. A real explicit rollback still counts. Read-only pins
append no lifecycle records (#1280); registered statement snapshots are outside this change.

Open defers the storage checkpoint, performs physical WAL recovery, validates graph/index formats
before coordinator record scrub, opens catalog/store indexes, purges unproven index writers using the same recovery
plan, and checkpoints last. The process fixture exits after committed graph/index creation and
after uncommitted detach/insertion page write-back, without disposal. Restart must recover the
committed path and index, remove partial nodes/types/edges, and undo partial tombstones; it then
reopens a second time to verify the recovery checkpoint.

Recovery fixtures compare selected-label reads before and after an uncommitted labeled create
and relabel: the committed label ranges and properties survive, while partial postings disappear.
The process fixture exits after page write-back with both operations still uncommitted and
checks the same committed label membership after recovery and a second reopen.

Each fixture must belong to every solution that includes its test project, and the build fails
if the fixture output is missing for the selected configuration. The Graph test build copies
`Graph.RecoveryFixture` outputs beside the test assembly, allowing `dotnet test --no-build`
after a Debug or Release solution build.

### Whole-pattern MERGE execution (#1735, GQ-M2)

The planner treats GqlMergeStage as a writing stage and validates both SET bodies through the same
local validation as ordinary SET. It admits one creation-compatible fixed path and binds all path
variables before checking branch items. Equalities see only the incoming scope and are evaluated
once per input row; known null/invalid equalities also fail EXPLAIN (CG03004). Dynamic invalid
values fail before the seam or creation. A bound null/missing/incompatible entity uses CG03005.
The language DIALECT records repeated branch ordering, undirected orientation and bare repeated
node variables. Already-declared relationship variables refuse during planning (CG03007); labels
or properties on a repeated or incoming node refuse there too (CG03006), including EXPLAIN.
No new public execution boundary or interface is added.

| Code | MERGE condition |
| --- | --- |
| CG03004 | Null, non-finite or non-scalar equality, proven at planning or evaluated per row |
| CG03005 | Null or absent bound node, or incompatible bound identity |
| CG03006 | Repeated or already-bound node decorated with labels or properties |
| CG03007 | Relationship variable declared before MERGE |
| CK04002 | Statement or session ended while the database is live, including writer, parent and pattern lock queues and late grants |

The executor gives every anonymous element a collision-free internal binding, constructs a fully
evaluated path and lock identity, then delegates both probes to GraphMergeConcurrency. Each probe
uses the supplied read view through GraphUpdates, includes overlays, and enumerates every complete
match. Its freshness read set includes all matched elements and bound node identities, even
when the remaining path has no match. Each probe re-reads incoming node and relationship values
at its supplied view, including overlays, so ON MATCH expressions and replacement construction
cannot republish stale incoming properties after a ReadCommitted pattern wait. That refreshed
view also supplies incoming aliases outside the pattern to ON CREATE. Each incoming entity
refresh checks cancellation and consumes one work unit. Work and both probe result tables are
charged to the statement budget and released per input row. Output copies leave probe tables
immutable while branch SET updates and binding cleanup run. Creation reuses bound nodes;
later bare occurrences reuse the first node slot without merging labels or property maps.
Both branches use ApplyAsync. After all input rows, RefreshMergeBindings refreshes the complete
output table through SET's recursive alias refresh. Ordinary creation validates schema before entering the overlay;
MERGE creation discovers definitions and checks supplied property types then, defers Required
checks until ON CREATE has finished, and validates every created entity before the row leaves
that branch. An entity still missing a Required property refuses with the existing CG03003.
ApplyAsync validates complete changed entities after each SET branch. The one-time PublishAsync
owns storage publication and affected counts; it does not own schema validation.

The planner chooses an indexed label/property for row-dependent MERGE equalities and retains
the expression as its value placeholder. The executor substitutes the already-evaluated row value
before both probes, so an UNWIND upsert performs a seek per row and view. Row-dependent
seeks rank ahead of every label or relationship-type scan, including zero published counts,
because those estimates exclude the growing statement overlay. EXPLAIN renders the placeholder
as GQL expression text. Property seeks maintain a lazy value-keyed view of current
overlay postings for each label/property, updated on creation, replacement, relabeling and deletion.
Exact graph scalar equality supplies the keys, including numeric equality across CLR tags.
Building a view charges each earlier overlay entry once; each probe charges its value lookup and
matching entries, and each subsequent change charges index maintenance. Persisted candidates
whose identities are in the overlay are already suppressed; original-value removal postings
would duplicate that check and are not retained. Overlay label scans visit only the selected
label's postings; unions deduplicate those postings, and only NodeScan visits every overlay node.
Every visited candidate is charged, including property-residual rejections. This follows Neo4j's
label-specific transaction diff set in
`community/kernel/src/main/java/org/neo4j/kernel/impl/newapi/DefaultNodeLabelIndexCursor.java:58-68`
(local clone, behavior consulted; no code copied). Retained change buckets and entries use
the existing statement memory lease. The MERGE read-view override lives in MERGE's lazy state,
so this cache adds no object size or eager allocation to ordinary writes. This follows Neo4j's
value lookup of transaction-state index additions at
`community/kernel/src/main/java/org/neo4j/kernel/impl/newapi/TxStateIndexChanges.java:333-345`
(local clone, behavior consulted; no code copied). Latest probes retain
the dropped-index fallback to a label scan. MATCH chooses its own seeks by a value of the row
([below](#seeks-by-a-value-of-the-row)).
EXPLAIN describes the probe and both branches; InMemory/TCP conformance and NativeAOT exercise the
same stage. Ordinary INSERT/SET/DELETE/MATCH retain their existing paths and lock resources. Release fixtures
retain their base allocation ceilings: the MERGE count box is allocated only in its branch, and
flow cleanup reuses RunAsync's existing finally without growing ordinary operations.
The fix-pass Release fixtures retain the pre-fix MATCH planning/execution minima and enforce
the measured ordinary INSERT, SET and DELETE allocation ceilings; MERGE-only checks avoid
captured delegates that would grow every plan's closure.
Ordinary-write measurements run their own warm-up in a fresh fixture process with fixed catalog
label identities, keeping the posting layout and runner state reproducible. Their ceilings use
that fixture's current-head minima plus 128 bytes, excluding the 4096-byte difference previously
observed in combined runs; that difference is not attributed to snapshot bookkeeping. Injection
tests require the guards to reject an additional 1 KiB on INSERT and DELETE, and a 129-byte payload on SET and DELETE. Successful assertions stay
outside measured loops; unexpected outcomes still fail immediately. Existing MATCH ceilings
and runtime compilation settings are unchanged.

### Internal MERGE serialization contract (#1735, GQ-M1)

`GraphMergeConcurrency.MatchAsync` executes every GQL MERGE decision (#1735, GQ-M2).
Call it inside the existing operation failure bracket, before choosing match or create. Supply
`GraphMergePatternIdentity` after binding: node binding slots with bound IDs, ordinal labels and
evaluated property equalities, and fixed relationships with endpoint slots, type, orientation,
optional bound ID and equalities. Repeated variables reuse a node slot; variable names are absent.
Incoming edges swap endpoint slots. Node slots are canonical content tokens: sorting the node
and relationship multisets makes incoming/outgoing spellings, reordered node-only parts,
label/property order, duplicate labels, relationship-part order and undirected endpoint order
independent of source positions. Equal node tokens can conservatively collapse different
topologies, just as any lock-hash collision can over-serialize. Equal numeric values share the
existing exact-fraction hash. Null, non-finite and composite equalities, zero bound IDs, empty
patterns and invalid endpoint slots are refused with structured CG05023. This validates the
internal identity only; the executor validates language equalities first with CG03004.

The seam takes the existing exclusive database writer lock, then an exclusive logical pattern
entry in Graph's reserved `ObjectId = ulong.MaxValue - 3` lock namespace.
`GraphLockNamespaces` defines it once beside adjacency, label and relationship-type posting
namespaces (`ulong.MaxValue - 2 .. ulong.MaxValue`) and the two element directories
(`ulong.MaxValue - 5` and `- 4`). All six exceed the signed sequence
allocator's range, so no allocated catalog/property-index object can collide. The entry is a process-local
32-bit equality hash; collisions only over-serialize. An absent pattern is still a resource.
No registry, public API, Transactions change or storage format is needed. These locks belong to
the transaction and remain held through commit/rollback, including an empty or matched return.
The writer lock is mandatory: differently expressed overlapping patterns, and ordinary writes,
must also serialize with this decision. Ordinary INSERT/SET/DELETE acquire no additional lock and
pay no new check. The source comment establishes lock/latch order; probes take only read latches
and must neither mutate nor acquire locks. Normal operation abort and coordinator undo release
ownership on exception/cancellation/disposal; an ended owner's late grant is explicitly released.

The caller supplies a read-only whole-pattern probe over the supplied `TransactionSnapshot`,
including its statement overlays and every match's persisted node/relationship read set. The
seam owns an internal GraphUpdates read-view override around the latest probe, restored in
`finally` on success, failure, cancellation or disposal. Every overlay-aware lookup, anchor,
type selection and incident stream uses that view; type-selection caches are invalidated at
each view transition and ReadCommitted writer refresh, including cached absence. A latest-view probe
whose planned property index was dropped falls back to a label scan under the same locks. The probe returns complete matches, reports
every persisted entity read, and charges ordinary query work and retained memory to its budget.
At Snapshot, the seam probes the original view, compares every matched and bound entity's writer
and revision against the latest committed view, and probes that latest pattern view before
returning the original decision. A changed/deleted entity, fewer latest matches than decided
matches, or a create decision with a new matching pattern raises retryable
`DatabaseTransactionAbortedException` with structured CG04024. This
detects replacements even if values are restored, and checks bound endpoints even with no whole
match. Each entity revision comparison checks cancellation and consumes one physical-work unit
from the operation's query budget. Caller-owned uncommitted versions appear in both views;
overlay-only identities are absent
from both store views. Unrelated commits and additional matches beside unchanged existing matches
do not invalidate the original match decision. The match-count cross-check also catches an
incomplete entity read set when a decided match disappears. At ReadCommitted the seam refreshes
the statement view after the pattern grant and probes once, so a competing creator matches and
a concurrent property/label update or deletion re-matches to absence. Its existing snapshot pin
continues protecting that newer view.

MERGE allocates its statement caches lazily. While the transaction-long database writer is
held, it captures one latest-state view and one ReadCommitted writer view per statement; a
pattern wait invalidates them and refreshes after its grant. Reentrant mutation writer requests
reuse the captured view. The evaluated-pattern overload caches the most recent identity by
reference to an immutable evaluation key, including every bound id and equality. An evaluation
whose inputs change must use a fresh key. This one-entry cache retains no factory closure and
cannot grow with distinct input rows; the executor accounts evaluated operands and both complete probe results.

GraphMergeLocks is lazy and transaction-owned, including across statements. For marked writers,
tracker parent/entry/escalation before-images join the existing ordered undo ledger through
memory-only admission without durable writer enrollment. Root ends drain those changes before removing the ledger,
so a late tracker publication cannot orphan undo after rollback. A matching MERGE that writes no
data appends no journal record, waits for no durability and opens no undo bracket, even when an
fsync failure is armed. No tracker monitor spans
admission, an apply-gate wait or a lock request. ROLLBACK TO restores the pre-marker tracker and
its retained memory charge before releasing scoped grants; RELEASE transfers those effects to
the enclosing scope. Repeated undo and later MERGE therefore reacquire released grants without
a spurious CG05020. This follows PostgreSQL lock owner removal/reassignment
(src/backend/storage/lmgr/lock.c:2633-2723,2727-2805). A new parent/entry
charges 640 bytes to the acquiring operation's existing query-memory budget (CG05020 on refusal),
covering manager state and local bookkeeping. Each MERGE statement also accounts for all retained
pattern state from earlier statements; 256 additional bytes cover its statement cache. All query
leases end with the statement, so the tracker never retains a completed query's budget or value
workspaces. A smaller later query budget refuses even a previously held pattern if the retained
state exceeds that limit, aborting the explicit transaction. Each pattern first takes parent
IntentExclusive. After 128 distinct entry resources, new patterns use a single Exclusive object
lock in the same namespace. The earlier, at most 128 entry grants remain held until their owning scope is undone or
normal coordinator release; escalation never grows that set. This caps both retained lock state
and the manager's end walk without a new kernel release API or an unsafe early release. The
parent protocol preserves phantom serialization. While the writer lock remains, production never
waits on a pattern lock: raw test holders exercise those waits and escalation. If writer serialization
were weakened, competing IntentExclusive-to-Exclusive upgrades would surface as detected retryable
deadlocks. The database writer remains mandatory for
overlapping patterns and ordinary writes. Normal writes allocate no MERGE tracker or cache.
End cleanup fences tracker charges before releasing the statement lease on the same budget;
late autocommit grant cleanup cannot race that release. FinishAsync atomically publishes an ended
sentinel and disposes only locks, with operation release in finally. RunAsync releases the statement
memory lease on its flow after execution has stopped, even if teardown already ended the operation.
Late Merge access returns CK04002; a closing session also ends the statement before rollback
and pin release publish that sentinel. A disposed pattern tracker reports the same code when
teardown wins after the seam re-reads its state. Failed writer, parent and pattern queue waits
also use CK04002 when the session ends while the database is live. Database disposal takes
precedence and retains CG09019, including engine shutdown during UNWIND MERGE and a disposed
read inside a probe. Every failure releases late lock ownership before reporting its code.
The seam rechecks the sentinel before touching its cached tracker
and after a late grant. A losing CompareExchange releases its unpublished lease. End-between-grants tests assert budget
and lease release for both explicit transactions and autocommit operations.

Non-parallel tests exercise real transactions for creators, ordinary deleters/replacements,
directed/undirected relationship overlap, all matched entities, bound endpoints, overlays,
unrelated commits and every return/failure/disposal path. Threaded stress runs for at least
250 ms, then until at least two recorded queued creator races of each isolation have completed,
under a 30-second cancellation ceiling; counters and lock-release checks decide success.
GQ-M2 also races teardown against active memory charges until at least two rounds and 200
post-teardown charges have completed after a 250 ms minimum, under the same 30-second ceiling.
Indexed-anchor and type-cache regressions cover the latest-view fallback and writer refresh.
Each creator-stress iteration disposes its database before the next begins. Actors publish their queued
progress before assertions, so a failed assertion reaches the caller instead of hiding behind
the progress wait's hang guard. The pending state is captured before publication: the signal
may let the main actor commit before the assertion executes. Deterministic inline-completion
and already-completed-task tests cover both orderings.

The strict unselected-MATCH allocation fixture runs in the same non-parallel collection.
Concurrent suite activity perturbs its small retained fixture ceiling; isolated baseline and
current implementations allocate identically. All existing allocation ceilings remain enforced.
Optional internal, instance-free test gates after writer acquisition and after pattern bookkeeping
deterministically end the session or cancel before the manager request, proving actual late-grant
cleanup and CK04002. Creator tests record the loser's pinned view before allowing the winner to
commit. The seam's wait hook records an incomplete grant before releasing a raw pattern holder.
Tests also force a
pattern-only wait and check failure release before the caller rolls back its faulted transaction.

Behavior consulted, no code copied: Neo4j
`community/cypher/interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/pipes/MergePipe.scala:32-45,79-102`
branches on a whole input match and its locking variant locks then re-reads. Neo4j's
`community/cypher/front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/semantics/SemanticPatternCheck.scala:467-488`
permits undirected MERGE and rejects variable-length update relationships. The fixed-Snapshot
retry requirement above is the stronger owner-approved contract (2026-10-25).
Redeclaration checks follow `SemanticPatternCheck.scala:670` and
`community/cypher/cypher-planner/src/main/scala/org/neo4j/cypher/internal/compiler/ast/convert/plannerQuery/ClauseConverters.scala:519,885`.
Repeated actions follow that converter at `:816-822` and
`community/cypher/front-end/parser/v5/parser/src/main/antlr4/org/neo4j/cypher/internal/parser/v5/Cypher5Parser.g4:188`.
Required-property deferral follows Neo4j's validation before commit
(`community/kernel/src/main/java/org/neo4j/kernel/impl/api/KernelTransactionImplementation.java:1383,1830`);
Graph validates the finished ON CREATE row before publication.

### Failed statements in explicit transactions (#1188)

A failed statement aborts the whole explicit transaction. This includes a write whose undo
found no room in the [transaction undo ledger](../../Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#transaction-undo-ledger).
A file engine moves undo past 64 MiB to `RootPath/.cohesion-temp/graph`, so Graph reports CG05020
when the temporary space is full or unavailable. The message has the reason and the
charged byte count and advises committing in smaller transactions. An auto-commit
failure leaves no writes. Only a live undo marker needs directory before-images. One is a
record in the ledger with the id of a new index definition, or with the names of labels or of a
relationship type when the change is the first to use them. Any other change needs none.
Graph writes can span separate physical brackets. The owner retained this full-abort rule with named savepoints
(#1726, 2026-10-25): ROLLBACK TO does not recover ordinary failed statements. The session
continues to follow the existing Neo4j-style failure contract:

1. The failure rolls the transaction's work back at once and releases its locks, so the aborted
   transaction blocks no other writer while it waits for the caller. (When the undo itself fails,
   the kernel keeps the writer lock until its version-purge pass completes the undo; see
   `Database.Transactions` DESIGN.md, "Ending a transaction".)
2. The transaction stays the session's `CurrentTransaction` and reports `TransactionState.Faulted`.
   Every later statement on the session fails with `CG04007`: GQL text or requests, typed
   `GraphDatabase` operations, traversals and schema statements. `BeginTransactionAsync` fails
   with `CG04007` too. The error names the original failure in its message (`Cause: ...`) and
   carries it as `InnerException`. A refused statement does not change the transaction, and an
   aborted transaction refuses text before parsing it.
3. `RollbackAsync` succeeds, leaves none of the transaction's writes, and returns the session to
   autocommit. Disposing the transaction or the session ends it the same way. A rollback of any
   transaction that did not commit may be repeated and raises nothing: one already rolled back,
   one a failed statement aborted, and one whose commit the kernel aborted (a commit record that
   could not be written). So a catch-block rollback after a failed commit never hides the
   commit's error. A rollback of a committed transaction is refused, because it cannot do what it
   says.
4. `CommitAsync` fails with `CG04007`, commits nothing, and ends the transaction (`RolledBack`);
   every later commit fails the same way, with the same cause, and so does a commit after the
   session's teardown ended the transaction (since phase 4 of the concrete-types plan, when the
   root transaction base took over the state machine; before it a later commit reported "The
   transaction is RolledBack.").
   A commit the kernel aborts throws `DatabaseTransactionAbortedException`, as a statement's kernel
   abort does, and leaves the transaction `Faulted` and ended. A commit whose record was written
   but could not be made durable is not an abort: it throws
   `DatabaseTransactionCommitUnconfirmedException` and leaves the transaction `Committed`
   (`Database.Transactions` DESIGN.md, "A commit record that was written but not made durable").
   Its Diagnostics carry the model's code on every path, the explicit commit and an autocommit
   statement's own commit alike (owner decision 24 of 2026-10-06, #1272):
   `Database '{name}' went offline while a transaction was committing: ...`, built by
   the root's `DatabaseTransactionCommitUnconfirmedException.Create(code, database, cause)` in
   `GraphDatabase.TranslateKernelFailure`, now an instance member so it knows the database, with
   the kernel's `TransactionCommitUnconfirmedException` as its inner exception. Before #1272 this
   path carried the kernel's message alone.
5. Every failure of a statement that started counts: parse diagnostics, planning and execution
   errors, ownership refusals, kernel aborts such as conflicts and deadlocks, cancellation while
   the statement runs, and (on the wire) a result the server cannot encode or deliver.
   Pre-execution planning failures such as an unbound parameter follow the same rule, in
   ordinary execution and EXPLAIN alike. Failures
   that come before a statement starts leave the transaction unchanged: argument validation (null
   or whitespace text; a null label list, or a null, empty or whitespace label or relationship
   type, on the typed `GraphDatabase` writes; an invalid traversal specification, reported as
   `CG05001` before the traversal starts), a session of another database (`CG07005`), a token
   canceled before the statement starts, a non-GQL request, and the refusal of a second
   concurrent operation on the session. A schema write inside an explicit
   transaction is an admitted CG04025 refusal and aborts it.
6. Autocommit statements are unaffected: a failure ends only its own statement transaction.
7. A rollback or commit observes its cancellation token only before it starts: a token canceled
   by then throws `OperationCanceledException` and leaves the transaction as it was. One that has
   started runs to completion. A rollback stopped half way would keep the writer lock, and a
   commit stopped half way would only become a kernel abort of work the caller asked to keep;
   PostgreSQL likewise holds interrupts through `AbortTransaction`
   (`backend/access/transam/xact.c:2854-2861`), and Neo4j's `commit` and `rollback` take no
   cancellation.
   A rollback or commit that started always ends the transaction. Until #1226 a journal or
   storage failure could leave the context active behind a failed rollback, and the session then
   kept the transaction `Faulted` until a later rollback completed. The transaction kernel now
   completes a started rollback whatever fails (a lost abort record is ignored, and a failed undo
   is retried by the kernel with the writer's locks held), and it aborts a commit it cannot
   complete. The kernel still refuses a rollback before it starts when the database is closing:
   once the manager's disposal begins, a rollback fails with `ObjectDisposedException` (the
   disposal flags itself before it claims any end, so no end refused during the close fails any
   other way). That refusal leaves the context active only until disposal's own abort ends it, so the
   `Faulted` end-failure state and its `CG04007` message were removed, and the stateless guard
   that remains covers the case: once a rollback throws with the context active, the session
   refuses statements in the ended transaction ("being committed or rolled back"), another
   `RollbackAsync` fails the same way while the close runs and is accepted once the close's abort
   ended the context, and a `CommitAsync` commits nothing the caller rolled back: it fails with
   `ObjectDisposedException` while the database closes, or reports the `Faulted` state once
   disposal's abort ended the context.
8. A statement whose transaction ends on another thread returns no result. The rollback, and the
   close of the database, take the nodes and edges back before the kernel transaction leaves
   `Active`, so a statement that only reads finds fewer of them, or a part of one. The operation
   checks when it completes that its transaction has not begun to end, and otherwise fails with
   `CK04002`, as it does when it notices the end earlier. A closed session gives `CK07004` and a
   closed database `CG09019`. The same error replaces a failure of the statement itself, such as
   `CG06006`, which would report the content that was taken back as damage. That failure becomes
   the inner exception, except a storage or damage failure, which the layers above would find there
   and report instead, and except for `CG09019`, which names the close as its cause. Damage that is
   real is reported by the next statement that reads it. A cancellation, a timeout, an abort by the
   kernel and an offline storage keep their own errors, also when the close of the database has
   already ended the statement's transaction. `EnsureActive`, which runs for every node, still only looks at the state of the
   kernel transaction and takes no lock. `GraphResultAfterEndTests` ends the transaction between two
   nodes.

The session's explicit-transaction lifecycle, where Faulted is the new state:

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
    Faulted --> Faulted: statement or BEGIN refused with CG04007
    Active --> Idle: CommitAsync (committed, or aborted by the kernel), RollbackAsync, or DisposeAsync
    Faulted --> Idle: RollbackAsync, DisposeAsync, or CommitAsync failing with CG04007
    Active --> UndoPending: partial undo fails
    UndoPending --> Active: ROLLBACK TO retained or outer scope
    UndoPending --> UndoPending: other work refused with CK04009
    UndoPending --> Idle: ROLLBACK or DisposeAsync
```

The reference engines agree on the failure and the refusal; they differ only on COMMIT. Citations
are to Neo4j commit `54a7dcf7c25` and PostgreSQL commit `85f55534e80`, under each repository's
`community/` and `src/` trees respectively.

| Behavior | Neo4j (followed) | PostgreSQL | Graph |
| --- | --- | --- | --- |
| A statement fails | Any failure, compilation included, marks the transaction for termination (`cypher/cypher/.../ExecutionEngine.scala:232-245`); every error classification rolls back (`common/.../Status.java:983-1005`); Bolt marks the transaction failed (`bolt/.../tx/TransactionImpl.java:130-145`) | Any error aborts the block into `TBLOCK_ABORT`, "failed xact, awaiting ROLLBACK" (`backend/access/transam/xact.c:171`) | Aborted; its work is rolled back at once |
| Later statements | Refused as terminated (`kernel/.../coreapi/TransactionImpl.java:529-535`, `fabric/query-router/.../RouterTransactionImpl.java:478-486`); Bolt answers every request but RESET with IGNORED or FAILURE (`bolt/.../fsm/StateMachineImpl.java:143-153`) | Rejected with SQLSTATE 25P02 before parse analysis (`backend/tcop/postgres.c:1150-1164`) | `CG04007`, checked before parsing |
| BEGIN | Refused with the rest in Bolt's failed state | 25P02: BEGIN is no transaction exit statement (`backend/tcop/postgres.c:2945-2958`) | `CG04007` |
| ROLLBACK | Succeeds, repeatably, on any transaction that is no longer open, a committed one included (`kernel/.../coreapi/TransactionImpl.java:210-214`, `kernel/.../KernelTransactionImplementation.java:1184-1194`, `RouterTransactionImpl.java:268-275`) | Ends the block; abort processing is already done (`xact.c:4272-4280`) | Succeeds, repeatably, on any transaction that did not commit; refused after a commit |
| COMMIT | Rolls back and throws `Terminated` (`KernelTransactionImplementation.java:1206-1210`, `1291-1303`; `RouterTransactionImpl.java:219-225`) | Ends the block and reports the tag ROLLBACK without an error (`xact.c:4133-4139`, `backend/tcop/utility.c:636-641`) | `CG04007`; nothing commits; the transaction ends |

COMMIT follows Neo4j: a caller awaiting `CommitAsync` must not see success when nothing committed.
A Bolt driver sends RESET after a failure; `RollbackAsync` plays that part here. ROLLBACK departs
from Neo4j in one case: Neo4j ignores a rollback of a committed transaction, and Graph refuses it,
because a rollback that returns normally promises that none of the transaction's work persists.

Reading a label or relationship type the database does not have is not a failed statement (#1228,
following Neo4j). A read such as `MATCH (n:Missing) RETURN n` or `MATCH ()-[:Missing]->() RETURN 1`
returns no rows and a `CG01010` or `CG01011` warning,
and the explicit transaction stays active with its earlier writes, as
[Unknown labels and relationship types in reads](#unknown-labels-and-relationship-types-in-reads-1228)
describes.

A wire session starts an explicit transaction through START TRANSACTION on Execute, or its
host can open one through the server session's engine session
(`DatabaseServerSession.DatabaseSession`, through `GraphDatabaseServer.Sessions`). The server hands
parsing and request validation to
that engine session, so a parse failure or an entity projection on `Execute` aborts the
transaction exactly as the same failure does in process. A statement whose result the server
then cannot encode or deliver (for example a property value the wire codec has no encoding for)
fails for the client after its operation completed, so the server aborts the transaction before
it writes the `ExecutionFailure`, as Bolt marks its transaction failed on any failure of a request,
result streaming included (`bolt/.../fsm/StateMachineImpl.java:156-162`). An empty statement is
rejected before it reaches the session and changes nothing. Each refusal is an `ExecutionFailure` whose message starts with `CG04007`, on
`Execute` and `ExecutePaths` alike, and the session stays ready.

## Planning, execution and bounds

GraphQueryRow supplies protected typed cores behind DatabaseRow's non-virtual ordinal
guards (#1264). Valid-ordinal invariant conversions, JSON/string UTF-8 and CK02001/CK02002
type/NULL failures retain their existing results. Out-of-range value access now throws
ArgumentOutOfRangeException from the base instead of the array's IndexOutOfRangeException.
The wrapper layout and GetRowsAsync remain unchanged. IsMissing retains its capability-first
NotSupportedException for every ordinal.

### Repeated statements (#1538)

Each open `GraphDatabase` keeps the statements that its sessions ran, so a repeated text is parsed
and planned once. Embedded sessions and server sessions look the text up in the same place. The key
is the whole text by ordinal comparison, so an application gains by passing values as parameters.

| Part of an execution | Repeated statement |
| --- | --- |
| Syntax tree and diagnostics | Kept from the first execution |
| Stages, pattern shapes, projections, grouping, ordering, subplans of EXISTS, comprehensions and CALL | Kept from the first planning that succeeds |
| Labels, relationship types and properties without data, and the warnings about them | Kept with the state of the catalog that was read |
| Parameter snapshot and the checks of names and types | Runs again |
| OFFSET, LIMIT and the LIMIT of SEARCH | Computed again, because they can read a parameter |
| Anchor of each path and its estimate | Chosen again for the values and the counts of now |
| Index lookup of SEARCH | Runs again on the snapshot of the operation |
| EXPLAIN | Planned again from the kept tree |

This is the way of one statement through the store:

```mermaid
flowchart TD
    Text["Text of a request"] --> Tree{"Tree kept?"}
    Tree -->|no| Parse["Parse"]
    Tree -->|yes| Version{"Does the snapshot see<br/>every catalog change?"}
    Parse --> Version
    Version -->|no| Full["Plan in full, keep nothing"]
    Version -->|yes| Plan{"Plan with the same key?"}
    Plan -->|yes| Bind["Bind parameters and page,<br/>choose the anchors"]
    Plan -->|no| Keep["Plan in full, keep a copy<br/>without values and anchors"]
    Bind --> Run["Execute"]
    Full --> Run
    Keep --> Run
```

The key of a plan is the tree, whether the request returns paths, the state of the catalog, and for
each parameter its name and its kind (`GraphParameterKind`). The kind is the type of a scalar. For a
list or a map that the statement reads, it also says at which depths a composite, an unsigned number
or a missing value can occur, because that is all that planning asks about it. One text can
therefore have several entries, and they share one tree.

`GraphCatalog.FindVersion` gives the state of the catalog a number. Every change of a label, a type,
a property name, an index, a constraint or the graph type starts a new number before it is written.
A snapshot has a number only when it sees every change. While a transaction that changed the catalog
is open, neither that transaction nor another one reuses or keeps a plan, and a reader with an older
snapshot plans for itself. A rolled back change also ends in a new number, so the next execution
plans once more. Permissions are checked by the session at each execution and are no part of a plan.

A plan refers to the nodes of its tree by identity, so a caller that passes a tree of its own
(`GraphQueryRequest`) takes no part. A text with an error is not kept, and its diagnostics come from
the parser every time. A statement that has REDUCE and a list or map parameter is planned at every
execution, because the number of its items counts against the limit of the reduction. A page value
that binding cannot use sends the statement to the full planning, which reports the error.

Several executions read one entry at the same time, and none of them changes it. Binding copies the
records of the plan that hold a value, and evaluation caches belong to the execution.

The store is `DatabaseStatementCache<TEntry>` in the root's
[shared source](../../Assimalign.Cohesion.Database/docs/DESIGN.md#shared-statement-store-1538), with
its limits: 128 entries and 16 MiB of estimated weight for each open database, no entry over 2 MiB
of weight and no text over 40,960 characters. The weight of an entry is what the parser and the
planner allocated for it plus its text and the names of its parameters, which is an upper bound for
what it keeps.

### Correlated pattern subplans (#1537, GQ-E1)

GraphCorrelatedSubplan owns the planned inner MATCH stream and its lexical argument contract.
GraphPlanExecutor.ExecuteCorrelatedAsync reuses the ordinary MATCH planner, endpoint/type
adjacency and label/type anchors with the same GraphOperation, snapshot, update overlay,
parameters and statement budget. It yields borrowed inner rows without a cardinality limit;
GQ-C3 drains this boundary to collect results. The EXISTS semi consumer requests one advance
and disposes immediately; scalar NOT supplies anti evaluation. Nested scopes copy binding
metadata at planning and retain the per-row argument values without modifying the outer row.
Programmatic ASTs may share subtrees: a copy-on-change binding pass gives each lexical correlated
expression occurrence its own identity before authoritative validation, grouping and plan registration.
Ordinary validation discovers whether binding is needed; only source-free statements containing
EXISTS or pattern comprehensions take the bound planning pass. Path identity/depth/shape checks precede copying. Iterator scopes
track shadowed imports so only references to the actual enclosing binding propagate outward.
This follows Neo4j's lexical dependency subtraction for filter, extract and reduce scopes
(`C:/Source/repos/neo4j/neo4j/community/cypher/front-end/expressions/src/main/scala/org/neo4j/cypher/internal/expressions/ScopeExpression.scala:42-60,94-99`).
Bound paths follow their supplied node/edge identities through the matcher; correlated node
and relationship positions keep their outer identity. NULL pattern arguments short-circuit
before optional null extension. New inner variables never enter the outer binding layout.

The existing function-binding reference carries a lazy GraphCorrelatedBindings registry,
avoiding new planner/plan/operation fields and allocations for statements without EXISTS.
Scalar evaluation remains synchronous: completed inner ValueTasks are consumed directly.
The invariant is that every inner evaluation completes synchronously, including cold stores
and faulted/canceled results. The registry counts evaluations and incomplete ValueTasks at
the actual scalar join; the cold/warm EXISTS corpus asserts a nonzero count and zero suspended
evaluations. The prerequisite is that before any inner read can suspend, the EXISTS seam needs
a real async evaluation path, as OQ-Q1 built for OQL. The existing blocking fallback is not
permission to add a suspending read source. Every inner await uses ConfigureAwait(false);
stream cleanup owns its cursor and memory leases on
first match, exhaustion, cancellation and evaluation/budget failures. EXPLAIN emits each
semi/anti apply with its correlated variables and ordinary inner MATCH operators.

Deterministic counters verify first-match work and complete iterator cleanup, while draining
consumers collect every inner row through the same boundary. Generated recommendations agree
with an independent brute-force oracle; see the language design for grammar and the local
Neo4j references followed. No public interface, disk or wire contract changes are required.

### Inline CALL planning and execution (#1807, GQ-N1 and GQ-N2)

[OPTIONAL] CALL [(a, b) | (*) | ()] { query } runs its body once for each incoming row, in input order.
A body may use MATCH, INSERT, MERGE, SET, REMOVE and DELETE. A body without a final RETURN must write in its
final segment. An omitted scope imports nothing; () explicitly imports nothing; (*) imports
all current bindings; a name list imports exactly those names. Imports retain their binding kinds
and remain visible across inner WITH, NEXT and composite boundaries. Inner declarations stay
inside the call. Returned bare variables or aliased expressions add bindings to the outer row;
computed results require aliases (CG05001). Every returned name, including RETURN * expansions,
must be absent from the outer scope (CG01024), even when it names an import. This strict rule
follows the owner requirement rather than Neo4j's exemption for imported star results.
RETURN * still expands imports after an inner WITH, so a body with imports conservatively
refuses that form with CG01024 even when WITH projects only local names.

For omitted scopes only, a leading importing WITH translates to a scope clause when it contains
only bare variables without aliases, or star, and no DISTINCT, GROUP BY, ORDER BY, paging or
WHERE. Explicit ALL is harmless. After the importing WITH, no later WITH, NEXT or composite
stage may occur: its scope lifetime must map exactly to one scope clause. Composite operands
must import the same set (order may differ); otherwise the translation is CK00001. With an
explicit scope, WITH is an ordinary inner projection. Imports cannot be rebound (CG03003);
a missing import is CG05001. Variables
introduced inside one invocation cannot escape except through its final RETURN.

The existing read-only UNION, EXCEPT, INTERSECT, OTHERWISE and NEXT rules apply inside the
braces, including validation of operands that will be empty or skipped. A returning CALL joins every result
row; zero results remove the input row. OPTIONAL CALL instead emits exactly one row with NULL
for each returned binding when the invocation is empty; an existing NULL result is a real row.
Empty outer input invokes nothing. Inner grouping, DISTINCT, ordering and paging apply separately
to each invocation. A returning CALL cannot conclude the enclosing query by itself (CG05001);
existing RETURN or mutation conclusions apply. Uncorrelated bodies are
also evaluated per input row, without caching.

The inner query shares the GraphOperation, snapshot, parameters, transaction clock, cancellation,
physical-work budget and retained-memory budget. Each invocation and emitted CALL row consumes
one work unit in addition to its inner operators. Borrowed arguments/results, grouping state,
composite state and cursors release their grants on completion, early exit, refusal or cancellation.
EXPLAIN uses Apply or OptionalApply for a read-only returning body, WriteApply or OptionalWriteApply
for a writing returning body, and UnitApply for a unit. Each operator describes its inner plan.
A read-only body can follow an outer write and sees that statement's update overlay.
A writing CALL uses the same GraphOperation for its imports, overlay, token, work and memory
limits, writer ownership and MERGE freshness checks. Only the enclosing executor acquires
the statement writer and publishes the overlay. Each inner table and its temporary projections
are released after that invocation. An error or cancellation aborts the owning transaction.
An explicit transaction then requires ROLLBACK under #1188.

A unit subquery has no final RETURN. Its final segment (after the last NEXT, if any) must contain
a data-modifying clause, directly or in a nested CALL. A nonempty body that ends in WITH, or whose
final segment has neither a write nor a final RETURN, fails with CG00002 at its final clause.
A write may be followed by MATCH. A unit executes its entire body and passes the incoming row
on exactly once, even when the body produces zero or many matches. A terminal unit CALL has
no result columns or rows. OPTIONAL adds no rows to a unit call and reports warning CG01025.
The affected count sums creations, deletions and each invocation's distinct surviving changes
to pre-existing entities. Repeated no-op updates contribute zero. An empty block is CK00001.

Before a writing CALL, the executor finishes reading its outer input. It runs each invocation to
completion in input order. A later invocation can match earlier creations, sees current properties
and skips deleted entities. A row or import, including CALL (*), may carry a deleted node or
relationship directly or inside lists, maps and paths. DELETE and DETACH DELETE of an already
deleted entity succeed and add zero to the affected count, including after a detach removed an edge.
IS NULL and equality use identity or nullness. COUNT, COLLECT and list size can consume such values.
Reading a deleted entity's properties or labels, updating it with SET or REMOVE, using it as a
MATCH anchor or an INSERT or MERGE endpoint, or delivering it anywhere in a statement result
fails the whole statement with CG03003. The diagnostic identifies the clause or expression and
says the entity was deleted earlier in this statement.

A shared scalar-only list or map reuses its shape and retained-memory charge across invocations.
A container holding graph elements can take work proportional to its elements times its invocations
to resolve current entities. The walk observes cancellation.

Inside the body, each stage consumes the complete table from the
previous stage. A final RETURN can therefore read what the invocation just wrote. Nested CALLs
share the same statement and can write. A composite operand containing a writing CALL fails
during planning with CG05033. EXISTS and pattern comprehensions accept pattern expressions only.
COUNT and COLLECT do not accept general query bodies. Named procedures, FOREACH and CALL ...
IN TRANSACTIONS retain CK00001.

Behavior consulted, no code copied, relative to C:/Source/repos/neo4j/neo4j:
community/cypher/interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/pipes/DeletePipe.scala:74-82
checks whether a node or relationship was already deleted in this transaction before issuing its delete, including detach.
community/cypher/front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/Clause.scala:2501-2530,2663-2750
checks isolated imported scope and outer output collisions;
community/cypher/front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/Query.scala:698-711
requires a returning subquery to be followed by a concluding clause.
community/cypher/front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/Query.scala:876-911
refuses rebinding scope-clause imports;
community/cypher/front-end/frontend-tests/src/test/scala/org/neo4j/cypher/internal/frontend/ScopeTreeTest.scala:307-320
and scoping/checker/GQL_42N44_InaccessibleVariableTest.scala:66-73 in that same frontend directory
pin scope-clause import persistence across WITH.
scoping/checker/GQL_42N62_VariableNotDefinedTest.scala:89-99,858-868 in that directory
pins the different lifetime and permitted rebinding of legacy importing WITH.
The GQ-N2 reference checkout is `c68156edf241`. In that checkout, Cypher25Parser.g4:212-220
defines inline CALL and its scope. Clause.scala:1858-1874,1918-1922,1992-2029 checks the
subquery and its imports and warns on redundant OPTIONAL. SubqueryCallPlanningIntegrationTest.scala:
351-365,435-506,759-806 tests exhaustive effects, terminal and nested unit calls, cardinality and
nested writes. Lines 862-882 show an eager scan before conflicting creations in a batched call.
Cohesion applies the same visibility boundary within one statement and transaction.
ISO GQL inline-call clause numbers remain unverified; this is no claim of full ISO conformance.

GraphCallStagePlan owns the child plan or composite tree and imported-name contract. Child
planning uses the same snapshot and token resolver, with isolated lexical/function caches and
shared reduction work. Output binding shapes retain entities, paths, composite values and
nullability; optional outputs become nullable before admission, including ExecutePaths checks.
Imports are invocation constants after grouping, available without adding extra grouping keys.
The executor restores the parent function registry before downstream evaluation and in finally.
CALL composes with ordinary read streams and already-materialized outer mutation inputs; each
invocation releases state before advancing the outer cursor. No new public seam or interface is
needed. GqlCallSubqueryTests covers generated rewrites, empty input admission, snapshot sharing,
registered functions and deterministic budget/cancellation cleanup; GraphCallSubqueryWireTests
uses both transports and retains the exact authenticated session after a coded refusal.
Unknown output kinds remain unknown when OPTIONAL adds nullability, and literal NULL retains
the ordinary strict-function admission used by LET. Child planners preserve parsed provenance
through NEXT, composite operands and importing-WITH normalization, avoiding programmatic AST
rebinding passes and depth caps for parsed text. CALL builds shapes only for imported names;
sequential empty-scope CALL planning therefore allocates linearly. Small explicit-stack tests
pin CG05008 at parse, plan and execution with session reuse after each refusal.

### Pattern comprehensions (#1736, GQ-C3)

`GqlPatternComprehensionExpression(Pattern, Predicate, Projection)` carries a nonempty
relationship chain, optional local path name, optional WHERE and mandatory projection.
`[ [p =] (a)-[r:T]->(b) [WHERE predicate] | projection ]` drains the E1 correlated
subplan in match order. Duplicates and NULL projections are retained. No matches, including
an existing NULL node/relationship argument, produce an empty list. The optional path name
is a new local binding and may shadow an outer name; other existing pattern names correlate.
Names introduced inside do not escape. Parsed and hand-built AST occurrences bind separately.
Fixed chains and existing relationship quantifiers (ISO and Cypher bracketed forms) are accepted; path selectors,
explicit path modes and parenthesized quantified path groups are outside this expression form.
A relationship quantified to zero still satisfies the syntactically nonempty requirement.

The form is an expression in RETURN, WHERE, SET scalar values, aggregate operands, nested
pattern/list comprehensions, list predicates and reduce. The inner projection may contain
nested collection expressions but cannot contain an aggregate over its own match scope
(CG05028). A known non-Boolean WHERE is CG02013 even on an empty scan. The existing property
storage restrictions still apply to collection-valued SET/INSERT values. Top-level label
bars use the list-comprehension disambiguation rule: prefer a complete WHERE | projection.
Malformed missing-projection forms use CG00014 or the ordinary CG00002 syntax diagnostic.

Lexical shape analysis binds inner node/relationship kinds and leaves outer callbacks live
through projection, including reduce accumulator closure. Lists of scalars, nodes, relationships and
paths cross Execute using GraphValueCodec, with the values of an in-process result.

Reference evidence (local Neo4j clone; no code copied):

- `community/cypher/front-end/parser/v25/parser/src/main/antlr4/org/neo4j/cypher/internal/parser/v25/Cypher25Parser.g4:723-725`: expression form with required projection and nonempty chain.
- `community/cypher/front-end/frontend/src/main/scala/org/neo4j/cypher/internal/frontend/phases/parserTransformers/ReplacePatternComprehensionWithCollectSubqueryRewriter.scala:59-69,94-138`: collect rewrite and path-name shadowing; other pattern variables reference outer bindings.
- `community/cypher/front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/semantics/SemanticExpressionCheck.scala:612-622`: the projection is checked in the simple (non-aggregate) expression context and its type is wrapped in a list.
- `community/cypher/interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/pipes/ExpandAllPipe.scala:49-71` and `community/cypher/runtime-spec-suite/src/test/scala/org/neo4j/cypher/internal/runtime/spec/tests/ExpandAllTestBase.scala:566-580`: NULL start yields zero inner matches.
- `community/cypher/interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/pipes/RollUpApplyPipe.scala:33-42` and `community/cypher/runtime-spec-suite/src/test/scala/org/neo4j/cypher/internal/runtime/spec/tests/RollUpApplyTestBase.scala:59-78,102-123`: collection is empty for zero matches and preserves projected NULLs. Together with the rewrite, these establish the empty-list result for NULL outer entities.

Collection uses E1's unbounded inner stream, with no first-match limit. The collector owns
its temporary output buffer and retains each projected value in the shared statement memory
ledger. Capacity growth reserves the new buffer before allocation and releases the predecessor;
final array creation reserves overlapping storage. Named paths reserve their path/wrapper
storage before binding, including paths rejected by WHERE. Every collected element consumes
statement work. CG05004 and CG05020 keep their existing work/memory refusal meanings.
Cancellation is checked before every advance and projection; all exits dispose the inner
iterator and release temporary owners. Result ownership follows the ordinary retained-row stage.
EXPLAIN adds CollectApply with correlated names, materialization and the complete inner plan.
The cold/warm synchronous seam corpus includes collection and nested collection; **before any
inner read can suspend**, a real asynchronous scalar evaluator is required. This preserves the
GQ-E1/OQ-Q1 invariant. Fanout tests prove exactly N+1 advances and one disposal for N outputs.

### Composite query planning and execution (#1737, GQ-Q1/Q2)

`GraphCompositePlan` retains the binary syntax tree, indexed binary nodes and source-ordered leaf
plans. A prewalk rejects writes and mixed UNION modes. Each leaf has its own `GraphPlanner` and
uses the same `GraphOperation` snapshot. The operands share the statement's parameter snapshots
and the answers to shape questions at each access depth. The 65,536-visit reduce planning cap
covers all operands and correlated passes. Binding scopes, native expression caches and correlated
registries stay per operand, including reused source-free AST occurrences. The planner reports
result shapes to the composite reconciler only when requested.
NEXT binds above composites: GqlCompositeStage carries a nested GraphCompositeStagePlan. Each
operand plans against the same incoming projected shapes and binding kinds, including named paths,
with isolated lexical registries. Displayed result names remain distinct from decoded binding names;
only referenceable BindingName values become keys for later stages, as at ordinary RETURN boundaries.
The composite cursor captures the incoming table once under the statement memory budget and
visits operands in source order. Later stages consume its combined projected bindings. Nested
cursors restore the enclosing function registry before yielding, and all segments share the
snapshot, cancellation and reduce planning cap. A prewalk refuses writes throughout a composite
pipeline before any cursor opens. Ordinary linear pipelines retain their existing stage layout. All names, kinds,
functions, parameters and wire capabilities are validated before opening an execution cursor.
See the language DESIGN/DIALECT for associativity, grouping, local page semantics and references.

UNION ALL drains operand cursors directly into the existing materialized final result contract;
it creates no per-operand result set or union distinct table. Each operand reuses existing match,
boundary, grouping, sort/page and lexical subplan execution. UNION uses GraphRowComparer and
GraphValueComparer without a second equality contract, retaining the first structural occurrence.
Its hash-state grants are shared with all operand/output memory and refuse with CG05030; other
memory/work refusals retain CG05020/CG05004. Every submitted composite row consumes one work unit.
Cancellation reaches every advance and projection, and failures dispose every cursor and owner.
EXCEPT and INTERSECT use an explicit cursor stack, retaining left rows and structural hash counts,
then reading the right operand and emitting eligible left occurrences in source order. DISTINCT
retains only the first left representative. ALL retains original left rows and emits the first
max(m-n,0) or min(m,n) occurrences, without coercing equivalent numeric representations. State is
charged to the statement grant (CG05032); rows retained solely by operands/output keep CG05020.
Each input hash visit and retained-row output visit consumes one work unit in addition to ordinary
operand work. A binary operation has expected O(m+n) work and O(m) retained state; DISTINCT uses
O(distinct left rows). The deterministic 100/200-row fixture records 700/1400 work units for each
of the four modes. Hash behavior is the existing GraphRowComparer/GraphValueComparer contract.
The explicit stack also handles mixed operators without recursive iterator chains. Homogeneous
UNION keeps its existing flattened fast path. Nested operations retain separate budgeted owners.
Every parent hash visit or forwarded row consumes one work unit, including UNION duplicate visits
and UNION ALL/OTHERWISE forwarding; work therefore grows with both row count and visited depth.
Frame reservations use the same retained-state diagnostic as their rows/keys: CG05030 for UNION,
CG05032 for EXCEPT/INTERSECT, and CG05020 for ordinary operand and forwarding frames.

OTHERWISE drains the complete left cursor; on any row it skips the right cursor entirely, while
retaining duplicates and NULL rows. Errors propagate and never trigger fallback. Both branches are
planned, shape-reconciled and wire-admitted first. This Cohesion whole-result fallback has no
Neo4j precedent. Equal precedence and quantifier mixing follow the language DESIGN's grammar
analysis; only UNION/UNION ALL mixing remains refused by owner decision.

Unknown root result kinds are reconciled during execution, before a result can escape. NULL is
kind-neutral; numeric representations are compatible. Collection values preserve heterogeneous
contents, with proven incompatible nested entity kinds refused during planning.

Result names come from the first operand; types and nullability cover every operand. Integral
kinds widen to the largest kind, floating/integral mixtures to Float64, and decimal/integral
mixtures to Decimal. Decimal/floating mixtures and other dynamic kinds use DatabaseType.Null
(unknown), with NULL-only inputs neutral. Materialized values further reconcile the header
without coercing cells, including when a composite ends a NEXT chain. Composite planning propagates CAST operand
nullability, and unresolved static nullability is conservatively nullable across skipped branches.
Terminal composites pass rows
directly to the same collector, including unaliased computed columns. Composite-value encoding flags
cover all operands. The Execute gate for entity columns visits every leaf, even an empty later
operand. EXPLAIN uses explicit-stack traversal to retain every operator group and append every
operand's complete plan, including correlated apply nodes. Root operator attribution also names the
actual conjunction. Warnings retain operand source order. No public interface, assembly reference,
persisted format or wire change is introduced. GraphUnionTests compares generated graphs to an
independent structural bag/set oracle; GraphUnionExecutionTests proves one statement snapshot,
cancellation in both operands, metadata and typed path delivery. Work accounting is deterministic
and linear: doubling two 100-row operands to two 200-row operands doubles recorded work from 400 to
800 units in each mode. GraphUnionWireTests covers InMemory and TCP, refusals, entity lists and
session reuse.

### Linear composition (#1145)

The planner validates each source-ordered stage against its incoming scope. LET adds bindings; FOR/UNWIND retains a proven node or relationship element kind from COLLECT, homogeneous entity lists and compatible result branches, while unproven or mixed elements stay Value bindings; a RETURN/NEXT or WITH boundary retains only referenceable projected columns, including entity kinds, optionality, composite possibilities and Int64 COUNT metadata. Carried columns use binding names independently of displayed source text; duplicate carried names are CG01015 during planning, including EXPLAIN. MATCH anchors prefer carried entities. An INSERT introduces its label and relationship-type names for later stages without retaining negative token-cache entries. Unknown names empty only their MATCH stage.

WITH WHERE validates independently of ORDER BY expression reuse. DISTINCT or aggregation restricts it to projected bindings; other WITH predicates also see incoming bindings. An out-of-scope reference or aggregate in WHERE is CG05001 during planning; aggregate aliases remain usable. MATCH declares every comma-separated pattern part before validating its maps. For paths without selectors or inline WHERE, inline maps are predicates on the complete bound clause: available inputs can filter early, while references to later pattern parts wait until the clause is fully bound, including anonymous elements and either expansion direction. Only literal/parameter equalities supply property-index seeks, so a deferred predicate cannot narrow the scan candidates. INSERT maps may reference only the incoming scope (CG05001 otherwise). Member access on value bindings admits maps and entities and propagates the accessed value's composite/entity shape; known scalar owners are CG03003 during planning, and invalid runtime containers are CG02013.

Behavior consulted, no code copied, relative to C:/Source/repos/neo4j/neo4j:
community/cypher/front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/Clause.scala:1723-1724,1965,1998-2030; front-end/rewriting/src/main/scala/org/neo4j/cypher/internal/rewriting/rewriters/PropertyPredicateNormalizer.scala:35-41; front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/semantics/SemanticPatternCheck.scala:101-103; front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/semantics/SemanticError.scala:725; front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/semantics/SemanticExpressionCheck.scala:495 and interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/commands/expressions/Property.scala:43-79 (the latter paths are also under community/cypher).

Read stages exchange one owned slot binding at a time in source order. Writes acquire the writer
lock before any stage. Each mutation receives its complete target table. Within a CALL that table
covers a single invocation, and the next invocation sees its changes. Paging never reduces an
already admitted mutation set. Both paths use the statement's retained-memory and physical-work
budgets (#1533). FOR elements consume physical work units. Statements observe their own writes at
both supported isolation levels. NEXT after a write without RETURN seeds one empty binding.
Entity-kind proofs and nullable element shapes survive WITH/NEXT and nested list access. COLLECT
omits null operands; nullable literal elements retain optional path restrictions. Runtime FOR
elements and carried MATCH/DELETE bindings are checked before graph operations: incompatible
values raise CG02013, while scalar binding rejections remain CG03003 during planning. The pipeline
uses typed dispatch without reflection or runtime code generation.

**Reading stages of a writing statement.** MATCH, LET, FILTER, FOR, WITH, a RETURN before NEXT and
a CALL that only reads pass on one row at a time in a writing statement too. Their rows become a
complete table before the next stage that writes, so a write never changes what the statement
still reads. They also become one after a projection with groups, DISTINCT or ORDER BY, which
releases that state before the next stage starts, before a composite query, before a NEXT that
drops them, and at the end. The statement therefore holds the rows that reach a write and the
cursors of the stages that are open together, and a LIMIT before the write stops the stages ahead
of it. An error that only a row behind the LIMIT would raise is not raised, as in a statement that
only reads. `GraphWriteTable.DrainAsync` hands out the rows of the last table and gives each one
back when the reader moves on, so two complete tables are not held at once.

MATCH and OPTIONAL MATCH execute as source-ordered joins over a nullable binding table. Each
`GraphMatchClausePlan` records its paths, clause-local predicate, optional flag, newly declared
variables and unsatisfiable flag. The planner validates WHERE immediately after that clause's
declarations and chooses fresh anchors from that clause's predicate only. Nodes bound by earlier
paths or clauses take precedence over every label scan or index seek at any pattern position;
otherwise a bound relationship supplies its adjacent endpoint, trying both orientations for an
undirected pattern. Each input row runs all paths of a clause and keeps the matches that its WHERE
accepts; mandatory joins discard failures and optional joins preserve exactly
one row with explicit NULL entries for all new variables when none survives. The initial table has
one empty row, including for a leading OPTIONAL MATCH. Earlier variables are preserved, and
trail uniqueness resets for every path. The retained-memory and physical-work budgets are shared across clauses. A null-bound node or relationship
refuses a later pattern before reading candidates, including when it is not the selected anchor.

**Conditions tested during the search.** A row needs every operand of a WHERE's top-level AND, so
the first operand that is false or unknown decides it. The planner splits the WHERE
(`GraphMatchConditions`), and the executor tests each operand at the first place where its
variables have their values (`GraphMatchFilter`):

| The operand | Tested |
| --- | --- |
| names no variable that the clause declares | once for an input row, before the first path |
| names only nodes and relationships outside repeated segments | where the search binds the last of them, before it copies a state for the element, and for a relationship before it reads the node behind it |
| names a path variable or a variable of a repeated segment | at the end of the last path that it names |
| contains a subquery or a function of the application | at the end of the last path that it names, because it can cost more than the search that it saves |

`MATCH (a:A), (b:B) WHERE a.k = 1` thus reads B once for each accepted A. The split changes no
order: the paths run in source order, and an anchor is chosen as before. The 64-hop cap comes
before the operands of a relationship, so a WHERE never hides it.

An operand that raises an error is postponed: the row goes on, and from then on this execution
tests that operand at the end of a match, after the others. The error is raised when all of them
accept the row. Which operand comes first, which element is the anchor and whether an index serves
an operand therefore never decide between rows and an error. A subquery that reaches the hop cap
or the limit of the statement's memory is postponed in the same way.

A clause with a path selector keeps its WHERE whole, because it filters the paths that the selector
chose. A write needs no such exception: the rows of a MATCH are complete before the next stage
writes, a CALL that writes included, so an early test and a test at the end read the same values.

**A pattern of one node.** `(a:A)` has no hop to come back to, so `SearchNodeStreamAsync` keeps no
frontier and builds no state for a candidate. One set of bindings serves all of them. The bindings
of a match belong to its search until the next advance, in every search: a stage that keeps a match
copies it. Rows copy their values into slots, and the branch of a MERGE copies its bindings. The
charge to the statement's memory is that of the path search.

Property access and RETURN expressions over null-extended variables yield NULL using #1140/#1141's
existing three-valued and exact numeric rules. DELETE ignores NULL and does not count it. INSERT
requires a non-null node endpoint (CG03003); statement rollback removes any prior writes, and a
failure aborts an explicit transaction. Null extension itself succeeds and leaves transactions active.
ExecutePaths rejects a variable bound only by optional clauses with CG05001 during planning,
even when every row would match, because a Path frame requires a first node. A variable bound or
subsequently constrained by a mandatory clause is projectable. These implement the owner's path
default. The old GqlQueryExpression constructor/view is retained; the engine reads the ordered Stages facade.
No catalog format or wire encoding changes are involved.

Behavior consulted, no code copied, relative to `C:/Source/repos/neo4j/neo4j`:
`community/cypher/interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/pipes/OptionalExpandAllPipe.scala:54-68`
null-extends an empty expansion or null source, and `:174` filters candidates before fallback;
`OptionalPipe.scala:30-42` returns one row with explicit null bindings on empty input.
`community/cypher/cypher-planner/src/main/scala/org/neo4j/cypher/internal/compiler/planner/logical/steps/leafplanner/argumentLeafPlanner.scala:33-37`
plans from existing node or relationship arguments before a fresh scan, and
`OptionalExpandAllPipe.scala:51-56` expands from the source node in the input row.

RETURN (#1141) evaluates the same expressions as WHERE after matching and mutation. A standalone
RETURN starts with the executor's one empty binding. The planner validates every projection and
parameter before data access, expands star in first-declaration order (path assignment, then
interleaved nodes/relationships), and records each expression's name and static result kind.
Aliases name columns exactly; unaliased parsed expressions use normalized source text. The
[language design](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#return-expressions-and-duplicate-elimination-1141)
records the owner's naming default and the limits of the ISO 14.11 check. Final names, implicit
and explicit, must be unique under ordinal case-sensitive comparison; the second occurrence
raises located planning error CG01015 before reads or mutations, including EXPLAIN and empty
matches. Path-request shape diagnostics retain precedence over duplicate names. Behavior consulted,
no code copied: Neo4j `community/cypher/front-end/frontend/src/main/scala/org/neo4j/cypher/internal/frontend/phases/parserTransformers/scoping/VariableCheckerUtil.scala:434-444`
(relative to C:/Source/repos/neo4j/neo4j) reports the second duplicate result column.

DISTINCT runs on projected tuples, after writes have completed for every input binding. It uses
NULL equality, ordinal strings, exact numeric value equality across CLR tags, entity IDs and
ordered path identities. Reduced fractions preserve transitivity and hash consistency for
large integers, decimals and subnormal floats. Comparisons (=, <>, !=, <, <=, >, >=), inline
property matching and IN use this same exact numeric equality and ordering: 0.1m differs from
0.1d, 1 equals 1.0, and an Int64 above 2^53 is never rounded to compare with a Double.
NULL comparisons remain UNKNOWN while DISTINCT groups NULLs. Overflowing numeric text such as
`1e999` fails parsing with CG00004. Non-finite AST literals and parameters, including NaN,
fail planning with CG03003; internal value equality groups NaNs consistently across float/double
and hashes, and treats signed zeros as equal. This #1141 owner choice changes #1140 comparison
promotion; grouping (#1147) reuses it, and #1145 must also. Arithmetic promotion remains unchanged.
Reference behavior consulted, no code copied, relative to C:/Source/repos/neo4j/neo4j:
`community/values/src/main/java/org/neo4j/values/storable/Value.java:162` delegates ordinary
non-NaN predicate equality to value equality, `IntegralValue.java:77-95` shares numeric equality
and exact mixed ordering, and `community/cypher/interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/pipes/DistinctPipe.scala:78`
uses value equality for grouping. Cohesion rejects NaN at its public planning boundary.
First representatives retain their actual values and types. ALL preserves multiplicity. These
implement the owner's duplicate-equality default; no persistent state or catalog version changes.
GraphProjectionPlan and GraphDistinctPlan both have EXPLAIN mappings and description rows.

The owner's Execute default is a conservative static gate over planned column kinds. The wire
request marks its scalar requirement internally; the executor checks it after binding and planning,
before writer locking, reads or writes. A column that may be a list or a map passes, whatever it
contains. Any other column that may be a node, relationship or path fails with CG05001
and the existing ExecutePaths guidance, even for empty matches. Collection and CASE result
kinds propagate possible entities through the closed planner dispatch (#1146). EXPLAIN
bypasses execution and continues to return scalar description rows for entity projections.

WHERE executes the scalar grammar in
[Graph.Language](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#scalar-where-expressions-1140):
OR/XOR/NOT, null/truth tests, arithmetic, concatenation, list membership and string predicates.
Only TRUE keeps a binding; evaluated non-Boolean conditions raise CG02013. CLR arithmetic
faults become that same code in DatabaseException.Diagnostics, with code-free Message.
Filtering finishes before result materialization or mutations, so the server sends value
errors as ExecutionFailure before ResultHeader and the pooled scalar session remains usable.
Arithmetic promotion is Double for floating operands, otherwise Decimal for ulong/decimal, otherwise
checked Int64 (division truncates toward zero).
Integral remainder by -1 is always 0, including Int64.MinValue, while its division by -1
keeps CG02013 (PostgreSQL `src/backend/utils/adt/int8.c:584-594`).
All recursive nodes check the stack; Boolean runs are n-ary. Index anchoring and required
unknown-name inference descend only through AND.
IN evaluates the entire list before comparing membership, preserving errors after a matching
item. A match still wins over NULL; without a match, a NULL operand or item yields UNKNOWN
(the empty list is always FALSE). This follows Neo4j's `ListLiteral.scala:36-45` and
`CachedIn.scala:38-49` under `community/cypher/interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/commands/`.

`GqlQueryParser` builds `GqlQueryStatement`; `GraphPlanner` resolves labels, relationship types,
variable kinds and access paths; `GraphPlanExecutor` applies that plan. The planner considers
scalar literal/parameter inline properties and equality predicates joined by `AND` for every node position in a
pattern. It can anchor at the middle or end, expanding right and then left with appropriately
reversed directions. Bound variables from earlier comma-separated paths or earlier MATCH and
OPTIONAL MATCH clauses take precedence over a fresh scan or index seek. Every selected candidate
still passes labels, property predicates and bindings.

Named parameters (#1138) bind through #1102's shared `ParameterBindings` helper. Before any data
read or writer lock, `GraphParameters` normalizes the request map once and matches bare names
ordinally. Normalization checks types even for unused entries. The first expression that names a
parameter captures its value. Only named lists and maps are copied. Byte arrays stay shared.
Every query body, including CALL and EXISTS, uses the same bindings. Planning caches whether a
captured container can yield a composite or is known to yield a scalar, by name and access depth.
CG05001 names an unbound reference, CG03003 rejects unsupported or non-finite values, and CG01014
rejects normalized-key collisions, including unused ones. Inline property maps and WHERE use the
same bindings. All references are validated even on empty matches or skipped branches. EXPLAIN
runs the same binder and planner without writes.
The [language dialect](../../Assimalign.Cohesion.Database.Graph.Language/docs/DIALECT.md#named-scalar-parameters)
records sigils, case rules, runtime type preservation and the remaining syntax boundaries.
Typed and query parameters follow the same [numeric store assignment](#numeric-store-assignment)
when written to a property. Comparisons use their exact numeric values.

Non-null parameters in inline maps or either side of a WHERE property equality supply index
anchors, just as literals do; null and a value that no exact index holds, such as a vector, supply
no anchor. Every execution chooses its anchors for its
own values, also when it runs a kept plan ([Repeated statements](#repeated-statements-1538)).
Execute and ExecutePaths bind the existing named scalar map on the wire without changing frame
encoding; unbound parameters return ExecutionFailure carrying CG05001 and leave the connection
ready.

Label expressions (#1139, #1245) supply required labels from a pattern's pure conjunction (`:A`,
`:A&B`, `:A:B`) and from non-negated labeled predicates in the clause's top-level `AND` chain
whose label expression is a pure conjunction (`WHERE n:Keep`, `n IS LABELED Keep&Tagged`).
Pattern labels precede WHERE labels in source order. Every required label participates in property
index selection with inline or WHERE equality values. Bound entities still take precedence;
the smallest candidate estimate across property seeks, required labels and pure pattern
unions chooses the node access path, preferring equality seeks on ties and otherwise retaining
source position. Label estimates count postings without a deleter. Snapshot visibility decides
which nodes qualify. Thus `(a)->(b:Keep)` and `(a)->(b) WHERE b:Keep` can both start at `b`,
expanding right then left.
EXPLAIN reports the actual LabelScan or IndexSeek label and node ordinal. Every candidate still
passes the full pattern and WHERE residual, including other required labels.
A pure pattern disjunction (`:A|B`, including nested disjunctions) merges all selected label
ranges in identity order and decodes each identity once. EXPLAIN uses LabelScan with entity
`A|B` and `combine=union`. Its summed estimate competes with other pattern positions. A
conjunction (`:A&B`) seeks the cheapest required label and evaluates the complete conjunction
as a residual, avoiding work on a common label's range. Negation, wildcard and mixed Boolean
expressions retain a full scan unless another safe anchor is available.

Relationship-type anchors (#1633, GQ-R2) compete at every outer singleton edge position.
A named type or pure disjunction of names selects only those persistent format-5 posting ranges.
The planner removes duplicate names and sums their estimates. Undirected and left-or-right
estimates double the sum conservatively. A self-loop still emits one orientation.

Each label and relationship type has a count per catalog identity. Open counts nothing. The first
plan that asks for a name estimates the range of each of its identities from at most ten pages on
each level of the tree. It counts the live postings of a range with at most 16,384 estimated ones,
on at most 256 pages (2 MiB). A longer range keeps the estimate, which includes postings that wait
for pruning. After that, inserting a posting adds one. Marking a posting deleted subtracts one, even
while a reader can still see its previous version. This includes uncommitted writes. Planning sums
the cached counts for all identities of a name without reading postings or records. The count
decides cost only. A query such as `count(*)` must check its own snapshot. The estimates of two
ranges of nearly the same size can be in the wrong order, and a plan then starts from the other one.

A rollback takes each change back from the count, so the estimate fits the graph again at once.
It also marks the identity for a recount, because an undo that restarts after a failure can take
the same change back twice. A write that fails while it changes a node or relationship restores
its pages without listing individual keys. Its changes stay in the count, and it marks every
identity in each affected posting tree. A write or an undo beside the first count of an identity
marks it as well, because the count may include that change already. A marked count can be wrong
until the next maintenance pass. A failed deletion that runs again can make a cached count
negative, so each identity contributes at least zero to the estimate. Under the apply gate,
maintenance counts the postings without a deleter in each marked range, or estimates it again when
it is too long, and clears its mark only on success. A missing tree contributes zero.

A count that started from an estimate comes up again in every pass, after pruning, until its range
is short enough to count. A lower estimate replaces it. A higher one replaces it only when the
identity is marked, because it includes the postings that a snapshot still keeps. With no marks and
no estimates, the pass skips the recount.

Equality seeks count at most 512 physical index entries and 32 page visits without graph-record
decoding. An incomplete count falls back to at least the label estimate, rather than treating a
partial prefix as an exact selective count. Numeric key collisions are included. Ties prefer an
equality seek, then the first node candidate, then the first relationship candidate. Selection
within a label uses the first value and first indexed key. Bound entities remain the first choice.
Equality probes reuse the clause's index identities rather than rediscovering definitions per
candidate. A deterministic definition-read regression pins one visible-index pass per clause.

The executor reads the selected relationship postings in identity order, resolves the left
endpoint for the requested direction and consumes the posting edge directly. It expands the
remaining right side, then the left side, preserving source-ordered nodes, relationships and
property checks. It never rescans the anchor edge through adjacency. Undirected edges seed
both endpoint orientations, except self-loops. The statement overlay has a type-keyed creation
directory; selected pending creations merge with persisted postings and property replacements
override stored values. Every candidate retains all pattern, binding, mode and predicate checks.
Quantified edges (including zero-length matches), wildcards, negations, mixed Boolean type
expressions and WHERE-only relationship type predicates retain the existing safe access paths.
An outer fixed edge can anchor a pattern that also contains quantified segments.

A label or relationship type scan checks cancellation and the work budget before it charges
one physical unit for a posting. The charge precedes inspection of the key or record. It covers
the first head of each range and every subsequent head, even a second label on a node already
returned. An exhausted range or a refused head costs nothing. The cursor advances only on the
next request, so `LIMIT` can stop without reading another posting. The shared B-tree stages
bounded batches. Both orientations of an undirected edge share its posting charge. Each accepted
hop consumes one viable unit. Endpoint lookups add no physical units, matching incident-hop
accounting. Cursor batches, pending identities and retained relationship properties use the
statement memory ledger and unwind on LIMIT, cancellation and failure.
The large unrelated-graph regression compares identical results with the explicit all-node /
incident fallback and bounds work by selected postings plus matching endpoint lookups, independent
of unrelated graph size. Neo4j's fixed relationship token leaf planning was consulted at
`community/cypher/cypher-planner/src/main/scala/org/neo4j/cypher/internal/compiler/planner/logical/steps/leafplanner/relationshipTypeScanLeafPlanner.scala:47-80`
under `C:/Source/repos/neo4j/neo4j`; no code copied. No format, public API or shortest-path API change.

Predicates under OR, XOR, NOT or truth tests, and label expressions using
disjunction, negation or wildcard, supply no required labels. Collection is clause-local and
only node variables can supply node anchors; a relationship's labeled predicate tests its type. The
executor evaluates the expression on every candidate node, and a relationship pattern's expression
against visible catalog type names before seeking their adjacency ranges. `GraphLabelEvaluator` validates each expression before execution:
an unknown kind, a null operand, name or operand list, a conjunction or disjunction with fewer than
two operands, or `Labels`/`Type` that disagree with the expression are `CG05001`. Every name a
match reads, including those under `!` and `|`, resolves against the catalog at the statement's
snapshot, and a chain that repeats a name resolves it once; a name the database does not have
matches nothing and is reported as a warning, not an error (see
[Unknown labels and relationship types in reads](#unknown-labels-and-relationship-types-in-reads-1228)).
`Undirected` and `LeftOrRight`
constrain neither end of a stored edge; insertion takes only `Outgoing` and `Incoming`, one type,
and a label conjunction. Storage cannot hold an empty or all-whitespace label, relationship type or
property key, and a delimited name such as `(n:" ")` or `{" ": 1}` can spell one, so insertion
rejects each with `CG05001` before anything is written; matching on such a name finds no catalog
entry, so no element carries it and a read warns (`CG01010`/`CG01011`).

Label expressions and `WHERE` predicates have no length or nesting limit (#1139 follow-up, owner
decision 2026-10-02: do what Neo4j does; the evidence is in the
[language design](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#chain-length-and-nesting-1139-follow-up)).
A conjunction or disjunction of labels, and an AND, OR or XOR chain of predicates, is one n-ary node, and the
engine evaluates it with a loop that stops at the first operand that decides it, under three-valued
logic for `AND` (false, otherwise unknown, otherwise true). Validation, name collection and the
anchor's predicate search walk with an explicit stack. Anchor selection reads the visible indexes
at most once per clause (the internal index-identity view, grouped by label) and that clause's `WHERE`
chain once for required label conjunctions and equalities, keeping each variable's first non-null value per key; each node then tries,
for each distinct label in order, only the keys that label has an index on. Planning each clause
therefore costs time linear in its `E`
equalities and WHERE labels, its `D` pattern labels and properties and its `I` visible indexes, plus for each node the
indexes its own labels carry, never the product of labels, equalities and indexes. Across `C`
clauses, listing and grouping visible indexes costs at most `C` times `I`. Neo4j's leaf
planner likewise groups predicates once and visits only each label's own index descriptors
(`NodeIndexLeafPlanner.scala`:184, :201, :248-296). Selection agrees with a per-pair search: the
first label with an index on a key the node has a value for, then that label's key whose value comes
first, inline properties before `WHERE` equalities. A node carrying more than 16 labels is tested
through a hash set built once per evaluation. Label scans decode only selected visible postings
and charge those candidates to expansion work. The deterministic sparse-label proxy compares
4,359 full-scan node decodes with 30 label-index decodes and 30 posting visits, using the R4
Person fraction and the minimum of three rounds. The external SF10 benchmark remains a
separate program gate. Statement-local label maps select pending additions and replacements;
merging them suppresses replaced stored identities without scanning unrelated stored or pending nodes.
Neo4j likewise builds label scans from selections' HasLabels predicates for any pattern node
(`community/cypher/cypher-planner/src/main/scala/org/neo4j/cypher/internal/compiler/planner/logical/steps/leafplanner/labelScanLeafPlanner.scala:45-46, :73-78`,
relative to C:/Source/repos/neo4j/neo4j; behavior consulted, no code copied).
Only label and predicate evaluation recurse, where the
tree nests, and each descent calls `RuntimeHelpers.EnsureSufficientExecutionStack`. A statement
whose parse (`CG00009`), plan or evaluation needs more stack than the executing thread has left
fails with `CG05008`, statement too complex (ISO SQLSTATE 54001; Neo4j's transient
`StackOverFlowError`, GQLSTATUS 51N37). A caller that runs `GraphQueryRequest.FromGql` itself gets
the failure before any statement starts. Text the session parses (`ExecuteAsync(string)`, the wire)
is part of its statement (#1188), and so is a typed request whose statement already carries
`CG00009`: a parse, plan or evaluation out of stack is a failed statement and, like any other,
aborts an explicit transaction (`CG04007` until the caller rolls back; see
[Failed statements in explicit transactions](#failed-statements-in-explicit-transactions-1188)).
The session stays open. Over the wire's `Execute` seam the
failure is an `ExecutionFailure` that keeps the connection ready; on the `ExecutePaths` seam a
terminal statement rejection before the first path also keeps Graph.Client's connection ready.
Failures after path output still discard the connection. Planner messages quote at
most 256 UTF-16 code units of a label expression, cut so that no surrogate pair is split.

The labels or type and the properties of an element share a budget of 16 MiB. What does not fit
one record goes to [overflow chains](#storage-overflow-chains). An indexed value can have any
length: a long string is keyed by its beginning, and the stored value decides. A name, a graph type
definition and an index definition must each fit one record of 8,092 bytes. Exceeding a size limit
raises `GraphElementTooLargeException` before publication and reports `CG02009` to the
statement. The session stays open. Catalog discovery uses identity and parent
directories (#1229), so introducing N definitions takes O(N log N) catalog work or better,
including property discovery. No size limit counts expression length.

GQL patterns include quantified relationships and parenthesized subpaths; the sum of finite upper bounds (or unbounded lower bounds) is at most 64 relationships. The default matched path is a trail: an edge
identity is used at most once within that path; a node may recur. Separate comma-separated paths
have separate edge sets and share variable bindings. This makes a three-edge cycle a valid
three-hop result but forbids reusing its first edge on a fourth hop. Intermediate read bindings stream;
retained results and operator state share a 256 MiB default statement memory budget. Physical work
defaults to 1,000,000 selected node/edge candidates or FOR elements, including dead ends. Memory
exhaustion is `CG05020`; work or the 64-hop path limit is `CG05004`, never silent truncation.
Cancellation is observed during expansion and materialization. Repeated node/relationship
variables enforce identity equality, and conflicting variable kinds fail before execution.


### Seeks by a value of the row

An equality can also take its value from the row that reaches the path: `x`, `e.from` or `e[0]`
after UNWIND, `b.k` of an earlier clause or path, or an expression over them. Without this seek,
the usual statement that loads edges,
`UNWIND $edges AS e MATCH (a:N {k: e.from}) MATCH (b:N {k: e.to}) INSERT (a)-[:R]->(b)`,
reads every `N` twice for each edge.

```mermaid
flowchart TD
    Equality["a.k = expression"] --> Known{"Does the row supply<br/>all its variables?"}
    Known -->|no| Residual["Checked for each candidate"]
    Known -->|yes| Compare{"One entry in 200 of the label:<br/>fewer than other anchors?"}
    Compare -->|no| Residual
    Compare -->|yes| Row["Read the value of each row"]
    Row -->|NULL| None["No match"]
    Row -->|"No exact index holds it,<br/>or it cannot be read"| Scan["The best other anchor"]
    Row -->|"Any other value"| Seek["Index seek"]
```

- **The planner chooses the seek once.** The row supplies the variables of earlier clauses, of
  earlier paths of the same MATCH and of the statement around a subquery. A variable that the same
  or a later path binds has no value yet, so its equality is only tested, where that variable is
  bound.
- **The count is assumed.** The planner does not know the value, so it takes one entry in 200 of the
  label, at least 1. PostgreSQL does the same without statistics (`DEFAULT_EQ_SEL` in
  `src/include/utils/selfuncs.h`; behavior consulted, no code copied). A label, a union or a type
  with fewer entries stays the anchor. The seek of a constant wins a tie, because its count is
  known. EXPLAIN shows the expression and leaves the estimate NULL.
- **The executor reads the value once per row**, before it opens the index. NULL equals nothing. For
  a value that no exact index holds (a list, a map, a point, a vector) and for an expression that
  fails, it starts at the best other anchor, which the plan keeps in `GraphRowAnchor.Otherwise`. The
  statement then gives the rows or the error that it gives without this seek.
- **MERGE keeps its own rule**: its seek goes ahead of every scan, because the nodes that it creates
  are in no published count.

### GQL path modes (#1733)

The outer `GqlPathPattern.Mode` flows into `GraphPathPlan.Mode`, resolving an omitted mode to
TRAIL. WALK permits repeated nodes and relationships; TRAIL forbids repeated relationships;
ACYCLIC forbids repeated nodes; SIMPLE permits only one closing repetition of the first node.
SIMPLE may reuse a relationship to close a two-hop path, and a self-loop closes a one-hop path.
All modes admit a zero-length path. Each separate path gets its own identity scope, including
comma-separated paths in one MATCH; the typed TraverseAsync contract is unchanged.

The existing accounted heap frontier carries source-ordered nodes and relationships. TRAIL
retains its relationship identity set; other modes leave that set empty. SIMPLE/ACYCLIC inspect
the already-accounted node list, bounded by 65 entries, avoiding another retained identity set.
Every branch copies this state before descent, so backtracking cannot leak sibling identities.
Right expansion runs before left expansion from an interior anchor. A SIMPLE candidate may
equal only the opposite endpoint of the current partial path; once endpoints coincide, further
edge tasks stop on either side. This gives the same complete-path rule for any anchor and
across all parenthesized and quantified segments, including zero-repetition junctions.

Shape validation rejects undefined modes and insertion modes with CG05001. Explicit nested
modes and unselected unbounded WALK are CK00001, independently of text parsing, empty data or LIMIT.
WALK is never silently restricted to TRAIL. Selector execution uses the search below; its plans
admit unbounded WALK without changing these identity rules. All modes preserve cancellation,
retained-memory accounting (CG05020), physical-work exhaustion and qualifying 65th-hop refusal
(CG05004); the text-bound sum above 64 remains CG00005. EXPLAIN reports `mode=<Mode>` on
ExpandPath and quantified Expand rows, including the default. No disk or wire format changes.

This follows the owner decisions of 2026-10-25. The language DESIGN's
[path-mode section](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#path-modes-1733)
records the rechecked Neo4j grammar, nested-prefix rejection, unbounded repeatability refusal
and effective-mode references. SIMPLE is the owner's GQL requirement beyond Neo4j's mode set.
GqlPathModeTests and GraphPathModeWireTests cover cycles, self-loops, repeated relationships,
whole-path identity, interior anchors, backtracking, rows and path frames over InMemory and TCP.

### GQL path selectors: execution (#1734, GQ-SP2/SP3)

MATCH accepts `ANY`, `ALL`, `ANY SHORTEST`, `ALL SHORTEST`, `SHORTEST k [PATHS]`
and `SHORTEST k GROUPS`. The prefix follows an optional `p =` assignment. Its complete
order is selector/count, optional WALK/TRAIL/SIMPLE/ACYCLIC, optional PATH/PATHS, then
GROUP/GROUPS for a counted group selector. For example:
`MATCH p = SHORTEST 2 TRAIL GROUPS ((a)-[r:T WHERE r.w > 0]->*(b) WHERE a.k <> b.k) WHERE path_length(p) > 2 RETURN p`.
GROUP is an accepted singular spelling; canonical rendering uses GROUPS. Counted SHORTEST
requires a positive Int64 literal (CG00011 otherwise); parameter counts, omitted counts and
counted ANY remain outside this delivery (counted ANY retains CK00001).

`GqlPathPattern.Selector` records the kind, count and complete prefix span. Its sealed
`GqlPathSelector` renders a canonical selector independently of optional mode/path tokens.
`GqlPathPattern.ToString()` uses the language renderer to emit the complete semantic path,
including predicates and quantifiers, in selector/mode/PATH/GROUPS order. Round-trip tests
compare every semantic AST field, normalizing source locations and redundant flat elements.
Omission preserves exhaustive matching; an explicit ALL retains its own selection plan.
Selection partitions by the actual ordered start/end identities for each incoming binding,
even for anonymous endpoints, equal endpoints and an interior scan anchor. ANY selects one
admissible path; ALL selects every admissible path. ANY SHORTEST selects one minimum-length
path; counted SHORTEST selects up to k paths in ascending hop count. ALL SHORTEST is equivalent
to SHORTEST 1 GROUPS: groups count distinct hop lengths and retain every path at each selected
length. A path count can split ties; a length-group count cannot. Shortest ties use the
lexicographically ascending complete relationship-identity sequence from start to end, as in
SP1; a node-identity sequence breaks any remaining identity tie. ANY uses that stable identity
order without length ranking. The omitted mode is explicitly TRAIL, Cohesion's existing
choice; SIMPLE, ACYCLIC and WALK retain their documented identity rules.

Labels, relationship directions/types, property maps and inline node/relationship WHERE are
element prefilters. A WHERE inside a parenthesized path is a path prefilter. These remain
inside search, including under quantifiers; each repeated body's variables denote its local
singleton occurrence inside its predicates and group lists outside it. Unquantified group
flattening retains predicate boundary offsets. One iterative pass appends each filter once to
its owning search shape; unquantified groups do not merge accumulated lists. Minimum-round
allocation regressions prove linear growth for nested filters and for a filtered singleton
preceding each growing nested group. Empty filter storage and quantified predicate locals
are allocated lazily; Release planning checks retain the base budgets for node, edge and
quantified paths without selectors or prefilters. Unselected execution dispatches directly to
the ordinary matcher; it allocates neither
a forwarding iterator nor search-only continuation grants or repeated-body predicate locals.
Ordinary match results keep the base two-reference carrier and unfiltered iteration tasks keep
their two-reference continuation layout; predicate/property checkpoints live only in filtered tasks.
A private execution variant of the internal path plan holds selector state, keeping search
arguments out of the ordinary iterator's retained parameter layout.
Budget profile counters are also lazy: ordinary queries retain no selector observations, and
test progress callbacks keep their values when the first selector counter creates that state.
Release minimum-of-five-round checks pin node, one-hop and quantified execution below the
reviewed base allocation ceilings (9,160, 28,696 and 204,546 bytes per match).
Ordinary MATCH WHERE remains a post-selection
filter, including in OPTIONAL MATCH before null extension. It cannot be pushed into an index
anchor or a matches-nothing shortcut for a clause containing a selector. FILTER and later
WITH predicates retain their ordinary downstream placement.
Search prefilters, with or without an explicit selector, may reference their own path bindings, including quantified
singletons and the named path, plus the scope entering MATCH. Peer-path-only dependencies
are refused with CG01016 at the reference, regardless of comma order (Neo4j
`community/cypher/front-end/ast/src/main/scala/org/neo4j/cypher/internal/ast/Clause.scala:1053-1098`).

SP2/SP3 deliver parsing, binding, execution and nonexecuting EXPLAIN, including zero-hop paths, cycles,
bound endpoints and quantified bodies in all modes. A selector admits unbounded WALK into
execution; an unselected unbounded WALK keeps its existing CK00001. EXPLAIN exposes SelectPaths,
PathSearch, ElementPrefilter, PathPrefilter and PostFilter, the count unit, endpoint partition,
resolved mode and stable order. Search work uses CG05004 and retained history/state plus output
use CG05020 under the existing configurable statement ceilings (defaults: 1,000,000 work units,
256 MiB); these are separate from SP1's vertex-visited BFS state contract. GQL's 64-hop backstop
is retained. No claim of memory independent of path histories or output is made.

SP3 executes selectors and inline WHERE in scalar and path requests, including source-free
ASTs, empty input and LIMIT 0. Selected searches anchor at the source boundary and select
per ordered endpoint pair and incoming row. The start and a known end are first checked against
their own labels, properties and WHERE, so a node that no path can use costs no search.

**One search for every end of a start.** A shortest selector (ANY SHORTEST, ALL SHORTEST, SHORTEST k
and SHORTEST k GROUPS) judges a hop alone where the pattern allows it. The pattern becomes states,
the positions between its hops. A single repetition has one state for each hop of its body, and any
other pattern has one for each hop of each iteration. One breadth-first search runs from the start
over pairs of a node and a state:

```mermaid
flowchart TD
    Start["Start node, first state"] --> Search["Breadth-first search over (node, state)"]
    Search --> Ends["Ends: nodes in an accepting state"]
    Ends --> Back["Per end: read the hops of its shortest paths back"]
    Back --> Matcher["Matcher walks those hops: mode, predicates, bindings"]
    Matcher -->|"count not reached"| Longer["Next length: exact-length layers"]
    Longer --> Matcher
```

- **The search keeps nodes and accepted hops**, never path histories. Its cost is the relationships
  of the nodes it reaches, once for each state. The ends share it. A hop that reads a variable of
  the end is the exception: each pair then has its own search, after a topology pass that excludes
  disconnected pairs.
- **It stops early**: at the last hop that the pattern allows, and at a known end once every
  shortest path to it is known. One path needs only the first arrival.
- **The matcher decides.** It walks the hops that lead to the end with the original pattern, so
  modes, predicates and group bindings have one implementation. It takes relationships in ascending
  order, so paths of one length arrive in identity order and nothing is buffered, not even for ALL
  SHORTEST.
- **A sequence of relationships counts once.** A pattern of several quantifiers can split one
  sequence in more than one way. The engine then lists the sequences first, each once, and the
  matcher takes the first split in source order for the bindings.
- **An expression that fails does not fail the search.** The search keeps the hop, and the statement
  reports the error only when a path takes it.

A path predicate, or a hop that reads a variable of another hop, needs the whole path. Those
patterns keep iterative deepening for each pair, with a buffer that is sorted by identity.

A shortest path between distinct vertices has no repeated node when the pattern has one state, so
every mode admits it. If the shortest length does not fill the count, exact-length reachability
layers prune each longer length. Those lengths, including unsatisfied quantifier minimums, keep the
history that TRAIL, SIMPLE and ACYCLIC need, because reachability alone cannot prove them. A walk
can go on where such a mode cannot: the search ends at the number of nodes or relationships that
lead to the end, or earlier when no path of the mode has the next length.

An unbounded pattern can reach 64 relationships before its count, or the shortest walk can be longer
than that. The engine then reads further lengths, without the matcher, until one of them has a path,
which is CG05004, or none can have one, which ends the search. Length 65 alone does not tell: in a
cycle of two nodes every second length has no path. The mode counts too: a walk that must repeat a
relationship is no path of TRAIL.

With S states the graph costs O(S*(V+E)), and the layers cost O(L*S*V) retained state and O(L*S*E)
work for a longest length L. Directed n-by-n grid regressions bound one witness by 5E+128 work units
and three witnesses at n=20 by 6E+128 (E=2*n*(n-1)). ALL SHORTEST on that grid has more than 10^10
paths and still refuses with CG05004.
The independent bounded oracle covers 3,240 selector/mode/pattern/graph cases, checking both
bags and order, including longer paths, cycles, filters, bound endpoints and decompositions.
ALL enumerates the pattern's
complete bounded domain. ANY deepens until its smallest complete identity sequence cannot be
preceded by any truncated prefix. The 64-hop backstop refuses an unresolved search with CG05004;
in particular, an unbounded WALK can have no lexicographic minimum (ever-longer lower-identity
cycles), and is refused rather than returning an unstable ANY witness. ALL WALK likewise refuses
if more qualifying paths exceed the backstop. A completed shortest quota does not explore longer
paths. Repeated prefixes, connectivity visits, retained history states, comparison work and output
all charge the statement's existing work/memory grants; no partial selection survives exhaustion.
Nullable-segment continuation chains reserve their retained memory before construction, even
when the complete match has zero hops.
Repeated-body predicates run with singleton bindings before group-list publication. A predicate
waiting for the enclosing named path retains that iteration's local bindings until completion.
Unquantified group filters retain their own variables and test the complete candidate before
selection. Multiple quantifier decompositions of one relationship/node identity sequence count
as one physical path; the first source-ordered decomposition supplies its group bindings.

EXPLAIN remains nonexecuting and reports source anchoring, count units and configured ceilings.
The PathSearch description with a live execution budget also reports statement-wide pairs, states, candidates
and selected paths. Existing statement metrics include all physical and viable work and peak
retained bytes. No EventSource, public interface, storage or wire format changes are introduced.
PATH SELECTOR joins the executable language profile, backed by GqlProfileExecutionTests and
GqlPathSelectorExecutionTests; InMemory/TCP GraphPathSelectorWireTests and the Graph NativeAOT
sample exercise the same operators.

Conformance lives in GqlPathSelectorParserTests and the keyword-disposition corpus,
GqlPathSelectorPlanningTests, and GraphPathSelectorWireTests (InMemory and TCP). Former parser
refusal cases now have AST/planning evidence; counted ANY and nested selectors stay pinned.
Local Neo4j behavior consulted, no code copied (paths relative to `C:/Source/repos/neo4j/neo4j`):
`community/cypher/cypher-logical-plans/src/main/scala/org/neo4j/cypher/internal/logical/plans/LogicalPlan.scala:3533-3560`
defines endpoint-pair selectors and distinguishes path counts from length groups;
`community/cypher/ir/src/main/scala/org/neo4j/cypher/internal/ir/NodeConnectionAndPathPattern.scala:389-407`
keeps prefilters in the selective path pattern;
`community/cypher/front-end/parser/v25/parser/src/main/antlr4/org/neo4j/cypher/internal/parser/v25/Cypher25Parser.g4:401-425,431-442,482-485`
provides prefix order and inline predicates. Cohesion requires explicit literal k, retains
TRAIL by default and strengthens arbitrary ties to the identity order above.
`community/cypher/runtime-util/src/main/java/org/neo4j/internal/kernel/api/helpers/traversal/BiDirectionalBFS.java:39-63,78-95`
separates filtered BFS exploration from lazy/eager path retracing; Cohesion uses reverse distances
and the stricter identity-minimal witness contract, without copying reference code.

### Retained execution memory and explicit query limits (#1533, D4)

The parameters of one wire request have an allowance of `QueryMemoryBudget`, checked before they
are decoded and separate from the statement's own
([request memory](../../Assimalign.Cohesion.Database/docs/DESIGN.md#memory-of-request-values)).

`GraphDatabaseEngineOptions.QueryMemoryBudget` defaults to 268,435,456 bytes and
`QueryWorkBudget` to 1,000,000 units. The engine snapshots both positive ceilings at construction.
Except for text-index maintenance described above, the default preserves the former 100,000-row envelope for one-property SET targets, FOR/INSERT,
entity RETURN and QueryPaths, and the 30,000-node collect/SET fixture. Wider properties and retained
intermediate stages reduce capacity; this is a memory limit, not a guaranteed row count for arbitrary
queries. Ten times that envelope is refused by memory accounting. To admit larger workloads, raise
QueryMemoryBudget on GraphDatabaseEngineOptions; raise QueryWorkBudget too when physical work
would exceed its ceiling. This does not change a process memory limit. `GraphQueryLimits` has optional `long? MemoryBytes` and `long? WorkUnits`;
omitted members use the engine ceiling, and a request may only lower it. Existing two-argument
request constructors/factories remain; GraphQueryRequest and GraphPathsQueryRequest add
three-argument `(statement/query, parameters, limits)` overloads. `GraphTraversal.Limits` applies
the same policy to typed traversal. TraverseAsync, previously uncapped, now refuses at the default
1,000,000 selected-candidate work units (CG05004), and also uses the memory ceiling; configure the
engine ceilings or lower per-traversal Limits explicitly. These lower-limit DTOs are currently an in-process request
surface; Execute wire payloads and capabilities do not change. Remote statements receive their
server engine's safe defaults. Plain EXPLAIN stays nonexecuting and reports the effective work
ceiling in Expand details, with null actual counts.

Each FOR and MATCH operator owns one reusable slot row, borrowed until its consumer requests the
next row. Retaining operators copy values or acquire ownership before that move. Mutation tables
release and reacquire ownership when INSERT, SET/REMOVE or DELETE changes a binding.

Accounting is deterministic and statement-local. Owned row and slot containers, group and
aggregate state, DISTINCT state, ordered results, writer overlays, scan identity arrays, bounded
cursor batches, merge heads and DFS state consume the same grant. Constructed FOR lists and
projected values remain charged while a downstream iterator holds them. Operators borrow input
lists from their parameter or variable scope. When an operator first keeps a list or map parameter,
the statement takes a reference too. Later rows find the same entry without walking its children
again. The last lease releases the statement's references. If a walk fails, its undo journal
returns both references. A list or map inside a parameter is treated the same way when the text
of the statement fixes its place, as in `$m.items`, `$rows[1]` and `$rows[$i]`. An index that
changes from row to row can name every part of the parameter, so its part is walked for each row.

A retained list or map does not change. For one with 32 values or more, the ledger keeps what the
statement has worked out about it (`GraphContainerFacts`): its encoded size with its number of
values and its depth, and its hash code. The size with the content of its nodes, relationships and
paths, which only a result on the wire counts, is kept apart from the size in process. A larger
value around it is then measured without reading it, and so is a result row that carries it.
DISTINCT, grouping, DISTINCT aggregates and the set operators hash it once. The facts leave
together with the entry. Equality for grouping takes one object as equal to itself. The `=`
operator still compares its values, because a NULL among them makes the answer unknown. An ORDER
BY key shares a list that holds no map. A slice, a comprehension or any other expression that
builds a list still costs its length for each row.

The ledger charges containers and supported immutable leaves once across operators, including
small strings, byte arrays and boxed scalars. Nested boxed scalars use a 48-byte identity entry.
A root scalar acquires the combined 96-byte grant, including owner bookkeeping, once. Containers
use the same combined grant. Operators need no separate 64-byte owner entry for each retained
container. Typed entity collections are traversed by index without boxing each node/relationship.
Decoded anchors have lexical grants; each incident cursor owns one decoded target grant until
that child's complete subtree finishes. Backtracking and iterator disposal release those grants.
Scalar property sizes are measured once per decoded node, while retaining operators use the
shared-value ledger. Simple Node/StartLeft continuations keep one active frame and resize its
metadata grant instead of repeatedly releasing and reacquiring the same ownership.
Container estimates include tracking/collection overhead and intentionally bound retained storage;
they are not GC heap samples or process working-set limits. Each active value traversal and
operator observes cancellation. Partial value-retention failures unwind successful increments;
exception identity and cancellation tokens pass through unchanged. No process-wide per-frame or
per-pass atomics, public interfaces, disk format changes or new events/counters are added.

A session reuses cleared accounting storage to preserve the existing TCP path-allocation budget.
Its cache holds at most one identity table with capacity 1,024, pending/journal buffers with
capacity 256 each, and eight owner maps with capacity 128 each. Larger high-water buffers are
discarded. Cached collections contain no query values; these bounded free buffers are session
cache storage rather than live statement state. Completed metrics drop their leased buffers and
retain totals only. Session disposal drops cache references without mutating actively rented
collections. The execution action disposes its overlay ownership in its own finally, before normal
completion releases session admission; teardown cannot concurrently clear the running action's
value ledger. No global buffer pool or per-state lock/atomic is introduced.


Local reference behavior consulted, no code copied: Neo4j
`community/cypher/interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/pipes/VarLengthExpandPipe.scala:74-87`
passes operator memory tracking into a closing expansion iterator;
`community/cypher/interpreted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/interpreted/pipes/TopPipe.scala:58-85`
uses a scoped top table and releases evicted row memory. Cohesion keeps materialized final results
and uses engine ceilings plus optional lower request limits. External SF0.01/R4 digest verification
and a controlled SF10 peak/work profile remain required acceptance evidence; local deterministic
fan-out/ownership tests establish neither external result digests nor SF10 measurements.

### Indexed adjacency and expansion work (#1532)

Each hop selects direction and catalog type IDs before decoding relationships or allocating
path states, including quantified bodies and TraverseAsync. Relationship bindings/properties and
safe target-node constraints still run before a viable descent, with deferred references retaining
their existing final checks. The statement ExpansionBudget has separate physical and viable
counters: physical includes visited anchor candidates and selected relationship candidates,
including heads required to initialize the identity-ordered merge, after type/direction selection
from storage or the overlay. A discovered type and its first stream head share one charge;
returning a primed head does not charge it again. Viable counts hops passing mode, binding, relationship and safe node
checks before copying state. Physical work defaults to a 1,000,000-unit ceiling, including dead ends; explicit engine/query limits are described below.
Its CG05004 message includes actual physical and viable totals; no EventSource counters are added.
The 64-hop path cap remains. TraverseAsync shares the configurable memory/work budgets and selected-range streaming;
its start lookup consumes one work unit, followed by selected merge heads. Its results remain materialized
before the statement releases its snapshot. Genuine matching fan-out can still exhaust an explicit budget.

EXPLAIN's Expand detail names the adjacency tuple, effective seek direction and type expression,
physical/viable counting rules and physical limit. EXPLAIN does not execute, so these are counting
semantics, not invented runtime totals; EXPLAIN ANALYZE remains unsupported. Tests inspect actual
per-budget totals and the store's internal decode counter. They also cover replacement/rollback,
old snapshots, journal replay, self-loops, cancellation between ranges, deterministic retention
across a commit between directions and independently running reader/writer loops with overlap
counters. B+Tree cursors now copy bounded batches and observe cancellation while acquiring the
latch and reading entries (#1542). DFS merges selected type/direction streams and the statement
overlay in relationship identity order, retaining one head per range instead of a full incident
list. Incident types are discovered lazily with one-entry B+Tree probes. The merge opens each
stream only when it needs its head and charges before decoding that head, so a small remaining
budget bounds initialization even with hundreds of distinct incident types. Only pending head
identities are retained for charge deduplication, including self-loops; no degree-sized visited
set is built. Deterministic tests cover 500 incident types and wildcard first-hop allocation
across twelve types with different degrees. Exhaustion, budget refusal, cancellation and evaluation/storage
errors dispose every active parent stream in the frontier, attempting all disposals and retaining
the first disposal exception; their cursors retain no page or latch
between moves. The store's mutation-gate entry documents
lock and latch order; no new lock, friend grant or public interface is introduced.

Behavior consulted, no code copied: Neo4j
community/kernel/src/main/java/org/neo4j/kernel/impl/newapi/DefaultRelationshipTraversalCursor.java:67-75
passes RelationshipSelection into the store cursor, and :217-218 applies it to transaction-state
added relationships (relative to C:/Source/repos/neo4j/neo4j).

### Quantified expansion (#1144)

GraphPathShape validates both AST representations and lowers juxtaposed node constraints and
parenthesized bodies into boundary nodes and repeated segments. Shape validation uses an explicit
stack; cycles and repeated path instances in one walk fail with CG05001 before any recursive walk.
Direct AST subpath depth above 128 also fails; parsed text is bounded only by the CG00009 stack guard.
Bounds over 64, nested repetitions, conflicting chain/element lists and quantified INSERT ASTs
also use CG05001. Text insertion quantifiers are CG00002. Parenthesized INSERT paths are outside
the insertion grammar and are refused before writes. No catalog/storage format change is needed.

The executor's DFS frontier and continuations live on the heap. Each incident cursor resumes after
one child, so live search states scale with depth rather than sibling fan-out; storage incident
buffers and materialized results retain their existing budgets. For a fixed hop, target node checks
precede copying the trail for descent. Each state carries the source-ordered entities, the TRAIL relationship identity set when needed, group lists and the actual pattern/property
pair for every occurrence. This mapping replaces positional indexing: repeated properties and
anonymous elements are checked correctly after full-clause binding, including forward references.
Fixed chains recheck node maps in source order, then relationship maps in source order, regardless
of anchor, preserving the base matcher's short-circuit behavior. Quantified paths recheck maps in
reverse encounter order (expansion goes right then left; constraints at a boundary are encountered
in source order); entries within each map retain their declared order.
Zero repetitions conjoin the outer boundary nodes; a Min=0 body's unknown labels/types cannot
set MatchesNothing on the clause, although their warnings are retained.

Only outer singleton nodes/relationships can anchor. Expansion proceeds right, then left, and
prepends leftward entities and group elements to restore source order without changing stored
relationship endpoints. Group lists retain node/relationship kind through FOR/UNWIND and projection
boundaries, including result-preserving expressions and container access at each depth; RETURN *
and WITH * include them. Inner property maps that reference a group, direct group member access, group deletion and mixed singleton/group declarations are CG03003.
ORDER BY resolves group provenance through projection aliases inside compound expressions and
container access, so `COALESCE(rs,rs).w` and `[rs][0].w` reject a projected group alias with
CG03003 during ordinary planning and EXPLAIN.

Finite upper-bound sums and unbounded lower-bound sums cannot exceed 64. An unbounded repetition
explores at most 64 successful hops; an unused 65th relationship passing direction, type,
bound-variable identity and its own property checks (including deferred maps)
raises CG05004 before testing its endpoint. Failed filters do not trigger the hop cap, and
An unordered read LIMIT may stop before an unvisited branch reaches it (D4); an ORDER BY or
aggregate that needs the complete expansion still observes it. The shared memory/work budgets
apply to every visited repeated branch. The internal per-budget OnConsume test hook cancels deterministically
after expansion begins; tests assert the consumed count. The unbounded default-TRAIL regression
uses OnFrontier to cancel after 32 viable hops in a dense graph, before dispatching the queued
end-of-iteration continuation. It asserts cancellation before another frontier visit, so removing
the dispatcher's cancellation check fails even when storage and materialization still check tokens.
The high-fan-out regression observes
all pending DFS states through a per-budget hook: 20,000 successful one-hop descents must retain
only the parent cursor plus one child, for fixed and quantified edges. This structural bound is
independent of whole-process heap accounting, JIT liveness and async thread hops.
No partial wire output precedes failure.

EXPLAIN emits Expand details `quantifier={min,max}; body_hops=n; mode=Trail` (empty max means
unbounded). The existing Path frame represents every length, including one node with no edges.
A Max=0 group is provably empty
and projects as `[]`. A possibly nonempty list of entities retains CG05001
with a message naming lists of nodes or relationships; scalar results after FOR/UNWIND travel
through the existing codec. In-process list/aggregate results preserve real entities. No new capability or encoding
is introduced. The [language design](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#quantified-paths-1144)
records the ISO and Cypher deviations and reference-engine evidence.

`TraverseAsync` implements the frozen `GraphTraversal` contract separately: breadth-first traversal,
an explicit nonnegative maximum depth, a visited-node set seeded with the start, and no repeated
nodes. It excludes the start even when a cycle or self-loop reaches it. Selected incident edges are ordered
by identity, making the breadth-first result deterministic. Its result contains visited nodes;
GQL's projected `a,r,b` values expose the actual frozen `GraphNode`/`GraphRelationship` objects
through `DatabaseRow.GetValue`. Property projections return scalars. This does not add a path member
to the frozen traversal contract.

### Typed shortest distance and path (#1536, GQ-SP1)

`GraphDatabase.FindShortestDistanceAsync(session, GraphShortestPathSearch, token)` returns
`int?`; `FindShortestPathAsync` returns `GraphShortestPathResult?`, with `Distance` and an
ordered `GraphPath`. A null result means no path, or an endpoint absent from the statement's
snapshot. A visible start equal to the target returns zero and a singleton path, even with
an unknown type. Default direction is Outgoing; Both supplies the undirected KNOWS benchmark
operation. A null type accepts all types; a supplied name compares ordinally and case-sensitively.
Unknown, empty and whitespace type names accept no edges and produce no warning, matching the
typed traversal's diagnostic surface. Identities are database-local and the session must belong
to this exact database. Default/zero identities are absent nodes.

The search runs as one ordinary read statement, using Snapshot or a pinned ReadCommitted
horizon and seeing earlier own writes. It has no GQL 64-hop limit. Identity-based BFS retains
one predecessor and distance per visited vertex and a FIFO frontier; cycles, self-loops and
parallel relationships cannot create path-history states. Equal-length ties use the
lexicographically smallest complete relationship-identity sequence from start to target,
deliberately strengthening Neo4j's arbitrary single-path choice. Stored relationship directions
remain intact when traversed backwards. Only the selected path's entities are materialized;
the distance-only call retains no explored entity payloads.

Adjacency ranges stream sequentially through one bounded cursor. For each expanded vertex,
new neighbors keep their smallest relationship identity, then enter the FIFO in that order
through a priority queue. This keeps search memory O(visited vertices + frontier), plus a
constant cursor/key batch and one decoded record, even for arbitrarily many types or parallel
edges between two nodes. It avoids the general executor's one-merge-head-per-type storage.
CPU work is O(selected candidates + sum of k log k), where k is each vertex's newly discovered
neighbors, plus index seeks/batches. The complete selected incident range of an expanded vertex
is read before accepting its target, so range order cannot change ties. A budget can therefore
refuse even after a target edge was seen. Bidirectional search remains an optional optimization.

`GraphShortestPathSearch.Limits` uses existing engine ceilings: 256 MiB of accounted retained
memory and 1,000,000 physical work units by default; per-search limits may only lower them.
Endpoint probes consume work (one for an equal/absent start, otherwise two); selected adjacency
candidates consume work before decoding, including dead ends and the second stored adjacency
entry of a self-loop. Path reconstruction additionally charges its node and relationship reads.
Container growth, cursor buffers, current edge properties and returned path payloads share the
memory grant. Cancellation is checked at frontier dispatch, candidate reads, neighbor ordering
and reconstruction. All owners/cursors unwind on success, refusal or cancellation. Work and
memory exhaustion raise existing CG05004/CG05020, never a partial path or a false no-path result;
invalid limits use CG08021. Invalid direction uses structured CG05001 before admission;
pre-cancellation also precedes admission. Admitted failures abort an explicit transaction under
the normal Graph statement contract. The APIs add no interfaces or boundary grants.

Expansion and reconstruction check the operation's database, session and transaction lifecycle,
including after record reads. A close during the search reports the existing CK07004 session
refusal; an ended operation reports CK04002. Reconstruction handles absent node and relationship
records explicitly: lifecycle refusals take precedence, and an absent selected record while the
operation remains active raises structured CG05022, never an unchecked nullable lookup or partial
path. Deterministic teardown, rollback and record-removal tests exercise both reconstruction reads
under Snapshot and ReadCommitted and assert released memory leases. This follows Neo4j's
closed/terminated transaction check before operations
(`community/kernel/src/main/java/org/neo4j/kernel/impl/coreapi/TransactionImpl.java:529-537,550-552`
in `C:/Source/repos/neo4j/neo4j`); no reference code is copied.

Deterministic tests compare the existing reachability traversal's retained wide entity payloads
with distance search over the same reachable set, and prove unchanged peak state for one versus
128 parallel relationship types, using the minimum of three rounds. One shared 16 KiB
adjacency cursor grant covers every successive range of a shortest-path search.
External benchmark digests
and SF10 measurements remain integration gates. GQL selectors, all-shortest output and richer
predicate/path-history searches belong to GQ-SP2/SP3, with separately budgeted retained state;
neither Graph.Language nor query planning changes here. No wire or disk format changes.

Local reference behavior consulted, no code copied: Neo4j
`community/cypher/slotted-runtime/src/main/scala/org/neo4j/cypher/internal/runtime/slotted/pipes/ShortestPathSlottedPipe.scala:90-120`
checks endpoint presence and supplies type, direction, maximum depth, memory tracking and
single-path selection to its BFS factory. Cohesion exposes these typed search results directly,
and selects the stable identity tie policy approved by the owner on 2026-10-25.

`GraphPathsQueryRequest.FromGql` selects real path execution through the existing
`GraphDatabaseSession.ExecuteAsync(GraphRequest)` capability. Both row and path requests derive
from `GraphRequest`, whose private protected constructor fixes their result shape. The returned `GraphPathsQueryResult.Paths` contains
materialized `GraphPath` objects from the matcher's bound entities and traversal sequence, under
the same pinned snapshot as scalar execution. Exactly one projection is required: a node variable
produces a singleton path, a relationship variable produces its stored source and target nodes,
and a named path (`MATCH p = (a)-[r:KNOWS]->(b) RETURN p`) preserves traversal order, including
reverse traversal and legal cycles. Properties, labels, types and database-local identities are
the actual engine values. DISTINCT deduplicates the projected binding by entity/path identity
before conversion to GraphPath; star is accepted when exactly one named binding is in scope.
Optional-only bindings, computed projections, multiple projections, multi-binding star, mutations
and catalog queries are rejected as path requests before execution. This new request/result pair adds no members to
existing public interfaces and does not infer paths from scalar rows.

The [supported-clause matrix](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#supported-clause-matrix)
is the single executable-language inventory: MATCH, OPTIONAL MATCH, WHERE, LET, FILTER, FOR/UNWIND, RETURN/NEXT, WITH, INSERT,
DELETE, DETACH DELETE, SHOW (catalog extension), GROUP BY and LABEL EXPRESSION.
COUNT, SUM, AVG, MIN, MAX, COLLECT_LIST and collect execute with implicit or explicit grouping.
Core scalar functions and CAST execute as described below; graph selection and language DDL are not advertised. ORDER BY, OFFSET, SKIP and LIMIT execute
after RETURN, as described below. Label/type/index management is the
session-bound C# schema API. The ISO decision and conformance corpus are documented alongside the
parser; this is a bounded ISO subset, not a full conformance claim.

### Core functions, planning and the transaction clock (#1148)

The [language function table](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#core-scalar-functions-and-cast-1148)
is the spelling/signature record. Immutable function and CAST AST nodes participate in every
expression walk, projection/entity shape proof, structural grouping key and EXPLAIN rendering.
Static enum metadata still describes native signatures and shapes; engine-registered function adapters now drive their common invocation pipeline without runtime code generation.
Parsed scalar arity shares aggregates' CG00002 rule; hand-built invalid calls are CG05001.
In general, provably incompatible kinds (including group lists) fail planning with CG03003 naming the
function. Dynamic wrong kinds and conversion/domain failures use CG02013.
The [point predicates](#planning-and-covers) apply their own NULL rule. Unknown calls
retain CG00010 after deferred engine resolution as well as standalone parsing. Strict NULL arguments return NULL before kind/domain checks. The main walk
checks each reference once, carrying the enclosing function; evaluation uses borrowed inline argument storage for native calls and formats function names only on errors. KnownFunctionKind proves non-integral
toBoolean arguments, Boolean numeric CAST and temporal MATCH/INSERT properties incompatible
(CG03003), including EXPLAIN and empty inputs.

Capture: GraphDatabaseSession.BeginTransactionCoreAsync reads one UTC instant from the existing
EngineOptions.TimeProvider or TimeProvider.System before Coordinator.BeginAsync. Autocommit
captures at that same point in GraphDatabase.BeginOperationAsync; an explicit transaction
reuses its saved instant. Carrier: GraphDatabaseTransaction.TransactionStart and
GraphOperation.TransactionStart, independently of TransactionContext, which ReadCommitted
replaces for each statement snapshot. Reader: an explicit GraphEvaluationContext argument
at every evaluator call, including MATCH maps, projection stages, grouping and sort keys.
Every stage and statement of a transaction shares the instant. CURRENT_DATE reads its UTC date;
CURRENT_TIMESTAMP reads the UTC DateTimeOffset. This mirrors SQL #1120's recorded seam; no
public option, interface, assembly reference or visibility grant is added. The test clock
advances on every GetUtcNow read so per-row or per-stage capture fails the regression.

abs/ceil/floor/round preserve numeric CLR types (unsigned inputs become Decimal), unlike
Neo4j's Float ceil/floor/round results. Round ties go away from zero. Exact comparisons remain
unchanged. sqrt/ln/log domain errors are CG02013. Strings use Unicode code points for length
and zero-based Cypher substring, invariant casing, and bounded ordinal replacement. Empty-search
replacement inserts at every boundary, including both ends, as Neo4j StringValue.java:197
does; the expanded size is checked before allocation. CAST shares
SQL's fractional rejection, nonzero floating underflow checks (SqlStandardCasts.cs:206-249),
direct decimal-text REAL conversion (:161) and optional timestamp fraction (resources/Database/Assimalign.Cohesion.Database.Sql/src/Internal/Types/SqlCastText.cs:27); Cypher conversions truncate and return NULL for unparsable text.
DateOnly and DateTimeOffset gain predicate and total ordering; total order places zoned timestamps then
dates between paths and strings (Neo4j storable/ValueGroup.java:56-65). PropertyScalar checks storage admissibility, so computed
dynamic temporal properties raise CG02013 inside the transaction rather than a storage ArgumentException.

Function result shapes drive Execute's static entity gate before writer admission or mutation.
nodes/edges/relationships and startNode/endNode entity outputs are rejected there; scalar
reads such as nodes(p)[0].name pass. LET endpoint bindings retain their proven Node kind for
ExecutePaths. Depth-one nodes/edges/relationships elements are proven non-null, including
through LET/WITH aliases and FOR expansion. labels/keys/properties use composite values, with ordinal
labels/keys and snapshot-correct endpoint nodes. Materialized value failures precede ResultHeader,
allowing exact pooled-session reuse. No catalog, storage or wire format change is needed.
GraphFunctionTests, GraphFunctionWireTests and the profile's one-live-case-per-name guard pin
these behaviors and both temporal regressions.

### Aggregates and grouping (#1147)

GraphGroupingPlan records the non-aggregate RETURN keys and the distinct aggregate expression
shapes. GraphPlanner validates placement, nesting and grouped scope before reads or writer
locking. An explicit GROUP BY must name exactly the non-aggregate RETURN items or use equivalent
input expressions; a plain variable resolves to a RETURN name first. Aggregate aliases are rejected.
The ISO empty grouping set `()` is valid when there are no non-aggregate keys. Omission derives the
same keys. A mixed expression can reference a grouping key or a grouped entity's properties,
but cannot introduce an ungrouped binding. ORDER BY sees aggregate aliases after grouping.
EXPLAIN maps the record to GroupAggregate with key count and aggregate expressions, without
evaluating arguments. Path requests retain the existing CG05001 projection message.

After matching and mutations, GraphGrouping hashes keys using GraphRowComparer's exact
numeric and composite equality. A group holds computed key values and statically typed
aggregate state; it exposes no arbitrary source row. Evaluation resolves grouped expressions
by structural shape, avoiding AST rewriting or assembly-boundary changes. ORDER BY excludes
cached expressions referencing shadowed input names from both projection and grouped-key lookup;
RETURN and aggregate operands keep their original input scope. Groups retain first
input order. One cached scope index serves every RETURN and ORDER BY item, avoiding quadratic
key-index allocation for wide projections. Each aggregate consumes non-null values; optional null-extension rows count
for COUNT(*) only. DISTINCT inside aggregates uses GraphValueComparer. MIN/MAX prepare keys
once per candidate and use the shared total order. Numeric totals remain exact until final
promotion; mixed integer/floating SUM converts the exact integer quotient once. Exact Decimal SUM
retains the largest input scale; only AVG searches for a rounded Decimal result. Floating-to-Decimal
shadow conversions check the range before conversion, avoiding per-row overflow exceptions.
Non-numeric SUM/AVG messages name the aggregate under CG02013. Running Double averages avoid
intermediate sum overflow. Count is Int64 in values
and column metadata. Other aggregate metadata retains unknown (DatabaseType.Null) because
property groups can have heterogeneous result types. Full typing and empty-input rules are in
the [language design](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#aggregates-and-grouping-1147).

Hash-group keys, aggregate state and DISTINCT sets consume retained-memory budget. Streaming
aggregation does not retain its complete input; an unordered LIMIT may stop upstream read work (D4). COLLECT_LIST additionally checks depth 64, 65,536 total values
and 16,777,216 encoded bytes while appending. GraphValueCodec tag 7 preserves Decimal scale without changing
the shared sortable scalar codec. Numeric and collection overflow uses CG02013
before any result header, so failures roll back mutations and preserve pooled-session reuse.
Aggregate syntax adds no catalog data or on-disk format; no catalog version changes.

### Ordering and paging (#1142)

Queries without ORDER BY have no guaranteed row order. Choosing a later-position anchor can
change their result row order, even though each matched path retains its source-ordered elements.
Tests compare unordered results with multiplicity preserved, including complete row tuples when
columns are related; tests that assert a row sequence specify ORDER BY explicitly.

GraphPlanner binds sort keys against projected names and source bindings. DISTINCT admits only
projected values, including a projected entity under any alias. Structural expression matching
ignores source spans and requires literal type and value to match. A per-plan structural hash
index caches subtree hashes, keeping ORDER BY planning linear in expression size and observing
cancellation while indexing and validating. Computed aliases that may hold entities permit label
tests, with runtime CG03003 for a non-entity value, following #1140.
GraphSortPagePlan records keys and validated non-negative Int64 offset/limit counts, including
named parameters; invalid dynamic graph counts are CG02013 before reads or writer locking;
non-finite and unsupported CLR inputs are CG03003 during binding.
EXPLAIN maps SortPage and SortKey records explicitly and never executes the stage.

Read execution streams bindings into projection and aggregates. Without ORDER BY, OFFSET/LIMIT
can stop upstream expansion, including LIMIT 0 before its first move (D4). DISTINCT is evaluated
before paging. ORDER BY consumes every required input, caches each key once, and retains a bounded
heap of OFFSET + LIMIT rows when the end is finite, with source ordinals preserving stable ties.
WITH applies its WHERE after ordering/paging as before. All final rows and paths remain materialized
until statement completion; this is internal streaming, with unchanged wire result ownership.
Mutation target tables and writes complete before final paging. The former 100,000-result/group/
DISTINCT guard is replaced by retained-memory accounting; affordable complete results may exceed it.
The 317-by-317 scalar-result test checks all 100,489 rows under the default budget.
Each map key, including maps nested inside lists or
maps, gets canonical ordinal key/value arrays during key materialization. Map comparisons use
those arrays without re-sorting or allocating.
Mixed numeric comparisons cross-multiply fixed 192-bit limbs (the maximum product is 162 bits)
and compare binary exponents, preserving exact CLR numeric order without heap allocation.
Sorting checks cancellation before it starts and throughout comparisons (including nested
values), and unwraps List.Sort's comparer cancellation
so statement rollback and session/transaction state follow the ordinary cancellation path.
Sorting uses static comparison with no reflection.

NULL defaults to last ASC / first DESC, with per-key NULLS FIRST/LAST overrides (owner default,
diverging from Cohesion SQL's NULL-first ASC). Exact numeric comparison agrees with equality,
IN and DISTINCT. The total ascending family order is map, node, relationship, list, path,
string, Boolean, number, NULL. Lists are lexicographic; maps compare count, sorted ordinal keys,
then values; nested NULL sorts last. Strings compare ordinally and entities by identity.
Neo4j behavior references and full language rules are recorded in
[Graph.Language ordering design](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#ordering-and-paging-1142).
Standalone ORDER BY/page statements remain CK00001 (owner default, T2). WITH ordering executes in its projection stage; aggregate ordering follows that stage's grouping. No public interface, catalog or wire format changes.

### Conformance corpus timing (#1140 fix pass)

Measured on Windows ARM64, Snapdragon X2 Elite (12 logical processors), .NET SDK 10.0.401,
in Release. Base `194faa5e9` was extracted inside the worktree and built from source without
switching branches. The fixed branch has 73 isolated cases; the base has 27. Temporary
Stopwatch instrumentation separated parsing, engine creation, database/session creation and
seeding, query execution plus assertions (including mutation verification), and disposal.
Each process ran only `Profile_AdvertisedClauses_AllHavePassingExecutionCasesAsync`, with
`--no-build --no-restore`. Four alternating base/branch pairs passed. The first pair overlapped
the end of the Debug suite and is reported separately; the table uses independent medians of
the remaining three measurements for each case. All temporary instrumentation was removed.

The slowest case medians, including setup and teardown, were:

| Revision | Case | Complete case (ms) | Query and assertions (ms) |
| --- | --- | ---: | ---: |
| Base | First Alice-to-Bob `KNOWS` match returning name and weight | 249.51 | 26.51 |
| Base | `SHOW LABELS` | 242.78 | 2.11 |
| Base | Delete Isolated and verify | 147.35 | 9.39 |
| Fixed | First Alice-to-Bob `KNOWS` match returning name and weight | 613.31 | 31.49 |
| Fixed | `WHERE a.age * 2 = 84` | 433.11 | 0.17 |
| Fixed | `WHERE a.name + 'x' = 'Bobx'` | 289.33 | 0.39 |

Complete corpus times (s) were base 2.281 / 1.585 / 3.425 and fixed 1.023 / 4.072 / 12.387;
the initial pair was 12.257 / 13.604, with maximum individual cases 5.166 / 6.405.
The complete-case variation comes from engine lifecycle and host scheduling: the two engine
construction/disposal implementations are unchanged from the base. For example, the fixed
12.387 s run spent 7.802 s constructing engines, 3.947 s disposing, 0.435 s creating/seeding
databases, 0.117 s parsing and 0.086 s executing/verifying queries. Each case creates an engine
with four dedicated worker threads and seeds a new graph. The first query also pays first-use
compilation costs. Its median execution increased by 4.98 ms; every other common case's median
execution increase was at most 0.331 ms. These measurements show no material query regression
requiring an evaluator change for performance.

The old 30-second cancellation source surrounded the entire corpus, including every fresh
engine, seed and teardown; #1140 expanded that work from 27 to 68 cases before this fix added
five more. Its budget was therefore spent chiefly on repeated fixture lifecycle and first-use
work, sensitive to host load. The per-case 30-second budget isolates parsing, setup and execution;
no individual case approached it in these measurements.

### Unknown labels and relationship types in reads (#1228)

A read names a label or relationship type the database does not have when the catalog has no
visible definition of that name at the statement's snapshot. Owner decision of 2026-10-03: follow
Neo4j, where such a read returns no rows with a WARNING notification rather than an error. The
statement does not fail, so it never aborts an explicit transaction
([#1188](#failed-statements-in-explicit-transactions-1188)): a probe for a label that does not exist
yet keeps the caller's transaction and its earlier writes.

- **Matching.** An unknown name is a label no node carries, or the type of no relationship, and
  every expression evaluates with it: `(n:Missing)`, `(n:A&Missing)` and `WHERE n:Missing` match no
  node, `(n:A|Missing)` matches the `A` nodes, and `(n:!Missing)` and
  `WHERE n IS NOT LABELED Missing` match every node. A label is not a relationship type, so
  `WHERE r:A` on a relationship and `WHERE n:T` on a node name unknown tokens of the variable's kind.
  Neo4j's token resolution likewise leaves an unresolved name out of its semantic table without an
  error (`cypher-planner/.../compiler/planner/ResolveTokens.scala:80-105`).
- **The warning.** A read-only statement reports each unknown name in its result's `Diagnostics`:
  `CG01010` for a label (Neo4j `Neo.ClientNotification.Statement.UnknownLabelWarning`, GQLSTATUS
  01N50) and `CG01011` for a relationship type (`UnknownRelationshipTypeWarning`, 01N51), each a
  `Diagnostic` of `DiagnosticSeverity.Warning` whose message quotes the name, cut to 256 UTF-16 code
  units (`common/.../kernel/api/exceptions/Status.java:346-355`,
  `neo4j-notifications/.../NotificationCodeWithDescription.java:190-199`). Neo4j's
  `CheckForUnresolvedTokens` reports every unresolved `LabelName` and `RelTypeName` in the statement,
  under negation and disjunction included (`CheckForUnresolvedTokens.scala:61-88`), into a set keyed
  by name and source position (`InternalNotificationLogger.scala:43-49`). Graph pattern names carry
  no source position, so a name is reported once per kind, at its first mention, clause by clause:
  each clause's patterns path by path (labels, then relationship types), then its `WHERE`. A
  warning for a name first met in a labeled predicate carries that predicate's span
  (`DiagnosticLocation.Absolute`); a pattern name's has none. `DatabaseResult.Diagnostics` is empty
  for a statement with nothing to report (#1264). The warning travels on a row result (`DatabaseResultSet`), on
  `GraphPathsQueryResult`, and on the result of a statement with no projection.
- **Writes.** `INSERT` still defines new labels and relationship types. A write whose `MATCH` names
  an unknown name empties that MATCH stage, so following `INSERT` or `DELETE` stages act on no rows until a resetting NEXT: the statement
  succeeds having written nothing (an affected count of 0, or an empty row result for
  `INSERT ... RETURN`) and reports no warning, because Neo4j checks unresolved tokens only when
  `query.readOnly` (`CheckForUnresolvedTokens.scala:53`). Schema writes still
  require the definition they drop. DROP LABEL and DROP RELATIONSHIP TYPE report
  `CG01002` for an unknown name unless the command specifies IF EXISTS.
- **Snapshot.** Resolution uses the statement's snapshot, so a transaction sees the labels and types
  its own earlier statements or stages created, and another session sees them only after the commit. Earlier INSERT stages introduce names for planning, invalidating any earlier negative token-cache result.
- **No wasted reads.** A pattern that requires an unknown name, a node conjunction (`:A`, `:A&B`,
  `:A:B`) or a relationship's type, can match no element, so the plan records that it matches
  nothing and the executor empties that MATCH stage without scanning the store. The `WHERE` form does
  the same: a non-negated labeled predicate with a pure conjunction among the clause's top-level
  `AND` operands (`WHERE n:Missing`, `WHERE n.k = 1 AND n IS LABELED A&Missing`, `WHERE r:Missing`)
  is never true, so under three-valued `AND` the clause keeps no row and the plan reads nothing.
  Without this, `MATCH (n) WHERE n:Missing` would scan every node and, past 1,000,000 candidates,
  fail with `CG05004` and abort the explicit transaction it was meant to keep. Neo4j treats both
  forms alike, planning a label scan from the selections' `HasLabels` predicates
  (`cypher-planner/.../steps/leafplanner/labelScanLeafPlanner.scala:45`). A name under `!`, `|` or
  `IS NOT LABELED` can be true for an element without it, so it leaves the plan as it is. The flag
  empties only the incoming rows of a mandatory MATCH stage; a later NEXT after a write may seed a new empty row. An unsatisfiable optional clause sets
  its local flag, reads no candidates and binds its new variables to NULL. Its read-only warnings
  still travel with scalar and path completion; required names in a later mandatory clause may
  still empty the statement.
- **Diagnostics.** `DatabaseResult.Diagnostics` is empty when a read reports no warnings.
- **Traversal.** `TraverseAsync` resolves `GraphTraversal.RelationshipType` through the catalog before its
  filtered adjacency lookup, so an unknown type visits nothing; its node stream has no diagnostics, so it reports no
  warning.
- **The wire.** Diagnostics (14) carries Warning/Error entries before ResultComplete or PathsComplete, and before Error on a statement failure. Information is never sent. GraphResultSet exposes scalar warnings; GraphPathResult.Diagnostics exposes path warnings after EOF. The server session remains ready after statement failures; the path client retains the rental after a terminal statement rejection before path output and discards it on later failures.

## EXPLAIN operator vocabulary (#1104)

EXPLAIN is a Cohesion extension, not ISO GQL or a D3 Cypher alias. The session validates and
plans the wrapped graph statement, then returns its description before acquiring a writer lock,
matching nodes, expanding relationships or inserting/deleting elements. An explicit transaction
may commit afterward with its node and relationship counts unchanged. The result uses the fixed
[Execution columns](../../Assimalign.Cohesion.Database.Execution/docs/DESIGN.md#plan-descriptions-1104),
with both count fields null in T1.

| Operators | Meaning |
| --- | --- |
| `Apply`, `OptionalApply` | Read-only returning CALL and its inner plan |
| `WriteApply`, `OptionalWriteApply`, `UnitApply` | Returning writing CALL, optional returning writing CALL and cardinality-preserving unit CALL |
| `Match`, `Insert`, `Delete`, `DetachDelete` | Statement intent; details include residual filtering and an unsatisfiable-match flag |
| `Match`, `OptionalMatch` below the root | Ordered matching clauses when there are several clauses or an optional; details include the local filter, unsatisfiable flag and new bindings null-extended on optional failure |
| `ExpandPath` | One chosen finite MATCH pattern |
| `NodeScan`, `LabelScan`, `IndexSeek` | Its actual anchor node ordinal, label, property and equality value. A value of the row is shown as its expression, and the estimate is NULL. A seek reports the catalog index name (or physical label/property identity if catalog metadata is absent) |
| `PointIndexSeek` | Selected node label or relationship type, index name, property and predicate kind (distance, box or equality). Execution checks the bound cover and retains the WHERE residual |
| `RelationshipTypeScan` | Its anchor edge ordinal, direction and selected type names; postings tuple, union combination and physical/viable counting rules; no adjacency expansion for the posting edge |
| `Expand` | One relationship expansion, in executor order: right of the anchor, then left; includes edge ordinal, direction and type/label expression |
| `InsertPath`, `InsertNode`, `InsertRelationship` | Intended insertion shapes and labels/types; a pure insertion has no read anchor |

Nodes are depth-first pre-order; expansion nodes form a chain below their anchor. Anchors with
cardinality metadata fill EstimatedRows; ActualRows stays null because plain EXPLAIN does not
execute. Label and type estimates count postings without a deleter. Type estimates account for
possible orientations. Property estimates use the bounded index count described above. Each
model owns its operator names. The closed plan switch and test-only record-enumeration guard require
future plan types to add a mapping and one EXPLAIN case.

Execute admits EXPLAIN even when the wrapped RETURN projects an entity, such as
`EXPLAIN MATCH (a:Person) RETURN a`, because the returned values are scalar description rows.
Existing ResultHeader/ResultRow/ResultComplete frames carry them. ExecutePaths returns the coded
`CG05001` error and keeps the server session ready; raw protocol tests send another request
on that same session. Graph.Client also retains the connection after this terminal rejection
before path output. EXPLAIN ANALYZE and PROFILE are deferred and fail at parse time.

## Catalog introspection (C2)

`GraphDatabaseSession` exposes the catalog through dedicated `SHOW` statements.
These statements are Cohesion GQL extensions. A catalog definition is
not a graph node: exposing it through `MATCH` would invent graph identities and relationships and
would reserve labels in the user graph. `SHOW` instead returns a typed result set with no fabricated
graph elements or persisted system data.

`GraphDatabaseServer.Create(engine, options)` exposes these statements to the existing generic
model-owned catalog exchange over the shared `Database.Client` connection infrastructure. The composition root supplies an
`IDuplexConnectionListener` through `GraphDatabaseServerOptions.Listener` and owns the engine lifecycle;
the server owns the listener and its accepted sessions. Startup authentication binds each connection
to one database. Typed scalar result columns and rows use the Graph-owned codecs, including GUID
identities and nullable ownership values. The same `Execute` exchange now serves scalar `MATCH`,
`INSERT`, `DELETE` and `DETACH DELETE` through the engine session; ownership, cycle and mutation
validation remain engine responsibilities. Entity and path projections use `ExecutePaths`, which
dispatches a `GraphPathsQueryRequest` and writes one `Path` frame for each real engine path,
followed by `PathsComplete`. Ordinary `Execute` returns entities inside lists and maps and rejects a
column that is itself an entity instead of producing scalar stand-ins.
[Graph.Client](../../Assimalign.Cohesion.Database.Graph.Client/docs/DESIGN.md) provides typed access
to both exchanges. The catalog contracts below remain unchanged. No existing interface gained a
transport member.

Each statement has a fixed ordered column contract. All name columns are strings, identity columns
are GUIDs, and `IS_REQUIRED` and `IS_UNIQUE` are Booleans.

| Statement | Columns in result order |
| --- | --- |
| `SHOW LABELS` | `DATABASE_NAME`, `LABEL_ID`, `LABEL_NAME` |
| `SHOW RELATIONSHIP TYPES` | `DATABASE_NAME`, `RELATIONSHIP_TYPE_ID`, `RELATIONSHIP_TYPE_NAME` |
| `SHOW PROPERTY KEYS` | `DATABASE_NAME`, `DEFINITION_TYPE`, `DEFINITION_ID`, `DEFINITION_NAME`, `PROPERTY_KEY`, `DATA_TYPE`, `IS_REQUIRED` |
| `SHOW INDEXES` | `DATABASE_NAME`, `LABEL_ID`, `LABEL_NAME`, `INDEX_NAME`, `PROPERTY_KEY`, `IS_UNIQUE`, `INDEX_KIND`, `ELEMENT_KIND`, `ANALYZER`, `DIMENSION`, `SIMILARITY` |
| `SHOW CURRENT GRAPH TYPE` | `DATABASE_NAME`, `MODE`, `DEFINITION` (all STRING, non-nullable; OPEN or CLOSED and canonical SET DDL with CLOSED appended for a closed type; no row for an absent type) |
| `SHOW OBJECT OWNERSHIP` | `DATABASE_NAME`, `DEFINITION_TYPE`, `DEFINITION_ID`, `DEFINITION_NAME`, `OBJECT_TYPE`, `OBJECT_NAME`, `OWNER`, `OWNING_SCHEMA` |

`DEFINITION_TYPE` distinguishes `LABEL` from `RELATIONSHIP TYPE`, including when both have the same
name. `DATA_TYPE` is the declared shared `DatabaseType` name, or null for an unconstrained key;
observed property values do not invent a declared type. All four index methods are nonunique,
so `IS_UNIQUE` is false. Each label or relationship type and property combination has a row.
The label columns identify the type for a relationship index. INDEX_KIND reports EXACT, TEXT,
FULLTEXT, VECTOR or POINT. ELEMENT_KIND reports NODE or RELATIONSHIP. ANALYZER is present
only for full-text indexes. DIMENSION (Int32) and SIMILARITY (lowercase string)
are present only for vector indexes. Storage pages and physical index registrations stay internal. Definition
names and their child names retain the catalog's ordinal ordering; label definitions precede
relationship-type definitions. Definitions remain discoverable when the last graph element is gone.

`SHOW OBJECT OWNERSHIP` returns one row per `NODE TYPE`, `EDGE TYPE`, `CONSTRAINT` and `INDEX`.
A node type appears under its identifying label and an edge type under its relationship type.
An index spanning several tokens appears once under the first. `OWNER` is `Schema` for an
object owned by the declaration, with the database name in `OWNING_SCHEMA`. Otherwise
`OWNER` is `Adhoc` and `OWNING_SCHEMA` is NULL.

The executor reads all definitions and children using the operation's existing pinned MVCC snapshot.
Snapshot transactions retain their original visibility; ReadCommitted and auto-commit statements
observe catalog changes at statement start. Own uncommitted definitions are visible in the same
transaction, other sessions cannot see them, and rollback leaves no virtual rows behind. Dropping a
definition removes its property/index/ownership rows from fresh snapshots. Results are computed at
execution time and never materialized into the graph's persistent record space.

`SHOW` always targets the session's logical database. There is no database qualifier, server listing,
graph selection, filtering, projection, or mutation composition in this bounded extension. An
attempt to append a mutation clause returns `CG00007: Graph catalog introspection is read-only.`
before any writer lock or data mutation; hand-built ASTs have the same protection. Unsupported
read composition returns the ordinary syntax/binding diagnostic. Since no synthetic graph objects
are created, ordinary graph writes cannot address or change these result rows.

## Metadata and diagnostics

Labels, relationship types and discovered property keys persist even when the last data object is
deleted. Discovery sees the session snapshot. New data introduces ad-hoc definitions. A key records only that its owner knows the name.

### Numeric store assignment

The catalog projects numeric rules from graph types and named constraints by label
or relationship type. It builds the directory from live records on open. The schema writer
checks its proposal under the writer lock. The transaction's outcome determines which
directory the next writer uses. Independent rules retain separate entries even when identical.

Assignment shares CAST's numeric conversions, with whole numbers in range for INT8 and INT16
as well. The [dialect](../../Assimalign.Cohesion.Database.Graph.Language/docs/DIALECT.md#numeric-store-assignment)
defines the rounding and range rules. A map is copied only for a conversion. The original
runtime type survives when no numeric rule applies or `GraphDatabase.TypeOf` already matches.
It classifies byte as Int16, ushort as Int32, uint as Int64 and ulong as Decimal (#1235).
All applicable rules check the assigned value. SET compares it with the stored value before
counting changes. MERGE assigns its pattern before forming its lock identity, index probe
and creation values. MATCH and WHERE retain exact comparison.

Schema validation collects changed entities in the statement's update buffer, once per identity.
The work and memory budgets cover the scan, retained entities and updates. After all cursors
close, ordinary versioned writes maintain the indexes in the schema transaction. Older snapshots
see their versions. A failed assignment rolls back the schema and data together.

### Property diagnostics

Unsupported property types are refused. Dropping an unknown relationship type names it in
the CG01002 diagnostic, as the unknown-label path does. Dropping an in-use label or relationship type is refused.
The [catalog](#catalog-definition-ownership) enforces declaration ownership.

| Code | Meaning |
| --- | --- |
| `CK00001` | Unsupported language capability, including counted ANY, nested selectors/modes and unselected unbounded WALK; planned selectors and inline predicates execute |
| `CG00001`–`CG00006` | Parser syntax/literal/bound errors; see language design. `CG00005` is the sum-of-repetition-bounds limit of 64 relationships |
| `CG00007` | Attempt to mutate catalog introspection results |
| `CG00008` | A Cypher arrow (`-->`, `--`) directly after a pattern element, which GQL reads as a comment |
| `CG00009` | Groups, unary expressions, CASE or collection constructors nested deeper than the parsing thread's stack; `GraphQueryRequest.FromGql` and the engine report it as `CG05008` |
| `CG00010` | Unknown function spelling; standalone parsing or deferred engine binding |
| `CG00011` | SHORTEST selector count is missing or is not a positive Int64 literal |
| `CG05001` | Invalid hand-built function arity or unbound argument; invalid pattern, variable binding, label expression, predicate or traversal specification, including an insertion that names `\|`, `!`, `%` or an either-direction edge, a binary `AND`, and a chain with fewer than two operands |
| `CG01002` | Unknown label or relationship type in a schema drop. For reads see `CG01010` and `CG01011` |
| `CG03003` | Proven incompatible function argument kind; schema/data mismatch, restricted deletion or invalid graph mutation; deterministic catalog identity reuse/rename, identity mismatch, index retargeting or missing owner |
| `CG03004` | MERGE equality is null, non-finite or non-scalar |
| `CG03005` | Bound MERGE node is null, absent or incompatible with its node pattern |
| `CG05004` | Physical-work budget or 64-hop path limit exceeded |
| `CG07005` | Session/database binding mismatch |
| `CG06006` | Storage, index or malformed catalog-record failure, including denied access and storage going offline during creation |
| `CG04007` | A retryable catalog conflict, or the session's explicit transaction is aborted by a failed statement: a statement, BEGIN or COMMIT is refused until a rollback completes; the message and `InnerException` name the original failure |
| `CG04024` | MERGE: retryable Snapshot match-or-create decision invalidated by a committed entity replacement/deletion or a new matching pattern |
| `CG05008` | Statement too complex: parsing, planning or evaluating it needs more stack than the executing thread has left (ISO SQLSTATE 54001). The statement fails and the session stays open; Graph.Client retains the connection after a terminal rejection before path output |
| `CG02009` | Element too large: a node or a relationship exceeds 16 MiB, or a catalog or index definition exceeds one record of 8,092 bytes. Nothing is written for the element; the statement fails and the session stays open |
| `CG01010` | **Warning**, not a failure: a read-only statement names a label the database does not have at the statement's snapshot. No node carries it, so the read returns the rows the expression still matches (none for a required label), reports this `DiagnosticSeverity.Warning` diagnostic in `DatabaseResult.Diagnostics`, and leaves an explicit transaction active. Neo4j's `UnknownLabelWarning`, GQLSTATUS 01N50 |
| `CG01011` | **Warning**, not a failure: the same for a relationship type the database does not have; no relationship has it. Neo4j's `UnknownRelationshipTypeWarning`, GQLSTATUS 01N51 |
| `CG06012` | Storage went offline during open or while the database was in use. `DatabaseOfflineException` carries the storage's `StorageOfflineException` (`CK06002`) and maps to `Unavailable` on the wire. |
| `CG02013` | Value error including invalid point coordinates or CRS, invalid vectors, vector inequalities, non-Boolean conditions, invalid arithmetic, concatenation, container, index or field types, invalid paging counts, function/CAST kind or value failures, unsupported computed property values, zero divisor, overflow or non-finite result. Reused by #1142, #1146, #1147 and #1148; structured Diagnostic, code-free Message |
| `CG01014` | Multiple map keys normalize to the same bare parameter name |
| `CG01015` | Duplicate final result column name, implicit or explicit, under ordinal case-sensitive comparison; rejected during planning before execution |
| `CG01016` | A path search prefilter, with or without an explicit selector, references a variable introduced by a peer path in the same MATCH; located at the offending reference. Its own path bindings (including quantified singletons) and the scope entering MATCH are allowed. An inner vector SEARCH predicate referring to a different binding also receives this code |
| `CG01017` | A hand-built list comprehension omits its iterator name |
| `CG01018` | Reduce/list-predicate iterator declaration is missing/empty, or a reduce accumulator is missing/empty or equals its iterator |
| `CG01019` | Binding/names — outer binding has a proven incompatible correlated pattern kind |
| `CG01020` | Composite operand column names, order or count differ |
| `CG01024` | A CALL result name is already declared in the outer scope, including imported names and RETURN * |
| `CG01025` | OPTIONAL on a unit CALL is redundant (warning) |
| `CG01026` | SEARCH requires a visible index of the requested family and element kind |
| `CG05033` | A composite operand contains a writing CALL, or a CALL body combines a composite query with a write |
| `CG00012` | List slice omits both bounds; refused during planning, including EXPLAIN |
| `CG00013` | Language/syntax — EXISTS omits its nonempty braced pattern |
| `CG00014` | Language — pattern comprehension requires a nonempty path and projection |
| `CG00015` | A composite operation is missing its query operand |
| `CG00016` | UNION and UNION ALL are mixed within one composite tree |
| `CG02014` | Invalid list-operation source or slice bound kind/range; known non-integer bound types fail planning |
| `CG02015` | Reduce/list-predicate source is neither a list nor NULL; known incompatible kinds fail planning |
| `CG02016` | Values/types — runtime correlated argument has an incompatible entity kind |
| `CG02017` | Composite operand result shapes are incompatible |
| `CG02018` | Unsupported or malformed Lucene query string with a UTF-16 offset |
| `CG02019` | Full-text prefix expansion exceeded its dictionary bound |
| `CG06017` | Unsupported graph record or tree-registration format, including formats 1–7: opening is refused before logical recovery scrub with the remedy to recreate the database. `GraphStorage` retains the code in its StorageCorruptionException cause's Diagnostics; the engine retains it as an additional Error diagnostic beside CG06018 under DatabaseCorruptionException / CK06003. No upgrade path exists |
| `CG06018` | Unfinished creation, a missing sidecar or unrecoverable data. |
| `CG09019` | The database or a resource used by a statement was disposed. ExecutionFailure on the wire; the session remains ready. Pre-statement direct-API lifetime guards retain ObjectDisposedException |
| `CG05020` | Accounted retained execution memory, or the memory for the decoded parameters of one request, exceeds the statement limit; no partial result escapes and every owned cursor/lease is released |
| `CG05022` | A selected shortest-path node or relationship is absent from the statement snapshot while the operation remains active; reconstruction fails without a partial path |
| `CG05023` | Internal MERGE seam: invalid bound pattern identity, topology or property equality |
| `CG05024` | Aggregate in a list comprehension predicate or projection |
| `CG05025` | Malformed reduce/list-predicate body or quantifier AST, or an aggregate inside that body |
| `CG05026` | Reduce shape/type analysis exceeds the fixed statement planning cap of 65,536 visited nodes or closure steps |
| `CG05027` | Execution — malformed or missing correlated subplan or missing argument |
| `CG05028` | Execution — malformed pattern comprehension, aggregate projection, or missing collection plan |
| `CG05029` | A composite query contains a modifying operand |
| `CG05030` | UNION duplicate-elimination state exceeds the statement memory budget |
| `CG05031` | An internal statement lookup unexpectedly lacks its key; the statement boundary retains the KeyNotFoundException cause and reports a code-free internal-error message. Application function failures retain their existing CG05021 wrapper |
| `CG05032` | EXCEPT/INTERSECT retained frames, rows and hash state exceed the statement memory budget |
| `CG08021` | Query limits are nonpositive or exceed the configured engine ceilings; invalid engine ceilings use the same code in the configuration exception message |
| `CK06101` | `Database.Indexing`'s code, carried unchanged: opening a database whose property-index pages are in a B-tree page format this engine does not read (formats 1 and 2, written before #1809) fails with "Database 'x' cannot be opened. CK06101: …", checked before any write, through a recovered preflight when replay is needed, preserving every file of clean and crashed databases (#1744) |
| `CK06001` | `Database.Storage`'s code, carried unchanged: opening a database whose file set is in another storage format (#1251) fails with "Database 'x' cannot be opened. CK06001: …", the storage's `StorageFormatException` as its inner exception, refused before its journal is read, so the files stay as they were |
| `CK06003` | Storage corruption; `DatabaseCorruptionException` names the database and page, retains the storage cause, and advises restoration from a verified backup. Operations fail as `ExecutionFailure` on the wire. |

Planner rejections carry stable codes in `DatabaseException.Diagnostics`, with Error severity
and source offsets wherever the AST has a location. Their Message has no code prefix; the
Graph server sends Diagnostics before Error.
Text and parsed typed requests with error diagnostics throw `DatabaseParseException` with
every diagnostic in source-offset order and the existing first-error Message. Graph path
factories use the same contract. Unknown labels in reads retain #1228's empty-result/warning
semantics; this change does not turn them into failures. Warnings are never exceptions
or message prefixes: they are `Diagnostic` objects with a `Code` and `DiagnosticSeverity.Warning` on
a successful result. Kernel aborts cross the engine
boundary as `DatabaseTransactionAbortedException`; deadlocks retain their specialized subtype.
Ownership uses the shared dedicated exception rather than an invented graph ownership code.

### Statement boundaries and programmatic arguments (#1199)

Catalog decode failures become `CG06006`, as do ordinary index and storage failures;
index/page corruption retains the common `CK06003` corruption signal. Catalog mutation
conflicts carry an internal classification and become `DatabaseTransactionAbortedException`
(`CG04007`), retaining the catalog cause. Only a snapshot-changed definition is retryable;
identity reuse/rename, different identities for one name, retargeted index properties and missing
owners are caller errors (`CG03003`). These translations and element-size failures
(`CG02009`) attach structured Diagnostics and leave embedded messages unprefixed. Disposal inside an admitted operation is
`CG09019`, checked before the general InvalidOperationException/schema mismatch mapping.
An accompanying storage/index/I/O failure takes precedence over disposal or a retryable catalog conflict.
Kernel transaction outcomes take precedence over disposal in their causes, preserving an
unconfirmed commit's durability warning and a confirmed abort's retry semantics.
The wire statement handler also maps ObjectDisposedException from the early lifetime guards
to that code, unless the database is closed: then the server ends the session with `CK07006`.
Each `CG09019` is an ExecutionFailure and keeps the authenticated session ready. An
explicit transaction aborts on a failed admitted statement and must be rolled back.
The per-catalog internal record-read hook exercises these engine-to-wire boundaries without
changing stored bytes or exposing a fault-injection API.

`CreateNodeAsync` rejects a null label list and null, empty or whitespace label names before
admitting a statement; `CreateRelationshipAsync` rejects a null, empty or whitespace type.
These are ArgumentException (ArgumentNullException for null) caller-contract failures and
leave an explicit transaction active. Session binding/null checks also precede admission.
GQL never calls these public argument guards: its planner validates inserted label/type names,
property keys, finite literals and parameter values before the executor uses the core methods.
Invalid wire text receives a located parse or planning diagnostic. The executor and catalog check identities, names, ownership and types.

## Lifecycle and delivery

Engine construction starts five workers. The `Workers` collection lists `{engine}/wal-flush`,
`{engine}/page-writeback`, `{engine}/checkpoint`, `{engine}/version-purge` and
`{engine}/index-maintenance`. Each runs on a dedicated thread named for the worker.
State is Running, Faulted while a worker keeps failing, and Disposed once disposal begins.
Disposal is idempotent and in the root base's order: dispose the servers, stop and join the worker
pumps, dispose the workers (last attached first), then abort outstanding transactions, durably
flush and close each database. The coordinator's logical commit goes through the
storage's commit gate (`Storage.EnsureCommitDurable`), so under grouped durability a commit
waits for the flush worker's group flush; `GraphWorkerResilienceTests` shows the failing fsync of
a grouped commit running on the flush worker's thread.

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
with `CG06012`, the workers skip the database, and the engine lists it in `OfflineDatabases`.
The root engine base's pump runs a worker again after the backoff if its loop ever ends early, and
the engine then reports Faulted until disposal; a `DatabaseEngineWorker`, the only kind the engine
attaches since phase 4 of the concrete-types plan, records a failed pass instead and its loop lets
nothing escape. Before #1268 one unexpected exception ended a worker for good.
`GraphWorkerResilienceTests` covers each case, a group flush's drain and its fsync both. It also
isolates its worker races from other test collections. The header-write fault regression commits
all setup writes with size-triggered checkpoints disabled, then arms the fault before enabling
the existing journal-size trigger. It waits for the header-failure counter and offline state,
and enables the healthy database's trigger only after capturing its committed journal length.
This prevents a timed checkpoint from taking the database offline before the setup INSERT;
the refusal, unchanged-file, single-fault and eleven-recovered-node assertions remain intact.
The suite also
checks that a database whose checkpoints keep failing leaves the other database a pace a
worker-wide backoff cannot reach: over a shared six-second window more than twice the backoff's
checkpoints, the floor that fails every worker-wide backoff or stall of one backoff a pass, with
the median second's share of the no-fault checkpoints as a secondary signal. A smaller worker-wide
slowdown can pass; the deterministic signal that would catch it is required follow-up work (the
SQL engine's DESIGN.md, "Engine-owned background workers"). It also checks that a writer queued
for the database writer lock when the database goes offline (a
header slot write, a journal fsync or a journal drain failing) gets the coded refusal at once
instead of waiting for the reopen: an offline database undoes nothing, so the writer holding the
lock keeps it, and the coordinator ends every lock wait instead
(`TransactionCoordinator.AbandonLockWaits`, wired to the storage's offline hook).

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
`GraphDatabaseEngine.TakeDatabaseOfflineCore` takes the database's storage offline with the
`StorageOfflineCause` that names the worker (`CheckpointFailures` and its siblings). A second checkpoint in a row
that fails while the database's journal holds `JournalSizeLimit` bytes (an engine option; zero, the
default, means four times `CheckpointJournalSize`, 1 GiB at its default) takes it offline with
`JournalSizeLimit`; one failure of a journal that reached the cap with no failure at all (#1283)
is retried like any other. Either way the database goes offline through the #1243 machinery: every
operation is refused with `CG06012`, its lock waits end, nothing more is written to it, and the
engine lists it in `OfflineDatabases` until `OpenDatabaseAsync` reopens it (a hosted engine's
application reopens it with backoff, owner decision 22). The engine takes it offline on a thread-pool thread, never the worker's,
so a give-up that waits for a hung fsync of that database holds back none of the others, and it
finds the database in its published snapshot, without its registry lock.
Once the database is offline, or whenever it closes, the engine ends every
worker's failure record of it, so the engine reports `Running` at once and a reopened database
starts a new streak; a database already offline or closed is not counted.
`GraphWorkerResilienceTests` pins it: a checkpoint failure that persists takes only its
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

**A database closed outside the engine is skipped, then forgotten** (owner decision 33 of
2026-10-06, #1289). A database its holder disposed (directly; `session.Database` is the same
instance) stays registered only until its close ends. The close then tells the engine
(`GraphDatabaseEngine.ForgetClosedDatabaseCore`), which stops tracking it, so a later
`OpenDatabaseAsync` opens it again
from its files: a new instance with every committed node and relationship. An in-memory database
reopens with its graph too, because the engine keeps each in-memory file set's streams until its
own disposal releases them (`DatabaseMemoryFiles`) and the open copies the closed streams' bytes
and runs the same recovery over them (#1272); before #1272 an in-memory reopen got empty storage.
While the close runs, an open waits for it (the root `DatabaseEngine.OpenDatabaseAsync`),
`TryGetDatabase` does not report the database, a create of its name is refused as existing, and a drop or the engine's
disposal waits for the close, so nothing reuses the files under it. The forget removes the
instance under the lock of the registry, and only when the registry still holds that same
instance. A holder's close that stalls (a fsync that does not answer) holds back the creates,
opens and drops of this database and the engine's disposal, and no other database (root
`DESIGN.md`, "A stalled close holds back its own database").

For the window between the close and the forget the workers skip the database:
`GraphDatabase.IsClosed` reads the base's disposed flag, `GraphDatabaseEngine.IsOpen` is false
for the closed database, the version-purge worker skips it in its pass and
in its trigger wait, and the checkpointer skips it
through the model's `IsCheckpointDue`, which is false for a closed database (the pass is the
engines' shared one, and its `IsOpen` check covers only a checkpoint that raced the close). A
close that was not idle leaves the journal untruncated: when its retry of a deferred undo still
fails, the close keeps that writer in flight (#1226), so the closed storage stays due for a
checkpoint it refuses. The flush and write-back workers skip it too (`GraphDatabase.IsClosed`), and
an `ObjectDisposedException` from a close that raced their visit is tolerated through
`IsOpen(GraphDatabase)` rather than recorded. Until owner decision 25's review they visited the
engine's storages rather than its databases, and reported under the storage's name, which a
storage reads from its file header: a database opened from a copied file set carries the
original's, so its persistent failures would have taken the original offline. Before the skips, the version-purge worker failed on
the closed database's disposed coordinator every pass (21 failed passes in half a second at 20 ms
intervals); and when the checkpointer had a failure recorded for a database whose close was not
idle, every poll handed a lane the refused checkpoint, which kept the failure recorded. Either way
the engine reported `Faulted` for good and `Database.Hosting` reported it degraded until the
engine was recreated; the Graph server does not read the engine's state, so it kept serving. The
workers do what PostgreSQL's background workers do with an object dropped under
them: check that it still exists and skip it quietly (autovacuum,
`src/backend/postmaster/autovacuum.c:998-1000`, `:1859-1868`, `:2510-2513`; the checkpointer's
canceled fsync requests, `src/backend/storage/sync/sync.c:400-411`, `:492-503`). A close here
happens outside the engine, which learns of it only when it ends, so until then the workers read
the database's own flag where PostgreSQL reads the cancellation.
`GraphWorkerResilienceTests.DisposeAsync_DatabaseClosedOutsideTheEngine_ShouldLeaveTheEngineRunningAndItsServerServing`
closes a database under 20 ms worker intervals and asserts that every pass succeeds, no worker
records a failure, the engine is `Running`, a server over the engine starts and serves a handshake
and a write to the other database, and the open opens the closed database again with its nodes.
`OpenDatabaseAsync_DatabaseClosedOutsideTheEngine_ShouldReopenItWithItsNodes` closes it both
ways, in memory and on disk, with a node of an uncommitted transaction: the reopened instance is
new, holds the committed nodes and not the uncommitted one, takes writes, and a second close and
open keeps them.
`GraphWorkerResilienceTests.CheckpointWorker_FailingDatabaseClosedWithAWriterInFlight_ShouldEndItsFailureAndLeaveTheEngineRunning`
records a checkpoint failure for a database whose page writes fail, closes it with a rolled-back
transaction's undo deferred behind a bracket that holds every page, and asserts that the
checkpointer's failure ends and the engine runs again (before the checkpointer's skip it stayed
`Faulted` for the test's 30 seconds).

GetDatabasesAsync opens stored databases through recovery, skipping only names whose open throws
DatabaseNotFoundException, while health reads the OpenDatabases snapshot without recovery.
Health never opens, reopens or waits for a database and takes no engine lock. A stored database
never attempted by this process is absent from health. A failed stored open contributes an
Unhealthy component from DatabaseEngine.FailedOpens, including when GetDatabasesAsync attempted
it. Successful open/create/drop, absence or engine disposal clears that failure record (#1790).
OpenDatabases retains offline open instances and excludes closing ones.

Names are single path components, directory lookup is case insensitive, and enumeration includes
persisted databases not yet open in memory. Root-builder `AddGraphEngine` captures a deferred
engine factory without Hosting dependencies. Engine packages ship in the App.Database framework;
Graph.Client ships separately as a NuGet-only package, with all solution, CI and release-inventory
entries. Model security policies and replication are outside the engine. The graph server uses the shared authenticator rather than adding
graph-specific authentication contracts, and the shared principals and role check: a caller's role
comes from the principals that the database stores, and every request needs the owner's
role ([Principals and roles](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-and-roles)).
No reflection or runtime code generation is used.

### Storage operations (#1243, #1254, #1226)

**A failed fsync takes the database offline (#1243).** When a durable flush of the
database's journal or data file fails, the storage goes offline (`Database.Storage`
DESIGN.md, "A failed durable flush takes the storage offline") and nothing more is written to
the file set, closing included — PostgreSQL's `PANIC` on a failed WAL fsync (`issue_xlog_fsync`,
`src/backend/access/transam/xlog.c:9877-9937`; the commit critical section in
`RecordTransactionCommit`, `src/backend/access/transam/xact.c:1470-1583`; and `data_sync_retry`
off, `src/backend/storage/file/fd.c:3966-3987`), scoped to the database. The statement whose
commit flush failed gets `DatabaseTransactionCommitUnconfirmedException`, its message leading with
`CG06012` (owner decision 24). Every later operation —
a new session, a GQL statement, a typed `GraphDatabase` call, BEGIN, and the COMMIT or ROLLBACK
of a transaction open at the failure — is refused with `DatabaseOfflineException`, code
`CG06012`, carrying the storage's `StorageOfflineException`; the offline check runs before the
generic storage translation for these calls. `GraphDatabaseServer`
answers a statement on an existing session, and a handshake for the database, with
`Unavailable` and the coded message. The workers skip the database; closing its sessions and
transactions writes nothing. A statement whose storage bracket wrote a commit record before its flush
failed is reported as unconfirmed (`StorageOfflineException.CommitRecordWritten`).
The engine stays `Running`; `GraphDatabaseEngine.OfflineDatabases` names the database, and
`Database.Hosting` reports the application unhealthy while it is listed.
`GraphDatabaseEngine.OpenDatabaseAsync(name)` disposes the offline
instance without writing and reopens the file set, whose recovery keeps the unconfirmed commit if
its record's bytes reached the media and aborts every transaction that was open.
`GraphStorageOperationsTests` covers it in process and over the wire, with a fault-injecting
strategy over durable in-memory handles, reopening with and without the unconfirmed record's
bytes.

**Buffer pool and checkpoint options (#1254).** `GraphDatabaseEngineOptions` (and
`GraphDatabaseEngineBuilder`) carry `BufferPoolCapacity` (32 MiB; whole 8 KiB pages, at least
1 MiB), `CheckpointJournalSize` (256 MiB; zero for time only; not negative) and
`CheckpointInterval` (5 minutes, was 30 seconds), all validated by `Create`. The checkpoint worker
checkpoints a database when its journal reaches the size (its storage wakes the worker at once)
or when the interval passed and its journal received records, looking at most once a second
otherwise, through the transaction coordinator's apply gate so a sustained load cannot keep it
out. The worker never waits for the gate: a statement that holds it runs the checkpoint as it
ends (`TransactionCoordinator.TryCheckpoint`), so a long statement in one database cannot stop
the other databases' checkpoints. An open database costs up to about 33 MiB of pool memory once
it touched that many pages; an in-memory one also holds its data and its journal (up to the
checkpoint size, briefly twice that while the buffer doubles past it, released by the
checkpoint). The reasoning is in `Database.Storage` DESIGN.md ("Capacity", "Checkpoint
triggers").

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
second (`Database.Transactions` DESIGN.md). A retry that fails makes the engine report
`Faulted`; the first pass with no failure and no undo still deferred clears it. A full pass that
fails keeps the database's failure until a later full pass completes: the retries between full
passes do not redo its work (owner decision 42 review; Sql DESIGN.md, "Deferred undo is retried
on its own backoff"). That later full pass is the database's own retry, a `FailureBackoff` after
the failure, not the next `MaintenanceInterval` (owner decision 46), so a full pass that keeps
failing gives up at about 101 s, like the other workers.

## Composite values and wire framing (#1146)

Graph.Protocol owns the public GraphValueCodec, consumed by the server and Graph.Client.
The engine links its stateless GraphValueEncoding helper and supplies an internal struct with
static abstract message getters, so successful measurement and writes perform no resource
lookups. Only throw paths read the engine's resources under the culture active at failure;
no message strings are cached or public interfaces added. Composites are transient query values, and stored properties and index keys stay scalar-only.

Each Execute/ExecutePaths parameter is one GraphValueCodec component.
ResultHeader's column type keeps its DatabaseType identity in bits 0–6; bit 7 marks a column
that may contain composites. An unmarked column remains one self-delimiting DatabaseValueCodec
component, with no extra bytes even on the wire. A marked column starts with tag 0
and one scalar tuple component, or tag 1 and a little-endian i32 byte length followed by one
GraphValueCodec component. Unsigned and Decimal scalars use the latter form to preserve their
CLR types and Decimal bits, including scale. Their header markers are learned from materialized
rows before ResultHeader; earlier rows are revalidated if a marker changes their framing.
The underlying query metadata remains DatabaseType.Null.

A value is checked where it is made. Parameter capture checks depth, total value count and encoded
bytes during planning (CG03003). Storage checks properties on write. Evaluation checks literals,
constructed lists and maps, slices, comprehensions, function calls and string operations inside
the statement transaction (CG02013). Reading a binding, property, member or subscript and choosing
a value with CASE, COALESCE or NULLIF pass the checked value on. A repeated path can bind a group
list directly. A list with 65,536 elements already exceeds the limit because its root counts too.
COLLECT_LIST counts the root as it accumulates elements.

A node, relationship or path inside a list or map is tag 10, 11 or 12; see
[Graph.Protocol](../../Assimalign.Cohesion.Database.Graph.Protocol/docs/DESIGN.md#nodes-relationships-and-paths-in-results).
It is one value at every check. Only a row that goes over the wire measures its labels, type and
properties. An in-process result holds a reference to the entity and has no such bound, so a list
that is above 16 MiB only through the content of its entities is refused over the wire (CG02013) and
returned in process.

Header sizes are checked before writer locking and row sizes during materialization before commit.
Wire encoding cannot be the first place a size limit refuses a write. The authenticated session
stays usable. Untagged scalar results have no encoding preflight pass, per-row stream or per-value
writer. One reusable tuple writer allocates only the outgoing row array. Composite results reuse
one stream and binary writer across rows and the same tuple scratch writer across scalar components.

Component tags: 0 = scalar (i32 byte length, then exactly one DatabaseValueCodec component),
1 = list (i32 item count, then recursive components), 2 = map (i32 entry count, then each
i32 UTF-8 key byte length, key bytes, recursive value). Tags 3/4/5/6 preserve Byte/UInt16/
UInt32/UInt64 in 1/2/4/8 little-endian bytes because the scalar component codec has no unsigned
tags. Tag 7 preserves Decimal as the four little-endian Int32 values from decimal.GetBits,
validating reserved flag bits and scale 0–28 before constructing it. The representation
preserves scale for parameters, nested values and scalar result columns. All counts/lengths are little-endian signed nonnegative Int32. Maps require unique
ordinal keys and strict UTF-8. Lists decode to object?[]; maps to read-only ordinal dictionaries.
Scalar component runtime types are preserved, including Decimal and finite floating elements.

One component permits depth 64 (root depth zero), 65536 total values including root, and
16777216 encoded bytes. A row fits the same frame byte limit. The decoder checks depth,
aggregate counts, remaining minimum bytes and lengths before allocating a container/string.
Malformed scalar/composite payloads, an entity in a request parameter, duplicate keys, invalid
UTF-8, unknown tags, trailing bytes or exceeded bounds are ProtocolViolation, for request parameters
and result rows alike. Encoding is explicit/static and uses no reflection, JSON serializer or
runtime code generation.

List comprehensions and slices (#1736, GQ-C1) use immutable public Values AST leaves and lexical
iterator frames over the enclosing binding. Sources evaluate once; nested frames shadow without
mutating outer rows. Shape callbacks resolve each iterator against its source element at every
container depth, so entity groups/path lists and their properties pass Execute through slices,
WITH/NEXT and nested projections.
Property positions admit indexed scalar comprehensions in MATCH, INSERT, SET and MERGE,
including both MERGE action branches and per-row UNWIND evaluation. The parser rejects completed
list/map constructors, comprehensions and unindexed slices with CK00001. Dynamic invalid property
results retain CG03003 for ordinary writes and CG03004 for MERGE equalities.
Grouping and deferred pattern-property checks respect lexical names. EXPLAIN validates the same
scopes without evaluating bodies. Known non-Boolean filters fail planning with CG02013 even
for empty/NULL sources; unknown types retain runtime checks. Aggregates are permitted in sources,
but not iterator bodies.

Comprehension iteration and slice copying consume the existing work budget; temporary source
ownership, output buffers and retained nested projections share the statement memory ledger.
Output capacity is reserved before allocation, and all grants unwind on value errors, budget
refusal or cancellation. No query without these expressions acquires an iterator frame or
additional shape callback closure. Comprehension/slice child enumeration uses separate iterators
so ordinary expression walks retain their original iterator size. The Release dispatch measurements preserve baseline allocation
costs; result checks and both wire transports cover scalar admission and pre-write entity refusal.
Slice admission follows Neo4j semantic analysis: both omitted bounds use CG00012; known
non-integer bounds use CG02014 during planning. Dynamic numeric bounds follow its runtime
conversion: truncate toward zero, require Int32 range, then normalize
negative offsets and clamp. NULL sources/bounds yield NULL and filters retain only TRUE.
See the language design's [semantics and local reference citations](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#list-comprehensions-and-slices-1736-gq-c1).
List comprehensions preserve disk, protocol and public interface boundaries.

Reduce and ALL/ANY/NONE/SINGLE (#1736, GQ-C2) reuse these lexical frames, with a second
accumulator frame for reduce. Sources evaluate once; a non-NULL reduce source evaluates the
seed once and folds in order. Predicates implement the reference three-valued truth table and
stop only on a decisive value. Known source/test kinds, all names and body aggregate placement
validate before execution, including EXPLAIN. Source and current accumulator ownership stay
live across nested evaluation; replacement retains its next value before releasing the previous
one, and every visited element consumes shared work. Cancellation and failures unwind both.

Reduction shape analysis computes a conservative finite closure of seed and body at demanded
container depths, allowing accumulator type changes while preserving scalar group projections
and the existing entity wire gate. Depths beyond the existing shape horizon remain unknown;
positive proofs are withheld. Grouped-expression reuse and ORDER BY aliases honor both lexical
declarations. Separate child iterators and reduce-only shape callbacks preserve ordinary-query
allocation paths. Release measurements retain baseline allocations and result validation.
See [binding semantics and Neo4j citations](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#reduce-and-list-predicates-1736-gq-c2).

Expression semantics and reference-engine evidence are in
[Graph.Language DESIGN](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#conditional-expressions-and-composite-values-1146).
No new plan record is needed: expressions stay in GraphProjectionPlan and EXPLAIN renders
their syntax; the existing closed projection gate propagates entity-valued result branches.

## Graph wire family

### Bounded path delivery (#1539)

The server uses the protocol's bounded writer for path results: at most 64 KiB or 32 frames
per batch, a cooperative 10 ms latency boundary between already-materialized paths, and an
explicit flush at completion, diagnostics and errors. A larger frame is sent alone under
the existing 16 MiB per-frame limit; results have no aggregate wire cap. Every write awaits
transport backpressure. Path encoding measures first, rents caller-owned storage, writes
directly from spans and returns cleared storage only after the writer has copied or sent it.
This keeps a temporary encoding buffer plus the batch copy, including for large paths that fit
the batch; a reserve API was deferred to keep the framing boundary model-neutral and avoid
another public seam. Paths larger than the batch use one standalone transport write.
Only the session pump uses the writer; teardown joins the pump before returning its buffers.
The terminal error output-completion and drain deadline contract remains unchanged.
Latency and completion flushes share the transport boundary: disposed flushes close the
session once and never become an engine CG09019 response or a second transport write.

GraphDatabaseEventSource adds Verbose event 15, PathPhaseCompleted, under Sessions, with
sessionId, phase (Execute, Encode or Send) and durationMilliseconds. Exact cumulative counters
path-execute-calls, path-encode-calls, path-send-calls and the corresponding *-milliseconds
attribute work independently of listeners. Execute includes parse/planning/materialization;
encode counts each attempted path; send counts each attempted Path handoff, including
backpressure and latency flush waits. Diagnostics and PathsComplete do not increment path
send counts or timings. Failure and cancellation still close the attempted phase. A failed
transport write faults the batched writer, so even a best-effort soft-stop terminal notice
cannot append to an uncertain stream; the session closes. Canceling only the final Ready
flush after a successful write preserves the terminal Unavailable notice (#1087).
Shared protocol transport-write-calls and transport-flush-calls expose batching at the
Stream boundary; for DuplexPipeStream their sum counts implicit plus explicit flush requests.
GraphClient's decode counters complete the per-phase view. No durability setting or Path
payload changed; the local allocation proxy is the 20-path TCP test in Graph.Client.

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

`GraphProtocol.Family` fixes the graph vocabulary for an accepted connection. Shared
`ProtocolChannel` handles framing and validates every type against the bound family; Graph owns
all request/result payloads. The endpoint selects Graph before startup. No model discriminator is
added to startup, and a connection or client pool cannot change families. Other endpoints may use
the same model-scoped bytes for other meanings. Shared codes are 1–4 and 10–14.

The endpoint uses protocol 4.0. Startup and handshake Ready each carry a mandatory
counted capability list. The agreed list is empty. An incompatible
version receives UnsupportedVersion before authentication. The wire envelope is unsigned 32-bit big-endian payload
length, one type byte, then the payload. The length excludes the five-byte header and cannot exceed
16,777,216. Integers below are big-endian. A string is a nonnegative signed `int32` UTF-8 byte length
followed by those bytes. There is no padding.

| Byte | Direction | Payload |
| --- | --- | --- |
| 64 (`Execute`) | Client → server | GQL string; `int32` parameter count; repeated parameter-name string, `int32` encoded-value byte length, value bytes |
| 65 (`ResultHeader`) | Server → client | `int32` column count; repeated column-name string and one type byte: DatabaseType in bits 0–6, composite-column flag in bit 7 |
| 66 (`ResultRow`) | Server → client | One value per column: unmarked scalar tuple component; marked tag 0 plus scalar, or tag 1 plus little-endian Int32 length and GraphValueCodec component |
| 67 (`ResultComplete`) | Server → client | `int64` affected count; -1 for read-only statements, mutation count for writes, including writes returning rows |
| 68 (`ExecutePaths`) | Client → server | The same GQL/parameter payload as byte 64, requesting path-shaped results |
| 69 (`Path`) | Server → client | Ordered node and relationship sequences in the format below |
| 70 (`PathsComplete`) | Server → client | Exactly eight bytes: nonnegative `int64` count of Path frames in this exchange |

GraphValueCodec frames each parameter. It uses tags 8 and 9 for vectors and points.
Marked result columns wrap these components with row tag 1. The payloads match path tags 15
and 16 below. Unmarked scalar result columns use DatabaseValueCodec. The precise scalar tags,
numeric transforms and variable-length escaping are specified in
[the unchanged SQL scalar wire encoding](../../Assimalign.Cohesion.Database.Sql/docs/WIRE-PROTOCOL.md).
The catalog response is Header, zero or more Row frames, Complete; command responses may have only
Complete. A shared Error ends the current exchange without Complete. Existing SHOW statements and
their ordered column contracts above remain supported by `GraphDatabaseServer`. Its channel is
bound to `GraphProtocol.Family` once, before the handshake. Path messages transport the engine's
real `GraphPathsQueryResult`, without changing the existing payload definitions. A path response
contains zero or more Path frames and one PathsComplete; a shared Error terminates either exchange
without a completion frame. Statement errors leave the server session ready. When present, Diagnostics precedes Error, ResultComplete or PathsComplete. Ready follows each statement response. Graph.Client retains scalar warnings on GraphResultSet and path completion warnings on GraphPathResult.Diagnostics after EOF. Malformed or out-of-order frames are protocol violations. Server/client acceptance tests use the
production `GraphDatabaseServer` and `Graph.Client` over `Connections.InMemory`.

### Path payload

A Path payload consists of the following fields, with no trailing bytes:

1. `int32 nodeCount`, followed by `nodeCount` node records in traversal order.
2. `int32 relationshipCount`, followed by `relationshipCount` relationship records in traversal order.

The other family layouts remain prose-only. `Execute` (64) and `ExecutePaths` (68) share one
payload: bytes 0–3 hold the signed 32-bit big-endian statement length `S`, the statement starts at
byte 4, and bytes `4 + S`–`7 + S` hold the signed 32-bit big-endian parameter count. Each parameter
then starts at some byte `Q` with a signed 32-bit big-endian name length `N` at `Q`, `N` name bytes
at `Q + 4`, a signed 32-bit big-endian encoded-value length `V` at `Q + 4 + N`, and `V` value
bytes at `Q + 8 + N`: one GraphValueCodec component. Pattern property maps remain scalar-only.
`ResultHeader` (65) starts with its signed 32-bit big-endian column count at
bytes 0–3; each repeated column has the same four-byte name length and name bytes followed by one
type byte: DatabaseType in bits 0–6, composite-column flag in bit 7.
`ResultRow` (66) contains one value per header column from byte 0 through the payload end.
Unmarked columns retain self-delimiting scalar tuple bytes. A marked column starts with tag 0
plus one scalar tuple component, or tag 1 plus a little-endian i32 length and GraphValueCodec bytes.
Negative/truncated lengths and trailing row bytes are ProtocolViolation. Lists materialize as
object?[] and maps as read-only IReadOnlyDictionary<string, object?>. Values permit depth 64,
65,536 values and 16 MiB; rows fit 16 MiB too. The `ResultComplete` (67) encoder emits one signed 64-bit big-endian affected count at
bytes 0–7. `PathsComplete` (70) is
exactly a nonnegative signed 64-bit big-endian path count at bytes 0–7 with no trailing bytes.

A valid Path always contains a first node, so its payload has an exact 16-byte fixed prefix. At
payload-local bytes 0–3 (bits 0–31) is the positive signed 32-bit node count in big-endian order;
bytes 4–11 (bits 32–95) are the first node's nonzero unsigned 64-bit identity in big-endian order;
and bytes 12–15 (bits 96–127) are that node's nonnegative signed 32-bit label count in big-endian
order. Its length-prefixed labels and property map follow, then any remaining node records, the
relationship count, and the repeated relationship records described below. The packet view below
shows this exact fixed Path prefix; all variable and repeated tails remain in prose.

```mermaid
packet-beta
0-31: "Node count (positive i32, big-endian)"
32-95: "First node ID (nonzero u64, big-endian)"
96-127: "First node label count (nonnegative i32, big-endian)"
```

A node record contains `uint64 id`, `int32 labelCount`, that many label strings, then a property map.
A relationship record contains `uint64 id`, `uint64 fromNodeId`, `uint64 toNodeId`, relationship-type
string, then a property map. Identities are nonzero, database-local unsigned integers; their entire
64-bit range is preserved. Counts are nonnegative and bounded by the remaining payload before
allocation. Each path contains at least one node and exactly one fewer relationships than nodes.
Relationship `i` connects node `i` and node `i+1`; either direction is permitted. From/To always
retain the graph's stored edge direction, including during reverse traversal. A one-node path has
zero relationships; repeated nodes, cycles and self-loops remain representable.

A property map is `int32 propertyCount` followed by property-name string and tagged value for each
property. Names are ordinal and unique within the map; map entry order is not significant. Graph's
scalar tags preserve the existing engine's numeric runtime types, including unsigned types absent
from the shared catalog tuple codec. Their precise payloads are:

| Tag | Value | Bytes after tag |
| --- | --- | --- |
| 0 | null | None |
| 1 | false | None |
| 2 | true | None |
| 3 | string | Length-prefixed UTF-8 string |
| 4 | byte | One unsigned byte |
| 5 | sbyte | One two's-complement byte |
| 6 | Int16 | Two-byte two's-complement integer |
| 7 | UInt16 | Two-byte unsigned integer |
| 8 | Int32 | Four-byte two's-complement integer |
| 9 | UInt32 | Four-byte unsigned integer |
| 10 | Int64 | Eight-byte two's-complement integer |
| 11 | UInt64 | Eight-byte unsigned integer |
| 12 | Single | Four-byte IEEE-754 binary32 bit pattern |
| 13 | Double | Eight-byte IEEE-754 binary64 bit pattern |
| 14 | Decimal | Four 32-bit words: low, middle, high 96-bit unsigned coefficient limbs, then flags |
| 15 | Vector | Little-endian Int32 length and a shared vector component of 9–64,005 bytes |
| 16 | Point | Little-endian Int32 SRID, dimension byte, then two or three little-endian Float64 coordinates |

For Decimal, flags bit 31 is the sign, bits 16–23 hold the scale 0–28, and all other bits must be
zero. Its value is `(-1)^sign × coefficient / 10^scale`. Each word is big-endian; limb order is low,
middle, high. Single and Double must be finite. Unknown tags, duplicate property names, malformed
lengths/counts, zero IDs, disconnected relationships and extra path bytes are protocol violations.
Node labels and relationship types remain model strings; no fake table schema is introduced.

After Ready, the path client sends ExecutePaths and consumes zero or more Path messages followed
by one PathsComplete, or a shared Error with no completion. Requests are serialized. The completion
count must match received paths; zero matches requires count zero. Each path fits one frame.
The client enumerates independently owned decoded paths through a bounded channel driven by
`DatabaseProtocolExchange<bool>`, keeping the shared connection lease until enumeration completes or is
disposed. Consuming PathsComplete or a terminal statement Error before any Path permits reuse;
an Error after path output discards the connection. Cancellation or
early disposal before terminal consumption leaves the exchange incomplete and discards the
connection. Engine materialization is bounded by the existing traversal limits; the client does
not promise unbounded graph traversal. Codecs perform static, explicit encoding and decoding with
no reflection or runtime serializer metadata.

The sequence shows the graph-owned path exchange within the shared connection lifecycle:

```mermaid
sequenceDiagram
    participant Client as Graph consumer
    participant Session as Graph path endpoint
    participant Engine as Graph engine
    Client->>Session: Startup / authentication
    Session-->>Client: Ready
    Client->>Session: ExecutePaths (GQL, scalar parameters)
    Session->>Engine: Execute graph query
    loop Each matched path
        Engine-->>Session: Ordered nodes and relationships
        Session-->>Client: Path (identities, labels, properties, directions)
    end
    Session-->>Client: PathsComplete (path count)
    Client->>Session: Terminate
```


## Engine composition

`AddGraphEngine(name, configure)` reserves the engine name on the application builder.
The configuration callback receives a `GraphDatabaseEngineBuilder` when the application
builds. Standalone programs obtain the same builder from `GraphDatabaseEngine.CreateBuilder`.

- `Options` holds engine settings. Build checks a copy and parses all named scripts before creating anything.
- `AddDatabase(name, configure)` reserves a database name before calling the optional
  configuration callback. The call refuses invalid names and duplicates ignoring case.
  The callback's `GraphDatabaseBuilder` takes the principals, the scripts and the provisioning mode.
  A callback failure releases that declaration. The engine refuses to drop declared databases.
- `AddServer(Action<GraphDatabaseServerOptions>)` creates a `GraphDatabaseServer` over the
  engine from options the callback configures, and disposes the listener the options carry when
  the server cannot be created. The server keeps its own copy of the options, as the engine does.
- `Build()` bridges `BuildAsync(CancellationToken)` on the thread pool; the token is observed
  before the engine is created and before each declared database. Factories and declarations
  reject mutation after the first build attempt.

`AddWorker` and `AddServer` take factories typed over the engine
(`Func<GraphDatabaseEngine, DatabaseEngineWorker>`,
`Func<GraphDatabaseEngine, DatabaseServer>`) whose engine argument exists before
the factory runs, so a model-specific factory needs no cast. A factory runs when
its product is attached, so it sees the products attached before it; every worker
is attached before any server. The engine schedules custom workers through the
root `DatabaseEngineWorker` base, and refuses a worker whose name another worker
of the engine has. The engine owns successful factory products and cleans them up
on subsequent construction failure. Nested servers must front that exact engine.
The application snapshots each engine's Servers for start/stop; disposing the
engine disposes its servers and custom workers.

`GraphDatabaseEngine.Create(name, options)` remains the standalone entry point; it keeps a copy of
its options, and every option refusal names the engine and the option
(`Graph engine '{name}': CheckpointJournalSize must not be negative.`).
Application factory registrations are application-owned; instance registrations
remain caller-owned, including their nested components. All four named database
operations take `DatabaseName`. Empty and default names are rejected.

### Provisioning declared databases

The options phase parses every named script of every database. One name identifies
one GQL statement. Transaction control and savepoints are refused (CG03018).
After attaching workers and stopped servers, the build opens each database in order.
Apply creates a missing database and can restart an unfinished creation. Verify
requires an existing database. For missing or unfinished databases it recommends Apply.
For other files preventing open, it passes on the remedy from the open refusal.

The catalog identifies a script by its ordinal, case-sensitive name within the database.
It stores the SHA-256 of the statement's UTF-8 text. CR LF and lone CR become LF
before hashing because a C# raw string uses its source file's line endings.
Spaces and comments count. Before any callback or statement for a database, the
build checks every registered name against its record. Different text fails the
build (CG03019). Removing a registration leaves its record in place.

After that check and before the first script, Apply stores the declared
[principals](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-stored-in-a-database).
A build that refuses a script's changed text therefore changes no principal. When a script
fails later, the new principals stay. Verify stores nothing. It refuses, by name, a declared
principal that is not stored exactly as it is declared (CG03017).

Named scripts and callbacks run in registration order. A recorded script is skipped.
A pending one runs even on an empty graph. Verify refuses it by name (CG03017).
The statement takes the writer lock even if it only reads. Immediately before
autocommit, the engine writes its record in the statement's transaction. One
statement needs only one commit. Recovery keeps the effects and record together
or rolls both back. A failed script can be corrected under the same name.

A callback receives a fresh ordinary session and the build token. It sees earlier
commits and its session closes on return. The build copies and checks its whole
list before running any entry. Each entry commits independently. Verify refuses
a nonempty list with its length and the start of its first statement.
[Graph.Schema.Migrations](../../Assimalign.Cohesion.Database.Graph.Schema.Migrations/docs/DESIGN.md)
uses this callback to compare a C# declaration with the live graph at each start.
The [schema builder](../../Assimalign.Cohesion.Database.Graph.Schema/docs/DESIGN.md)
checks property types and named indexes at registration. For a nonempty schema
it emits one graph type addition followed by the index commands. The comparison
uses the declared index names and canonical GQL to decide which owned indexes
to keep. Renaming one produces a drop and a create.

| Session | May change owned objects | New owner | Owner of a changed node or edge type | ALTER takes over unchanged ad hoc elements | Work limit |
| --- | --- | --- | --- | --- | --- |
| Ordinary | No | Ad hoc | Ad hoc only | No | Yes |
| Named script | Yes | Ad hoc | Keeps its owner | No | No |
| Callback's statements | Yes | Schema | Schema | Yes | No |

Only the build chooses either privileged session. No request or wire option selects one.
Their work counters check the remaining range before adding to a signed 64-bit count.
The statement memory budget still applies. For a large repair that exceeds the default
256 MiB (CG05020), raise `Options.QueryMemoryBudget` for that start. The runner drains
and disposes result sets. It rolls back and refuses a callback statement that leaves
a transaction open.

A failed build disposes the engine. Earlier commits stand. A later build asks the
callbacks again. Callback exceptions, cancellation, offline and unconfirmed commit
failures propagate directly. Other statement failures retain the diagnostics and cause.
The message names engine, database and script or one-based statement position.
The position counts executed named scripts and callback statements together.
A quotation stops at 200 UTF-16 code units and keeps surrogate pairs intact.

### Storage strategy

The internal
`GraphStorageStrategy` provides create/open/drop, existence and discovery using
the existing `GraphStorage` product. It overrides RootPath without allocating
default files; returned storage is engine-owned and the strategy itself is
borrowed. Durability is supplied explicitly, and opening must defer
checkpointing until engine recovery. Default file/memory selection remains
unchanged. Since phase 4 of the concrete-types plan the strategy is
`internal abstract` (D9): no shipped code implemented the former public
`IGraphStorageStrategy`, so the options and builder property are internal and
only this assembly's test doubles (fault-injecting and recording) supply one.

`GraphDatabaseEngine.CreateBuilder(name)` exposes the model builder for the
concrete hosting builder's `AddEngine(name, build => ...)` overload. The consumer
assigns resolved configuration/service values, registers nested server/worker
factories, and returns `Build()`; the model package still never sees DI. The
builder implements no root interface: no Hosting code consumed
`IDatabaseEngineBuilder`.

## Concrete types (concrete-types plan, phase 4, #1260)

The engine, database, session and transaction are sealed leaves of the root bases.
The `Open` factories construct the sealed `GraphCatalog` and `GraphStore`.

| Type | Base | Was |
|---|---|---|
| `GraphDatabaseEngine` | `DatabaseEngine` | a sealed `IDatabaseEngine` |
| `GraphDatabase` | `DatabaseInstance` | `IGraphDatabase` and the internal `GraphDatabaseInstance` |
| `GraphDatabaseSession` | `DatabaseLanguageSession<GraphRequest>` | an internal `IDatabaseSession` |
| `GraphDatabaseTransaction` | `DatabaseTransaction` | an internal `IDatabaseTransaction` |
| `GraphDatabaseServer` | `DatabaseServer` | a sealed `IDatabaseServer` |
| `GraphDatabaseServerSession` (internal) | `DatabaseServerSession` | an internal `IDatabaseServerSession` |
| `GraphDatabaseEngineBuilder` | none | `IGraphDatabaseEngineBuilder` and its internal implementation |
| `GraphStorageStrategy` (internal abstract) | none | `IGraphStorageStrategy` |

- **Typed surface without casts.** The engine re-exposes `CreateDatabaseAsync`,
  `OpenDatabaseAsync` and `GetDatabasesAsync` typed (`GraphDatabase`) with `new` members over
  the base's public members; a database re-exposes its `Engine` and `CreateSessionAsync`
  (`GraphDatabaseSession`); a session its `Database`, `CurrentTransaction` and both
  `BeginTransactionAsync` overloads (`GraphDatabaseTransaction`); the server its `Engine`. Each
  `new` member awaits or reads the base's public member and casts once, so the base's checks
  always run. `TryGetDatabase(DatabaseName, out GraphDatabase)` is a typed overload of the base's
  lookup, not a `new` member: an `out var` call binds it, and an explicitly typed
  `out DatabaseInstance` binds the base's. The typed operations (`CreateNodeAsync` and its
  siblings) take a `GraphDatabaseSession` belonging to that database.
- **What the bases own now.** The engine base owns the name, the model, the workers' pumps (the
  model no longer compiles `shared/DatabaseEngineWorkerPump.cs`), the state fold, composition and
  the disposal order; the database base owns the disposed flag; the session base owns the session
  state, the session's transaction, the "already active" check and the statement hold (the model's
  former reservation flag and operation set, at most one statement at a time); the transaction base
  owns the whole end state machine, the admission of statements (the model's former operation
  counter) and the abort; the server base owns the lifecycle. The model supplies its vocabulary:
  `CG04007`, `CG06012`, the kernel calls and the translation of the kernel's exceptions. It
  keeps its per-statement rule (#1188) except for undo limit refusals. Other failures abort through
  the base's `AbortAsync`, and a statement holds the session from its start to its end.
- **What changed for a caller** (plan `6.4): a closed session fails every operation with "The
  session is closed." (was "The graph session is closed."); BEGIN refuses a closed session, then
  an active transaction or operation, then a canceled token, before the isolation-level and offline
  refusals, which came first; on an offline database BEGIN from the session that holds an open
  transaction fails "already active" (was `CG06012`), and a canceled token is refused by
  `CreateSessionAsync`, both execute seams and BEGIN before `CG06012`, and so are the seams'
  argument errors, a null request and a blank statement (the typed operations keep their order);
  BEGIN refuses a transaction the kernel ended under its caller with `CG04007`, where it
  reported the disposed database; BEGIN and both execute seams refuse a closed session as closed
  before they check its database, so a closed session of a dropped or closed database reports "The
  session is closed." where it reported `ObjectDisposedException` (the typed operations and the
  schema surface check the database first and still report it); every commit of an aborted transaction reports
  `CG04007` with the cause, a second commit and a commit after the session's teardown included
  (both reported "The transaction is RolledBack."), and a commit after the session closed an
  active transaction names "The session closed before the transaction ended."; a commit while a
  statement of the transaction runs fails with "An operation of the transaction is still running;
  commit after it completes." (was "Dispose every graph operation before committing its
  transaction."); a statement refused while the caller's commit or rollback runs says
  "operation" where it said "statement", and one refused after the caller's own end says the
  transaction "ended before the operation started" where it reported `CG04007` without a
  cause; a transaction whose session closed while its database was offline reports `Faulted`
  (was `Active`); a session that fails to close reports "The session failed to close." (was "One
  or more graph operations failed to close."); and the engine's disposal aggregate is "One or
  more components of engine '{name}' failed to close." (was "One or more graph engine components
  failed to close."), with the databases that fail to close as one component, nested in "One or
  more graph databases failed to close." when there are several. The engine's guards check an
  empty name, then disposal, then the token, and the model's single-file-name-component rule after
  them (it checked the whole name, then the token, then disposal); `GetDatabasesAsync` checks
  disposal when it is called; a blank engine name is refused by `Create` and
  `CreateBuilder` (`ArgumentException`, parameter `name`; it was the options' `EngineName` until B3); a worker whose name another worker of the engine
  has is refused (the model never checked names); each worker's pump thread is named for the
  worker. A null session given to a typed data operation raises `ArgumentNullException`.

## Diagnostics

The create core accepts the root's explicit `object? creationState` parameter (#1349 review).
This model's public create uses null/defaults; the root continues to own validation and
create telemetry, with no per-call options allocation or additional model event.

The model raises its own events through one internal event source, named for the assembly:
`Assimalign.Cohesion.Database.Graph` (`src/Internal/EventSource/GraphDatabaseEventSource.cs`). It reports the wire server and its sessions, the index
recovery of a reopened database, and the wire statement that fails to parse. A statement's
outcome, the engine, its databases and its workers are the root source's
(`Assimalign.Cohesion.Database`); kernel transactions, locks and storage are the Transactions and
Storage sources'. The SQL, Key-value and Blob servers write events 1-9 with the same ids, names
and payloads from their own sources (plan, D2), so one provider list and one log query cover the
four servers.

| Id | Event | Level | Keyword | Payload |
| --- | --- | --- | --- | --- |
| 14 | TerminalDrainTimedOut | Warning | — | sessionId, drainTimeoutMilliseconds, suppressedCount |
| 1 | `SessionAccepted` | Verbose | `Sessions` | `engineName`, `sessionId`, `activeSessions` (this one included, as the accept loop counted them) |
| 2 | `SessionRejected` | Warning | — | `engineName`, `reason` (`SessionLimit`), `activeSessions`, `maxSessions`, `suppressedCount` (int) |
| 3 | `HandshakeRefused` | Warning | — | `sessionId`, `database` and `principal` (as the startup named them, cut to 256 characters; empty before it was read), `code` (the `ProtocolErrorCode` name), `detail` (the server's reason with what the error frame leaves out, which is file details, what was wrong with a password, or the issuer, the subject and the number of groups of a caller without a principal; cut to 1024 characters), `suppressedCount` (int) |
| 4 | `HandshakeTimedOut` | Warning | — | `sessionId`, `timeoutMilliseconds` (the timeout lapsed anywhere in the handshake: at a read, or while a frame was written, the authenticator ran or the session was created), `suppressedCount` (int) |
| 5 | `SessionClosed` | Verbose | `Sessions` | `sessionId`, `reason`, `durationMilliseconds` (zero for a session accepted while the event was off) |
| 6 | `SessionProtocolViolation` | Warning | — | `sessionId`, `exceptionMessage` (cut to 1024 characters), `suppressedCount` (int) |
| 7 | `SessionFaulted` | Error | — | `sessionId`, `exceptionType` (full name), `exceptionMessage` |
| 8 | `SessionCleanupFailed` | Warning | — | `sessionId`, `exceptionType`, `exceptionMessage` |
| 9 | `SessionsAborted` | Warning | — | `engineName`, `sessions`, `drainTimeoutMilliseconds` |
| 10 | `IndexRecoveryStart` | Informational | — | `database`, `abortedWriters` (the writers the journal's analysis found aborted) |
| 11 | `IndexRecoveryStop` | Informational | — | `database`, `status` (`Success`, or `Error` for a recovery that threw), `durationMilliseconds` (written when the recovery ends, whatever ended it) |
| 12 | `StatementParseFailed` | Error | — | `sessionId`, `database`, `code` (first Error diagnostic, otherwise the first diagnostic; empty when absent), `exceptionType`, `suppressedCount` (int) |
| 13 | `StatementCleanupFailed` | Warning | — | `database`, `exceptionType`; snapshot-pin cleanup failed after a successful autocommit |
| 15 | `PathPhaseCompleted` | Verbose | `Sessions` | `sessionId`, `phase`, `durationMilliseconds` |
| 16 | `IndexBuildBegan` | Informational | — | `database`, `objectId` |
| 17 | `IndexBuildEnded` | Informational | — | `database`, `objectId`, `succeeded` |
| 18 | `PagesReclaimed` | Informational | — | `database`, `objectId`, `pages` |
| 19 | `EngineRootPermissionsTightened` | Warning | — | `path`, `oldMode`, `newMode` |
| 20 | `DatabaseProvisioned` | Informational | — | `engine`, `database`, `statements`. Once per successful declaration with work. Counts executed named scripts and callback statements. |
| 21 | `ScriptApplied` | Informational | — | `engine`, `database`, `script`. Once per named script applied. No statement text or hash. |
| 22 | `IndexReclamationStarted` | Informational | — | `database`, `objectId` |
| 23 | `IndexReclamationCompleted` | Informational | — | `database`, `objectId`, `pages` |
| 24 | `IndexReclamationFailed` | Warning | — | `database`, `objectId`, `exceptionType`, `exceptionMessage` |

`IndexReclamationStarted` marks the first page batch for a tree in this process. A live or pinned
tree emits nothing. `PagesReclaimed` reports each nonempty committed batch. Once the registration is
gone, `IndexReclamationCompleted` reports the sum of those batches. The sum can be zero when
recovery leaves only a receipt. `IndexReclamationFailed` reports each failed attempt with the
exception type and message. Cancellation, shutdown, offline storage and memory exhaustion are
excluded. The worker retries a busy page and reports persistent contention separately.

The source reports `SessionRejected` (2), `HandshakeRefused` (3), `HandshakeTimedOut` (4),
`SessionProtocolViolation` (6) and `StatementParseFailed` (12)
at most once per second per event, with the suppressed count on the next report.
Each event has its own `DatabaseEventThrottle` across all sessions. The final
`suppressedCount` field saturates at `int.MaxValue`. The totals count every occurrence,
including suppressed reports and failures while nobody listens.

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
internal-error frame; the handshake timeout and the session-close failures were silent before.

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

Every open of an existing database writes `IndexRecoveryStart` and `IndexRecoveryStop` around
`GraphStore.RecoverIndexesAsync`, from the constructor that recovers it; a create writes neither.
The stop is written from a `finally`, so a recovery that throws still closes the activity its
start opened on the opening flow (event-source.md rule 8): without it, every later event on that
flow, the root's failed open among them, would be nested under a recovery that never ended. The
root's failed open reports the failure itself.

`StatementParseFailed` closes the gap the root's statement events leave on the wire path: the
server parses a statement inside the delegate it hands `ExecuteStatementAsync`, before the root
session sees a request, so a statement that fails to parse or validate there (a GQL syntax
error or an empty statement) counts here and propagates unchanged. The delegates catch
only `DatabaseException` and `DatabaseTypeException`,
the failures the session answers as statement failures; any other exception is an unexpected
fault, which the pump reports once, as `SessionFaulted`. The in-process text path parses inside
the root call, so the root's `StatementFailed` reports it and this event does not.

**Counters.** `current-server-sessions` rises on registration and falls on removal.
`total-server-sessions` counts accepted sessions. Events 2, 3, 4 and 6 increment
`total-rejected-sessions`, `total-refused-handshakes`, `total-handshake-timeouts` and
`total-protocol-violations`, respectively. The source also publishes
`total-statement-parse-failures` and `total-terminal-drain-timeouts`.

Path execute, encode and send counters and event 15 are documented under Bounded path delivery.

Every write sits behind `IsEnabled(level, keywords)`; a session reads its start timestamp only
while `SessionClosed` is on, and a recovery reads its own only while its start is written. No
payload carries statement text, parameter values or authentication evidence; principal names are
kept as identifiers. A parse failure is written by its code and type only, never its message (the
area's failure rule, `docs/resources/Database/DESIGN.md`, "Diagnostics"): the parser's diagnostic
quotes the token it stopped at. A string a peer sent can reach a payload before authentication,
and a frame may hold 16 MB, so the handshake's `database` and `principal` are cut to 256
characters and a `detail` or violation message to 1024,
marked with `...` (event-source.md rule 11). `GraphDatabaseEventSourceTests` checks the name,
the strict manifest, the gauge's return, the counters, that no write allocates while nobody
listens, events 1-7 and 9 once each with their payloads over real sessions on the in-memory
driver (every handshake refusal code, a timeout at a read and inside the authenticator, the
bound on an oversized startup), a reopen with an aborted writer (a `Success` stop), a GQL syntax
error over the wire (event 12 once, by code and type; the root's `StatementStart` and
`StatementFailed` not at all for that session) and in process (the root's `StatementFailed` once,
event 12 not at all), and a peer that resets its TCP connection while its session idles and while
the server writes (a transport reason, never `SessionFaulted`; the write case, reset once the
peer's unread pongs stop growing, accepts only `TransportFailed` or `ConnectionAborted`, so it
fails if the reset stops reaching a send). Not yet driven by a real
operation: `SessionCleanupFailed` (no test double makes the session's own close fail) and a
recovery that throws (no fault-injection seam reaches `RecoverIndexesAsync` inside the open), whose
`Error` stop is checked by a direct write.

## Connection contracts

The server accepts `IDuplexConnection` values through `IDuplexConnectionListener`:
framed database traffic requires the byte-pipe contract. The transport listener's live
`Connections` collection is observational; the server owns every connection it accepts,
performs its I/O, and drains, aborts or disposes it during shutdown. Disposing the listener
alone does not close accepted connections. `ConnectionClosed` signals local close, abort,
peer close and, at the latest, completion of connection disposal.

## Session execution (#1576, 2026-10-16)

`GraphDatabaseSession` derives from `DatabaseLanguageSession<GraphRequest>`. It offers typed
and text execution; a foreign-model request fails compilation. `GraphRequest` owns its typed
`Statement` and optional `Parameters` over the memberless `DatabaseRequest` root. Results
use the model-neutral `DatabaseResult` family. Lifecycle and explicit transactions remain
on `DatabaseSession`.

ProtocolPayload string decoding uses strict UTF-8. The shared startup/error reader refuses invalid
sequences with ProtocolException; the server reports fatal ProtocolViolation and closes the session.
Model statement, parameter-name and result-header strings use that same shared strict reader.

## Diagnostic completion (#1103 review)

Invalid catalog mutations carry CG00007 with the query location and an unprefixed message, and
the server sends the code in Diagnostics. Invalid GraphPaths projections and SHOW
compositions carry CG05001 with query.Location, including early executor rejections
before GraphPlanner runs.

### Wire request rejection carriers (second #1103 review)

Empty wire text retains ParseFailure and leaves an explicit transaction active. Its
DatabaseParseException carries CG00001 over the complete empty/whitespace text span. Entity or
path projections sent through Execute carry CG05001 on GraphPlanningException with the query
span. An unexpected ExecutePaths result uses the same invalid-request code and the current
exchange's complete text span, retained by the serial session pump because results have no AST.
Rejected scalar results preserve their complete diagnostic list on DatabaseException; the first
error supplies the unprefixed message. The server sends diagnostics before Error.

## Statement diagnostics

If a statement has warnings or errors, the server sends one bounded Diagnostics frame
immediately before Error, ResultComplete or PathsComplete. Error carries the protocol
category and plain detail. The client preserves codes, severity, messages and source
locations in the diagnostic collection. Ready carries the resulting transaction status.

Diagnostic overflow is preflighted before output and retains a source-order prefix plus
CK07001 with exact retained/omitted counts; the original Error category/message or
successful result is preserved and the session stays reusable. Both the 4,096-entry
and 1 MiB bounds include the notice. See [wire policy](../../Assimalign.Cohesion.Database.Sql/docs/WIRE-PROTOCOL.md#statement-diagnostics).


## Catalog component

### Catalog: Graph catalog design

#### Catalog: Intent and dependencies

The catalog gives each logical graph database a durable vocabulary. A label or relationship
type has a stable GUID identity and an ordinal, case-sensitive name. Property, index and named constraint
metadata references the stable identity, so dropping and recreating the same name does not
reuse old child metadata. Identities cannot be reused across definitions or renamed.
Label names and relationship-type names occupy separate namespaces.

The Graph engine depends on this catalog. The catalog depends on `GraphStorage`'s raw metadata
record operations and on the shared transaction kernel; it does not reference the engine.
`GraphStore` owns physical node-property B+Trees, while catalog index records supply names
and object discovery. The engine coordinates both through the same logical transaction.

Catalog and Storage live within `Database.Graph`; the diagram shows their internal
dependency direction and references to shared kernel packages.

```mermaid
flowchart LR
    Engine["Graph engine component"] --> Catalog["Graph Catalog component"]
    Catalog --> Store["Graph Storage component"]
    Catalog --> Tx["Database.Transactions"]
    Catalog --> Root["Database root ownership"]
    Store --> Kernel["Database.Storage"]
```

#### Catalog: Definition ownership

Every mutation takes the caller's `TransactionContext`, and none commits it. The caller
holds the database definition lock to serialize DDL and detect conflicting writes before
publication. Reads use the caller's snapshot.

After acquiring that lock, each catalog mutation compares the snapshot's physical metadata
reference with the latest committed reference. A changed definition, property, or index
raises a graph catalog write conflict; changing a child also checks its parent. Dropping a
definition compares its entire child set, preventing a stale snapshot from leaving newly
committed child metadata behind. The graph-type writer refreshes its read-committed snapshot
under the same lock. Its load supplies the latest records for the ownership check.

Node types, edge types, indexes and constraints have individual owners. Labels,
relationship types, property keys and the graph mode carry no owner. Ownership persists
when an engine opens the database without declaring it.

- A live session can create labels, relationship types and indexes, add elements and change
  mode. It cannot add a constraint on the identifying or implied label of an owned node
  type or on the relationship type of an owned edge type.
- A live session cannot alter or remove an owned element, or drop an owned index or
  constraint. A token named in the graph type is in use. Otherwise a cascading drop
  checks every affected index and constraint before retiring any physical tree.
- A named script can change any object. It creates ad hoc definitions. When SET or ALTER
  changes a node or edge type, its owner stays the same. Kind and name identify the
  element, so a node type and an edge type with the same name keep separate owners.
- A callback's statements can change any object. The declaration owns what they create
  or change. SET preserves
  the owners of unchanged elements. An explicit ALTER by the declaration also takes over
  unchanged elements listed in that ALTER without checking their data again. Taking over
  an index or constraint requires dropping it and creating it again.

The catalog refuses a change before writing. `DatabaseObjectLockedException` names the
protected object, the database and the GQL operation. A cascading drop names the blocking
index or constraint.

The executor checks stored entities against proposed constraints and graph-type declarations.
Indexes are nonunique. Exact and trigram indexes name one label and one property.
Full-text indexes name one or more labels or relationship types and one or more properties.
Vector indexes name one label or type and one property, with a fixed dimension and metric.
The physical tree identity and registration stay entirely in `GraphStorage`. A catalog
index save cannot silently retarget an existing name to another property or index kind.

#### Catalog: On-disk format

Catalog records occupy owner 0 pages in `GraphStorage`. Graph data, adjacency, and physical index
registrations occupy other owners. Each record begins with the shared 16-byte stamp prefix:
an unsigned 64-bit little-endian creator sequence at offset 0, and an unsigned 64-bit
little-endian deleter sequence at offset 8. Zero means no deleter. The shared record-space
adapter scrubs these records with all graph data during recovery.

The payload begins at byte 16:

| Offset / order | Encoding | Meaning |
| --- | --- | --- |
| 16 | byte | Kind: 1 label, 2 relationship type, 3 property key, 4 named index, 5 named constraint, 6 current graph type, 7 node type, 8 edge type, 9 applied script |
| 17 | byte | Format version 12 for every kind. A mismatch reports CG06019 before any write |
| 18 | 16 bytes | CLR `Guid.ToByteArray()` representation: definition ID for kinds 1/2, parent ID for kinds 3/4/5, private database GUID for kinds 6/7/8/9 |
| 34 | string | Token, object or script name, or CURRENT |
| Following name, kinds 1/2/3 | empty | Label, relationship type or property key |
| Following name, kinds 4/5/7/8 | byte | `DatabaseObjectOwner` (0 Adhoc, 1 Schema). Any other value is corruption (CG06006) |
| Following owner, kind 4 | string + byte | First property key, then kind (0 exact, 1 text, 2 full-text, 3 vector, 4 point) |
| Following kind 4 method 2 | byte, string, int32, GUIDs, int32, strings | Element kind (0 node, 1 relationship), analyzer, additional owner count and IDs, additional property count and keys |
| Following kind 4 method 3 | byte, int32, byte | Element kind (0 node, 1 relationship), dimension (1–2,000), similarity (1 cosine, 2 euclidean) |
| Following kind 4 method 4 | byte, four binary64 values | Element kind (0 node, 1 relationship), Cartesian min X, min Y, max X, max Y |
| Following owner, kind 5 | string, byte | Constrained property key and type (255 means existence) |
| Following name, kind 6 | empty or byte 1 | CURRENT with no payload means OPEN. Exactly one byte 1 means CLOSED. An absent marker means no type |
| Following owner, kind 7 | int32, strings, properties | Implied-label count and labels, then property declarations |
| Following owner, kind 8 | string, string, properties | Source and target endpoint labels, empty for any node, then property declarations |
| Following name, kind 9 | 32 bytes | Raw SHA-256 of the normalized UTF-8 statement. There is no owner byte |
| Properties in kinds 7/8 | int32, repeated (string, byte, byte) | Property count, then name, DatabaseType and NOT NULL flag (0 or 1) |

A script name has at most 128 UTF-16 code units. A missing, short or long digest is
catalog corruption (CG06006). SHOW statements never list these records.

For kind 4, the parent ID and first key count toward the index totals. Both additional
counts must fit the remaining payload. The decoder rejects unknown methods, element
kinds or analyzers, empty or repeated owner IDs, blank or repeated keys, and more than
127 properties as catalog corruption (CG06006). Vector records require a valid element kind, dimension and similarity and have no additional owners or properties.

Point records require one owner, one property and a finite, strictly increasing extent on each axis (CG06006).
The v12 decoder rejects any other CURRENT payload with CG06006. The recovered read-only gate
refuses a different format with CG06019 before any write. Graph entity format is 7.

All fixed-width numeric values are little-endian. Strings use a signed 32-bit little-endian
UTF-8 byte length followed by exactly that many strict UTF-8 bytes. Definition IDs must
be nonempty. Names and index keys must be nonblank. Unknown kinds, versions, enum values,
invalid lengths, malformed UTF-8 and trailing bytes raise `GraphCatalogException`.
The complete record must fit in `SlottedPage.MaxRecordSize` bytes before physical apply.
An oversized record raises `GraphElementTooLargeException` (CG02009). Exact-fit records are
accepted. Decoding has no reflection or dynamic serialization.

#### Catalog: MVCC, mutation, and recovery

Opening scans only owner 0 and builds an in-memory directory keyed by kind, parent, and name.
The directory holds physical references and creator stamps, not mutable metadata copies.
Every read reloads the record and checks identity, creator, and deleter visibility against the
snapshot. Reclaimed slots and reused identities invalidate cached references; corrupt live
records propagate an error rather than appearing absent. The reload is `Storage.TryReadRecord`
with owner zero, the storage's shared reclamation check (#1342): the catalog made the same
allocation, page-type, owner and slot checks inline before, and the other models' catalogs
now make them through the same member.

Saving a version tombstones the old version and inserts the new one inside one shared physical
statement bracket. Both changes register with the coordinator's version store. Deleting a
definition tombstones its property, index and constraint records in that same bracket. A failed bracket
publishes no directory references; logical rollback removes created versions and restores
deleters. Snapshot readers continue to see their original definitions until they leave.

Recovery order is storage open, graph/index and catalog format fences, coordinator analyze-and-scrub, catalog open, then coordinator
complete-recovery. The graph store separately scrubs physical index entries before the recovery
checkpoint. Catalog crash tests copy live data and WAL before disposal, proving that committed
definitions survive and partial definition/child changes disappear.

Identity discovery uses an in-memory id → set of (kind, name) keys for labels/types. Child
discovery uses (kind, parent id) → ordinal sorted names for properties/indexes/constraints.
A shared ordinal schema-name directory locates indexes and constraints across every parent. Both are built
on open and maintained under the same catalog lock as the version directory; stale-reference
removal prunes their entries. They select candidates only: every result still reloads and decodes
the record and applies the original per-version MVCC checks. Recreating a dropped name with
another id preserves old-snapshot lookup and never returns the replacement for the old id.
Base databases can contain a dropped and a live name sharing one id; every candidate is checked,
and purging one key never removes the other. New mutations refuse renaming an id, and reusing
a dropped id for another name waits until version purge has reclaimed its old records.
`FindLabel(Guid, snapshot)` and `FindRelationshipType(Guid, snapshot)` expose this lookup.
Property validation uses these owner lookups once per entity and a local property-name set;
it never lists the whole catalog per property. Saving N definitions is O(N log N) or better
in catalog work for bounded version chains. Whole-kind SHOW discovery still enumerates that
kind, and physical graph index maintenance has its own cost. The deterministic complexity
tests count directory-key visits and physical record reads, including a 2,000-label/2,000-type
INSERT spread over many nodes; they impose no machine-dependent wall-clock threshold.
PostgreSQL's identity cache lookup was consulted, without copying code:
`src/backend/catalog/namespace.c:933` uses SearchSysCache1(RELOID, relid), in the local clone
at `C:/Source/repos/postgres/postgres`. No disk-format change is needed.
This is a metadata directory; traversal uses graph adjacency and physical indexes.
Catalog disposal and flushing remain owned by the engine and its shared storage/coordinator.

#### Catalog: Scope

The catalog supplies no server-scope names, security checks, wire client or replication.
Graph index create/drop must coordinate catalog metadata with
the corresponding physical store change; publishing only one side is not an engine operation.


## Storage component

The engine keeps storage internal in `src/Internal/Storage/`. The
[model component boundaries](DESIGN.md#model-component-boundaries) govern its dependencies.

### Storage: Graph storage design

#### Storage: Ownership and composition

The engine creates the transaction coordinator over `GraphStorage`, the model's
storage subclass, and binds `GraphStore` to both. The engine owns the streams
and coordinator. The store has
no independent disposal or background workers. All identities are reserved from the
kernel's durable transaction-sequence namespace, so rollback and restart do not reuse
an identity.

The same storage holds the database's
[principals](../../Assimalign.Cohesion.Database/docs/DESIGN.md#principals-stored-in-a-database),
under the owner that every engine reserves for them.

The Graph root owns query planning, label/type validation and session scoping.
The Catalog component owns schema metadata. The Storage component owns physical graph records and their
indexes. The dependency arrows point to the shared Storage, Transactions and Indexing
packages; no model-specific paging, journal, lock manager or B+Tree is implemented here.

#### Storage: Physical layout and adjacency

The shared file header persists `StorageModel.Graph`. On slotted data pages, owner 0 holds
the catalog and owner 1 holds physical B+Tree registrations. Owner 2 holds nodes and
relationships. Owner 3 holds the logical index definitions, so open reads them without the elements.
Shared B+Tree pages use the kernel's `PageType.Index` format.

**The element directory.** Two B+Trees lead from an identity to the location of its element:
`UInt64.MaxValue - 4` for nodes and `UInt64.MaxValue - 5` for relationships, both named `graph`.
The key is the identity in big-endian order and the value the packed location. A new version
inserts its entry and tombstones the entry of the version it replaces, in the bracket that writes
the records, and each entry carries its writer and deleter like a posting. So a snapshot finds the
version it sees with one descent of the tree (`BTreeIndex.TryFindVisible`), whatever the number of
versions, and rollback, recovery, purge and pruning treat the entry as they treat a posting. A scan
of all nodes reads the first tree in identity order.

An identity costs a leaf entry of about 40 bytes on disk. A lookup in a tree of 100,000 identities
reads three pages from the cache.

The first node creates all five trees that every graph has: both directories, the label postings,
the type postings and the adjacency. A graph with an element and without one of them has lost a
registration, and open refuses it. The trees stay when that first transaction rolls back. When its
first statement fails, the storage takes their pages back, so readers follow the trees only after
that statement has succeeded.

**Alternatives considered.** A dictionary from identity to location in memory finds an element in
two thirds of the time, but it needs about 80 bytes for each element and a pass over every record at
open. A cache of locations in front of the tree has to follow rollbacks and purges, and a query
for one node spends less than one percent of its time in the tree. The page cache already keeps
the pages of the tree that are in use, inside the memory limit of the database.

One relationship record contains both directed endpoint identities and the relationship type's
catalog GUID, supplied explicitly to CreateRelationshipAsync by the Graph engine. The store does
not verify that this ID matches relationship.Type; the engine resolves that pairing from the catalog.
The store does not reference `GraphCatalog` or hash names. One shared adjacency B+Tree, registered under object
ID UInt64.MaxValue and name graph, maps (node, direction, type ID, relationship ID) to the packed
physical location. Keys occupy 33 bytes: UInt64 node (big-endian), direction byte (1 outgoing,
2 incoming), 16-byte GUID (big-endian), UInt64 relationship (big-endian). Every relationship has
two entries, including a self-loop. Both-direction reads skip an incoming self-loop using the
record's fixed source field before decoding it again, without a set proportional to outgoing degree.

The diagram shows endpoint adjacency references to records that retain both endpoints.

```mermaid
flowchart LR
    X["B+Tree endpoint A, outgoing, type ID"] --> R["Relationship record: A, B, type ID, type, properties"]
    Y["B+Tree endpoint B, incoming, type ID"] --> R
    R --> A["Node A record"]
    R --> B["Node B record"]
```

The filtered GetIncidentAsync overload streams per-direction, per-type closed ranges from
(node, direction, type ID, 0) through (node, direction, type ID, UInt64.MaxValue). Null type
selection reads all types within each requested direction; an empty selection reads none.
Duplicate type IDs add no visits. For t selected type/direction ranges and r retained entries in those ranges, index work is
O(b log E + r) for b bounded cursor batches; only snapshot-visible references are decoded. Unrelated directions and types
cause no record decodes. The instance-local IncidentRecordsDecoded counter proves this with
leaf splits and minimum-of-three-round comparisons. The unfiltered list overload and engine
materialization sort by relationship identity; the streaming overload specifies no cross-range
ordering. Shared B+Tree cursors open without a page read. They probe one result, take up to 64,
then finish the leaf that brings a batch to 64 results or 32 KiB (#1542). A 16 KiB reservation
covers up to 63 adjacency keys plus a full final leaf, descriptors and merge state. Invisible
runs yield at the 256-entry work threshold or the end of that leaf. Empty leaves also yield.
Cancellation is checked during latch acquisition and on page and entry reads.
The executor merges single-type/direction streams by identity, preserving its deterministic
order while decoding and charging candidates incrementally. Only one decoded head per selected
range is prefetched; stopping at the expansion budget closes all streams instead of loading the
whole range. List-returning storage APIs still materialize the result their contract requires.
Creating, replacing or deleting a relationship maintains both entries in its single physical
statement bracket, preserving the record's writer/deleter stamps.

Compound keys make every current relationship entry distinct. This is also deliberate
protection against a duplicate-key lower-bound seek starting in a later leaf after a
shared B+Tree split. A regression creates 240 incident edges, forces splits, reopens the
file set, and checks all edges. There is no kernel change.

#### Storage: Version 8 record format

All multibyte fixed-width values below are little-endian unless a key explicitly says
otherwise. Every slotted record starts with the shared 16-byte stamp prefix: writer
sequence at offsets 0-7, deleter sequence at offsets 8-15. Zero deleter means live.
Graph records have kind at offset 16, format version `8` at offset 17 and a nonzero
64-bit logical identity at offsets 18-25 and a UInt64 revision at offsets 26-33. Revision starts at zero and increases with each replacement. The remaining payload is:

| Kind | Meaning | Payload after identity |
| --- | --- | --- |
| 1 | Node | Int32 label count, (label string, 16-byte catalog GUID in Guid.ToByteArray order) pairs, property map |
| 2 | Relationship | UInt64 source, UInt64 target, 16-byte catalog type GUID (Guid.ToByteArray order), type string, property map |
| 3 | Index definition | Label and property key for revisions 0 and 1, index name and empty key for revisions 2 (full-text), 3 (vector) and 4 (point) |

A property map is an Int32 count followed by ordinally sorted `(key string, scalar)`
pairs. Counts must be nonnegative and at most the number of bytes that follow them. Strings use
the .NET BinaryWriter length format: a 7-bit encoded nonnegative UTF-8 byte length and
those bytes, with strict UTF-8 validation. Labels are ordinally deduplicated and sorted.
The explicit scalar encoding is:

| Tag | Payload |
| --- | --- |
| 0 | Null, no payload |
| 1 | Boolean byte |
| 2 | String |
| 3, 4 | SByte, Byte |
| 5, 6 | Int16, UInt16 |
| 7, 8 | Int32, UInt32 |
| 9, 10 | Int64, UInt64 |
| 11 | Decimal, BinaryWriter's four Int32 words |
| 12, 13 | Finite IEEE-754 Float64, Float32 |
| 14 | Int32 component length, then exactly one shared `DatabaseType.Vector` component with 1–16,000 finite Float32 coordinates |
| 15 | Int32 SRID, dimension byte (2 or 3), then finite Float64 X, Y and optional Z |
| 16 | Byte index of the overflow chain that holds the value. Only in the root of an overflowing record |

The component length for a vector of dimension D is 5 + 4D bytes, at most 64,005.
The largest vector field including the tag and length is 64,010 bytes. A point uses
22 or 30 bytes including the tag. SRID 0 allows either dimension. SRIDs 4326 and
7203 require two coordinates, 4979 and 9157 require three. WGS-84 longitude and
latitude on disk must lie within ±180 and ±90 respectively.

#### Storage: Overflow chains

A node or a relationship may encode to 16 MiB: its labels or type, its property names and its
values together. A larger one fails with `CG02009` before anything is written, and a string that
is certainly too long fails before its UTF-8 bytes are allocated. Arrays and nested objects cannot
be stored. The statement grant accounts for retained strings, vector coordinates, points,
entity maps and results. Exhaustion raises `CG05020`.

An encoding of up to `SlottedPage.MaxRecordSize` (8,092 bytes) is one record, and nothing in it
speaks of chains. An index definition is always one record.

**What leaves the record.** A longer encoding keeps a root in owner 2 and moves parts of its body
to chains until the rest fits. Each part is one chain, and the parts leave in this order:

1. String and vector values of at least 1,024 encoded bytes, the largest first, at most 64.
2. The names, when the rest is still too long and they take more than 4,046 bytes. These are the
   labels with their catalog GUIDs, or the type of a relationship.
3. The property map as a whole, with every value that is still in it.

Labels and small values therefore stay in the root whenever the large values alone make enough
room. A reader names what it needs. Open, the conflict checks, `MERGE` version checks and the
label pass of an index build read the labels or the type and no chain of a value. An exact or a
text build then reads the one property it indexes, and the chains of the other values are not
read. A query reads the whole element.

**The root.** The flag 0x80 is set in the kind byte. An index stands in the place of each part:

| Part | In its place |
| --- | --- |
| A value | Tag 16 and the index as a byte |
| The labels | The bitwise complement of the index as an Int32, where the label count was |
| The type | A zero byte, which no type name starts with, and the index as a byte |
| The property map | The bitwise complement of the index as an Int32, where the property count was |

The body ends with one 28-byte pointer for each chain and a byte that counts them. Values have the
first indexes, then the names, then the property map. A pointer holds the Int32 length of the
part, the UInt64 location of its first chunk, and the UInt64 writer and UInt64 revision of the
version that wrote it. A location packs a page number above a 16-bit slot number. The pointers end
the root so that the step that stamps the chains finds them without parsing the body.

Each chain is named exactly once, and the values name theirs in the order of the property map. A
reader checks this over the whole map, also when it needs one property. A record whose bytes are
damaged behind a valid page checksum therefore fails, and no value is missing from an index
build or read in the place of another.

**The chunks.** Chunks use owner 2⁶³ and share pages when tails fit. Each carries the first 34
bytes of the version that wrote it, an Int32 remaining length including this chunk, a UInt64 next
location and up to 8,046 payload bytes. Zero ends the chain. All except the final chunk are full.
A read checks the owner, writer, kind, format, identity, revision, remaining length, exact chunk
size and termination against the pointer. A missing, cyclic, truncated or mismatched chain is
storage corruption with the page and slot of the damage: the place of the missing or damaged
chunk, or the record whose link is empty. The length bounds the walk even for corrupted pointers.

**An unchanged part is stored once.** An update compares each large part of the new version with
the chains of the version it replaces. Where the bytes are equal, the new root names the old chain
and nothing is written: a change of one small property beside a vector of 64,005 bytes writes
about 1 KiB of journal. Two equal values of one element keep two chains, so each pointer frees its
own. The comparison reads the old chain, which costs page reads and no writes. In an element with
more than 64 large values, a new larger value takes the chain of the smallest one, which moves into
the property map. That map is then written again as a whole with every change of a value in it.

A chain lives from the version that wrote it to the last version that names it. The update or the
delete that ends the last such version stamps the chunks with its deleter, together with the root.
No count of references is kept, and none is needed, because a version that is replaced is always
the newest one: a chain that a version stops naming is never named again. Everything else follows
from the ordinary version ledger, which holds each created chunk and each stamp:

- **Snapshots.** Visibility comes from the root. A snapshot that still sees a version cannot see
  the deleter of its chains, because that is the deleter of this version or of a later one.
- **Savepoint and transaction rollback.** Reverse undo removes the chunks that the abandoned
  version wrote and clears the stamps it set. A chain that both versions name was not touched.
- **Purge.** Chunks and roots are released only past the snapshot low watermark. The final deleted
  slot returns its page to the free pool. A chain outlives the roots of the older versions that
  named it.
- **Crash.** Chunks are inserted from tail to head and the root last, in one journaled physical
  statement. Recovery applies committed statements and scrubs aborted writers through the same
  stamps on all owners. Open reads names from live roots only, because an interrupted purge can
  already have removed some chunks of a dead one. The remaining tombstones are purged independently.

A statement that fails after allocating overflow pages rolls its storage bracket
back, and Storage returns those pages to the free pool (#2143). The overflow owner
holds no page the failed statement allocated.

The open checks the recovered pages of owners 1 to 3 before any write, including an unclean
image of an earlier format.

**What the chains do not change.** The label index has one posting for each label and version, so
one label more on a node with 10,000 labels changes about 20,000 postings. A query that needs one
small property still reads the large values of its node. `GraphStoreTests.LargeRecords` counts the
pages of a node with 10,000 labels and a property of 1 MB through a crash, a delete and a purge.
`GraphLargeElementTests` runs the same node through the label index, `SHOW LABELS`, open and closed
graph types and every kind of index.

Nodes and relationships are immutable versions. UpdateNodeAsync replaces labels and properties;
UpdateRelationshipAsync replaces properties and preserves endpoints and type. Both publish a
replacement even when the supplied values equal the visible version. The engine filters entities
whose assignments were all no-ops; a changed-then-restored entity retains its write conflict. Creation accepts complete StoredGraphNode/StoredGraphRelationship
records whose nonzero identities the caller reserves from the backing storage's durable sequence;
duplicate identities are refused. Reserving identities before insertion lets the engine stage all
changes before first publication. Formats 1 through 7 are refused before logical recovery scrub with CG06017
and the remedy to recreate the database; no legacy reader or upgrade path exists. The existing
StorageCorruptionException retains the code in its internal format-refusal cause's Diagnostics; the engine retains it in DatabaseCorruptionException.Diagnostics beside CK06003 and CG06018.
Graph uses record and tree-registration version 8, catalog version 12 and B-tree page format 3.
GraphRecordCodec.FormatVersion is the single fence used by pre-recovery validation and open.
Format 3 shipped with #1532's typed adjacency and entity revisions. Format 4 (#1534) adds a
catalog GUID after each node label and a label-postings tree. Format 5 (#1633) requires
a persisted relationship-type postings tree; format 6 adds the two typed fields. Format 7 (#1234)
gives each large part a chain of its own and shares the chains between versions. Format 8 (#1535)
adds the element directory and moves the index definitions to owner 3.
The version fence refuses the old labeled-node layout with CG06017 on the recovered pages, before
any write, and leaves clean and crashed file sets byte-identical (#1744). There is no backfill,
upgrade path or legacy reader.
Open attaches the persisted trees and reads the index definitions. A posting holds the catalog
identity of a label or type but not its name, so open reads one live record for each identity in
use, and that record names every label it carries. Open reads no other element. An element with
damaged bytes, or on a page whose checksum fails, therefore fails where a query reads it, with
`CK06003` and its page. It does not stop the database from opening, with three exceptions: a damaged
page when recovery has a writer to undo, because it then reads every page, a record that open reads
for a name, and an unknown format in the first element.

Owner-one physical registration records are exactly 34 bytes: a zero stamp prefix,
kind `4` (B-tree), `5` (posting) or `6` (vector), version `8`, UInt64 object ID and Int64 root page ID. Every tree is named
`graph`; its object ID distinguishes it. A tree's root page stays fixed through splits
(#1159). A registration changes during initial build, publication and retirement. Every mutation bracket
saves changed registrations as a backstop. Registrations are reloaded after
physical statement rollback. They are physical
infrastructure, so logical rollback leaves an unused tree available for recovery;
logical property-index definitions remain stamped and determine visibility.

The trees' pages carry `Database.Indexing`'s own B-tree page format (3 since #1809: entries
ordered by key, record location and writer), which the index manager checks on each tree's root
page when the store attaches it. The store opens after the coordinator's recovery scrub, so
`GraphStore.EnsureIndexFormat(storage)` makes the same check first from the registration records
(zero-stamped, so the scrub never changes them) and the root pages, writing nothing. The Graph
open of the storage calls it before recovery writes a page and refuses a database whose indexes use
an earlier page format with "Database 'x' cannot be opened. CK06101: …" (the `IndexFormatException`
as its inner exception). Clean and crashed databases are left byte-identical: the check reads the
recovered pages before all writes (#1744). There is no upgrade path (owner decision of 2026-10-02;
#1152). The fence runs one way only: engines before #1194 check neither the page format nor
anything this store changed, so they cannot detect a database this engine wrote and must not open
one (owner review of #1194).

Physical references use the high 48 bits for the page ID and low 16 bits for the slot.
Readers check page allocation, data-page owner, record identity and both stamps before they
trust a location. A snapshot that is pinned keeps the version its entry names. Without a pin,
purge may have removed the record or given its slot to another element, and the lookup then
returns absence. Checksum errors and real I/O failures propagate. The allocation, page-type,
owner and slot checks are `Storage.TryReadRecord`, the storage's shared reclamation check (#1342).

The lookup first checks that a present record has one of the three graph kinds and a nonzero
identity. Unknown kinds and identity zero are corruption, reported with page and slot through
`StorageCorruptionException` (`CK06003`), and never absence. Repairing the bytes restores the
lookup.

Graph records use strict UTF-8 for labels, property names and string values.
Malformed text raises `CK06003` with the record's page and slot and retains the
decoder failure. Exact string index keys use a separate binary ordering.

Neo4j likewise checks decode errors after its cursor retry and before verifying record use:
`community/record-storage-engine/src/main/java/org/neo4j/kernel/impl/store/CommonAbstractStore.java:785-792`,
`:861-865`, and `record/RecordLoad.java:31-40`, `:155-175`. No code copied. The checks of the fixed
header allocate nothing.

#### Storage: Secondary indexes

The relationship-type postings B+Tree (#1633, GQ-R1) mirrors label postings. It is registered
under UInt64.MaxValue - 2, name `graph`, and maps a 24-byte key (big-endian catalog type
GUID, big-endian UInt64 relationship identity) to the packed record location. Each relationship,
including a self-loop, has one posting. Type names never enter keys. The existing type GUID in
the relationship payload supplies the stable token; no catalog or wire format changes.

CreateRelationshipAsync inserts the posting in the same physical bracket as the record and
both adjacency entries. Property replacement tombstones the old posting and inserts the new
location; explicit deletion and detach deletion tombstone it. All changes use the shared index
undo ledger, writer scrub and safe-bound pruning. Physical statement failure reloads registrations;
logical rollback leaves unused tree infrastructure while removing created entries and restoring
deleters. A graph with an element and without the registration of this tree refuses open as
corruption. An empty graph has no tree; its first node creates it transactionally.

`StreamRelationshipTypes` and `StreamLabels` share a merge in entity identity order. The name
directory retains historical GUIDs for reused names. It is candidate discovery, not visibility
state. Each selected GUID opens one range. The streams recheck record visibility, entity identity,
catalog GUID and ordinal name, and return each visible entity once. Instance-local counters record
each posting read. Together with the mutation and read hooks they support deterministic storage
tests without EventSource events or public surface: split ranges, long names, multiple
replacements, old snapshots, rollback, detach, recovery images, missing registration and
interrupted mutation or cursor cleanup.
The nonparallel scripted reader/writer test pauses each selected type posting before its
record recheck across multiple cursor batches, then replaces or deletes that relationship,
commits or rolls back, and purges while the reader's snapshot stays pinned. Pruning tests
also count removed entries: each dead relationship version contributes two adjacency entries
and one type posting, so two replacements and one deletion remove nine entries.

GQ-R2 consumes these ranges for planner anchors, with advisory estimates and deterministic
large-graph scan-avoidance evidence; see Planning, execution and bounds. Neo4j token-scan behavior was consulted at
`community/cypher/cypher-planner/src/main/scala/org/neo4j/cypher/internal/compiler/planner/logical/steps/leafplanner/relationshipTypeScanLeafPlanner.scala:47-80`
in `C:/Source/repos/neo4j/neo4j`; no code copied. Cohesion persistence and MVCC follow its
existing label-postings design rather than Neo4j physical storage.

The label-postings B+Tree is registered under UInt64.MaxValue - 1, name `graph`. Its fixed
24-byte key is a big-endian catalog label GUID followed by the UInt64 node identity in
big-endian order; its value is the packed record location. Label bytes never enter a key,
so a long label still fits. CreateNodeAsync and UpdateNodeAsync require a label-name/catalog-ID
map resolved by the caller, like CreateRelationshipAsync's type ID; Storage takes no Catalog
dependency. The store trusts this pairing and persists each ID beside its name.

Creation, replacement (including property-only replacement) and deletion insert or tombstone
every posting through the same coordinator bracket and version ledger as property entries.
Logical rollback and safe-bound purge restore or erase postings together with records; recovery
scrubs unproven label writers through the existing index-manager pass. An empty graph has no tree
and matches nothing. Trees and token names can remain after logical
rollback; their stamped entries determine visibility. Historical catalog IDs for a reused name
merge through a priority queue with duplicate suppression, without a full-store identity array
or a final sort. Pure pattern unions reuse this merge.

Readers copy the token selection under directory _sync, release it, then acquire tree/page
latches. Writers follow transaction mutation gate -> database writer lock -> coordinator apply
gate -> B+Tree latch -> page latches. Directory publication never holds _sync across an await.
The merge disposes all cursors on exhaustion, cancellation or failure. BTreeCursor operations
complete synchronously. OpenCursor is lazy and each move copies a bounded batch with cancellation
(#1542). Each range reserves 8 KiB for its probe and up to 64 more entries. The second result
raises this to 16 KiB before a move can fetch whole leaves. Exact-property ranges also reserve
space for the composite keys. Both scans check cancellation between postings. No tree
latch crosses graph record decoding or the priority queue merge. Anchor tests bound selected
posting visits so background maintenance cannot disturb their measurements. A nonparallel,
iteration-bounded stress test holds a posting cursor across replacement, commit/rollback and
purge, asserts overlap counters, and checks a one-node decode bound with unrelated nodes present
after both tasks stop. A separate test interrupts a mutation bracket.

Each exact label/property definition owns a B+Tree whose object ID is its durable definition
identity. Keys consist of the shared `DatabaseKeyWriter` scalar encoding followed by
the node identity as eight unsigned big-endian bytes. The scalar encoding is null,
Boolean, ordinal UTF-16 big-endian string bytes, or Float64 for every numeric CLR type.
The scalar prefix may occupy at most 1016 bytes, leaving eight bytes within the shared
1024-byte key limit. A longer string is keyed by its longest beginning that fits and that does not
cut a surrogate pair: 337 characters of ASCII text, up to 506 of other scripts. Strings with the
same beginning share a key, so an entry is a candidate and the stored value decides, as for the
numeric keys below. An exact index answers equality only. Ranges, `ORDER BY` and `DISTINCT` compare
whole values and do not read it, and no graph constraint depends on it. The row estimate of a seek
counts the entries of a key together. Missing properties have no entry; a present null has a null
key.

`GetIndexIdentities` lists the definitions a snapshot sees in one pass, so a planner matching many
labels and property keys reads them once rather than once per pair. The store keeps the
locations of the definitions in memory, so listing them costs the definition count.

Numeric keys are a candidate projection. Nearby Int64 or Decimal values can map to the
same Float64 value. Every result is compared to its original scalar: integral/Decimal
pairs compare exactly as Decimal, and a pair involving Float32 or Float64 compares as
Double. This matches the root evaluator and supports very large and very small finite
floating values. Positive and negative zero share one key. Prefix seeks bound the
candidate range by node identities zero and `UInt64.MaxValue`; the identity suffix
also makes a heavily repeated property value safe across B+Tree leaf splits.

Index creation backfills visible nodes under the database writer lock and preserves source record
stamps. Node creation, updates and deletion maintain current trees and trees visible to a Snapshot
writer's older view. Dropping an index tombstones its logical definition. Old snapshot pins retain
the tree. After the safe prune bound passes the drop, maintenance detaches the tree, releases at
most 64 pages per batch and deletes the receipt once the tree is empty. Reopen resumes incomplete
retirement. Text indexes follow the same rules with trigram keys and mandatory stored rechecks, as
described above. An exact seek costs `O(log N + k)` index work for `k` candidates, including numeric
projection collisions and retained versions. Ordering its `m` visible matches adds `O(m log m)` CPU
work.

#### Storage: Atomicity, conflicts and recovery

All graph writers acquire the shared database-level exclusive lock and retain it until their owning savepoint is undone or until
logical commit/rollback; readers use MVCC snapshots. A weakly associated per-transaction
async gate serializes complete store mutations, including statement views of the same
transaction, from lookup and encoding through directory publication. The gate is allocated
once per transaction; repeated uncontended entries and their value-type leases allocate
nothing. The physical apply gate alone cannot protect a prior-version lookup or the later
publication. The lock is deliberately coarse
for the MVP. Once the writer lock is acquired, a mutation given the transaction's original
ReadCommitted context captures a fresh statement snapshot. A caller-pinned statement view
retains its horizon and reports conflicts against that view; the caller decides whether to
refresh and retry, as PostgreSQL's executor does (`src/backend/executor/nodeModifyTable.c:2636-2665`).
Snapshot isolation retains its fixed horizon.
After a wait, the store checks cancellation and active transaction state
and releases a grant received after rollback. Update and deletion checks compare the
caller's snapshot with the latest committed view while holding the lock; a changed
record produces `TransactionAbortedException`. A stale detach cannot silently cascade
a relationship that appeared after its snapshot.

Creating a relationship applies the record, type posting and endpoint indexes in one coordinator
statement. Deleting a connected node without detach is refused before mutation.
Detach tombstones the node, every incident relationship, its type posting, both adjacency entries and
all node-property entries in one physical bracket. Version-ledger entries allow logical
rollback to restore those records and index stamps together. Committed tombstones remain
available to older snapshots until the shared version-purge worker's safe bound passes.

Opening follows this order:

1. `GraphStorage.Open(..., checkpointOnOpen: false)` runs shared physical recovery.
2. The engine constructs the coordinator and calls `GraphStore.EnsureIndexFormat` before logical recovery writes.
3. `AnalyzeAndScrub()` undoes unproven record writers. It reads the records only when there are any.
4. `GraphStore.Open` loads the index definitions, attaches the trees of the owner-one registrations
   and names the labels and types in use.
5. `RecoverIndexesAsync(plan.Aborted)` scrubs aborted index writers and deleters, the entries of the
   element directory among them. When it had writers to scrub, it names the labels and types again,
   because a deletion that did not commit hid its postings until now.
6. `CompleteRecovery()` checkpoints after lifecycle classification has been consumed.

Crash tests ordinarily flush the journal and clone data and journal memory streams
without disposing the live database. MemoryStream has no durable-flush contract;
these serialized images test recovery replay and scrub, not physical persistence. They
prove committed nodes, relationships and property indexes survive while a partially
applied logical transaction disappears.

No query runs before step 6, so none can read the directory before its entries are right. Memory
after open does not grow with the number of elements: the store keeps the trees' roots, one
location for each index definition and the names in use. The page cache holds the pages of the
trees and elements that queries touch, up to its configured size. The time to open still grows with
the pages of the file, because Storage reads the header of every page. Recovery reads the stamps of
every record only when it has a writer to undo. After any other open the version purge searches for
the records deleted earlier while the database is in use.

Label scans visit the selected ranges in key order and decode visible references. Unfiltered
scans read the node directory. The Graph root owns and documents traversal path enumeration
and cycle limits.

Updates encode the replacement and every new index key before mutation. They move every
label posting and property-index entry, or the type posting and both direction-specific adjacency entries (also for a self-loop), to the new physical
location and tombstone the old record in one physical bracket. Rollback restores old stamps
and removes new versions. Relationship insertion checks endpoint existence in the latest
committed view, so property updates do not conflict with insertion. Snapshot pins protect
old versions from purge.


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

A graph record shorter than the 18-byte format header is located truncation corruption, preserving
an EndOfStreamException cause. Only a readable unsupported version receives CG06017 and the
recreate-database remedy.

GraphStore open, format validation, cached identity reads and index/label/
adjacency fetches pass the known page and slot into the record decoder. The decoder creates
its corruption error with that location and preserves scalar/count/truncation parsing causes.
Catalog open and cached metadata reads retain GraphCatalogException and its flags while
attaching location-bearing corruption. Valid replacement identities remain stale references.
The latest-state audit confirms mutation entry takes the transaction gate and writer lock
before RefreshSnapshot: original ReadCommitted contexts refresh; caller-pinned statement views
retain conflict detection (GraphStore.Mutations.cs and GraphStoreMutationTests).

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

Physical B+Tree registrations are part of the same decode contract. Graph registration length,
header, format and identity errors carry the record page and slot. Documents registration
header/format/name/flags/root validation and truncated payloads retain DocumentCatalogException
and their original cause with that context; storage iterator I/O runs outside the decoder catch.
Both ordinary open and the pre-recovery format fence use these readers. Regression cases corrupt
one committed registration, require its exact location, repair it, and successfully reopen.

The unsupported-record-format refusal retains CG06017 in the existing Diagnostics carrier
under the located StorageCorruptionException. The engine reads this structured identity instead
of parsing a message prefix. The message is unprefixed, with page/slot context, and the unchanged
engine diagnostic sequence remains CK06003, CG06018, CG06017. Earlier formats still fail
before scrub writes any file. The original prefix-dependent implementation lost CG06017 after
location was added (four full-suite failures); the revised format regression requires the same
complete codes plus structured physical context and byte-identical files.

## Explicit transaction text (#1540, D5)

START TRANSACTION, COMMIT and ROLLBACK are standalone ISO statements on Execute, using the
existing session transaction objects. BEGIN [TRANSACTION] is an alias for START TRANSACTION.
Both start a Snapshot transaction. Execute also accepts [named savepoints](#named-savepoint-integration-1726-xt-4). Transaction options,
statement composition and EXPLAIN of transaction controls remain outside this profile.
After BEGIN, WORK, TRAN, access modes, isolation levels and deferrability retain CG00002 before a transaction
starts. GraphBeginAliasTests pins both aliases' Snapshot isolation and commit/rollback behavior;
the wire corpus covers both aliases over InMemory and TCP.
Except for the undo limit, statement failure aborts the transaction and refuses work with CG04007 until
ROLLBACK. Failed COMMIT rolls back and reports failure, never silently commits. Duplicate START
uses CG04022 and aborts the existing transaction; COMMIT/ROLLBACK without an open transaction
uses CG04023. ExecutePaths refuses controls with CG05001 before any control takes effect.
Disconnect and session teardown roll back. The client uses the Ready status
to roll back unfinished transactions before pool reuse.

An idle open wire transaction holds the database writer lock once it has acquired it, until
COMMIT, ROLLBACK, disconnect, pool return or IdleTimeout (30 minutes by default). Keep transactions
short: an idle writer blocks other writers.

The [GQL parser](../../Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#explicit-transaction-text-1540-d5)
records the command and any savepoint name on the query expression.
The server owns the connection's existing transaction, following Neo4j's
community/bolt/src/main/java/org/neo4j/bolt/protocol/common/fsm/transition/ready/CreateTransactionStateTransition.java:63-81
(local Neo4j clone). No code is copied, and no transaction wire message is added.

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

## Graph diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.


## Reusable conflict throw member (#1470)

Catalog conflict callers use the internal static extension member
`DatabaseTransactionAbortedException.ThrowGraphConflict()`. The root Database assembly owns the
exception; Graph retains its cached resource and structured `CG04007` diagnostic. The message
contains no code prefix. Exception identity, diagnostic severity and catalog conflict behavior
are preserved, with no public API, wire, storage-format, event or counter change.


## Shared validation message completion (#1470)

Engine option requirements and portable database-name refusal reasons, including their rule
text, resolve through each consuming model's generated internal resources. Valid name checks
still avoid resource lookup; the engine-description template is cached for construction.
Existing message text, parameter names, refused values and pre-I/O validation order remain
unchanged. No public API, error identity, SQLSTATE, storage or wire format, event or counter changes.
Local predicate guards remain with the policies they validate; reusable unconditional catalog
throws use exception-type extension members. Private cold comparison and location-attachment
paths retain their allocation and exception-identity behavior.

## Explicit private execution state

Memory accounting leases, query accounting and path frontiers use explicit constructors and fields. Lease disposal remains idempotent, the final lease returns only cleared buffers, and each frontier retains the same accounted work and memory ownership. Private asynchronous iterators have `Async` names. Conflict extension members and assembly-local Engine resource bindings live under `src/Internal/`; shared binding namespace markers and public component namespaces remain unchanged.

## Direct catalog diagnostic carriers

The internal `GraphCatalogException` distinguishes malformed metadata (`CG06006`),
invalid schema input (`CG03003`) and a snapshot conflict (`CG04007`).
The engine reports a `DatabaseTransactionAbortedException` for the conflict and a
`DatabaseException` for the other two, retaining the cause.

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
| `CK04001` | Unsupported transaction isolation |
| `CK04002` | The transaction of the statement or operation has ended, or its rollback has begun |
| `CK07003` | Another statement/operation already holds the session |
| `CK02001` | Result field does not support the requested byte accessor |
| `CK02002` | Required result field is NULL |

The normal successful paths add no diagnostic allocation, counter or process-wide atomic.
There is no storage-format or protocol-version change and no new SQLSTATE mapping.
Existing prefix-bearing Graph failures retain their established identities and text. The
completion-status fallback comes from resources; an existing result diagnostic still wins.

The result-header size guard uses the same `CG02013` value-limit diagnostic as row-size
validation, retaining the existing limit detail and ExecutionFailure category. A synthetic
header regression exercises the guard directly through the existing runtime test seam;
ordinary projection admission and the 16 MiB cap are unchanged.
Graph handshake refusals and the CK07001 overflow notice bind their existing wording through
resources. Protocol categories, authentication/version negotiation and the overflow notice's
invariant formatting and published limits remain unchanged.

## Debugger inspection (#1470)

Graph debugger views expose stored request/result metadata, fixed identities and reviewed owned-array counts. They omit binding Keys/Values enumeration, arbitrary schema-result collection counts, synchronized current-transaction getters, engine/session snapshots and private memory/counter state. Internal helpers with no safe public or protected data have empty views.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

## Engine-registered functions

An engine builder exposes `Functions`. Register `GraphScalarFunction` or
`GraphAggregateFunction` before its one build attempt; the engine exposes the frozen
`GraphFunctionCatalog` before any storage is opened or workers are created. Direct
`GraphDatabaseEngine.Create` uses the same standard catalog. Native scalar and aggregate
calls enter the same public non-virtual invocation members and protected cores as developer
callbacks. Native adapters retain the existing scalar domain/type errors (CG02013), exact
aggregate promotion, empty identities, star and DISTINCT behavior. CASE, COALESCE, NULLIF and
CAST remain grammar forms with their existing evaluation rules.

Names use generated `GraphFunctionName` (Graph.Language), with implicit string conversion
and ordinal case-insensitive equality. The identifier matches the lexer: a letter or underscore,
then letters, digits or underscores. Default names fail registration. Native identities, aliases
and the full lexical keyword vocabulary remain reserved. Recognized unsupported call words are
also refused by a parser-only admission check at registration; no callback or engine is run. Disjoint-arity overloads are supported; same-arity type
overloads and scalar/aggregate name sharing are refused at registration. Graph's dynamically
typed property bindings cannot choose a same-arity overload reliably before execution, so this
profile rejects that ambiguity instead of introducing SQL coercions or row-dependent name
resolution. `GetOverloads` returns immutable metadata or an empty collection.

`GraphQueryRequest.FromGql` automatically admits a `GqlNamedFunctionCallExpression`;
the planner resolves its immutable descriptor once per statement by name and arity.
Hand-built named native calls reuse the native enum AST shape proofs during planning only;
runtime invocation still uses the bound catalog descriptor. Named-call binding and native-shape
lookup maps are created only when needed. Enum-native-only plans and operations share an
immutable empty binding map, avoiding empty per-statement dictionaries without bypassing
the common function invocation pipeline.
The standalone parser keeps its CG00010 unknown-name behavior unless constructed with
`allowCustomFunctions: true`. Execution and wire requests require no catalog argument and
introduce no wire message, persisted registration, disk format or protocol version change.
EXPLAIN binds and validates metadata without invoking scalar, seed, step, finish or
retained-size callbacks.

`GraphFunctionType` declares exact CLR scalar kinds, entities, and recursively typed list
elements/map values. Its immutable result metadata feeds LET/FOR/WITH propagation and the
existing pre-write scalar/entity/composite admission gates, including empty inputs. Runtime
callbacks must honor their declared shapes. Strict scalar invocation metadata conservatively
marks the top result nullable even for a non-NULL callback contract; nested element/value
nullability is unchanged. Carried result columns retain that invocation nullability. Strict functions evaluate argument expressions
eagerly, then return NULL (or skip the aggregate row) before callback invocation when an input
is NULL; called-on-NULL functions receive those NULLs. The borrowed `GraphArguments` and
`GraphFunctionContext` carry query values, database name, captured transaction timestamp and
statement cancellation. They expose no mutable operation, snapshot or transport.

Each group receives fresh `GraphAggregateAccumulator` state. Attachment is claimed once;
Add after Finish and repeated Finish are refused. Developer state reports its retained byte
count through `RetainedBytesCore`; the typed factory requires a retained-size delegate.
Initial, post-step and post-finish charges flow into the statement's existing
`GraphMemoryOwner`. DISTINCT tuple state and native aggregate values use the existing
statement accounting. Every created group is disposed and its charge released on completion
or failure. Cleanup visits every state and does not replace an earlier statement failure.
The callback must report retained referenced data honestly; arbitrary private temporary
allocation, synchronous CPU and external I/O inside trusted developer code cannot be preempted
or measured by this retained-state contract. Callbacks must observe cancellation and return
stable supported query values. There is no process-wide hot-path accounting or spill.

Unexpected developer failures and invalid callback contracts use CG05021, with the original
cause and source span in the diagnostics carrier and no code prefix in the message.
The callback filter follows SQL IsFunctionFailure: only DatabaseException, out-of-memory,
insufficient stack and actual statement cancellation keep their identity. Application timeout,
I/O and storage exceptions are CG05021, with the original cause and its message, and use
ExecutionFailure without closing the wire session. The established Graph transaction-abort
behavior remains. Native leaves retain their original coded
arithmetic/type failures before the common callback filter.

Reference behavior was compared with Neo4j
`community/procedure/src/main/java/org/neo4j/procedure/impl/ProcedureRegistry.java:127-201`
(shared scalar/aggregate registry and cross-kind collision checks),
`community/kernel/src/main/java/org/neo4j/kernel/api/procedure/CallableUserFunction.java:27-37`
(borrowed query values and execution context), and
`community/kernel/src/main/java/org/neo4j/kernel/api/procedure/CallableUserAggregationFunction.java:28-47`
(group-local state creation). PostgreSQL's
`src/backend/utils/fmgr/fmgr.c:149-189` likewise installs builtin and catalog function
metadata into one invocation descriptor. No reference code is copied.

Function callbacks must not reenter an engine. In particular, a Graph write acquires the database
writer lock before invoking callbacks; a nested write on another session can wait indefinitely
without a lock-wait timeout or detected wait-for cycle. Same-session reentry is refused before
execution. Typed delegates cannot observe the statement token; a derived core can use the context.

Graph registration Add returns its collection and duplicate application signatures throw
InvalidOperationException. ReturnsNullOnNullInput is the shared NULL-policy spelling. Typed numeric
adapters accept Int64, Double and Decimal (including nullable forms); small, unsigned and Single
CLR types are refused at creation. CalledOnNullInput rejects nonnullable value arguments at creation.
Dynamic argument mismatches, including adapter-owned CLR casts, use CG02013 before callback entry. Result-contract validation rejects
non-finite numeric leaves, including in nested values, and Any retains arbitrary container depth.
Application call appearances are never merged by structural grouping/projection reuse: each
aggregate appearance evaluates its arguments once per input row and owns its group state.

Unknown names keep CG00010 but ordinary engine requests now resolve them during execution,
producing ExecutionFailure and no StatementParseFailed event. Standalone parsing still rejects
unknown calls; no frame layout or version changes.

Interleaved same-process Release comparisons retain bounded native-dispatch allocation overhead;
elapsed-time distributions remain descriptive rather than an acceptance gate.

ORDER BY alias result kinds resolve projection expressions in the saved incoming scope,
including Boolean and list aliases referenced beneath shadowing collection iterators (#1736).

Reduce result kinds form a conservative seed/body union closed over accumulator feedback.
NULL adds no non-NULL kind; unknown absorbs the union. Predicates and list sources with a
provably incompatible union fail planning even on empty inputs and under EXPLAIN. Every check of a
kind goes through `GraphPlanner.CanBe`: a union is incompatible only when none of its kinds is
accepted, and a kind that is NULL alone is never incompatible. CAST once refused a union with one
list in it, and a column that was NULL in every operand of a composite was refused by functions
although the literal NULL was accepted. Shape
closures memoize invariant seeds and sources and share depth results using a dependency work
queue. Binary body result shapes have no accumulator feedback, so scalar folds avoid
closure allocation. Nested body closures are recomputed when their incoming accumulator facts change.
All reduce shape/type analysis shares a cancellable statement cap of 65,536 node visits and
closure steps (CG05026), independently of execution work and retained-memory budgets.
The cap bounds temporary planning allocation, including nonexecuting EXPLAIN. Ordinary
statements retain their planner object size and allocation path.

## Ready retained-state contract (#1717)

Every statement Ready now carries transaction I/T/E followed by a zero retained-state
byte. This model retains no state requiring a family reset and declares no reset statement. Pool
return therefore sends only a needed ROLLBACK. The exact two-byte public record/payload replaces
the former form without a compatibility reader; see Database.Protocol DESIGN.

A short snapshot fence advances the coordinator's idle horizon beyond each reserved build owner before allocation. The older logical creator pins that owner for the entire build; after a failed creator ends, committed chunks can retire without waiting for another user transaction. Open-time detach commits and orphan-receipt inserts are explicit crash boundaries.

For a file with at least 1 GiB of valid allocated pages under an unrelated owner, the minimum of three Release opens on the same ARM64 host was 4.875 s at d33f62363 and 2.758 s with bounded owner-directory discovery. This measures removal of the second page scan, rather than a document/node/value workload.

`IndexBuildBegan` and `IndexBuildEnded` report build lifetimes without EventSource Start/Stop
activity semantics. Every begun build emits one end event on success, failure or abandonment, and
the end includes `succeeded`. Reclamation events identify the same physical object as
`PagesReclaimed`. The completion total covers the pages this process freed across all batches and
retries.

Before direct open records a receipt for an unknown index owner, it loads every page of that owner through checksum verification. Ordinary registered owners incur no extra reads. The reserved owner enters the retirement queue before the root bracket. Its active creator pins the retirement horizon, so early purge passes only requeue it. A failed root bracket with no registration records its receipt during live retirement after the creator ends, so its allocated page does not wait for reopen.

The journal bound of a text build is checked with 64 KiB and 256 KiB triggers. The second is above
the size of a batch, so a window accumulates several batches. The first compares the peak with the
inserts of the same entries in one bracket.

Exact property keys count UTF-16BE bytes and zero escapes before encoding, and builds reserve their temporary prefix and composite buffers before allocation through a high-water mark. Ordinary INSERT, SET and DELETE do not reserve exact-key workspace, with any text index, including one on the same label and property. Text extraction already walks the original string and reserves each fixed nine-byte trigram before yielding it. Planner enum validation uses allocation-free comparisons; GC eviction of reflection enum caches must not alter ordinary-write allocation floors or ceilings.

Indexed-write allocation children warm and measure in a verified GC-free window, so Gen2 trimming cannot hide their unique smallest encoded-preimage sample and raise the observed DELETE floor by 248 B. Preallocated probes record allocations, pre-image bytes, page counts and threads, emitting diagnostics after measurement; Debug and Release hosts run the optimized child with unchanged ceilings, 128 B headroom and injected 129-byte controls.

## Service registration verb (2026-11-23)

`builder.Services.AddGraphEngine(string name, Action<GraphDatabaseEngineBuilder> configure)` is the same registration as
`builder.AddGraphEngine(name, configure)`, projected onto `IServiceProviderBuilder` as a component
integration (`src/Properties/ComponentIntegrations.cs`, `component-integration.md`), the way Web
feature packages register on `builder.Services`. The package takes no DI reference: it compiles
Core's `ComponentIntegration` shared-source module, and the generator emits the verb in every
compilation that references this package and `Assimalign.Cohesion.DependencyInjection`.

- **Static-factory template.** The engine name is a required argument, so the declaration uses the
  `Factory` template over the hidden `GraphComponents.CreateEngineRegistration(name, configure)`
  (`src/ComponentModel/`), the shape owner decision 39 of 2026-10-10 keeps for a required value. It
  returns a `DatabaseEngineRegistration` (area root), which the verb registers as a singleton
  instance. Creating it does no I/O; the engine is built once, during application Build.
- **One factory body.** The `extension(IDatabaseApplicationBuilder)` verb creates the same
  registration and hands its name and `CreateEngine` to the root seam's `AddEngine(name, factory)`,
  so both spellings build, abort and dispose the engine identically.
- **Name check.** The builder verb refuses a duplicate name when it is called. The services verb
  cannot read the container, so `Database.Hosting` refuses its duplicate when Build begins, still
  before any engine factory runs (owner decision 52 of 2026-10-09).
