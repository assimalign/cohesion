# Documents engine

## Wire contract ownership

`Assimalign.Cohesion.Database.Documents.Protocol` owns this model's wire messages, codecs, family singleton and transferred value shapes (14 public types). Both engine and remote client reference that one assembly. Its public namespace and RootNamespace equal its project name. Engine requests, planning, catalog, storage and server lifecycle stay in `Assimalign.Cohesion.Database.Documents`. This extraction preserves wire bytes and validation; moved public types intentionally change namespace and assembly identity with no forwarders.


`Assimalign.Cohesion.Database.Documents` implements named logical databases containing
versioned UTF-8 JSON documents. Each session is bound to one database. The engine
supports document CRUD, OQL queries, KEY/VALUE INSERT and UPSERT, SET/UNSET UPDATE, DELETE, MERGE and collection/index DDL, secondary B+Tree indexes,
snapshot and read-committed transactions, durable file or in-memory storage, and a wire server.

Lookup and key-equality ANSI MERGE stage updates, deletes and inserts against the statement snapshot
before writing. EXPLAIN describes the source, key access and actions without reading documents.
RETURNING projects the updated or inserted post-image or the deleted pre-image.

OQL executes ranking, navigation, value functions and built-in or registered aggregates over named or inline windows. ROWS, numeric-offset RANGE and GROUPS frames with optional exclusion use JSON peer semantics and the statement's memory and work budgets.

OQL executes UNION/INTERSECT/EXCEPT [ALL] with independent operand scopes, parenthesized local pages,
compound ordering/paging and statically chosen RAW/typed/document headers (T3-30). UNION ALL
streams operands; distinct keys, sorts and output share statement memory and work budgets.
Compounds also execute as expression arrays, derived FROM and INSERT/UPSERT SELECT sources, including correlated operands.
OQL accepts ALL/DISTINCT aggregate arguments and ARRAY_AGG, BOOL_AND, BOOL_OR, aggregate EVERY,
STDDEV and VARIANCE alongside COUNT/SUM/AVG/MIN/MAX. Retained distinct values and arrays consume
the statement memory budget, shared with groups, GROUP AS wrappers and DML pending buffers. Scratch reservations release at expression and sort boundaries. GROUP BY supports term aliases; GROUP AS retains input binding wrappers for projection, HAVING, ordering and ARRAY/FIRST or quantified expressions. OQL executes 34 SQL++ scalar functions, including Unicode string operations, exact math,
UTC date conversion, type/array tests and short-circuit conditionals. Clock functions share the
transaction-start instant. COUNT and string/array lengths and positions return Int64 long values,
with matching wire column types; the language [dialect](../../Assimalign.Cohesion.Database.Documents.Language/docs/DIALECT.md)
records the full contract. LIMIT/OFFSET page stored and system queries after grouping, DISTINCT
and ordering. Counts accept literals or parameters through Int64.MaxValue; invalid values carry
CD00007. LIMIT 0 returns planned column metadata after static validation and skips all sources
and blocking stages. The columns of every other page have the types of the values that are
returned, and a column without a value keeps its planned type.
INNER/LEFT key JOIN and NEST use statement-snapshot document lookups with a bounded statement
cache capped at one eighth of the statement memory grant, per-source metadata and synthetic stars.
A condition on a joined document reads only the documents that name it, when an index finds both.
NEST returns zero/one-element arrays, with MISSING for unknown keys on LEFT NEST. Collection names
are implicit aliases everywhere; a system source uses its last segment as written. Explicit and
implicit binding names share duplicate checks. General predicates and UPDATE/DELETE source joins
remain deferred.
INNER/LEFT UNNEST expands array elements into scoped rows before WHERE, grouping and paging.
ANY/SOME/EVERY and array-value IN query arrays without expansion. Expression SELECTs
return arrays on a shared nested execution context; EXISTS and IN (SELECT RAW ...) compose with
SELECT expressions. Derived FROM streams inner rows; expression sources accept arrays,
parameters and subqueries. Their stars wrap the source alias, and META returns NULL without a
stored identity. Correlated queries and FROM sources execute per row, including in DML; nested reads see statement-start data. Uncached arrays have expression ownership, and all depths share work/memory bounds. A star with UNNEST returns
synthetic objects keyed by variable names; an ordinary star preserves the stored document.
CREATE INDEX admits one DISTINCT ARRAY path projection with an optional restricted WHEN among
scalar keys. Matching ANY and direct UNNEST sources use deduplicated document candidates while
retaining full predicate residuals and UNNEST multiplicity. DESIGN and DIALECT state the measured
selective fetch bound and its limit for unfiltered multi-field predicates.

