# Cohesion Data Platform — Area Design

## Shared-source modules

Each `CohesionSharedSource` declaration selects one named subfolder of its owner's
`shared/` directory with required `Module` metadata. Database uses these compilation units:

| Owner | Module | Internal source compiled by consumers |
| --- | --- | --- |
| `Database` | `Engine` | Engine construction, declarations, file naming and worker machinery |
| `Database.Client` | `Diagnostics` | Client diagnostic snapshots |
| `Database.Execution` | `Parameters` | Parameter name and binding normalization |
| `Database.Graph.Protocol` | `Encoding` | Graph value encoding and local message contracts |
| `Database.Sql.Language` | `Types` | SQL type resolution, cast rules, persisted expression walks, type modifiers, namespace names and temporal readers |
| `Database.Sql.Schema` | `Defaults` | SQL default literal rendering |
| `Database.Sql.Schema` | `MigrationLowering` | Column definitions and ALTER operations for the schema script renderer |
| `Database.Storage` | `JournalFormat` | CRC-32C and the header slot layout and verifier, compiled into Storage and the five model engines. SQL, Documents and Blob check stored content with the first. Every engine tells from page 0 whether a creation finished with the second (#1744) |
| `Database.Transactions` | `RecordDirectory` | The versions of a catalog's named records in memory, for Blob and Documents |

Owners use their full `Assimalign.Cohesion.` project names in declarations. The Database SDK
selects `Types` and `Defaults` for extraction. It gets migration statements from
`SqlSchemaMigrationPlanner.PlanForScript`. The SQL engine consumes `Types` and
no schema-owned module. The dependency guards also apply to shared sources.

## Remote client and model wire ownership

The five independently consumable Database.Sql.Protocol, Graph.Protocol, Documents.Protocol,
KeyValuePair.Protocol and Blob.Protocol assemblies own the model messages, family singletons,
codecs and transferred values. Each engine references its Protocol sibling. Each remote client
references that sibling plus shared Database.Client, Protocol, Types and Connections.
Documents.Client additionally references model-neutral Execution. Database.Client itself
references Protocol, Types and Connections. Cache.Client remains an empty placeholder.

The arrows show the contract ownership shared by the two peers:

```mermaid
flowchart LR
    Engine["Model engine"] --> Wire["Model.Protocol"]
    Client["Model.Client"] --> Wire
    Client --> Core["Database.Client"]
    Core --> Shared["Database.Protocol / Types"]
    Wire --> Shared
```

Graph's public GraphValueCodec facade lives only in Graph.Protocol. Its stateless internal
encoding algorithm is linked explicitly into both assemblies, with local immutable resource
messages and no linked family singleton or event source. Documents' JSON/wire helpers and Blob's
payload helper live with their codecs. Catalog, storage, requests, planners and servers remain engines.

The five sealed clients derive from `DatabaseClient`. Each supplies its message family and takes
a sealed `DatabaseClientOptions` subclass with the settings and transport factory. SQL and
Key-Value also accept an observer. The base validates the options and owns the pool. Each call
to `ConnectAsync` returns a fresh model connection derived from `DatabaseConnection`. Only the
authenticated session is pooled. The connection keeps its handshake metadata after disposal.
Disposal returns a healthy session and abort discards it. Both join an active exchange and
repeated calls wait for the first return.

The model connections expose typed operations. Protected, non-virtual methods on
`DatabaseConnection` run the exchanges that implement them. A client for an application protocol
can derive from the same bases and supply its own exchanges.

One `catch (DatabaseClientException)` covers connection text errors and all five models.
Each client creates its own sealed exception, even when the shared code detects the failure.
The base stores the protocol `Code` and a non-null, read-only `Diagnostics` snapshot ordered by
source offset with unlocated entries last. The direct inner exception is the underlying cause,
when available. SQL and Key-Value also expose `Kind` and `ConnectionUsable`. Engine exceptions
derive separately from `DatabaseException`.

COHDBCLIENT001 rejects model and shared engine dependencies from every shipped Database client,
first by evaluated project references (including build-order-only references), then by actual
resolved assembly identity. Only repository-relative tests/examples/samples/fixtures path segments
exempt harnesses. Embedded intentionally composes engines and lies outside the rule's
client-name scope. The client-only sample checks the reference closure before trim/AOT publishing.

**Owner:** Chase Crawford · **Scope:** everything under `resources/Database/`, plus the `Assimalign.Cohesion.Sdk.Database` build tooling under `sdks/` and the `App.Database` framework family.

This document records the architecture, requirements and design decisions of the multi-model OLTP database.
GitHub Project #13 tracks sequencing in its Priority and Wave fields. The issue bodies describe each step.

---

## 1. What we are building

### Provisioning state and Build cancellation (decision 49a)

A model publishes an immutable, nullable
`DatabaseProvisioningProgress` snapshot as `DatabaseInstance.Provisioning` through the protected
`SetProvisioningProgress` method. Its vocabulary is operation,
object name, position/total, running state, optional processed/total rows, failure code
and model-supplied detail. It carries no SQL executor or schema interface. Hosting can
report Degraded during a physical SQL table rewrite.

The schema add-on records automatic revisions in `dbo.__cohesion_schema`. It evaluates any return
to an earlier declaration against the last applied record with the usual destructive-change
gate. Verify compares the declaration with that record. The SQL catalog stores a script receipt in a kind-12
header and ordered continuations. The catalog commits all changes to a receipt together.
An invalid chain reports CS06059. A different format reports CS06041 before mutation.

Provisioning.Detail retains full detail. Hosting event and health detail are capped at
4,096 UTF-16 code units including ellipsis, without splitting surrogate pairs.

A schema supplier can create `dbo.__cohesion_changes` before the transition script.
With a change log the log supplier checks the declaration in memory and supplies
the scripts. An older release ordinarily leaves newer change sets in place.
Both modes refuse a gap if a change declared without `RunOnChange()` first
ran after an omitted change. A repeatable view can first run later on a
fresh installation.
With [rollback enabled](../../../resources/Database/Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/DESIGN.md#rolling-back),
Apply replays the execution history and proposed changes in memory.
It resupplies the original scripts for the engine to check against its receipts
before running stored SQL in reverse execution order. Statements commit independently. Reopening
with the same declaration resumes at the first uncommitted statement. The checkpoint worker
visits the registered database while the script runs.

`StorageOfflineCause.ProvisioningFailure` identifies a post-commit
in-memory publication fault; `RecoveryInterrupted` fences a canceled recovery from shutdown writes.
Storage-safety failures still take the database offline: a journal write or flush whose
outcome is unknown, an unconfirmed commit wait, a durable data-flush failure, and the
engine-wide write-back and checkpoint policies (owner confirmation, 2026-11-02).

The root `IDatabaseApplicationBuilder.Build()` stays parameterless, as O34 specifies for all 18
areas (owner decision 76, 2026-10-11). The concrete hosting builder retains
`Build(CancellationToken cancellationToken = default)`, and its explicit interface member forwards
with no token. `DatabaseApplication.CreateBuilder` returns that concrete builder to `Program.cs`.
The token remains exposed to factories on `IDatabaseApplicationContext.BuildCancellationToken`;
SQL's composition passes it to its Build.
The runtime host shutdown lifecycle starts later, so the application caller supplies the token
when it needs shutdown during construction. This adds no model reference to Hosting, new public
interface, friend assembly grant, capability flag, or implementation-only public bridge.

A **multi-model OLTP database platform**: five independent database engines — **SQL**, **Documents**, **Graph**, **Blob**, and **KeyValuePair** — that share one durable kernel (storage, write-ahead logging, transactions, indexing) while keeping model semantics explicit and separate. Inspirations: PostgreSQL (relational engine discipline, MVCC, WAL), RavenDB (document model, embedded + server duality), Neo4j (native graph storage and traversal).

The platform runs in two modes, matching Cohesion's identity:

- **Out-of-process:** a standalone database server hosted by `Database.Hosting` (a `Host<TContext>` composition), fronted by the wire protocol server.
- **In-process (embedded):** an engine linked directly into an application process — no server, no wire protocol, same engines, same ACID guarantees. `Database.Embedded` is the facade for this mode, and it is a first-class deliverable: the Database area is the **data layer for the rest of the Cohesion platform** (R10) — resources like ConfigurationStore, SecretStore, Scheduler, and the hubs embed engines for their own state rather than depending on a separate database service.

## 2. Requirements

### 2.1 Platform requirements (all models)

| # | Requirement | Where it lands |
|---|---|---|
| R1 | **ACID compliance for every model.** Atomicity and durability via WAL + recovery; isolation via MVCC snapshots with pessimistic locks where required; consistency via per-model constraint enforcement. | `Database.Storage` (WAL, recovery), `Database.Transactions` (MVCC, locks, isolation levels), per-model catalogs (constraints) |
| R2 | **Every model has its own independent engine.** One `DatabaseEngine` leaf per model (`SqlDatabaseEngine`, `DocumentDatabaseEngine`, `GraphDatabaseEngine`, `BlobDatabaseEngine`, `KeyValueDatabaseEngine`). Engines compose kernel subsystems internally; no engine depends on another engine. | `Database.{Model}` root projects |
| R3 | **Every model builds on the shared kernel.** Storage, journaling, transactions, and indexing are reused, never duplicated per model. A model may bring a model-specific storage *layout* (e.g. graph adjacency pages) but it lives on the shared page/WAL substrate. | [Kernel projects](#32-the-kernel) |
| R4 | **Hosting via `libraries/Hosting`.** The database host is a `Host<DatabaseApplicationContext>` whose composed services follow the per-service execution menu: each wire-protocol endpoint is adapted directly to `IHostService`, so its `StartAsync` bind must complete before the host reports `Started`. Provisioning is the model's: a SQL engine's build provisions the databases its builder declares before it returns, inside application `Build()`, and servers start only when the application starts, so provisioning precedes accept with no schema knowledge in Hosting (owner decision 49 of 2026-10-09; until B1 it was an additional host service). Additional services start before servers; concurrent lifecycle options are rejected and post-build mutation cannot weaken that order. No second lifecycle model. The Lane-H dedicated-thread guardrail (WAL flush and page write-back on dedicated threads, immune to pool starvation) is satisfied *inside the engine* — the engine spawns and owns those threads for its whole life (2026-07-13; engines are data machines, see §3.5). | `Database.Hosting` (composition and admin health), model engine builders (provisioning), engines (durability threads) |
| R5 | **Managed resources wait for the new application model.** The application model is being rebuilt under [`fabric/`](../../../fabric/README.md). | none until the new design |
| R6 | **NativeAOT throughout.** No reflection-based serialization, no runtime codegen, no plugin discovery via `Assembly.LoadFrom`. Model engines are composed statically. | all projects (`IsAotCompatible=true`) |
| R10 | **The platform data layer.** Every other Cohesion resource can use this area as its data layer. That mandates the **engine self-sufficiency principle**: an engine owns its internal background workers (WAL flush, checkpoint, version pruning) whether embedded or hosted, so `Database.Hosting` is composition-only and `Database.Embedded` is thin. Cross-resource packaging rides the `CohesionPrivateProjectReference` + `CohesionFrameworkPrivateAssembly` pattern when a resource hides its data layer from consumers. | `Database.Embedded` (facade, shipped), every engine (#862) |
| R11 | **Enterprise readiness.** Beyond correctness: encryption at rest keyed by the platform key ring (#861, consuming `Security.DataProtection` #774), per-model authorization (#177 …), quotas/tenancy/audit (#167), backup/restore with version compatibility (#161, PITR via WAL archiving as the follow-on), health/readiness/diagnostics (#168, delivered by #973). Security and governance run in parallel with engine work, not after it (roadmap feature-ordering rule). | kernel + governance features |

### 2.2 Tooling requirements (Database SDK)

| # | Requirement | Where it lands |
|---|---|---|
| R7 | **Database projects.** A consumer creates an executable using `Assimalign.Cohesion.Sdk.Database`. Its C# entry point declares each database using `AddDatabase(name, configure)` or a `SqlSchema.Create` or `Compile` factory. The [schema compiler](../../../resources/Database/Assimalign.Cohesion.Database.Sql.Schema/docs/DESIGN.md#document-and-identity) combines the named schemas, tables, constraints, indexes and domains into one v14 document per database. SDK extraction passes the same declaration to that compiler and writes `$(IntermediateOutputPath)cohesion/database/<database>.schema.json` and `.schema.sha256`. It reports unreadable builder uses with `COHDBSDK108`. Other models own their vocabulary. | `Database.Sql.Schema` and `Sdk.Database` targets/Tasks |
| R8 | **Migrations as a build tool.** The Database SDK compares one declared database's compiled schema with its latest ordinal baseline under `Migrations/<database>/`. `CohesionDatabaseName` is optional for a single database. The SDK file and the migrations add-on use the same ordered DDL and destructive-change policy. Each statement commits independently. The add-on tracks schema revisions and uses script receipts to resume after the committed prefix. | `Sdk.Database` Tasks, `Database.Sql.Schema`, `Database.Sql.Schema.Migrations` and the `Database.Sql` script runner |
| R9 | **Model-specific build tools, loaded by model.** The SDK inspects `$(CohesionDatabaseModel)` on the consumer project and selects from explicit static imports (`Sdk.Database.Sql.targets`, `Sdk.Database.KeyValuePair.targets`). SQL compiles schema artifacts and generates migrations. KeyValuePair compilation and migration generation fail explicitly until that model supplies its own schema package and catalog/statement surface. Static allowlisted MSBuild imports — no consumer-controlled path or runtime plugin loading — keep this AOT-clean. | `sdks/Assimalign.Cohesion.Sdk.Database/Targets/` |

### 2.3 Explicit non-goals (for the MVP)

- **Replication, distributed consensus and sharding** are outside the single-node design. Single-leader log shipping over the journal is the intended first form of replication, and it gets its own design when it is built. Raft-style clustering is out of scope until the engines are durable and correct on one node.
- **No cross-model queries.** A query runs against one database in one engine. Multi-model joins are a product decision for later, not an engine seam to pre-build.
- **Cache** is deferred. The Cache projects are placeholders.
- **Serializable isolation** is unsupported. All five model sessions reject `IsolationLevel.Serializable`.
- **Object mapping** is deferred until near the end of the Database program.

### 2.4 Standing design principles (owner direction, 2026-07-14)

These are permanent commitments, not MVP scoping — features that contradict them need the owner's explicit sign-off, not a convenient exception.

- **Public abstractions receive explicit design review.** Changes to shared contracts follow the [Database API rules](../../../.claude/rules/database-area.md#where-interfaces-survive).
- **Code-first is the prime directive.** Application code declares databases on the model engine builder. Database creation and removal belong to the engine API. Wire clients connect to an existing database and have no database-management verbs.
- **The database is the maximal scope of a statement.** Statements and commands run only in the session's database. No model exposes server or cluster administration through its query or command surface. This boundary keeps application queries independent of reporting databases on the same server.
- **Each language opts into its clauses.** SQL, OQL and GQL each declare a `QueryLanguageProfile`. The lexer can recognize a keyword even when the parser reports its clause as unsupported (`CK00001`). The three engines test every advertised clause against a live database.
- **Schema ownership protects definitions.** SQL rejects direct ad-hoc changes to schema-owned definitions. Documents refuses drops and index changes on schema-owned collections. Graph protects the node types, edge types, indexes and constraints owned by a database declaration. Blob refuses to drop schema-owned containers. KeyValuePair has one implicit key space and no schema owner.
- **Catalog discovery is database-scoped.** SQL exposes read-only [system views](../../../resources/Database/Assimalign.Cohesion.Database.Sql.Language/docs/DIALECT.md#system-view-matrix-c1) in `INFORMATION_SCHEMA` for standard metadata and `COHESION_SCHEMA` for engine-specific metadata such as indexes and ownership.
- **Identity is database-scoped.** Authentication and authorization attach to the database, not the server — there are no server-level principals granted across databases. The rejected pattern is the SQL Server-style login-vs-user split: a second principal directory layered on top of the real one, managed forever in parallel. The wire startup already binds `(database, principal)` in one handshake — that is deliberate and stays. An authenticator proves who a caller is, and the caller's role (owner, writer or reader) counts in the session's database only. That role comes from the principals that the database stores ([Principals stored in a database](../../../resources/Database/Assimalign.Cohesion.Database/docs/DESIGN.md#principals-stored-in-a-database)). A principal stands for a subject or a group of an outside issuer, or has a password that this database alone knows ([Passwords of principals](../../../resources/Database/Assimalign.Cohesion.Database/docs/DESIGN.md#passwords-of-principals)). So no directory of logins lies above the databases.
- **External integration happens through explicit hooks, not shared databases.** Warehouses, ETL, and reporting tools will integrate by tapping purpose-built engine seams (future direction: change-feed/CDC-style hooks on the engines) — never by pointing analytical workloads at operational databases. The hooks are the sanctioned path that keeps the separation principle real when integration pressure arrives. (Future epic; no contracts pre-built.)

## 3. Architecture

### 3.1 Layering

Model engines and clients share wire contracts and the kernel. Arrows mean "references"; the runtime composes engines through the root seam.

```mermaid
flowchart TD
    Runtime["Database.Hosting"] --> Root["Database — area root"]
    Root --> Kernel["Storage, Transactions, Indexing, Types, Text, Language, Execution, Protocol, Security"]
    Model["Sql, Documents, Graph, Blob, KeyValuePair: engine, server, Catalog, Storage"] --> Root
    Model --> Wire["Model.Protocol"]
    Client["Model.Client"] --> Wire
    Client --> SharedClient["Database.Client"]
    SharedClient --> SharedWire["Database.Protocol / Types / Connections"]
```

Dependency direction is strictly downward. Model engines depend on kernel projects; kernel projects never depend on a model. The shared service surface (`Database.Client`) depends on shared Protocol, Types and Connections and is model-agnostic; each typed client references its model Protocol. Each model's wire-protocol server lives in its engine package, derives from the root's `DatabaseServer` base, and carries its **own copy** of the server machinery (per-model duplication, owner decision 2026-07-14 — decision log).

**The root rolls up the child roots** (2026-07-13 inversion — decision log). `Assimalign.Cohesion.Database` references its ten child roots — `Types`, `Text`, `Spatial`, `Language`, `Storage`, `Transactions`, `Execution`, `Indexing`, `Protocol`, `Security` (the `Governance` placeholder was deleted with #1257) — and **no child root references the root**. A database has a vast base-component surface; the child roots break it out for separation of concerns and testability, and stay independently consumable precisely because the arrow points root → child. Child-to-child references are fine (`Transactions → Storage`, `Execution → Types`, `Language → Types`); each child owns its own vocabulary (`ProtocolVersion` in `Protocol`, `TransactionId`/`TransactionState` in `Transactions`) and its own exception root (`StorageException`, `ProtocolException`, `TransactionAbortedException`, `IndexException`, … inherit `Exception` directly — `DatabaseException` covers the root and everything built *above* it). `Database.Indexing` joined the child roots on 2026-07-13 (owner direction) once its only root coupling — `DatabaseException` ancestry — was re-rooted onto its own `IndexException`.

### 3.2 The kernel

- **`Database`** — the public area root: the abstract bases of the concrete-first rule (`DatabaseEngine`, `DatabaseInstance`, `DatabaseSession`, `DatabaseExecutionSession<TRequest>`, `DatabaseLanguageSession<TRequest>`, `DatabaseTransaction`, `DatabaseServer`, `DatabaseServerSession`, `DatabaseEngineWorker`; added beside the interfaces in phase 3 of the concrete-types plan, #1259, which phase 6, #1262, deleted), the kept composition seams (`IDatabaseApplication`, `IDatabaseApplicationBuilder`, `IDatabaseApplicationContext`), `DatabaseException`, `DatabaseNotFoundException`, `DatabaseName`, lifecycle enums, and the `DatabaseObjectOwner`/`DatabaseObjectLockedException` ownership contract four model catalogs persist. It holds no schema type and `DatabaseInstance` has no capability member (owner decisions 50 and 51 of 2026-10-09). It rolls up the child roots so their common vocabulary arrives transitively. A shape that differs by model belongs in that model family, never here. SQL and the SDK Tasks share [Database.Sql.Schema](../../../resources/Database/Assimalign.Cohesion.Database.Sql.Schema/docs/DESIGN.md) for relational declarations, compilation, serialization and migration planning.
- **`Database.Storage`** — the physical layer: slotted pages, buffer pool with pin/evict, free-space map, journal (WAL) streams, backup/recovery seams. The buffer pool verifies each page's CRC-32C on load and stamps it on write-back. [Recovery](../../../resources/Database/Assimalign.Cohesion.Database.Storage/docs/DESIGN.md#recovery-replay-rules) replays full page images and committed changes from the journal. Durability policy (fsync cadence, group commit) is an engine-level option surfaced through storage. Data pages carry an owner tag driving **per-owner record chains** (2026-07-14): owner-scoped inserts, iteration, and transactional chain release, so a model's "scan one object" costs O(object) instead of O(storage) — the SQL engine keys chains by table object id.
- **`Database.Transactions`** — the transaction kernel with `TransactionManager` (begin/commit/rollback under an `IsolationLevel`; sealed, composed per database by `TransactionCoordinator`), `TransactionSnapshot` (MVCC visibility: xmin/xmax/active-set), `LockManager` (shared/update/exclusive + intent modes, deadlock detection), and an internal transaction log (the seam that binds transaction lifecycle to the WAL). `TransactionId` identifies a transaction. `TransactionSequence` orders versions for MVCC.
- **`Database.Indexing`** provides order-preserving byte-comparable `IndexKey` encoding,
  `BTreeIndex` (point/range search, insert/delete), `BTreeCursor` streaming iteration, compressed,
  stamped posting lists with per-document length and physical ranking counters (#1626), built on
  shared pages so index updates ride the same WAL/transaction path as data. B+Tree inserts and
  deletes take the writer's `TransactionContext`. In B-tree page format 4 a leaf entry can carry a
  payload, up to a whole row, and a step. Open refuses other formats (#1809). Every SQL, Documents,
  Graph and KeyValuePair index has a separate physical page owner in Storage's resident structure
  directory (#1808). SQL, Documents and Graph DROP INDEX reclaim exactly their owner after the last
  reader snapshot. Bounded builds charge their workspace. SQL format 57 uses registration kind 3,
  table extension 10 and the index extensions 4 (B-tree), 5 (full-text), 6 (spatial), 7 (clustered)
  and 8 (row numbers). Documents uses index format 8 and KeyValuePair uses entry format 5. All
  models require storage and journal format 7. Documents uses the same package for OQL `CREATE
  INDEX`/`DROP INDEX`, transactional write-path maintenance, planner seeks, and recovery. Graph
  adjacency lookups and the KV primary structure follow the same seams.
- **`Database.Types`** — the shared scalar type system: type identity, comparison/collation, binary encoding. Anything that ends up inside an `IndexKey` or a stored value goes through here so ordering is consistent across models.
  It also owns `DatabaseVector`, a dense value with 1 through 16,000 finite binary32 components and a byte-comparable encoding. Indexing supplies four distance definitions, a bounded exact nearest-neighbor scan and a versioned, page-backed HNSW graph for up to 2,000 coordinates (#1627). Models admit vectors only when their own storage and query contracts support them.
- **`Database.Types.Spatial`** depends only on Types and supplies planar operations on geometry, great-circle relations on geography and measurements on a sphere of a specified radius or the WGS84 spheroid. It supplies Hilbert cell keys, candidate ranges and exact nearest-neighbour search for a model-owned B-tree. See the [Spatial design](../../../resources/Database/Assimalign.Cohesion.Database.Types.Spatial/docs/DESIGN.md). The area root aggregates Spatial. SQL accepts spatial columns and parameters through the shared value codecs. Compiled SQL schemas still reject spatial declarations.
- **`Database.Types.Text`** owns versioned `simple` and `english` analysis, immutable vectors and queries, PostgreSQL and Lucene-subset query readers, matching and document-local ranking. The Database root aggregates Text, whose sole shipped dependency is Types. Tokenizer, Unicode folding, stop-list or stemmer output changes require an analyzer version bump and index refusal or rebuild. Future model consumers own translation of its `TextException` codes.
- **`Database.Execution`** — the model-agnostic request/result vocabulary: a memberless `DatabaseRequest`, the `DatabaseResult` family and result streaming. `DatabaseRow` owns the ordinal contract: an out-of-range ordinal throws from the base, and `IsMissing` checks its capability first. It references only `Database.Types`. Plans and operators stay in each model engine; the unused shared pipeline this project once carried was deleted with #1257.
- **`Database.Language`** — shared lexer/parser infrastructure and diagnostic production for model languages; the diagnostic value types live in `Database.Types`.


**Execution capabilities (owner decisions D1, D6–D8, D13 and D14, 2026-10-16, #1576).**
The root session owns Open/Closed state and explicit transactions. Fault state belongs to
the transaction. `DatabaseExecutionSession<TRequest>` serves Sql,
Documents, Graph and KeyValuePair; `DatabaseLanguageSession<TRequest>` adds text execution
for the three language models. Blob derives directly from `DatabaseSession`. These bases
live in the root assembly and constrain requests to the memberless `DatabaseRequest`.
Each language request owns its typed statement and parameters. KeyValuePair's command
grammar is an internal wire entry. Foreign-model requests fail compilation; a plain root
session has no execute member. Tracing identifies a typed request by its runtime type (D5).
`Database.Types` owns shared diagnostics (D2). Execution owns the memberless request and
the `Database`-prefixed result family (D3–D4). Its [row contract](../../../resources/Database/Assimalign.Cohesion.Database.Execution/docs/DESIGN.md#row-access-contract-1264)
and result diagnostics implement the follow-up work originally reserved by D9–D10.

### 3.3 Model engines

Each model owns a `DatabaseEngine` and a `DatabaseInstance` subclass. The engine provides
`Create(name, options)` and `CreateBuilder(name)`. The [Database type rules](../../../.claude/rules/database-area.md#type-shape)
govern these public types.

| Model | Database type | Shape | Language |
|---|---|---|---|
| SQL | `SqlDatabase` | tables/schemas/views over row-oriented slotted pages | [SQL statement matrix](../../../resources/Database/Assimalign.Cohesion.Database.Sql.Language/docs/DIALECT.md#statement-matrix) |
| Documents | `DocumentDatabase` | named collections of versioned documents (`DocumentCollection`) | [OQL clauses](../../../resources/Database/Assimalign.Cohesion.Database.Documents.Language/docs/DESIGN.md#supported-clause-matrix) |
| Graph | `GraphDatabase` | property graph: nodes, typed directed relationships, traversal; trigram text indexes for ordinal string predicates, with stored-value recheck (introduced in catalog v4, #1644) | [ISO/IEC 39075:2024 GQL subset](../../../resources/Database/Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#supported-clause-matrix) |
| Blob | `BlobDatabase` | containers of streamed large objects (`BlobContainer`) + metadata catalog | [Container API](../../../resources/Database/Assimalign.Cohesion.Database.Blob/docs/DESIGN.md#sessions-concurrency-and-ownership) |
| KeyValuePair | `KeyValueDatabase` | one ordered key space, point and range operations | [Typed requests and wire commands](../../../resources/Database/Assimalign.Cohesion.Database.KeyValuePair/docs/DESIGN.md#typed-execution-and-the-wire-command-grammar) |

Each of the five model assemblies keeps its catalog and storage internal.
`src/Internal/Catalog/` holds metadata and `src/Internal/Storage/` defines the
model's record layout on the shared kernel. Both use the model namespace plus
`.Internal`.

KeyValuePair keeps index registrations and its entry-space
format marker in the catalog. SQL and KeyValuePair expose `SqlCatalogException` and
`KeyValueCatalogException` in their model namespaces. Documents exposes
`DocumentConstraintViolationException`. Graph sessions use GQL statements to declare and inspect the schema.

The dependency direction is engine → Catalog → Storage → shared kernel. Storage
must use no catalog or engine types, and the catalog must use no engine types.
Each model tests the resolved symbols of its actual compiler inputs with Roslyn,
including the catalog exceptions in the catalog layer. Generated resource accessors
and assembly metadata are common infrastructure. `.Language` (where implemented),
`.Client`, SQL `.Schema` and optional `.Tcp` are separate projects.
`Database.Embedded` is the in-process consumption facade for the platform data layer (R10).

#### Database names and their files (#1392)

`DatabaseName` compares ordinally, ignoring case, so `sales` and `SALES` name one database. Every model maps a name to its files through `DatabaseFileNames`. Each engine compiles the rule in `Database.Types/shared/DatabaseNames` and the storage mapping in `Database/shared/Engine`.

- **One name rule, the same on every OS.** A name is 1 to 128 characters, each an ASCII letter, digit, `_`, `-` or `.`. It does not start or end with a dot or hold two dots in a row. The part before its first dot is not a Windows device name (`CON`, `PRN`, `AUX`, `NUL`, `COM0`–`COM9`, `LPT0`–`LPT9`, in any case). A fixed set makes a valid name valid everywhere and a legal directory name everywhere. The extra characters (`_`, `-`, `.`), the length and the dot placement follow RavenDB (`src/Raven.Client/Util/ResourceNameValidator.cs:12-25`, `Constants.cs:443`). The letters and digits narrow RavenDB's, which are any Unicode letter or digit (`char.IsLetterOrDigit`, `ResourceNameValidator.cs:118`), to ASCII, which is what makes lower-casing safe (next point). Every engine checks the rule in its create, open and drop cores, and every engine builder checks it when a database is declared. The client, IDE database tool, SQL schema library and SDK compile the same rule and messages. A startup frame negotiates its version and checks engine availability before validating the name and authenticating. An invalid name gets the rule and the specific reason in the engine refusal, the server's `DatabaseNotFound` response and the SDK's `COHDBSDK102` diagnostic. Hosting delegates declarations to engine builders. Its catalog-mutation commands were retired with #1759.
- **The directory is the invariant lower case of the name.** `GetDirectory(root, name)` is `root/` plus `name.ToLowerInvariant()`. Because the rule admits ASCII only, lower-case equality is exactly `DatabaseName` equality: equal names share one directory on every OS, unequal names never share one, and no culture (Turkish I) or Unicode folding (`ſ`, the Kelvin sign) can merge two names. Neo4j folds database names the same way (`community/common/src/main/java/org/neo4j/kernel/database/NormalizedDatabaseName.java:27-29`, `toLowerCase(Locale.ROOT)`). The mapping is a pure function: nothing enumerates the root to find a database, and listing skips any directory that is not a lower-case valid name. A case-variant directory made outside the engine (`Sales` for `sales`) is outside the contract and behaves as its file system makes it: Linux ignores it, while on Windows and macOS the file system resolves the lower-case path to it, so an open finds it and a create refuses it.
- **A database is its data file.** An open, and so a server handshake, finds a database only when its directory holds its data file (`sql.dat`, `keyvalue.dat`, `graph.dat`, `document.dat`, `blob.dat`). Each engine lists directories with its data file. A directory without that file receives a coded `DatabaseNotFoundException`. Only a declared create can start an unfinished creation over, under the [shared restart rule](../../../resources/Database/Assimalign.Cohesion.Database/docs/DESIGN.md#interrupted-create). With nonempty sidecars alone, finish a known drop or preserve everything and restore the complete set from backup.
- **Files live inside the database directory.** Each model uses `{set}.dat`, `{set}.log` and `{set}.bak` with one data set named `sql`, `keyvalue`, `graph`, `document` or `blob`. SQL reserves owner 0 for catalog records. KeyValuePair keeps its entry-space marker and primary registration on Data pages under owner `1UL << 63`. In both engines only a declared create can resume an unfinished bootstrap. A verified header generation above 1 proves that the creation checkpoint finished. In memory, `DatabaseMemoryFiles` keys the files by storage name and set name. Drop releases the database's files.
- **The reported name is the spelling the database was created with.** A created database reports the name its create used. An opened one reports the spelling its data file set's storage header kept from its creation (the header's name field holds 128 bytes, which is why the rule stops at 128), so `sales` opened as `SALES` reports `sales` in every engine and after every restart. A listing reports the same spelling, not the lower-case directory it found.

The rejected alternatives: a directory named from the caller's spelling, found by a case-insensitive scan of the root. It costs a directory scan per open, and on Linux it is ambiguous when `sales` and `Sales` both exist. A directory named by an identifier (PostgreSQL's database OID, `src/common/relpath.c:110-121`), with a name catalog beside it. That needs an engine-level registry and a crash-safe rename protocol. A case-preserving directory name that escapes each upper-case letter. It is unreadable on disk, and it is not needed, because the header already keeps the display spelling.

#### Engine root permissions (owner decisions 115 and 121)

Every file-backed engine prepares its root before other file work through the internal
DatabaseRootDirectory helper in Database/shared/Engine. The five engines already compile that
stateless module, so no new reference or public preparation API is required. Embedded receives
those already constructed engines. The five data file-set names live in one internal list; each
model tests its own DataFileSet constant against that list.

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
models have no configurable temp directory and use the folder of their model below `.cohesion-temp`.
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

### 3.4 Service surface

- **`Database.Protocol`** — shared wire mechanism: the bounded big-endian frame envelope (`u32 length + u8 type`), startup/authentication, session lifecycle, errors, version negotiation, and immutable `ProtocolMessageFamily` / `ProtocolChannel` binding. Each model package owns its request and result vocabulary. SQL and Key-Value retain their deployed model message identifiers and payload layouts; Blob owns bounded chunk transfer, Documents owns nested JSON results, and Graph owns path-shaped results alongside its existing catalog exchange. No sockets or model payload policy live in this child root.
- **The per-model servers** — the network front-end. **Servers are per-model** (2026-07-13): each model ships its own `{Model}DatabaseServer` fronting exactly one engine (`SqlDatabaseServer` in `Database.Sql`, `KeyValueDatabaseServer` in `Database.KeyValuePair`), which is where model-specific wire behavior grows. The **root bases are the only area-wide requirement**: a model server derives from `DatabaseServer` (its `Engine` and `Sessions`), and its sessions from `DatabaseServerSession`, against `Connections` and the protocol child root (via the root's rollup). **Each model package carries its own copy of the session machinery** — session table, the session state machine and frame pump, authentication/idle/session-limit guardrails — per-model duplication chosen by the owner (2026-07-14) with the second model's extraction evidence in hand: model independence outweighs the duplication/drift cost, and **wire-behavior parity is maintained by the protocol contract plus per-model E2E suites, not by shared code** (see the decision log and the preserved evidence table in §3.10). The accept loop, the two-phase drain and the frame checks that no model varies are [shared source](../../../resources/Database/Assimalign.Cohesion.Database/docs/DESIGN.md#a-listener-that-fails-under-a-running-server-2316): one file, compiled into each model. So is [the login](../../../resources/Database/Assimalign.Cohesion.Database/docs/DESIGN.md#the-login-of-a-server-session). "Running" lives on the server; engines beneath it are data machines with no lifecycle.
- **`Database.Client`** supplies the client, options, connection and exception bases. A pool
  fixes its message family at composition and rejects an exchange from another family. Each
  model's `.Client` project owns parameter encoding and result materialization.
- **`Database.Security`** — the authentication contract the per-model servers drive from their handshake (`DatabaseAuthenticator`, which returns the caller as a `ClaimsPrincipal`) and the roles (`DatabaseRole`). The root's `DatabaseServerSession` holds them and checks the role before every request ([Principals and roles](../../../resources/Database/Assimalign.Cohesion.Database/docs/DESIGN.md#principals-and-roles)). Each database stores which callers have which role, and the engines read that from their storage. Which role a request needs is for its model to say.

#### Request flow when one host runs more than one model

The diagram below traces a query from client to kernel in a host composing two models, and the
facts it depicts are stated here in prose so the section stands without it:

- **The endpoint is the model selector; there is no multiplexing front door.** Each model server
  owns its own `IDuplexConnectionListener` (`SqlDatabaseServerOptions.Listener`,
  `KeyValueDatabaseServerOptions.Listener`), so a host running two models binds two listeners in
  one process. `ProtocolStartupMessage(Version, Database, Principal)` carries **no model field** —
  connecting to a given endpoint has already chosen the model. Routing several models behind one
  endpoint would require a model discriminator in the handshake, which is a protocol change.
  Each accepted session binds one immutable message family. Core codes 1–4 and 10–14 belong to the shared protocol.
  Each model assigns its own codes from 64 through 255.
  Bytes are interpreted only by the bound endpoint family, never by a union of model codecs.
- **Provisioning always precedes accept, regardless of composition order.** A model engine's
  build provisions the databases its builder declares before it returns, inside application
  `Build()`, and the built application starts its services and then its server adapters only when
  it starts. Shutdown reverses it: servers drain first, then services stop in reverse
  registration order.
- **A session binds to exactly one database at handshake and cannot leave it.**
  Each model server resolves `startup.Database` during the handshake. Subsequent requests
  use the resulting database session.
- **Engines share the kernel and never reference each other.** Both reach `Database.Storage`,
  `Database.Transactions`, and `Database.Indexing`; neither depends on the other. Writes serialize
  per database at the apply gate, so a write in one model never contends with a write in another.
- **All five models ship servers and clients.** Graph serves scalar, list and map
  `MATCH` results, also with nodes, relationships and paths inside a list or map, `INSERT`,
  `DELETE`, `DETACH DELETE`, and the existing read-only `SHOW` surface
  through the engine's database-bound session. Its separate `ExecutePaths` request returns real
  engine paths for a single bound node, relationship, or named MATCH path projection, preserving
  identities, labels, relationship types, properties and traversal order. Paths are materialized
  under one engine snapshot, then streamed as `Path` frames ending in `PathsComplete`. The shared
  client decides connection reuse from the exchange's terminal-frame state. Graph accepts
  [transaction statements](../../../resources/Database/Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#explicit-transaction-text-1540-d5)
  through `Execute`. `ExecutePaths` refuses transaction controls. Blob bounds each content frame and
  acknowledges chunks. Documents serves OQL rows and whole JSON values, document CRUD and collection commands;
  its completion carries both result and affected counts and its terminal Failure preserves diagnostic
  codes while leaving the session reusable. `Documents.Client` and `Graph.Client` are NuGet-only,
  outside `App.Database`.
- **Transport selection belongs to the composition root.** All engine servers accept
  `IDuplexConnectionListener`. `Database.Tcp` sets `UseConnectionThreads` on the TCP
  listener for plain and TLS endpoints. An active socket can resume the session on its
  connection thread. Idle sockets share a watcher. The application supplies the client's
  factory and chooses whether its reads can wait briefly on the caller. Engine packages
  reference no concrete transport.
- **A session writes one answer at a time.** The five models share the
  [channel's bounded batches](../../../resources/Database/Assimalign.Cohesion.Database.Protocol/docs/DESIGN.md#bounded-batches-and-borrowed-payloads-1539)
  and flush rows before waiting for more. A ready session reuses one cancellation source
  linked to the session lifetime and the server's soft stop. It arms the idle deadline only
  for a pending frame read and resets it before execution. A source that cannot reset is
  replaced. A graceful stop still lets a running statement finish.
- **Wire version is 4.0** for all models. Startup and Ready require counted capability lists.
  Servers reject incompatible versions before authentication. See the
  [shared negotiation contract](../../../resources/Database/Assimalign.Cohesion.Database.Protocol/docs/DESIGN.md#statement-diagnostics).

The flow below follows composition into the two server execution paths and their shared kernel.

```mermaid
flowchart TD
    App["Build engines and provision declared databases"] --> Start["Start per-model listeners"]
    Start --> SqlWire["SQL handshake, authentication and database session"]
    Start --> KvWire["Key-value handshake, authentication and database session"]
    SqlWire --> SqlText["Decode parameters, then language ExecuteAsync"]
    SqlText --> SqlParse["Parse SQL profile, validate and plan"]
    SqlParse --> Kernel["Shared Storage, Transactions and Indexing; snapshot reads"]
    KvWire --> KvText["Decode parameters, then internal command entry and refusal checks"]
    KvText --> KvParse["Parse command and operands"]
    KvParse --> KvTyped["Public typed ExecuteAsync with KeyValueRequest"]
    KvTyped --> Kernel
    Kernel --> Rows["Model result frames, then ready for the next command"]
    App --> Stop["Stop: servers drain before services stop in reverse order"]
```

### 3.5 Hosting and orchestration

`Database.Hosting` remains **composition-only** with respect to the Database area: its only
same-area reference is the root, it wraps composed `DatabaseServer` instances generically as
endpoint host services (started last, drained first), and the per-model server machinery remains
inside each model package (§3.4). The module retains the private Web admin health implementation.
Provisioning left it for the model
engines in B1. Its
private cross-area references to `Web.Hosting` and `Web.Health` are the sanctioned
`CohesionPrivateProjectReference`/`CohesionFrameworkPrivateAssembly` pattern; Web implements the
HTTP surface without becoming part of the Database reference API.

Composition is **builder-first**. The root's `IDatabaseApplicationBuilder` is the seam model
packages register deferred engines on, each by the name it reserves — `Database.Sql` ships
`AddSqlEngine(name, sql => ...)`, with servers nested under `sql.AddServer(...)` and the databases the
engine owns under `sql.AddDatabase(...)`. The other four models use the same engine builder contract.
`AddKeyValueEngine`, `AddGraphEngine`,
`AddDocumentsEngine` and `AddBlobEngine` take `(name, builder => ...)`, and each builder offers `Options`
(values only, copied when the engine is built), `AddDatabase(name, configure)` (opened, or created,
before the build returns, and never dropped while declared; its callback declares the principals of
the database with `AddPrincipal`), `AddServer(options => ...)` beside
`AddServer(engine => ...)` in all five models, `AddWorker` and `Build`/`BuildAsync`. The engine name is written once: no options type
carries one, and a standalone engine is `XDatabaseEngine.Create(name, options)`, which copies its
options too. The root contract references no hosting library (O34). `Database.Hosting`
implements the builder and exposes `DatabaseApplication.CreateBuilder(args)`, which loads
the application's default configuration.

Register ordered lifecycle services with `builder.Services.AddSingleton<IHostService>(...)`.
`Build` closes configuration provider registration before the first engine factory runs.
It freezes the engine and server registries, then resolves the `IHostService` aggregate once.
Factories can resolve `DatabaseApplicationContext` from the provider. Application services
start in registration order, followed by the optional health listener, the optional reopen
service and the servers. Stop reverses that order. The provider owns factory products and
callers own registered instances.

Provisioning belongs to the model (owner decisions 49 to 58 of 2026-10-09).
`sql.AddDatabase(name, database => ...)` declares a
database on the SQL engine builder with its default collation, principals, scripts and
provisioning mode. Apply may create a missing database. Verify requires it to exist, with every
declared principal stored. The declared
collation must match. Suppliers run after open and before any script in that database.
The [SQL provisioning contract](../../../resources/Database/Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#provisioning-with-declared-scripts)
covers admission and recovery. The engine refuses to drop a database
its builder declared. The former `builder.Provision(...)`, `builder.AddDatabase(engine, name,
schema)` and the `DefaultDatabaseProvisioner` host service are deleted.
Engines still own their background loops unconditionally and the customer composition root owns
their disposal, preserving the embedded/hosted equivalence from R10.

`Database.Sql.Schema` compiles declarations in one step with `SqlSchema.Compile`
or retains a snapshot through `SqlSchema.Create` and its instance `Compile()`.
All `Schema`, `Domain` and `AllowDestructiveChanges` calls on the same database
contribute to one document. Each table belongs to a SQL namespace, defaulting to
`dbo`. Moving a table across namespaces drops the original and loses the rows.
The SQL catalog durably records ownership
and the database name for script-created objects. Session `DROP TABLE`, `ALTER TABLE`,
and `DROP INDEX` refuse schema-owned targets with `DatabaseObjectLockedException`;
later declared scripts can change them. A table and its secondary
indexes can have different owners. The [ownership rules](../../../resources/Database/Assimalign.Cohesion.Database.Sql.Language/docs/DIALECT.md#system-view-matrix-c1)
distinguish a direct index drop from the effects of changing its table.

`Database.Graph.Schema` declares node labels, relationship types, endpoints,
properties and indexes by name. Each property has an explicit GQL type and
permits null unless marked `NotNull()`. Index names are unique across the graph.
Each index must refer to compatible properties declared on its own element.
A nonempty declaration emits one graph type addition followed by the named index
commands in declaration order.
[Database.Graph.Schema.Migrations](../../../resources/Database/Assimalign.Cohesion.Database.Graph.Schema.Migrations/docs/OVERVIEW.md)
registers one callback. At each start it compares those commands with the graph
type, indexes and owners exposed by SHOW. The engine runs the differences in Apply
mode or refuses pending work in Verify mode. The comparison needs no stored history.
A named Graph script runs once in its place among the callbacks. Its name and text
digest commit with its single statement. A script can change owned definitions and
creates ad hoc objects. The declaration owns the objects its callback creates.

The internal `DatabaseAdminEndpointService` uses private Web routes for health, readiness and
liveness. `DatabaseApplicationContext.GetHealthAsync` reports on engines, databases and the
host's accept gate. The process check belongs only to HTTP.

Each model server requires a listener supplied by the application. Call `server.Listen(endpoint)`
for plain TCP or `server.Listen(endpoint, tlsOptions)` for TLS.
Multiple servers need distinct bind addresses. If two servers
try to bind the same address, startup fails and the host rolls back the first bind.

The framework-owned `Assimalign.Cohesion.Database.Application` executable is deleted; #973
superseded the target described by #906. The customer's `Sdk.Database` executable composes the
host in its ordinary `Program.cs`. The non-packable
`resources/Database/Assimalign.Cohesion.Database.Testing/fixtures/Assimalign.Cohesion.Database.SampleHost` is the in-repo executable proof.
`Database.Testing` is the area's sole explicit
hosting-isolation exemption holder: `DatabaseApplicationTestFactory.FromProgram<Program>()`
invokes the real entry point inside an AppEnvironmentScope, while
the real-process E2E obtains the sample apphost through `ReferenceOutputAssembly=false`.

### 3.6 ACID, concretely

SQL retained SELECT buffers share the statement memory grant. Eligible ORDER BY, hash aggregation,
DISTINCT and joins spill after their original admission refuses. Every eligible retained SELECT
output has a spill owner: final-result spools, unordered CTAS sources, primary-key scans, nested
SELECTs and hash-aggregation output. Window stages process one partition at a time and spool its rows when it exceeds the remaining grant.
A window without PARTITION BY treats its entire input as one partition. Set operations and nested-loop inners spool in input order.
INSERT SELECT and DML subqueries share the statement grant (#1828). Subqueries of other DML keep
their rows in memory. INSERT SELECT can spool eligible SELECT sources. Batches release their row
charges after each write. RETURNING retains one result across batches. A retained source, write
set or result can exhaust the grant (CS05067).
Temporary files share engine and statement quotas; in-memory
engines need an explicit temp directory. Delivery owns bounded readers and no database locks.
Membership equality probes use a partitioned temp hash index. Ordered quantified comparisons reduce
to extrema and NULL/empty flags. Recursive CTEs spool the working range and shared result, and
UNION indexes previously accepted rows. Ordered DISTINCT's seen set, joined DML,
deferred collations and cells the temp codec cannot encode retain their refusals. The planner
refuses non-equi FULL joins with `CS05070`. The SQL project DESIGN holds the eligibility and
lifetime details.
Spilling only adds capability: a statement that completes at the prior statement grant and temp
quota still completes there, with the same rows, CLR types and metadata (#1789). One exception:
a statement with arrays, SQL/JSON or regular expressions keeps 1/8 of its budget for them where
temporary files are available, so state that cannot spill refuses at 7/8. Charging DML
sources to the shared grant can refuse statements that completed before #1828. EXPLAIN output differs only in the hash_budget value and the added hash_status field. Index builds also charge
their build workspace (#1808). A SQL build sorts its entries in runs of up to half the grant and
refuses CS05067 only when one entry does not fit.
Full-text and spatial index builds sort their entries in temporary files when the grant is used up.
Result corrections are recorded under their own issue, including ungrouped typed-NULL
CASE/COALESCE refusing CS02011 instead of returning text under Int64 metadata (#1788).
CASE/COALESCE follow PostgreSQL common-type resolution with the recorded numeric and CHAR departures, including persisted expressions (#1788).
OQL ranking, navigation, value and aggregate windows share partition ordering. ROWS, numeric-offset RANGE and GROUPS frames with optional exclusion run within the statement memory and work budgets (#1805).
OQL MERGE executes lookup and ANSI key-equality forms, staging all actions against the statement snapshot before writing (#1804).
SQL target lists admit at most 1,664 entries after expansion (CS05097, #1792); a CTAS
table's separate catalog-record size limit can refuse a narrower shape.

- **Atomicity** — all writes stage through the transaction's WAL records; commit is a single durable WAL commit record; rollback replays undo.
- **Consistency** — per-model catalogs enforce constraints (SQL: PK/unique/FK/check; Documents: optional schema + unique indexes; Graph: relationship endpoint integrity and optional CLOSED graph types validating labels, properties and membership; KV/Blob: key/etag uniqueness) inside the transaction boundary.
- **Isolation** — MVCC snapshots (`ReadCommitted`, `Snapshot` by default) with a lock manager for write-write conflicts.
- **Durability** — Commit confirmation follows the selected WAL flush policy. Group commit batches the durable flushes. Recovery rebuilds each changed page from its first full image after the redo point and committed byte-range deltas. This repairs torn pages and pages written during uncommitted brackets. Two alternating checksummed slots on page 0 select the redo point in the journal's logical stream of frames (storage format 7, `Database.Storage` DESIGN.md).

Crash/recovery test suites (kill the process mid-commit, replay, verify) are the acceptance bar for R1 — per-model correctness tests build on a shared crash-harness in the kernel.

Checkpoint BEGIN runs between physical brackets under the statement apply gate.
It records the active logical writers. WRITE covers the preceding interval's dirty
pages beside new writers. END publishes the redo point before Storage can recycle
earlier pieces of the same journal file. The size trigger counts frame bytes since
BEGIN. Admission and the journal limit J count the bytes after the checkpoint
named by the newest durable header. At ceil(J/2), an observation requests a
checkpoint independently of the size trigger and pauses new physical brackets
(#1283). A pending
checkpoint that is not failing may pause indefinitely online (Degraded, `CK06006`). Persistent
checkpoint and write-back failures keep the default offline window of 100 seconds across at least
three failed passes, and two failed checkpoints past J can fence sooner. Blob refuses a failing
database, and going offline wakes parked writers. One admitted bracket, mandatory undo and
lifecycle records can overshoot J.

During an admission pause SQL statements wait, including catalog writes, index builds, table copies
and startup scripts. Self-committing statements check catalog admission before taking locks.
A pause that starts later can leave a writer holding model grants, a snapshot pin, the DDL
definition lease and a script's apply lease. It releases catalog locks and the publication gate
before waiting. A statement deadline during this wait reports `CK04014` (SQLSTATE 57014).
`LockTimeout` bounds individual lock waits only. Caller cancellation remains cancellation.

**The three transaction layers.** The area deliberately has three transaction contracts, one per layer — they are not redundant names for one thing:

| Contract | Lives in | What it is | Lifetime |
|---|---|---|---|
| `DatabaseTransaction` | `Database` (root) | The **caller's ACID bracket** a session hands out: `Id`, `IsolationLevel`, `CommitAsync`/`RollbackAsync` | one per user transaction |
| `TransactionContext` | `Database.Transactions` | The **logical transaction**: sequence, snapshot, lock scope, version visibility | 1:1 with the caller's bracket (the model engine binds them) |
| `StorageTransaction` | `Database.Storage` | The **physical WAL bracket**: pages touched, journaled mutations (a full page image on a page's first change since the checkpoint, page deltas at commit), rollback from in-memory pre-images | **many per logical transaction** (per-statement brackets since the MVCC integration, §3.8) |

How one `UPDATE` flows through them: the session's `DatabaseTransaction` is bound to an MVCC `TransactionContext` (snapshot captured, sequence allocated from the storage counter); the statement takes its row lock, then opens a *short* `StorageTransaction` that journals only that statement's page mutations and inner-commits **non-durably**; the caller's `CommitAsync` writes one logical commit record and awaits durability once. Rollback never touches the physical layer — it is a logical undo of version stamps through the record-space version store. Crash recovery composes the same way: storage recovery replays the physical layer (page images and committed deltas), then transaction recovery classifies the logical layer (committed writers stand; unproven writers are scrubbed).

The 1:N shape is why the physical and logical contracts cannot merge (the ARIES-style physical/logical split): a logical transaction spans many storage brackets, acknowledges durability once at the logical layer, and rolls back logically while its physical brackets stay committed. It is also why `Database.Transactions` stays a separate child root from `Database.Storage`: the reference is one-way and thin (only the journal-bound `TransactionLog` touches Storage; locks/snapshots/deadlock detection know nothing about pages), storage-only consumers exist (`Indexing`'s page surface; append-heavy models may want brackets with no MVCC), and each model engine *binds* the same concurrency machinery differently rather than reimplementing it. Watch item: Storage currently knows only two small logical-transaction facts (the shared sequence counter it allocates from, and in-flight sequences carried in checkpoint records) — if that back-channel ever grows into Storage making isolation-aware decisions, revisit the split.

### 3.7 The platform data layer (embedded consumption)

Other Cohesion resources consume this area in one of two ways:

- **Embedded (the default for platform resources):** reference the model engine packages + `Database.Embedded`, compose engines with `EmbeddedDatabase.Create(...)`, and operate on the model engines (`DatabaseEngine` leaves) and their `DatabaseInstance` databases directly. Same engines, same ACID, no server process. A resource that hides its data layer from its own consumers pairs the reference with `CohesionPrivateProjectReference` and a `CohesionFrameworkPrivateAssembly` entry (the repo cross-resource pattern — `.claude/rules/build-system.md`).
- **Hosted (shared database service):** a Database application serves the database over its model servers; dependents receive its wire address as a setting and connect through `Database.Client`. Right when several resources share one database service or the data outlives any single resource.

Because embedded and hosted use the same engine surfaces, a resource can start embedded and move to the hosted service without rewriting its data access. Feature #862 enforces the self-sufficiency invariant and lands a reference adoption (ConfigurationStore or SecretStore) as the pattern-setter.

### 3.8 Transaction/MVCC integration — closing the isolation split-brain (implemented 2026-07-13, #907–#910)

**The problem this section solved: the area had a split-brain.** `Database.Transactions` shipped a complete MVCC manager — `TransactionManager` with snapshot capture and per-level refresh semantics, the S/U/X/IS/IX `LockManager` with wait-for-graph deadlock detection, `VersionStore` with `VersionStore.PurgeWriterAsync`, the journal-bound `TransactionLog` — and **no engine used any of it**. The SQL engine isolated through `Database.Storage`'s transactions instead: page-grain, single-writer, no-wait locks (conflict = throw), full-page-image WAL. Consequences at the time: writers to the same page serialized even on disjoint rows; concurrent readers scanned pooled pages with **no snapshot filtering**, so they could observe uncommitted in-flight page state; the `SqlVersionPurgeWorker` was an inert stub because there was no version store to purge. R1's "isolation via MVCC snapshots" was therefore not yet true end-to-end. The four steps below (work items under #862) closed the gap — **all four are implemented in the SQL engine**; each step's entry records where reality refined the design.

The integration architecture, in the order the work items landed:

1. **Session ↔ manager binding + isolation levels** — **implemented (#907)**. The model engine owns both vocabularies — the root's `DatabaseTransaction` and the Transactions child root's `TransactionContext` — so the *engine session* is where they bind (the placement decision recorded with the child-root inversion: the child never sees the root's contracts; whoever owns both translates). `SqlDatabaseSession.BeginTransactionAsync(isolationLevel, ct)` begins a `TransactionContext` on a per-database `TransactionManager` **and** a storage transaction, pairing them for the executor through the index manager's statement-bracket resolver (`Database.Indexing`'s `IStorageTransactionSource` seam then, `BTreeIndexManagerOptions.TransactionSource` since #1258); `SqlDatabaseTransaction` commits/rolls back through the *manager* (which owns commit ordering and durability await through its journal-bound transaction log, internal since #1257), with the storage transaction as the physical WAL bracket beneath it. Two refinements reality added to the design: (a) **one sequence namespace** — the manager allocates from the storage's counter (`Storage.ReserveTransactionSequence`) and the paired bracket *adopts* the sequence (`Storage.BeginTransaction(long)`), so the bracket's commit record proves the logical transaction at recovery, with a header-persisted sequence floor keeping the namespace monotonic across checkpoint truncation and reopen; (b) **classification-safe checkpoints** — the data storage checkpoints through the coordinator so the truncating checkpoint record carries in-flight logical sequences (`TransactionRecovery.Analyze` reads them back), and the open-time checkpoint is deferred until after recovery analysis has driven `VersionStore.PurgeWriterAsync` for unproven sequences. The per-level snapshot semantics are real (`ReadCommitted` = per-statement refresh, `Snapshot` = fixed at begin); `Serializable` is rejected until conflict detection exists (never weaker than requested); kernel aborts surface wrapped in the root's `DatabaseTransactionAbortedException`.
2. **Row-level version stamping + snapshot-visible scans** — **implemented (#908)**. Rows in the SQL record space carry a fixed 16-byte writer/deleter `TransactionSequence` stamp header ahead of the tuple payload — precedent: the B+Tree's leaf entries already carry exactly these MVCC stamps (tombstone deletes; aborted stamps revert physically via page images), so the record layer adopted the proven design. Scans evaluate `TransactionSnapshot.IsVisible(writer)` per row (and treat a visible deleter as absence), which removed the dirty-read window: a reader's snapshot never admits an uncommitted writer. **Where the design said version chains ride `VersionStore` "where in-place rewrite would destroy a version a live snapshot still needs", the implementation went one step further and eliminated destructive rewrites entirely:** updates tombstone the old version in place (same-length stamp write) and insert the new version — the chain lives in the record space itself, WAL-covered, so restart visibility is correct by construction and no stable row identity is needed. The record-space format is versioned in the catalog (v1 unstamped → v2 stamped, originally a one-time idempotent in-place upgrade at open; the in-place upgrades were withdrawn on 2026-10-01 with format 4, and the engine now refuses any format but its own — #1099, upgrades #1152). The Sql DESIGN.md records the layout and migration decisions.
3. **Row-grain write conflicts through the lock manager** — **implemented (#909)**. Write-write detection moved from page-grain no-wait to row-grain waits via `LockManager` — exclusive locks on row identity (packed page/slot location, the same identity the version-store ledger keys on) plus IntentExclusive table locks, the precedent the B+Tree's uniqueness enforcement set; DDL takes the Exclusive table lock, so DROP/ALTER wait for in-flight row writers. Page-level single-writer locks *remain* beneath as the storage invariant that makes page logging correct — realized as **per-statement brackets applied under a per-database gate** (the migration path's "per-statement brackets" option): page locks never outlive a statement and one writer statement applies at a time, so page contention cannot surface to users at all; the trade (physical apply serialization per database, which page-grain single-writer never bettered anyway) and the rejected alternative (concurrent appliers with page-conflict retry, which reintroduces unbounded retries and lock-manager-invisible wait cycles) are recorded in the Sql DESIGN.md. Same-row writers wait, then resolve **first-updater-wins** by a latest-state re-validation under the lock (snapshot-only checks would admit write skew — the B+Tree lesson). A statement that loses outside a `Snapshot` transaction begins again by itself (Sql DESIGN.md, "A statement begins again"). Transaction rollback consequently became *logical* — the version store's ledger undoes the writer's stamps before its locks release — while statement failures and crash recovery still revert physically. Deadlocks surface to sessions as the manager's `TransactionDeadlockException` (retryable by construction), wrapped in the root's `DatabaseTransactionDeadlockException` at the model boundary per the area error policy — `ExecutionFailure` on the wire, session stays usable.
4. **Version-purge worker activation** — **implemented (#910)**. `SqlVersionPurgeWorker`'s body is real: per pass it retries `VersionStore.PurgeWriterAsync` for aborted writers whose inline undo failed (the normal unlink happens at rollback, before locks release — a correctness requirement, not a worker courtesy) and prunes reclaimable versions — with one refinement over the design's "prune below the manager's `OldestActive`": the safe bound is the **minimum snapshot floor across open transactions** (anchored above the recovered sequence namespace after reopen), because a live snapshot can hold a lower minimum than the oldest active sequence and must keep seeing versions whose deleters are below `OldestActive` (the pinned-snapshot proof in the Sql suite). The stub and its inventory slot were kept precisely so this landed without touching the worker seam — and it did.

**Migration path (page-grain → row-grain), as built:** storage transactions were not replaced — they remain the physical WAL bracket (#1253, a full page image once per checkpoint interval, byte-range deltas + commit record, ordered redo), and the MVCC layer sits **above** them; `BTreeIndexManagerOptions.TransactionSource` (an interface, `IStorageTransactionSource`, until #1258) is the seam that pairs a `TransactionContext` with its bracket — since step 3, its *current statement bracket* (the migration path's per-statement-bracket option, taken). Each step shipped independently in order: binding first (semantics unchanged, level carried for real), stamps + visibility next (dirty reads closed), row locks after (disjoint-row concurrency), purge last (space amplification bounded). Recovery gained the step-2 obligation as designed: `TransactionRecovery.Analyze` results drive the version store's aborted-writer purge for every sequence the journal cannot prove committed — at open, in bulk (one record-space pass), since the in-memory ledger dies with the process.

### 3.9 Operational root seams

- **Health/diagnostics (#168, #973, #1790):** `DatabaseApplicationContext` exposes immutable
  transport-neutral health observations through the same core as HTTP health. `Running` is
  Healthy, `Faulted` is Degraded, and `Disposed` or an unknown state is Unhealthy. Since #1268
  `Faulted` lasts exactly while a worker keeps failing (the workers catch per database, skip a
  failing database for a second and retry it while the others keep their pace, PostgreSQL's
  background-worker error recovery), and the degraded result names each failing worker with the
  type of its last failure, never the message, which the `Assimalign.Cohesion.Database` event
  source carries. Engine observations retain state, workers and counts. Offline databases and
  pending reopens are Unhealthy: a database a failed fsync, journal drain or header slot write
  took offline stays unhealthy until it is reopened, and every lock wait on it ends with the coded
  refusal (`TransactionCoordinator.AbandonLockWaits`). Journal admission pauses and physical
  rewrite progress are Degraded with their existing codes and bounded detail. Health reads
  `OpenDatabases`, pending reopens and `FailedOpens` from immutable snapshots without opening,
  reopening, waiting for databases or taking engine lifecycle locks. At most one create, open or
  drop runs for a database name, and it publishes its outcome before it gives the name back.
  Stored databases never attempted by this process are absent. A failed open of stored
  data remains Unhealthy, including a manual reopen with `ReopenOfflineDatabases = false`, with
  the structured failure code when present, exception type name, invariant UTC failure time and
  consecutive attempt count; exception messages never enter health. Successful open or create,
  successful drop, `DatabaseNotFoundException` or engine disposal clears the record. An online
  instance outranks a stale pending reopen; an offline instance merges its cause with pending
  reopen attempts and fault. Pending reopens outrank failed-open records, so each name contributes
  one database component. Records need repair and an explicit open; the reopen service does not
  retry them. The integration contributes these observations as
  `engine/<escaped engine>`, `database/<escaped engine>/<escaped database>` and
  `database.accepting`. The database segment is the invariant upper case of the name with its
  ASCII letters lowered, and every inventory uses that spelling. Lookup ignores case as
  `DatabaseName` does. Engine registration and `DatabaseName` reject invalid UTF-16.
  Engines follow registration order and databases follow component-name order.
  `AddHealthEndpoint(Uri)` enables the private `Web.Health` listener. `/healthz` reports all three
  checks. `/readyz` takes the minimum of `database` (all engine and database contributions) and
  `database.accepting` (Healthy only while the outer host is `Started`, which it reaches after all
  servers confirm acceptance, and no server's listener has failed). `/livez` runs only the HTTP check `database.process`, which fails if the
  outer host has failed or finished disposal while the listener still answers. It does not
  track worker progress. Other paths return 404.
  Configure the orchestrator to restart on `/livez` and route traffic on `/readyz`. A restart
  discards the in-memory offline record and cannot repair a damaged file, so the next open
  can fail again. See the
  [HTTP health listener](../../../resources/Database/Assimalign.Cohesion.Database.Hosting/docs/DESIGN.md#http-health-listener).
  A bind failure fails start with `CK07102`. The wire protocol's
  `Ping` remains distinct from readiness.
- **Backup/restore (#161):** becomes an **engine-level, per-model operation on the data-machine contract** — a data machine that can be snapshotted while running (checkpoint + copy of the file sets; PITR later via WAL archiving per R11), not a host service (embedded consumers need it identically, R10). The storage layer already reserves the backup seams (`.bak` asset naming in the strategy contract). Design note only; the contract lands with #161.
- **Authorization (#177 family):** the shared part is one role per session, checked before every request ([Principals and roles](../../../resources/Database/Assimalign.Cohesion.Database/docs/DESIGN.md#principals-and-roles)); each database stores the principals that give a caller its role; every model admits owners only. Design note for the rest: each model says which role a request needs, and **rights on single objects are enforced in the model packages** (SQL over its catalog objects).

#### Diagnostics: one event source per assembly

The [provider catalog](../../EVENT_SOURCES.md#cohesion-event-sources) links each assembly to its
**Diagnostics** section, which owns its event IDs, payloads, keywords, counters and write sites.
The #1343 rollout set these cross-project conventions on 2026-10-08. The owner ruled on Q5 and
on the message carried by `SessionFaulted` on 2026-10-09. The rollout applied Q1–Q4 as
recommended. Formal owner confirmation was left open.

- **D1. Emit at the owner.** The root reports engine, database, worker, server, session,
  statement and explicit transaction lifecycle. A model reports the work only its implementation
  sees. The outermost call on a session emits the statement pair. A model that refuses a wire
  request before it enters root execution reports the failure itself.
- **D2. Keep providers private to their assemblies.** SQL, KeyValuePair, Graph and Blob use the
  same IDs and payload names for server events 1–9. Documents preserves IDs 1–2 for index
  recovery and uses its own wire IDs and throttled fault payloads.
- **D3 / Q1.** Failed statements and client commands report at Error, including syntax errors,
  constraint violations and deadlock victims. Cancellation ends an operation without a failure
  event. Warnings identify degradation or a slow operation, Information marks lifecycle, and
  Verbose carries operation detail.
- **D4. Pair work on one flow.** A written Start closes on success, failure or cancellation,
  including early disposal of a streamed result. A Stop requires a written Start. Failure and
  slow-operation reports can still reach a listener that missed the Start. A lock wait reports
  its domain outcome. Cross-flow lifetimes use names such as `Opened`, `Closed` or `Begun`.
  A streaming Graph path query closes its activity in the execution context captured at its Start.
  Under activity tracking, the kernel transaction and inline commit flush of an in-process SQL
  INSERT run inside the root statement activity. Background flushes run on the worker's flow.
- **D5. Keep disabled paths cheap.** Guard formatting with `IsEnabled`. A timed asynchronous
  operation keeps its direct return while disabled and uses a pooled wrapper when it needs to
  await a traced core. Already-queued lock and group-commit waits can take a timestamp regardless
  of listeners. High-volume event families use keywords. The log forwarder enables all keywords
  at the configured level, so keywords cannot protect a payload.
- **D6. Keep counters exact.** Count both sides of a lifecycle even without a listener. Ordinary
  row and frame paths avoid process-wide counter updates. The kernel counts real transactions
  and excludes statement snapshot pins. Batched transport and Graph path-stream counters measure
  the specific operations listed in their projects' Diagnostics sections.
- **D7 / Q2.** `SlowStatementThresholdMs` (root) and `SlowLockWaitThresholdMs` (Transactions) are
  EventSource arguments. Both default to 1000 ms. The last enabling session sets the value and
  any session's disable restores the default.
- **D8 / Q3–Q4.** Keep statement text, parameter values, keys, values, document and blob content,
  blob names, credentials, tokens and connection strings out of payloads. Request kind, status,
  diagnostic code and SQL access path identify an operation without its text. Authentication
  events retain the principal name for the audit trail and exclude authentication evidence.
  Peer-supplied names are bounded to 256 characters and refusal detail to 1024, followed by
  `...` on truncation. Lock events omit the entry identifier, which can hold a key hash.
  Operation failures carry the available code and exception type. The root selects the first
  error from structured diagnostics, falling back to the first diagnostic, then an empty code.
  Device, infrastructure and lifecycle failures can carry a message. The owner kept
  `SessionFaulted`'s message on 2026-10-09 to diagnose an unexpected server bug. A model must
  translate ordinary statement failures before they reach this catch.
- **D9. Report absorbed operational faults.** A peer hang-up or reset closes the session with
  a transport reason. All five model servers recognize a `ConnectionException`, a
  `SocketException`, or an `IOException` wrapping either. A bare `IOException` can indicate a
  storage failure and remains a fault. A session leaves its server exactly once, whatever its
  cleanup throws. Expected shutdown cancellation and MVCC reclamation
  skips stay silent. Synchronous listeners can run under the storage pool lock, index tree latch
  or storage offline hook as documented by each owner.

Across providers, `sessionId` is a wire session's GUID, while `sessionNumber` is the in-process
session's number. The root writes an explicit `transactionId`; the kernel writes its numeric
`transactionSequence`. Durations are milliseconds. The kernel takes the database name from
the owning storage. A standalone transaction or lock manager reports an empty database name.

The [uninstrumented Database projects](../../EVENT_SOURCES.md#database-assemblies-deliberately-left-uninstrumented)
leave reporting to the runtime caller, kernel, transport or build logger that owns the operation.

### 3.10 The second model: the kernel-generality verdict (2026-07-14, KeyValuePair bring-up)

The KeyValuePair engine was built as the deliberate test of R3's premise — that the kernel is model-general, not SQL-shaped. The test was honest by construction: the model composes the kernel in the **inverse shape** of the SQL engine (index-primary — the B+Tree primary key index *is* the key structure, and every read is a seek — versus SQL's scan-primary record space with secondary-index accelerators), with a different conflict grain (key locks only; no per-row location locks — one key lock subsumes them because every mutation is keyed by exactly one key), a different statement surface (a command grammar over `Execute`), and a near-empty catalog. What follows is what the second model **proved** and what it **exposed**, both earned by the delivered story list (engine #205, server + extraction #917, typed client #207, builder verbs + wire E2E), not asserted.

**What composed cleanly (proved, with the proving artifact):**

| Kernel piece | Composed by | Proof |
|---|---|---|
| Storage substrate (slotted pages, WAL, recovery, per-owner record chains, transactional page surface) | `KeyValueStorage` shares one pool and journal across entries, statistics, catalog and tree pages | Bootstrap, restart and recovery tests check one registered primary and exact contents |
| Transactions (MVCC manager, snapshots, per-level semantics, lock manager, one sequence namespace, statement-bracket pairing through `BTreeIndexManagerOptions.TransactionSource`) | the per-database coordinator, bound by sessions exactly as SQL binds it | snapshot/read-committed visibility, disjoint-key concurrency, first-updater-wins, deadlock-victim, and logical-rollback suites |
| Indexing (B+Tree with MVCC stamps, latest-state uniqueness under hashed-key locks, snapshot cursors, `PurgeWritersAsync`, registration export/re-attach) | **as the primary structure** — the role the design reserved for it ("the KV primary structure follows the same seams") | ordered/prefix/bounded scans; index re-attachment proven by reads-after-restart (a get *is* an index seek); open-time scrub through the tree |
| Types (order-preserving self-describing tuple codec, `DatabaseValueCodec`) | entry records (key/value binary components) and every wire value | raw key bytes double as `IndexKey`s — the model's ordering contract *is* the codec's |
| Execution (request/result families) | `KeyValueRequest` family + materialized result sets | the typed seam and the wire ride the same shapes |
| Protocol + the server machinery | the command grammar rides the existing `Execute` message; results ride the generic result framing — **zero protocol changes** | the extraction evidence (preserved below; the owner subsequently chose per-model duplication): even the execute pump proved model-agnostic |
| The composition surface (`IDatabaseApplicationBuilder`, per-model verbs, root server contracts) | `AddKeyValueEngine` / nested `AddServer(factory)` + `KeyValueDatabaseServer` (the model's sealed `DatabaseServer` leaf) | the TCP E2E composes the whole stack builder-first, restart included |
| The engine-owned worker discipline (data machines, five-worker inventory) | same inventory, same pump base; the version-purge worker is **live** from the first cut | worker-inventory and purge-pass suites |

**What it exposed (the gaps, each filed rather than hacked around):**

1. **The per-database MVCC composition has no kernel home — the one substantive gap ([#918](https://github.com/assimalign/cohesion/issues/918)).** The transaction coordinator (gated journal-bound log, per-statement brackets under the apply gate, recovery analyze/scrub/checkpoint interlock, safe prune bound) and the record-space version store (stamp ledger, logical undo, prune, open-time scrub) had to be adapted **near-verbatim** from `Database.Sql` (`KeyValueTransactionCoordinator`/`KeyValueVersionStore`). The mechanics are model-agnostic; only the record codec behind them is model policy. The copy was deliberate for this bring-up (re-homing proven machinery mid-bring-up would have put the SQL engine's stability at stake for a refactor the third model can validate instead — the same n-of-2 discipline the server extraction followed), but the third model must not pay it again.
2. **The 16-byte stamp discipline is convention, not contract.** Three copies of the same `[writer u64][deleter u64]` prefix logic now exist (B+Tree leaves, `SqlRowCodec`, `KeyValueRecordCodec`). It travels with #918 — the shared composition is where the stamp helpers belong.
3. **Entry expiration.** Key-value entries have no TTL. [#919](https://github.com/assimalign/cohesion/issues/919) tracks per-entry expiration. See the model's [non-goals](../../../resources/Database/Assimalign.Cohesion.Database.KeyValuePair/docs/DESIGN.md#non-goals-current-cut).

**Verdict:** the kernel held. No `IDatabaseEngine`/`IDatabaseSession`/storage/transaction/index contract needed changing to build a non-SQL model in the kernel's inverse composition shape; the wire protocol and the server machinery needed literally nothing. The gap the exercise found is a *missing extraction*, not a wrong abstraction — the kernel's pieces are general, and the thing that isn't shared yet (#918) is machinery both models already run identically.

**#918 resolution (Phase 1 / Run 3):** the per-database composition now lives in
the existing `Database.Transactions` child root as `TransactionCoordinator` and
`RecordSpaceVersionStore`. Both engines compose these types; their private
coordinator/version-store copies are removed. `TransactionRecordSpace` keeps
record access and location encoding in each engine, while `RecordVersionIndex`
lets Indexing supply stamp-checked undo without a reverse Transactions → Indexing
dependency. `RecordVersionStamp` owns the 16-byte little-endian writer/deleter
prefix used by both record codecs; the contract and recovery ordering are
documented in `Database.Transactions/docs/DESIGN.md`. Existing public interfaces,
snapshot/conflict semantics, and model-specific index recovery remain unchanged.
This closes gaps 1 and 2 above for the shared record-space composition; the
historical bring-up findings are retained as the extraction evidence.

#### The server-core extraction evidence (preserved record) and the final placement outcome

Building `KeyValueDatabaseServer` fired the extraction trigger the decision log
had recorded on the Sql-internal fold (*"on the second model server, extract the
then-proven common core — predicted: session table + guardrails + two-phase
drain, NOT the execute pump — with evidence"*). The evidence, gathered by
executing the extraction into a shared `Database.Server` library, **exceeded
the prediction** — this table is that evidence, preserved verbatim from the
deleted library's DESIGN.md because the knowledge must outlive the placement:

| Machinery | Predicted common? | Proved common? | Why |
|---|---|---|---|
| Session table + `MaxSessions` rejection | yes | **yes** | model-free bookkeeping |
| Auth-timeout / idle-eviction guardrails | yes | **yes** | model-free timers over the frame reader |
| Two-phase drain (soft stop → budget → hard abort) | yes | **yes** | model-free lifecycle |
| Handshake (version negotiation, database binding, authenticate exchange) | implicitly | **yes** | binds through `IDatabaseEngine`/`DatabaseAuthenticator` only |
| **The execute pump** (Execute decode → text seam → result framing) | **no** | **yes** | the second model rides the root's text-execute seam: its command grammar travels the existing Execute message and its results ride the generic ResultHeader/Row/Complete framing — the pump never learns the model |

The prediction expected "KV wants binary command paths, not statement text";
the KV bring-up took the opposite, cheaper path (the model's `docs/COMMANDS.md`
grammar decision) — a five-verb text grammar over named tuple-codec parameters,
zero protocol changes. One evidence-driven adjustment rode along and **is kept
in both models' copies**: result-set framing writes the set's real
`AffectedCount` into `ResultComplete` instead of a hardcoded `-1` (KV outcome
sets carry 1/0; SQL's materialized sets still report `-1`, so SQL wire behavior
is unchanged).

**The final outcome (2026-07-14, owner review):** the owner reviewed this
evidence and **chose per-model duplication anyway** — the shared
`Database.Server` library was removed, and each model package carries its own
full copy of the machinery. The trade-off was stated and accepted: model
independence (each server free to evolve pump, framing, and guardrails without
coordinating a shared base) outweighs the duplication/drift cost; wire-behavior
parity is maintained by the protocol contract and per-model E2E suites, not by
shared code. The copies are near-identical today and sanctioned to diverge. No
shared server assembly exists. Behavior that no model varies lives once, in the root
base or in the root's `shared/Engine/` source (`database-area.md`, rule 8).
The evidence table above stays the honest record: the machinery *is* common
today — sharing it was rejected as a policy choice about coupling, not because
commonality was disproven.

What existed before this scaffold vs. what a real multi-model OLTP engine needs. Backlog references are the L03.02 tree in GitHub Project #13.

| Gap | Existing coverage | Resolution |
|---|---|---|
| Transactions / MVCC / lock manager — nothing beyond the `IDatabaseTransaction` surface | only task #164 ("transaction boundaries") | New `Database.Transactions` project + new feature under #31 (Core Engine) |
| Shared index infrastructure — `IStorageIndexManager` was a name with no design | indexing mentioned only for Documents (#188) | New `Database.Indexing` project + new feature under #31 — **adopted by the SQL engine 2026-07-14** (#912/#913: DDL + write-path maintenance + planner seeks; per-object record chains #911 made the fallback scan O(table)) |
| Wire protocol + server front-end + client core — `IDatabaseServer` was an empty stub | per-model "client APIs" tasks, no protocol foundation | New `Database.Protocol` project + new feature under #31 (the server machinery's placement history: folded into `Database.Hosting` 2026-07-12 → resurrected as the shared `Database.Server` base 2026-07-13 → folded into `Database.Sql` 2026-07-14 → extracted back into `Database.Server` the same day when the second model server fired the recorded trigger → **settled 2026-07-14 by owner review: per-model duplication** — the shared library removed, each model package carries its own copy; the root contract remains the only area-wide server requirement) |
| ApplicationModel manifest — no `Database.ApplicationModel`, no typed resource/planner | not in original backlog | Delivered by #853 and realigned by #973: manifest-backed `DatabaseResource : PlannedResource`, Database planner, generated default-control-plane registration, no framework-owned apphost or resource-specific environment bridge **Superseded 2026-11-02 by #1759:** the generated resource design is retired; #1785 supplied Database.Hosting.ApplicationModel and explicit AddResource registration, with unmanaged/managed behavior and a generic gateway declaration, until #1869 removed it with the old application model (2026-11-18). |
| Code-first resource schema had no retained model | schema compile/migrations #857–#859 | #973 added the root declaration vocabulary; #859 lowers it to a validated, dialect-bound `CompiledSchema` with canonical JSON/hash; #857 adds deterministic table/collection diff and the shipped SQL statement/apply path |
| SDK build tooling — `Migration.targets` and the Tasks project were empty shells | #176 covers migration *workflows* as engine behavior only | #858 adds explicit per-model target loading, static C# schema compilation for SQL/KV, and ordinal SQL migration/baseline generation |
| Shared type system — `Database.Types` skeletal, no collation/encoding story | #173 covers SQL type coercion only | Fleshed out via new feature under #31; `IndexKey` encoding depends on it |
| `Sql.Replication` missing (matrix asymmetry) | — | Project added during scaffolding, then retired with the other empty Replication projects in #1257; replication returns with its implementation design. |
| Structural defects: `KeyValuePair.Cataalog.csproj` filename typo; `KeyValuePair.Security` test project living under `src/`; stray `using Assimalign.Cohesion.Web` in a root abstraction | — | Fixed in the scaffold PR |
| Graph query standard | Language and engine need a common target | [ISO/IEC 39075:2024 GQL](../../../resources/Database/Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#standard-decision-193) |
| Encryption at rest — no coverage anywhere in the L03.02 tree | #807 covers only the Security area's key documents | New feature #861 under #31: page/WAL/backup encryption consuming the `Security.DataProtection` key ring |
| Embedded consumption undefined — `Database.Embedded` was a `Class1.cs` placeholder despite the platform-data-layer role | not in backlog | `EmbeddedDatabase` facade scaffolded (implemented + tested); feature #862 enforces engine self-sufficiency + reference adoption |

## 5. AOT posture

Everything under `resources/Database/` builds with `IsAotCompatible=true` (area `Directory.Build.props`). Concretely: document/values serialization is span-based over UTF-8 with source-generated model binding where consumers bring types; protocol frames are hand-encoded value objects; engine composition is static (the host news up engines — no `EngineModel`-keyed activation); the SDK's build tasks run inside MSBuild (not the app) so they are exempt (same sanctioned exception as `analyzers/`).

## 6. Decision log

| Decision | Why |
|---|---|
| Keep Catalog and Storage in each model assembly (2026-10-20) | Roslyn architecture tests enforce component direction and external-assembly limits. Language, Protocol, Client, SQL Schema and optional Tcp are separate projects. |
| Transactions as its own kernel project (not inside Storage or Execution) | ACID is the platform's defining requirement (R1); the MVCC/lock/snapshot machinery has consumers in every engine and a different change cadence than page I/O. |
| One shared wire protocol, model-agnostic server | Five per-model servers would quintuple the security surface. Model semantics live in message payloads (and per-model clients), not in transport framing. |
| Protocol project split from the server runtime | The client core must speak the protocol without referencing server internals; value-object frames are testable without sockets. |
| `Database.Server` folded into `Database.Hosting` (2026-07-12, owner decision) | The server runtime exists to put engines on the network — the hosting concern (mirrors the Web-area `Web.Server`→`Web.Hosting` direction). Keeping it separate only existed to satisfy COHRES002 and forced a cross-assembly endpoint-adapter seam (`DatabaseServer.CreateHostService`); the fold replaces that with direct composition plus (at the time) the sanctioned per-project `CohesionHostingIsolationExemptions` for `Database.Protocol` + `Database.Security` (the server's own machinery, not hosted features). The exemption was retired by the child-root inversion below. **Half-unwound 2026-07-13** — see "Servers are per-model" below. |
| **Engines are data machines; servers are per-model; the context goes plural** (2026-07-13, owner decision — the approved root redesign) | Three coupled reversals with one root cause: "running" belongs to the per-model server, not the engine. (1) **Engine lifecycle members removed** (reverses the #903 decision that added `StartAsync`/`StopAsync` to the root contract): an engine is operational from creation and disposal is its one transition (quiesce workers → durable flush → close). New information: once servers became per-model, the engine's start/stop was revealed as accidental service-shape — what #903 needed (host-aligned durability) is satisfied by "composition root disposes the engine". A "restart" is a fresh engine over the same storage root. `EngineState` shrank to observational `Running`/`Faulted`/`Disposed` (worker-fault reporting kept a minimal `State` — throwing from dispose is hostile). (2) **The worker claim handshake deleted** (supersedes the #902 claim model): engines spawn their loops at creation on engine-owned dedicated threads (the Lane-H guardrail satisfied engine-side) and quiesce them on dispose; `IDatabaseEngineWorker` is observational (name/kind/cadence). One owner, no two-owner protocol. (3) **`IDatabaseApplicationContext` converges with Web**: plural `Servers` + server-less `Engines`; `IDatabaseApplication` = `Context` + start/stop; the builder's deferred server factory receives the context (`Func<IDatabaseApplicationContext, IDatabaseServer>`), and multiple servers are allowed — one per model. |
| **Servers are per-model; `Database.Server` resurrected as the shared base** (2026-07-13, owner decision — records the partial reversal of the 2026-07-12 fold) | A server fronts exactly one engine (`IDatabaseServerContext.Engine` is singular), so model-specific wire behavior has a home: `SqlDatabaseServer : DatabaseServer`, and each future model ships its own. The new information that changed the fold's calculus: per-model servers must **derive from** the shared machinery, and COHRES001 makes `Database.Hosting` unreferenceable by area libraries — a base class living in the hosting module is underivable by exactly the packages that need it. The generic machinery (session state machine/pump, framing, auth/idle/session guardrails, two-phase drain) therefore moved to the resurrected `Assimalign.Cohesion.Database.Server` (refs: root + `Connections`; Protocol/Security transitively via the root). What the fold got right is retained: `Database.Hosting` still composes servers into the host process — it just no longer owns their implementation, and is now composition-only (root + `Hosting` refs; `Connections` dropped). `DatabaseServerOptions` lost its `Engines` list (the derived server supplies its single engine). **Superseded 2026-07-14** — the per-model direction stands, but the shared base itself was folded into `Database.Sql`; see the next row. |
| **The server machinery is Sql-internal; the root contract is the only area-wide server requirement** (2026-07-14, owner decision — the third placement of the server machinery: Hosting fold 2026-07-12 → shared `Database.Server` base 2026-07-13 → folded into `Database.Sql` 2026-07-14) | The shared `Database.Server` guided base was premature abstraction from n=1: exactly one model server existed, and the future model servers are expected to diverge from the SQL-shaped execute pump (Blob wants streaming, KV wants binary command paths — not header/row/complete statement framing). The machinery (accept loop, session pump, guardrails, two-phase drain) moved inside `Database.Sql` as the internal implementation behind `SqlDatabaseServer` (options renamed `SqlDatabaseServerOptions`), and the project was deleted. The root contracts (`IDatabaseServer`/`IDatabaseServerContext`/`IDatabaseServerSession`) are untouched and remain the only area-wide requirement — future model servers implement them directly against `Connections` + `Protocol` (via the root), their own way. **Extraction trigger:** when the second model server is built, extract the then-proven common core — predicted: session table + guardrails + two-phase drain, NOT the execute pump — into a shared library, with evidence; model #2's implementer extracts instead of copy-pasting. **The trigger fired 2026-07-14** — see the next row. |
| **The trigger fired: the proven core is extracted into `Database.Server`** (2026-07-14, the second model server — the fourth and evidence-based placement of the server machinery: Hosting fold → shared base → Sql-internal → extracted shared core) | Building `KeyValueDatabaseServer` (#917) supplied the evidence the trigger demanded, and the evidence **exceeded the prediction**: the predicted core (session table, guardrails, two-phase drain) proved common — and so did the handshake *and the execute pump*, because the second model rides the root's text-execute seam (its command grammar travels the existing Execute message; its results ride the generic result framing — the predicted "KV wants binary command paths" divergence never materialized, by the model's own recorded grammar decision). The extraction scope followed the evidence: `Assimalign.Cohesion.Database.Server` (refs: root + `Connections`) carried the whole machinery as the guided `DatabaseServer` base + `DatabaseServerOptions`; `SqlDatabaseServer` and `KeyValueDatabaseServer` were thin sealed derivations in their model packages; `Database.Hosting` untouched. **Superseded by owner review, 2026-07-14 — see the next row.** |
| **Per-model duplication: the shared `Database.Server` library is removed; each model carries its own full copy of the server machinery** (2026-07-14, owner decision on review of the extraction evidence — the fifth and settled placement: Hosting fold → shared base → Sql-internal → extracted shared core → per-model copies) | The owner reviewed the fired trigger's evidence (preserved in §3.10) and chose per-model duplication anyway, with the trade-off stated and accepted: **model independence outweighs the duplication/drift cost**. Each model package (`Database.Sql`, `Database.KeyValuePair`) carries its own copy of the session pump, handshake, guardrails, two-phase drain, and framing glue as internals behind its sealed `{Model}DatabaseServer` (options standalone per model; refs: root + `Connections`); **wire-behavior parity is maintained by the protocol contract and per-model E2E suites, not by shared code**. Explicitly rejected: linked-source `<Compile Include>` tricks and shared-internals assemblies (hidden shared libraries — divergence per model is the point). The evidence-driven `AffectedCount` fix from the extraction is kept in both copies. The root contracts (`IDatabaseServer`/`IDatabaseServerContext`/`IDatabaseServerSession`) remain the only area-wide server requirement; `Database.Hosting` still composes any `IDatabaseServer` via the root seam. The shared-core fake-engine suite was redistributed: each model's server suite now covers its own copy's machinery behavior (session lifecycle, guardrails, drain, error taxonomy). |
| **Child roots roll up under the root** (2026-07-13, owner decision) | Unlike the Web area, the database has a vast base-component surface, broken out as child roots for separation of concerns and testability: `Types`, `Language`, `Storage`, `Transactions`, `Execution`, `Protocol`, `Security`, `Governance`. The root references THEM; no child references the root — so each stays independently consumable and one root reference delivers the whole base surface. Consequences: `ProtocolVersion` moved home to `Protocol` (plain static `Current`), `TransactionId`/`TransactionState` moved down to `Transactions`, `ProtocolException`/`TransactionAbortedException` re-rooted on `Exception` (child roots own independent exception roots — `DatabaseException` covers the root and everything above it), and `Database.Hosting`'s COHRES002 exemption became unnecessary (Protocol/Security arrive transitively via the root). The rejected alternative — children referencing the root for shared vocabulary — made Protocol/Transactions unaggregatable and pushed exemptions into the hosting module. |
| **The resource instance is the customer's `Sdk.Database` executable; `Database.Application` is retired** (#973, 2026-09-07; supersedes #906) | One concept now has one name and owner: the customer's ordinary project and its `Program.cs` are both the executable and the resource definition. `CohesionApplicationModel=enabled` adds manifest/typed-resource/default-control-plane generation at build time; disabled stays plain. The framework-owned `.Application` project made image ownership and composition ambiguous, so it was deleted. The real-process acceptance fixture is the non-packable `resources/Database/Assimalign.Cohesion.Database.Testing/fixtures/Assimalign.Cohesion.Database.SampleHost`; `Database.Testing` is the area's one explicit hosting-isolation exemption holder. **Superseded 2026-11-02 by #1759:** the generated resource design is retired; #1785 supplied Database.Hosting.ApplicationModel and explicit AddResource registration, with unmanaged/managed behavior and a generic gateway declaration, until #1869 removed it with the old application model (2026-11-18). |
| **Provision before accept, independent of verb order; retain one C# schema model** (#973, 2026-09-07; compiled/apply delivered by #857–#859) | `builder.AddDatabase(engine, name, schema)` compiles the one retained declaration and registers `DefaultDatabaseProvisioner` with its immutable `CompiledSchema`; `DatabaseApplication` always starts all additional services before every server wrapper. The model database diffs/applies only that compiled contract and records its hash after convergence. A separate administration or build-only schema vocabulary would violate the code-first prime directive and invite drift. **Mechanism superseded by B1 (owner decisions 49 to 58 of 2026-10-09):** the principle stands, but the SQL engine builder declares its databases and provisions them while the engine is built, inside application Build, so the Hosting verbs, the provisioner service and the root `CompiledSchema` are deleted. |
| **The `admin` endpoint is the Database default control plane, implemented with private Web hosting** (#973, 2026-09-07; delivers #168) | `Database.Hosting` privately consumes `Web.Hosting`/`Web.Health` and App.Database carries that private runtime closure. This keeps the owner's HTTP-delivered-health principle and one health implementation across resource kinds while preserving the public Database boundary. Rejected: a leaner hand-rolled `/readyz` responder over `Http.Connections`, because it would reimplement health outside the Web area. `DatabaseApplicationContext` implements the `Hosting.Health` `IHealthContributor` contract and derives engine health from `State` and `Workers`; generated code registers the `Hosting.Resources` plane only for enabled executables. Readiness additionally gates on the outer host reaching `Started` (all servers accepting), while liveness remains process-oriented; gateway-scoped namespaced routes require the bootstrap credential and fail closed if none was supplied. **Superseded 2026-11-02 by #1759:** the generated admin registration was retired. T3 run EN-A1 later bound the retained health service through the runtime's `http` endpoint. |
| No `.Language` for Blob and KeyValuePair | Blob exposes container and stream operations. KeyValuePair parses its [command grammar](../../../resources/Database/Assimalign.Cohesion.Database.KeyValuePair/docs/COMMANDS.md#grammar) inside the model and dispatches typed requests. |
| SQL migrations | The SDK and `Sql.Schema.Migrations` call `SqlSchemaMigrationPlanner.PlanForScript` with the latest baseline or recorded document respectively. The add-on includes the schema history statements. SQL commits each statement and resumes from its receipt. |
| Key-value engine identity | `EngineModel.KeyValuePair` matches the project name. Hosting writes the enum name `KeyValuePair` in `database.json`. |
| Engines are self-sufficient; `Database.Hosting` is composition-only | The area is the platform's data layer (R10): embedded consumers must get identical durability. If the host owned flush/checkpoint work, embedded mode would silently lose ACID. |
| Encryption at rest sits under the buffer pool, keyed by `Security.DataProtection` | Engines/models stay encryption-unaware; key material and rotation policy stay in the one platform key-management stack instead of a second bespoke one (the #774 lesson). |
| **A database's directory is the lower case of its name; one name rule for every OS** (#1392, 2026-10-10) | `DatabaseFileNames` maps equal names to one directory on every OS. Each model names its files for the model, and the storage header keeps the spelling supplied at creation. See §3.3 for the rules and rejected alternatives. |
| `Database.Embedded` elevated from post-MVP to MVP-adjacent | Platform resources (ConfigurationStore, SecretStore, Scheduler) need a data layer before the hosted service matures; embedded-first is how they get it without coupling to server operations. |

### Concrete-first owner decisions

The owner approved #1255 D1–D12 on 2026-10-04 under O34a. The
[Database area rules](../../../.claude/rules/database-area.md#type-shape) govern the five
models, kernel and clients (D1, D2). The
[interface inventory](../../../.claude/rules/database-area.md#where-interfaces-survive)
lists the four remaining interfaces covered by D3. `DatabaseInstance` avoids a type/namespace
collision (D4). The five model engine builders are sealed with internal constructors (D5).
Models own execution and transaction brackets (D6). D11 accepts the preview source break.

| Decision | Contract and owner |
|---|---|
| D7, D12 | Execution owns [row access](../../../resources/Database/Assimalign.Cohesion.Database.Execution/docs/DESIGN.md#row-access-contract-1264) and [non-null result diagnostics](../../../resources/Database/Assimalign.Cohesion.Database.Execution/docs/DESIGN.md#request-and-result-families). Optional inputs can still be absent. |
| D8 | Blob and Documents put the operations on typed sessions. Disposing `session.Database` closes the underlying database. See [Blob session ownership](../../../resources/Database/Assimalign.Cohesion.Database.Blob/docs/DESIGN.md#sessions-concurrency-and-ownership). |
| D9 | Each model's storage strategy is internal abstract. The [test-double rules](../../../.claude/rules/database-area.md#test-doubles) govern fault injection through the model's own test assembly. |

The root constructors remain protected because the model leaves ship separately. Whether to add
an analyzer that restricts external derivation, or checks that typed forwarders use the public
base entry point, remains open. Review currently enforces the forwarding rule.

### Finished programs cited by name

B1–B3 identify builder phases in #1353 and provider batches in #1343.

| Name as cited | Work item | Labels in use | Where the contract lives now |
|---|---|---|---|
| Concrete-types plan | #1255, phases #1256–#1264 | P0 rules, P1 unused seams, P2 kernel, P3 root bases, P4 model leaves, P5 clients, P6 composition, P7 Studio and former ApplicationModel, P8 row and parser bases. D1 concrete-first, D2 area scope, D3 surviving interfaces, D4 `DatabaseInstance`, D5 sealed builders, D6 retired pipelines and placeholders, D7 row access, D8 session-bound operations, D9 internal strategies, D10 journal fix before P2, D11 preview break, D12 non-null collections. | [Owner decisions](#concrete-first-owner-decisions), [type shape](../../../.claude/rules/database-area.md#type-shape), [row and language bases](../../../resources/Database/Assimalign.Cohesion.Database/docs/DESIGN.md#shared-row-and-language-bases-1264) |
| Engine extensibility design | #1353 | B1 model provisioning and builders, B2 provisioning hardening, B3 other four model builders, E1 bound expressions, E2 function ABI and built-ins, E3 domains and casts, E4 SQL-defined functions, domains and scripts, P7 Studio typed fields and former ApplicationModel verification. | [Provisioning](../../../resources/Database/Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#provisioning-with-declared-scripts), [model builders and Studio](#35-hosting-and-orchestration), [bound expressions](../../../resources/Database/Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#bound-expressions-e1), [functions](../../../resources/Database/Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#functions-e2), [domains](../../../resources/Database/Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#types-domains-and-casts-e3), [SQL definitions and scripts](../../../resources/Database/Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#sql-defined-functions-domains-and-declared-scripts-e4) |
| Database event-sources plan | #1343 | D1 emitting assembly, D2 private providers, D3 levels, D4 activity pairs, D5 disabled-path cost, D6 counters, D7 thresholds, D8 payloads, D9 swallowed faults. Q1 statement failure level, Q2 slow thresholds, Q3 sensitive data, Q4 principals, Q5 NativeAOT default, Q6 SQL index-read failures. B1 root, B2 Storage, B3 Transactions and Indexing, B4 wire and clients, B5 model servers and recovery, D post-redesign Hosting and SQL diagnostics. | [Area Diagnostics](#diagnostics-one-event-source-per-assembly), [provider catalog](../../EVENT_SOURCES.md#cohesion-event-sources), [NativeAOT](../../EVENT_SOURCES.md#nativeaot), [SQL row-read errors](../../../resources/Database/Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#error-model) |

Section numbers in these citations, such as §6.4, refer to the retired files in Git history.

## 7. Related documents

- [README.md](../../../resources/Database/README.md) — area overview and project catalog
- [Database API rules](../../../.claude/rules/database-area.md) and [hosting isolation](../../../.claude/rules/resource-areas.md#the-hosting-isolation-rule-build-enforced-all-areas)
- [Database.Hosting design](../../../resources/Database/Assimalign.Cohesion.Database.Hosting/docs/DESIGN.md#composition) — host composition and lifecycle
- `libraries/Hosting/Assimalign.Cohesion.Hosting/docs/DESIGN.md` — the per-service execution menu the host composition follows
- `docs/SERVICE_LAYER_DESIGN.md` §Database, `docs/programs/SERVICE_STORY_REQUIREMENTS.md` §Database — the earlier requirement passes this design reconciles

## Phase 29 hosting composition

The owner-approved [hosting design](../../programs/DATABASE_HOSTING_DESIGN.md), with its implementation corrections, is now Add intent → one-shot Build → engine access / Run. All five model verbs are deferred and return the application builder. No Use method is introduced. Each model owns a sealed engine builder with options and deferred worker/server factories. `DatabaseName` is the root and concrete engine name parameter for create/open/drop/lookup operations.

Hosting snapshots engine-owned servers for start and stop, disposes factory-created engines,
borrows registered instances and builds one configuration manager and interpreted service
provider per application. Lifecycle services start in registration order before the optional
health listener, reopen service and servers. Servers drain first. Application disposal closes
owned products before infrastructure and aggregates cleanup failures. See the
[Hosting design](../../../resources/Database/Assimalign.Cohesion.Database.Hosting/docs/DESIGN.md)
for ownership, configuration precedence and failure rules.

## E4 persisted SQL extensions

Sql.Language owns function and domain grammar. SQL's catalog component owns immutable
definitions and script receipts. Its engine binds, executes and provisions them. Each database merges SQL definitions
with engine registrations. `SqlDatabaseBuilder.Script` and `Scripts` share declaration
order and recover at statement boundaries. Only static declarations use the script-set
digest and generation shortcut. The typed add-on registers one supplier in this order.
The SDK emits compiled schemas and refuses explicit `Script` and `Scripts` declarations
with COHDBSDK110. Its [script artifact decision](../../../sdks/Assimalign.Cohesion.Sdk.Database/Tasks/docs/DESIGN.md#e4-script-artifact-decision)
describes how to deploy scripts before Verify-mode startup.
