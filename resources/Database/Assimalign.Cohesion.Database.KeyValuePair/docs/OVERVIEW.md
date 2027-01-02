# Assimalign.Cohesion.Database.KeyValuePair — Overview

## Wire contract ownership

`Assimalign.Cohesion.Database.KeyValuePair.Protocol` owns this model's wire messages, codecs, family singleton and transferred value shapes (6 public top-level types). Both engine and remote client reference that one assembly. Its public namespace and RootNamespace equal its project name. Engine requests, planning, catalog, storage and server lifecycle stay in `Assimalign.Cohesion.Database.KeyValuePair`. This extraction preserves wire bytes and validation; moved public types intentionally change namespace and assembly identity with no forwarders.


The key-value model engine: `KeyValueDatabaseEngine`, an ordered key space with
point operations (get/put/delete/exists), ordered range scans, and per-entry
etags for conditional writes — the second model engine on the shared database
kernel, and deliberately the kernel-generality proof (area DESIGN §3.10).

## Purpose

Derives sealed leaves from the area root's `DatabaseEngine`/`DatabaseInstance`/
`DatabaseExecutionSession<KeyValueRequest>`/`DatabaseTransaction`/`DatabaseServer` bases for the key-value
model (the concrete-first rule, `.claude/rules/database-area.md`) by composing the
shared kernel — storage
(pages/WAL/recovery), transactions (MVCC snapshots, lock manager), indexing
(B+Tree) — never re-implementing it. Keys and values are opaque byte sequences;
keys order by unsigned lexicographic byte comparison.

## Scope

- `KeyValueDatabaseEngine` and `KeyValueDatabaseEngineOptions` manage one storage
  per database. The lower-case directory under `RootPath` holds `keyvalue.dat`,
  `keyvalue.log` and `keyvalue.bak`. The data file contains entries, statistics,
  catalog records and the primary index. One pool and one journal serve all four.
  Without a root the engine retains the three streams in memory.