Proven scalar index order serves ORDER BY forward or reverse and elides sorting. INCLUDE MISSING
supports ORDER BY alone; sparse indexes require a predicate rejecting leading MISSING. Complete
equal-key buckets retain document identity ties. LIMIT/OFFSET end the read when the page is
complete. DESIGN and DIALECT state the eligibility and fallback rules.

`DocumentDatabaseServer.Create(engine, options)` or `engineBuilder.AddServer(options => ...)`
serves OQL and document/collection commands on a consumer-supplied listener. Each authenticated
connection binds one database. [Documents.Client](../../Assimalign.Cohesion.Database.Documents.Client/docs/OVERVIEW.md)
provides pooled concrete client APIs, whole-document and row results, versioned mutations and
structured diagnostics. Text transactions run on the connection-owned session. Pool return rolls
back active or failed work, requiring Idle status before reuse.

The public entry points are `DocumentDatabaseEngine.Create(name, options)` and the builder from
`DocumentDatabaseEngine.CreateBuilder(name)`; no options type carries the engine name. A created database is a
`DocumentDatabase`; open a `DocumentDatabaseSession`, create or get a collection through it, and
use the `DocumentCollection` methods. Collection operations exist only on the session
(`session.CreateCollectionAsync` and its siblings; owner decision 32): they run in the session's
transaction, or in an automatic statement transaction when none is active. Disposing a database,
directly or through `session.Database`, closes it for every session; once the close ends the
engine forgets it, and `OpenDatabaseAsync` opens it again with its documents, in memory as on
disk (owner decision 33). Index definitions are changed with autocommit OQL on the session;
OQL collection/index DDL inside an explicit transaction is refused with CD04105. Neither the database nor the session
has index-management members. A statement that fails inside an explicit transaction aborts the
whole transaction: the session refuses further statements and BEGIN with `CD04101` until the
caller rolls back, and a commit fails without committing.

In-process and wire OQL accept BEGIN/START, COMMIT and ROLLBACK on the session's transaction, with
Snapshot by default and optional SNAPSHOT or READ COMMITTED isolation. Text ROLLBACK recovers
a faulted session. COMMIT/ROLLBACK without an open transaction gives CD04104; nested BEGIN gives
CK04004 and faults the transaction. Ready follows each Execute and Command. The language DIALECT lists spellings.

OQL INSERT creates externally keyed documents from VALUES pairs or SELECT output names and
reports the number inserted. META([alias]).id and .version read stored identity and version;
missing object members are omitted and explicit NULL members are stored. Duplicates fail the
whole statement with DocumentDuplicateKeyException (CD03012).

OQL UPSERT shares INSERT's grammar and validation, inserting an absent key or replacing its
whole document with a fresh version. Repeated keys fail atomically. It reports written-document
count; EXPLAIN UPSERT describes the VALUES or SELECT plan without writing.

OQL UPDATE collection [AS? alias] accepts SET assignments and/or UNSET property paths, optionally
filtered by WHERE. It reads every value from the pre-update document, creates missing intermediate
objects, preserves property order and reports the number matched with fresh versions. MISSING
removes named properties and becomes null in array elements. Shape and overlapping-target failures
abort the statement; EXPLAIN UPDATE includes its chosen access path without writing.

OQL ARRAY/FIRST comprehensions map one lexically scoped IN binding with optional WHEN filtering.
They compose with nested expressions, grouping, registered function arguments and RETURNING.
ARRAY omits mapped MISSING values; FIRST returns the first qualifying mapping or MISSING.
Both use ANY's input-unknown rules and check cancellation per element.

All four writes accept RETURNING named expressions or RAW/VALUE and return owned rows with
the affected count. DELETE returns its pre-image; INSERT/UPSERT/UPDATE return stored post-images.
Projection and serialization preflight run inside the transaction, and retained rows spend the
positive StatementMemoryBudget (64 MiB by default). Failure rolls back all statement writes.
The existing wire completion carries both counts without a capability flag.

OQL DELETE FROM collection [AS? alias] [WHERE predicate] reports the number deleted. It
reuses query index seeks, filters the statement snapshot before writing, and retains the
collection and its index definitions. EXPLAIN DELETE describes the access without writing.

