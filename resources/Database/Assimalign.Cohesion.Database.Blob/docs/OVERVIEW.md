# Blob database engine

## Wire contract ownership

`Assimalign.Cohesion.Database.Blob.Protocol` owns this model's wire messages, codecs, family singleton and transferred value shapes. Both engine and remote client reference that one assembly. Its public namespace and RootNamespace equal its project name. Engine requests, planning, catalog, storage and server lifecycle stay in `Assimalign.Cohesion.Database.Blob`. This extraction preserves wire bytes and validation; moved public types intentionally change namespace and assembly identity with no forwarders.


`Assimalign.Cohesion.Database.Blob` implements named databases, containers, and streamed
objects. Create an engine with `BlobDatabaseEngine.Create(name, options)`; a null `RootPath` selects memory,
and a path selects durable files. `AddBlobEngine(name, engine => ...)` captures
construction through the root `IDatabaseApplicationBuilder` and returns that builder.
At Build the callback configures the sealed `BlobDatabaseEngineBuilder`: its `Options` (copied at
build), the databases it declares with `AddDatabase(name, configure)`, each with its containers and
the [principals](../../Assimalign.Cohesion.Database.Security/docs/OVERVIEW.md#principals-of-a-database)
that may use it through a server, a server
from options (`AddServer(options => ...)`), and deferred
nested worker and server factories typed over `BlobDatabaseEngine`. The application owns the
resulting engine and its nested components. The feature has no Hosting reference.

```csharp
builder.Services.AddBlobEngine("BookstoreBlobEngine", engine =>
{
    engine.AddDatabase("OrdersBlob", database =>
    {
        database.AddContainer("OrdersBlobContainer1");
        database.AddContainer("OrdersBlobContainer2");
    });
});
```

The build opens or creates each declared database, stores its principals and provisions its
containers before the server
starts. Declared containers belong to the database's schema and are locked against runtime drop.
An existing container keeps its blobs when adopted. Removing a declaration releases its container
to ad hoc ownership and preserves its data.

```csharp
await using var engine = BlobDatabaseEngine.Create("media-blob", new() { RootPath = "data" });
var database = await engine.CreateDatabaseAsync("media");
await using var session = await database.CreateSessionAsync();
var container = await session.CreateContainerAsync("images");
await using (var upload = await container.OpenWriteAsync("cover", new() { ContentType = "image/png" }))
{
    await source.CopyToAsync(upload);
}
await using var download = await container.OpenReadAsync("cover");
await download.CopyToAsync(destination);
```

Successful upload disposal publishes the completed content atomically. Flush writes buffered
chunks but does not publish the object. Failed or cancelled uploads abort. Readers retain the
selected version until their streams close. Listings use catalog metadata and optional ordinal
name prefixes. Empty objects, replacements, checksums, and persisted timestamps are supported.

In-process container operations run on the session (`session.CreateContainerAsync`,
`GetContainerAsync`, `DropContainerAsync`, `GetContainersAsync`), and the containers they return
stay bound to that session. Disposing a database, directly or through
`session.Database`, closes it for every session; once the close ends the engine forgets it, and
`OpenDatabaseAsync` opens it again with its blobs, in memory as on disk (owner decision 33).

```csharp
await using var transaction = await session.BeginTransactionAsync();
var scopedContainer = await session.GetContainerAsync("images");
await using (var upload = await scopedContainer.OpenWriteAsync("cover"))
{
    await source.CopyToAsync(upload);
}
await transaction.CommitAsync();
```

Session operations use the active explicit transaction when present; otherwise each uses an
automatic transaction. Sessions write different blobs at the same time. A write of a blob that
another session's open transaction has written waits for that transaction to end, and so does the
drop of its container. Two explicit transactions that change the same blobs or containers in
different orders can wait for each other: one of them is then refused with
`DatabaseTransactionDeadlockException`, and the caller can run it again. An operation outside an
explicit transaction is never refused this way.
An operation that fails inside an explicit transaction aborts the whole transaction: the session
refuses further operations and BEGIN with `CB04001` until the caller rolls back, and a commit
fails without committing.
A failed journal or data fsync takes the database offline: every later operation, streams and
the server included, is refused with `DatabaseOfflineException` (`CB06002`) until
`OpenDatabaseAsync` reopens it and recovery decides the unconfirmed upload (#1243). While an
engine worker's work on a database keeps failing, the server refuses that database alone with
`CB06003` until the work succeeds or the engine gives up on the database
(`WorkerFailureWindow`, `WorkerFailureMinimumPasses`) and takes it offline.
`BufferPoolCapacity` (32 MiB), `CheckpointJournalSize` (256 MiB) and `CheckpointInterval`
(5 minutes) size the buffer pool and trigger checkpoints (#1254); a failed undo is retried on a
100 ms backoff (#1226). See DESIGN.md, "Storage operations".
Close each stream before starting another operation on the same session or committing.
Disposing a session aborts its pending work. Blob has no statement or query language:
`ExecuteAsync` rejects commands, including database switching and server administration.
Creating and dropping logical databases remains the host-side engine API.

The package also supplies `BlobDatabaseServer`, created with the engine and a
`BlobDatabaseServerOptions.Listener` implementing `IDuplexConnectionListener`. Call
`StartAsync` to bind and accept, then `StopAsync` to drain and terminally release the
listener. The composition root retains engine ownership. Startup binds each authenticated
session to one database; requests identify only containers and objects in that database.
The default authenticator trusts every principal; configure `Authenticator` or
`AcceptPasswords` for authenticated access.
Session limits, authentication deadlines, idle eviction, and bounded two-phase shutdown
are configurable. While a background worker fails on one database, the server refuses only that
database's handshakes and exchanges (`Unavailable`, `CB06003`) and serves the others; an
offline database is refused as offline (`CB06002`). Only a disposed engine, or one that has
failed as a whole (`DatabaseEngine.HasEngineWideFailure`), rejects every session, and a start
refused for that reason releases the listener and leaves the server stopped for good (owner
decision 42). A refused exchange, like every wire failure, ends the connection and aborts a
host-opened transaction first.

Blob.Protocol owns the Blob wire message family. Bind a `ProtocolChannel` to `BlobProtocol.Family`
at the Blob endpoint. `BlobReadMessage` and `BlobWriteMessage` identify an object;
`BlobProtocolTransfer.SendAsync` and `ReceiveAsync` copy its content using at most one 64 KiB
chunk in flight, with a receiver acknowledgement after each destination write. The helpers
accept non-seekable streams and unknown lengths. The caller supplies the shared handshake,
request dispatch, authentication, and upload publication when using the helpers directly.
The server supplies those responsibilities. The separate
[Blob.Client](../../Assimalign.Cohesion.Database.Blob.Client/docs/OVERVIEW.md) package provides
stream upload/download, typed delete and property operations, and blob and container listings over the shared
Database.Client connection. After validating the complete upload, the server acknowledges commit
of its own transaction or completion of the write in the host's open transaction. Cancellation,
disconnect, malformed completion, or engine failure before commit rolls back, preserving the
previous object. A connection loss after commit but before its acknowledgement leaves the caller
uncertain whether publication succeeded. Verify properties before retrying when that distinction
matters.

Dependencies are Connections, the Database root, Blob.Protocol, Database.Protocol,
Database.Storage, and Database.Transactions. Catalog and Storage are components in this assembly. The implementation targets .NET 11, Preview C#, and NativeAOT without
reflection or Microsoft.Extensions packages. It references no concrete transport. Transport
construction belongs to the composition root; security policy beyond the supplied authenticator,
replication, hosting integration, and compiled-schema provisioning remain outside this package.

See [DESIGN.md](DESIGN.md), the [storage format](DESIGN.md#storage-component),
and the [catalog format](DESIGN.md#catalog-component).

`BlobDatabaseEngine.CreateBuilder(name)` returns the same model builder for
standalone composition or the concrete hosting builder's build-aware engine
factory. This lets the consumer pass already resolved values and register nested
components while keeping the model package dependency-free.

The engine, database, session, transaction, server, container and builder are sealed types; the
first five are leaves of the area root's bases (`DatabaseEngine`, `DatabaseInstance`,
`DatabaseSession`, `DatabaseTransaction`, `DatabaseServer`), which own the shared lifecycle, the
explicit-transaction state machine and their checks, so the typed members need no casts
(concrete-types plan, phase 4; DESIGN.md, "Concrete types").

`BlobDatabaseServerOptions.Listener` takes an `IDuplexConnectionListener`, including TCP and InMemory listeners. The server owns accepted duplex connections and their protocol I/O.

## Session capability (#1576, 2026-10-16)

`BlobDatabaseSession` derives directly from `DatabaseSession` for lifecycle, state and
explicit transactions. Blob operations use its container API. It has no execute member
and inherits no unsupported query-language operation.


## Catalog component

The Catalog component is internal to `Assimalign.Cohesion.Database.Blob` and lives in `src/Internal/Catalog/`. The [model component boundaries](DESIGN.md#model-component-boundaries) govern its dependencies.

### Catalog: Blob catalog

The catalog persists the containers and blob metadata of one logical database. It depends on the Database
root for the ownership vocabulary, `BlobStorage` for record access, and the shared Storage and
Transactions kernels for durability and MVCC.

The engine opens `BlobCatalog` after the database coordinator has scrubbed recovered records. Container
records carry a stable identity, case-sensitive name, `DatabaseObjectOwner`, and optional owning
schema. Blob records carry the container identity, name, length, media type, entity tag,
creation/modification times, content checksum, and chunk-chain head.

The engine supplies a `TransactionContext` to every catalog mutation and a `TransactionSnapshot`
to every read. It acquires the model locks and owns commit or rollback. The catalog never commits
the supplied transaction. Its metadata shares the content storage and journal so publication
of a new head and its chunks has one logical commit decision.

Blob listing supports an ordinal prefix and reads metadata records only. Ownership enforcement
belongs to the Blob engine; the catalog can persist a directly marked schema-owned container
without introducing compiled-schema provisioning.

See [DESIGN.md](DESIGN.md) for the directory, format, and recovery rules.


## Storage component

The engine keeps storage internal in `src/Internal/Storage/`. The
[model component boundaries](DESIGN.md#model-component-boundaries) govern its dependencies.

### Storage: Blob storage

The component supplies chunk streams and the record
adapter used by the Blob engine and catalog. It references the shared
`Database.Storage` and `Database.Transactions` packages. Pages, page checksums,
free-space tracking, journal framing, physical recovery, locks, snapshots, and
logical recovery remain kernel responsibilities.

The engine creates or opens one `BlobStorage` file set. It binds the coordinator to
`WriteAheadJournal` and `Records` and runs recovery before accepting operations.
Catalog records and chunks share the file set and logical transaction. Metadata uses owner-zero pages, so catalog
listing does not scan blob content.

`OpenWrite` returns a forward-only stream holding one chunk buffer, and up to 16 chunks during a
write. Its completion callback receives the length, the CRC-32C, the chain head (zero while nothing
is stored) and the write of the last chunks. The callback runs that write in the bracket of the
metadata, which publishes both together, and takes the head of the chain from it.
`OpenRead` follows that reference one chunk at a time. An optional disposal callback keeps the
caller's snapshot pinned until the download closes.
Cancellation and failed uploads invoke the abort callback with the failure and cannot publish.

The [design](DESIGN.md) specifies the binary format and recovery invariants.

Offline refusals and unconfirmed commits expose their existing model code through Diagnostics,
with unprefixed exception detail and the original cause. Failure tracing reads that carrier;
the server sends codes in structured diagnostic fields. See DESIGN, structured failure codes (#1350).

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.


## Confirmed decode failures (#1372)

Storage's D1 seqlock confirms private record copies before models decode them. Malformed
copies report the existing corruption code with page and slot. Internal catalog operations retain
their model exception type and cause. Engine boundaries use the common corruption exception. The shared version store rejects records shorter than its
16-byte stamp header and retains failed undo/prune work for retry. StorageCorruptionException
adds a record-scoped constructor and nullable SlotIndex. Formats and wire frames are unchanged.

Unsupported blob catalog versions retain their existing model refusal and terminal wire behavior,
with page/slot context appended. Malformed current-format metadata uses located corruption.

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

## Blob diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.


## Write conflicts (#1470)

A write in an explicit transaction at `Snapshot` that finds a change another transaction committed
after its snapshot is refused with `DatabaseTransactionAbortedException` and `CB04002`. The message
names what changed: the blob, the container or its blobs. Roll back and run the transaction again:
the new attempt reads the new state. A write outside an explicit transaction, or in one at
`ReadCommitted`, waits for the other writer and then works on what it left.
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

## Internal convention maintenance

Internal conflict/resource helpers and private names follow the coding rules. See [DESIGN.md](DESIGN.md) for the Storage namespace, transfer behavior and error identities.

## Direct catalog diagnostics

`BlobCatalogException.Diagnostics` is non-null and preserves the existing catalog error identities
without changing exception ancestry or message text. See [DESIGN.md](DESIGN.md#direct-catalog-diagnostic-carriers)
for producer codes and the constructors that leave the collection empty.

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
Handshake refusal descriptions resolve through resources with their existing text and numeric
protocol error categories. Authentication/version negotiation and refusal control flow are unchanged.

## Debugger inspection (#1470)

Blob debugger views show safe stored metadata without reading streams, taking session snapshots or exposing content.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.