- `KeyValueDatabaseEngineBuilder` (from `CreateBuilder(name)` or
  `AddKeyValueEngine(name, ...)`) carries the options, declarations, servers
  and workers. Build opens or creates each `AddDatabase(name, configure)` declaration.
  The `KeyValueDatabaseBuilder` of the callback declares the
  [principals](../../Assimalign.Cohesion.Database.Security/docs/OVERVIEW.md#principals-of-a-database)
  that may use the database through a server.
  Only a declared create can restart or resume an interrupted creation. An
  ordinary open leaves it untouched. A declaration prevents dropping its database.
  `KeyValueDatabaseEngine.Create(name, options)` creates a standalone engine.
- `KeyValueDatabase` — the typed model surface (get/put/delete/exists/scan with
  etag-conditional writes); `KeyValueDatabaseSession` and
  `KeyValueDatabaseTransaction` are its typed session and explicit transaction.
- Explicit transactions: a failed command writes nothing and leaves the transaction
  active, so later commands stay inside it until the caller commits or rolls back. The
  exception is a storage, I/O or index failure (`CV06105`, or `CK06003` for corruption):
  it aborts the transaction, which then refuses commands and COMMIT with `CV04101` naming
  that cause until the caller rolls back (#1364). In autocommit the next command can run. A
  rollback can be repeated, and a started rollback always ends the transaction, even when
  its abort record or its undo fails (an undo that fails keeps the written keys locked until
  a retry completes it: about 100 ms later, then at doubling delays up to the maintenance
  interval, #1226; a failed journal write takes the database offline instead, #1252). A
  transaction the kernel ended under its
  caller refuses commands and COMMIT with `CV04101`. A rollback or a closed session ends
  the transaction even under a running command, which then fails and writes nothing; a
  commit while a command runs is refused.
- Sessions address exactly one database (A5). All five typed operations reject
  sessions from another database; text and typed requests execute only against
  the receiving session's database. Database/server administration stays on the
  host-owned engine and is absent from the command grammar.
- The typed request family (`KeyValueGetRequest`, `KeyValuePutRequest`,
  `KeyValueDeleteRequest`, `KeyValueWriteRequest`, `KeyValueExistsRequest`,
  `KeyValueScanRequest`, `KeyValueKeySpacesRequest`, `KeyValueFunctionRequest`) —
  the model's members of the shared `Database.Execution` request family.
  `KeyValueWriteRequest` holds puts and deletes of different keys, each with its own
  condition, that apply together or not at all.
- The text command grammar (`GET`/`PUT`/`DELETE`/`WRITE`/`EXISTS`/`SCAN`/`KEYSPACES`/`CALL`) — the contract
  in [COMMANDS.md](COMMANDS.md), parsed by the internal `ExecuteCommandTextAsync` wire entry so the
  wire protocol's Execute message serves the model with zero protocol changes.
- `KeyValueDatabaseServer` (+ `KeyValueDatabaseServerOptions`) — the model's
  wire-protocol server, carrying its own copy of the session machinery
  (servers are per-model and each model package owns its copy — owner decision
  2026-07-14; see DESIGN.md for the placement history). The login, the accept loop and
  the drain are shared source of the root.
- A failed journal or data fsync takes the database offline.
  Every later operation, in process and over the server, is refused with
  `DatabaseOfflineException` (`CV06102`) until `OpenDatabaseAsync` reopens it and recovery
  decides the unconfirmed commit (#1243); `OfflineDatabases` feeds health. `BufferPoolCapacity` (32 MiB), `CheckpointJournalSize` (256 MiB) and
  `CheckpointInterval` (5 minutes) size the pool and trigger checkpoints (#1254). See
  DESIGN.md, "Storage operations".
- Closing: a database its holder disposed is forgotten once the close ends, and
  `OpenDatabaseAsync` opens it again with its entries, in memory as on disk (owner decision 33).

## Dependencies

- `Assimalign.Cohesion.Database` — the area root (contracts + child-root rollup).
- `Assimalign.Cohesion.Database.KeyValuePair.Protocol` — independently shared wire contracts.
- `Assimalign.Cohesion.Connections` — the transport abstraction for the model server.
- This assembly includes the `KeyValueStorage` binding in `src/Internal/Storage/` and the catalog
  for index registrations and the entry-space format marker in `src/Internal/Catalog/`.
- `Assimalign.Cohesion.Database.Storage` / `.Types` / `.Indexing` — durability options,
  the shared tuple codec and B+Tree (direct references; the rest of the kernel arrives
  through the root).
- `Assimalign.Cohesion.Connections` — the transport listeners the model's
  wire-protocol server binds and accepts from (the server owns listener
  lifecycle once start is attempted).

## Usage

```csharp
var builder = KeyValueDatabaseEngine.CreateBuilder("app-kv"); // the engine name, written once
builder.Options.RootPath = "/var/lib/app/data";               // omit for in-memory
builder.AddDatabase("app");                                     // opened, or created, by the build

await using var engine = await builder.BuildAsync();
var database = await engine.OpenDatabaseAsync("app"); // a KeyValueDatabase, no cast
await using var session = await database.CreateSessionAsync();

var put = await database.PutAsync(session, key, value);
var entry = await database.GetAsync(session, key);
var swap = await database.PutAsync(session, key, updated,
    new KeyValuePutOptions { ExpectedETag = entry?.ETag });
```

See [DESIGN.md](DESIGN.md) for the architecture and the decisions behind it.

`KeyValueDatabaseServerOptions.Listener` takes an `IDuplexConnectionListener`, including TCP and InMemory listeners. The server owns accepted duplex connections and their protocol I/O.

The public session accepts typed `KeyValueRequest` commands only. Its command grammar is an
internal wire entry (`ExecuteCommandTextAsync`), with validation and refusals before parsing,
then execution through the public typed NVI. Results use `DatabaseResult` and
`DatabaseResultSet`; [COMMANDS.md](COMMANDS.md) defines the wire order and reporting.


## Catalog component

The catalog and its snapshot are internal to `Assimalign.Cohesion.Database.KeyValuePair`.
Only `KeyValueCatalogException` is public, under `src/Exceptions/` in the model namespace.
The [model component boundaries](DESIGN.md#model-component-boundaries) govern the component's dependencies.

### Catalog: KeyValuePair catalog overview

The engine loads one sealed `KeyValueCatalog` from a reserved chain of Data pages
in the database's storage.

#### Catalog: Purpose

Persists exactly what re-attaches a key-value database on open:

- **Index registrations** — the physical identity (object id, definition, root
  page id) of the database's primary key index, exported by the index manager and
  saved during bootstrap. The B-tree keeps its root page fixed, so nothing
  saves the registration again.
- **Entry-space format version** — format 5 covers entry records, the primary
  index tree and the fixed statistics record. The engine checks it before
  attaching the primary tree. Bootstrap commits the marker before registering the tree.

#### Catalog: Scope

Deliberately minimal — the key-value model has no schemas, tables, columns, or
constraints beyond key uniqueness (enforced by the primary index itself, not
described here). Deferred model features with catalog surface area when they land:
named key spaces, per-entry expiration (TTL) metadata.

#### Catalog: Dependencies

- `Assimalign.Cohesion.Database` — the area root (`DatabaseException` ancestry).
- `Assimalign.Cohesion.Database.Storage` through the local `src/Internal/Storage/` component
  for owner-scoped records and self-committing writes.
- `Assimalign.Cohesion.Database.Types` — the shared tuple codec records encode with.
- `Assimalign.Cohesion.Database.Indexing` — `BTreeIndexRegistration`.

#### Catalog: Usage

The engine opens the catalog internally. `KEYSPACES` returns a read-only view
of the implicit key space.


## Storage component

The engine keeps storage internal in `src/Internal/Storage/`. The
[model component boundaries](DESIGN.md#model-component-boundaries) govern its dependencies.

### Storage: KeyValuePair storage overview

The key-value model's storage binding: `KeyValueStorage`, the model-typed storage
file set (`StorageModel.KeyValue`) the key-value engine composes over the shared
`Database.Storage` kernel.

#### Storage: Purpose

`KeyValueStorage` derives from the kernel's `Storage` base. Entries follow the
key-space owner's chain. Statistics occupy the single slot on page 1. A catalog
adapter writes records with zero writer and deleter stamps under owner `1UL << 63`.

#### Storage: Scope

- The engine opens with `checkpointOnOpen: false` so recovery can classify
  writers before a checkpoint retires the earlier journal records.
- Entry encoding belongs to the model. The kernel owns physical pages, buffer
  pool, free-space map, journal and physical recovery.

#### Storage: Dependencies

- `Assimalign.Cohesion.Database.Storage` supplies pages, journal, recovery and record operations.
- `Assimalign.Cohesion.Database.Transactions` supplies the stamp width and checkpoint interlock.

#### Storage: Usage

The engine's in-memory and file-system strategies create and open `KeyValueStorage`.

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
copies report the existing corruption code with page and slot. The catalog retains
the cause in `KeyValueCatalogException`. Engine boundaries use the common corruption
exception. The shared version store rejects records shorter than its
16-byte stamp header and retains failed undo/prune work for retry. StorageCorruptionException
adds a record-scoped constructor and nullable SlotIndex. Formats and wire frames are unchanged.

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

Existing-storage refusal text comes from a generated resource, preserving its text and exception contract. Internal placement and private naming follow the coding rules; see [DESIGN.md](DESIGN.md).

## Direct catalog diagnostics

`KeyValueCatalogException.Diagnostics` is non-null and preserves the existing catalog error identities
without changing exception ancestry or message text. See [DESIGN.md](DESIGN.md#direct-catalog-diagnostic-carriers)
for producer codes and the legacy public-constructor contract.

## Shared lifecycle diagnostic completion

Duplicate logical database/storage creation carries CK03001, whether the database is open or
represented only by its closed files. Ordinary logical absence remains the precise
DatabaseNotFoundException and carries CK03002. Each diagnostic has Error severity, the unchanged
unprefixed exception message and no statement span. Existing coded interrupted-creation failures
and original causes are retained. No ownership, file mutation, lifecycle ordering, format or
protocol message-kind change accompanies these diagnostics.

Without a data file, an explicit create reports CV06106 for an empty directory or
only empty sidecars and CK06004 for journal or backup bytes or foreign entries.
A direct storage open reports CK06005 if the data file is absent. In-memory and file-backed
strategies share the same condition identities.

## Model failure producer completion

Session-state, result-row and model-specific refusals expose structured codes while preserving
their exception types and detail. The [producer table](DESIGN.md#model-failure-producer-completion)
lists each condition. Successful execution, transaction ownership, storage formats and wire
layouts are unchanged; the existing wire formatter includes an error code once.
Handshake refusal descriptions resolve through resources with their existing text and numeric
protocol error categories. Authentication/version negotiation and refusal control flow are unchanged.

## Debugger inspection (#1470)

Key-value debugger inspection uses stored metadata and existing public memory values without reading or copying their contents or evaluating session/storage operations.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

## Application scalar functions

Register stateless/thread-safe callbacks before build. The engine freezes the catalog before
I/O and shares it across its databases; direct `Create` registers none.

```csharp
var builder = KeyValueDatabaseEngine.CreateBuilder("app-functions");
builder.Functions.Add(KeyValueFunction.Create<long, long>("increment", value => value + 1));
builder.AddDatabase("app");
await using var engine = await builder.BuildAsync();
var database = await engine.OpenDatabaseAsync("app");
await using var session = await database.CreateSessionAsync();
await using var result = (DatabaseResultSet)await session.ExecuteAsync(
    new KeyValueFunctionRequest("increment", [41L]));
```

`KeyValueFunction.Create` supports statically compiled delegates with 0–4 primitive arguments;
subclass `KeyValueFunction` and override protected `InvokeCore` for another fixed arity.
The metadata uses exact native primitive types, not numeric widening. Strict NULL input skips
the callback; nullable delegates can explicitly opt into `CalledOnNullInput`. Trusted callbacks
can have external effects; the context supplies only database identity and cancellation.
Binary input/output buffers are detached. CALL uses existing Execute/result frames, returning
one nullable `value` column and one row. [COMMANDS.md](COMMANDS.md) defines overload ambiguity,
errors and parameter-only grammar. No built-in scalar library or aggregates are introduced.

Binary argument snapshots are deduplicated per request by original backing-buffer and range
identity, including repeated CALL references to one decoded parameter. Each unique input range
is copied once, and argument slots share that detached snapshot; equal bytes in independent
buffers and distinct slices remain separate. Thus owned payload bytes follow unique supplied
ranges plus the argument slots, rather than multiplying a payload by its alias count. Typed
`byte[]` delegate access still returns a defensive copy, and binary results remain detached.
No arity limit, message limit, public API, disk format or wire version is added by this ownership rule.

Every open checks primary-tree owner and registration shape before attachment or orphan cleanup. Cleanup enumerates bounded owner-directory batches, observes cancellation and checkpoint admission, and requires progress while pages remain.