OQL also creates and removes collections with `CREATE COLLECTION [IF NOT EXISTS] name` and
`DROP COLLECTION [IF EXISTS] name`. They share the C# collection operations' ownership rules,
run only in autocommit and return Success with affected count zero. `IF` remains usable as a name.

A failed journal or data fsync takes the database offline: every later operation is refused
with `DatabaseOfflineException` (`CD06102`) until `OpenDatabaseAsync` reopens it and recovery
decides the unconfirmed commit (#1243). `BufferPoolCapacity` (32 MiB), `CheckpointJournalSize`
(256 MiB) and `CheckpointInterval` (5 minutes) size the buffer pool and trigger checkpoints
(#1254); a failed undo is retried on a 100 ms backoff (#1226). See DESIGN.md, "Storage
operations".

```csharp
await using var engine = DocumentDatabaseEngine.Create("shop-documents", new());
var database = await engine.CreateDatabaseAsync("shop");
await using var session = await database.CreateSessionAsync();
var orders = await session.CreateCollectionAsync("orders");
await orders.PutAsync(session, "order/1", "{\"customer\":{\"name\":\"Ada\"},\"total\":42}"u8.ToArray());
await session.ExecuteAsync("CREATE INDEX by_total ON orders (total)");
var result = await session.ExecuteAsync("SELECT o.customer.name FROM orders o WHERE o.total >= 40");
```

`AddDocumentsEngine(name, engine => ...)` captures engine construction on the root
`IDatabaseApplicationBuilder` and returns that application builder. During Build,
the callback configures the sealed `DocumentDatabaseEngineBuilder`: its `Options` (copied at
build), the databases it declares (`AddDatabase(name, configure)`: opened or created by the build,
never dropped while declared, with the
[principals](../../Assimalign.Cohesion.Database.Security/docs/OVERVIEW.md#principals-of-a-database)
that may use them through a server), and deferred worker and server factories typed over
`DocumentDatabaseEngine`. The application owns the resulting
engine and its nested components. The model has no Hosting dependency. Standalone Create
remains available. All five built-in workers start with engine creation and stop when the
engine is disposed.

The engine, database, session, transaction, collection and builder are sealed types; the first
four are leaves of the area root's bases (`DatabaseEngine`, `DatabaseInstance`,
`DatabaseSession`, `DatabaseTransaction`), which own the shared lifecycle, the
explicit-transaction state machine and their checks, so the typed members need no casts
(concrete-types plan, phase 4; DESIGN.md, "Concrete types").

The engine references the Documents Language, Catalog, and Storage packages and
the shared Database root. [DESIGN.md](DESIGN.md) describes transaction ownership,
OQL semantics, and limits. The [language design](../../Assimalign.Cohesion.Database.Documents.Language/docs/DESIGN.md)
defines the supported grammar; the [storage design](DESIGN.md#storage-component)
defines the on-disk format. Compiled-schema provisioning remains outside this composition change.

`DocumentDatabaseEngine.CreateBuilder(name)` returns the same model builder for
standalone composition or the concrete hosting builder's build-aware engine
factory. This lets the consumer pass already resolved values and register nested
components while keeping the model package dependency-free.

## Session execution (#1576, 2026-10-16)

`DocumentDatabaseSession` derives from `DatabaseLanguageSession<DocumentQueryRequest>`. It offers typed
and text execution; a foreign-model request fails compilation. `DocumentQueryRequest` owns its typed
`Statement` and optional `Parameters` over the memberless `DatabaseRequest` root. Results
use the model-neutral `DatabaseResult` family. Lifecycle and explicit transactions remain
on `DatabaseSession`.


## Catalog component

The [internal catalog](DESIGN.md#model-component-boundaries) lives in `src/Internal/Catalog/`.
The model namespace exposes `DocumentConstraintViolationException` for UNIQUE index violations.

`DocumentCatalog` uses the
same `DocumentStorage` file set as document content. It stores collection
ownership, versioned document identities/content references, and secondary index definitions.
Its B+Trees come from `Database.Indexing`, and every data/index mutation joins the caller's
`TransactionContext` through `TransactionCoordinator`.

`DocumentCatalog.Open(storage, coordinator)` reads all metadata into memory and opens the persisted
physical trees. Lookups and listings answer from memory and read no page. A listing is in the order
of the ids. `DocumentCatalog.EnsureIndexFormat(storage)` checks, before the coordinator's recovery
scrub and without writing, that every persisted tree is in the B-tree page format this engine
reads, and throws `IndexFormatException` (`CK06101`) when one is not (#1194). Read methods
accept an explicit visibility snapshot. Mutation methods neither begin nor
commit the caller's transaction. The engine takes the logical database's exclusive writer lock,
rejects write conflicts and stale index definitions, and enforces schema ownership before calling
the catalog.

OQL `CREATE INDEX` and `DROP INDEX` manage scalar and DISTINCT array indexes.
Document writes maintain every visible index in the same transaction as the metadata.
`SearchIndexAsync` performs a B+Tree equality or range seek, or one seek for each value of a
list, and resolves only snapshot-visible document versions, ordered by ordinal identity.
See [DESIGN.md](DESIGN.md) for the format and the precise scalar/array posting semantics.


## Storage component

The engine keeps storage internal in `src/Internal/Storage/`. The
[model component boundaries](DESIGN.md#model-component-boundaries) govern its dependencies.

### Storage: Documents storage component

The component stores immutable UTF-8 JSON content as chunk
chains over `Database.Storage`. `Database.Transactions` supplies the shared logical coordinator,
version stamps, undo ledger, and recovery classification. The storage component has no dependency on the
document engine, Hosting or a serializer that discovers runtime types.

The engine writes chunks through `DocumentStorage.WriteContentAsync` and publishes the
returned `DocumentContentReference` in the catalog within the same transaction.
`ReadContent` validates integrity and returns the original
bytes. JSON objects, arrays, and scalar roots are supported, including mixed document shapes.

The engine validates the complete JSON value before it writes a chunk. Query evaluation
materializes documents in memory. The format allows up to `Int32.MaxValue` bytes per
document. Available memory can impose a smaller limit. See [DESIGN.md](DESIGN.md)
for the record format and recovery order.

Offline refusals and unconfirmed commits expose their existing model code through Diagnostics,
with unprefixed exception detail and the original cause. Failure tracing reads that carrier;
the server sends codes in structured diagnostic fields. See DESIGN, structured failure codes (#1350).

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

## Index history reclamation (#1195)

The version purge worker sweeps indexes in bounded batches. A separate worker visits leaves
that deletes fill with dead entries. Both respect old snapshots and return empty leaves and
empty ancestors to Storage. The root and the last leaf stay. A full leaf can make room for
an insert by removing safe entries. Unique inserts also prune the history of their key.


## Confirmed decode failures (#1372)

Storage's D1 seqlock confirms private record copies before models decode them. Malformed
copies cause a corruption exception with the page, slot and decoding cause. The version
store rejects records shorter than the 16-byte stamp header and retains failed undo
and prune work for retry.

Documents keeps the existing model refusal for a recognized unsupported catalog version;
its location is appended to the original format remedy. Current-format damage carries the
common corruption code. Both paths retain the original cause and refuse before recovery writes.

## Costed document access (#1527)

Competing scalar and composite index paths use bounded snapshot-visible entry probes. A rare
range can beat a common equality. Comparable complete inputs may intersect ordinal document
identities before reading JSON; full residual filtering, ordering, snapshot and mutation rules
remain intact. EXPLAIN names IndexSeek/IndexIntersection and labels entry estimates or bounds,
without executing the statement. There are no persisted statistics, ANALYZE command or format
changes. See DESIGN for probe budgets, eligibility thresholds and the limits of incomplete counts.

`d.path IN (...)` seeks an index for each value of its list. `META(d).id = value` and
`META(d).id IN (...)` read the named documents directly. The list may be written out, or come from
a parameter, an array or a subquery without outer references.
[DESIGN.md](DESIGN.md#lists-and-document-ids-2321-2322) describes the estimates and lists the
conditions that choose neither access. A range such as `META(d).id >= 'a' AND META(d).id < 'b'`
reads only that part of the collection.

A SELECT reads the documents of a collection one after the other and needs memory for its result,
not for the collection. LIMIT ends the read when the page is complete. When the rows have to be
sorted first, all documents are read and LIMIT keeps only the rows of the page. GROUP BY and
aggregates need memory for their groups. GROUP AS and windows keep all matching documents.
A subquery below EXISTS ends with its first row.
[DESIGN.md](DESIGN.md#reading-in-portions-and-ranges-of-ids-2323) lists what each statement keeps.
A SELECT that uses only the number, the ids or the versions of its documents, such as
`SELECT COUNT(*) FROM users`, [reads none of them](DESIGN.md#selects-that-the-catalog-answers).

The server options for all five models derive from `DatabaseServerOptions`.
Import `Assimalign.Cohesion.Database` for
[plain TCP and TLS listeners](../../Assimalign.Cohesion.Database.Tcp/docs/OVERVIEW.md).
Both `Listen` overloads return the concrete options type.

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

A statement outside an explicit transaction, or in one at READ COMMITTED, that finds a change another
transaction committed after its snapshot begins again by itself and works on the new state. A
function of the application that it calls can run twice then.

In a transaction at SNAPSHOT the write is refused with `DatabaseTransactionAbortedException` and
`CD04102`. The message names what changed: the document, the collection, its indexes or its
documents. Roll back and run the transaction again: the new attempt reads the new state.
[DESIGN.md](DESIGN.md#write-conflicts-1470) lists which change refuses which write.


## Shared validation message completion (#1470)

Engine option requirements and portable database-name refusal reasons, including their rule
text, resolve through each consuming model's generated internal resources. Valid name checks
still avoid resource lookup; the engine-description template is cached for construction.
Existing message text, parameter names, refused values and pre-I/O validation order remain
unchanged. No public API, error identity, SQLSTATE, storage or wire format, event or counter changes.
Local predicate guards remain with the policies they validate; reusable unconditional catalog
throws use exception-type extension members. Private cold comparison and location-attachment
paths retain their allocation and exception-identity behavior.

## Catalog failures

The engine reports catalog failures through `DatabaseException`. See the
[catalog diagnostics](DESIGN.md#direct-catalog-diagnostic-carriers) for codes and causes.

## Shared lifecycle diagnostic completion

Duplicate logical database/storage creation carries CK03001, whether the database is open or
represented only by its closed files. Ordinary logical absence remains the precise
DatabaseNotFoundException and carries CK03002. Each diagnostic has Error severity, the unchanged
unprefixed exception message and no statement span. Existing coded interrupted-creation failures
and original causes are retained. No ownership, file mutation, lifecycle ordering, format or
protocol message-kind change accompanies these diagnostics.

## Model failure producer completion

Session-state, result-row and model-specific refusals expose structured codes while preserving
their exception types and detail. The [producer table](DESIGN.md#model-failure-producer-completion)
lists each condition. Successful execution, transaction ownership, storage formats and wire
layouts are unchanged; the existing wire formatter includes an error code once.

## Debugger inspection (#1470)

Documents debugger views show stored metadata without evaluating queries, reading content or taking session snapshots.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

## Engine-registered document functions

Configure `builder.Functions.Add(...)` on the engine builder before Build. Native and application
scalars and aggregates use the same validated function family, and the built engine exposes its
frozen catalog through `DocumentDatabaseEngine.Functions`. Registrations are engine-wide and
case-insensitive; native names cannot be replaced. Typed scalar factories cover one through four
inputs, and the typed aggregate factory supplies a per-group seed, step and finish.

```csharp
var builder = DocumentDatabaseEngine.CreateBuilder("custom-documents");
builder.Functions.Add(DocumentScalarFunction.Create<string, string>(
    "slug", value => value.ToLowerInvariant()));
builder.Functions.Add(DocumentAggregateFunction.Create<decimal, decimal, decimal>(
    "total_value", () => 0m, (total, value) => total + value, total => total));
await using var engine = await builder.BuildAsync(CancellationToken.None);
```

Ordinary FromOql, session ExecuteAsync and remote Execute/Query calls bind names against that
engine automatically. DocumentValue preserves NULL and MISSING, and advanced implementations
derive from scalar/aggregate bases with protected cores. Function context supplies database,
statement cancellation and transaction clock. Callback faults carry CD05017 with their original
cause; native arithmetic codes, query planning, rollback, formats and wire layouts are preserved.
See [DESIGN.md](DESIGN.md#engine-registered-document-functions) for contracts and reference anchors.

Index backfill retains a bounded chunk and one document's extracted keys under
StatementMemoryBudget. UNIQUE validation walks the completed tree. DROP schedules exact owner
reclamation after old snapshots end; open discovers orphan owners from the recovered storage
directory without another full-page scan.
