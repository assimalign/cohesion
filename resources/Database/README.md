# Cohesion Data Platform (`resources/Database/`)

Five independent Cohesion database engines — **SQL**, **Documents**, **Graph**, **Blob**, and **KeyValuePair** — share one durable OLTP kernel (storage, write-ahead logging, transactions, indexing). A hosted database is an ordinary customer-owned `Sdk.Database` executable whose `Program.cs` composes its engines, code-first schema, servers, and provisioning. See the [area design](../../docs/resources/Database/DESIGN.md) for the architecture, requirements, and decision log.

A model server requires a configured listener. For TCP, configure it with Database.Tcp's
`Listen(endpoint)` or
[`Listen(endpoint, tlsOptions)`](Assimalign.Cohesion.Database.Tcp/docs/OVERVIEW.md#listen-over-tls).
Without an authenticator, both listeners accept every caller on loopback only. For any other
address, including wildcards, set `server.Authenticator`, or `server.AcceptPasswords` on a TLS
listener. Otherwise `Build()` fails with
[CK07103](Assimalign.Cohesion.Database/docs/ERROR-CODES.md#kernel). With either of them, declare who
may use a database with
[`database.AddPrincipal(...)`](Assimalign.Cohesion.Database.Security/docs/OVERVIEW.md#principals-of-a-database).
Any other caller is refused.

Enable HTTP health with `builder.AddHealthEndpoint(uri)`.
Hosting's health observations cover each engine and database, plus the database.accepting
accept gate, which a failed listener makes Unhealthy. Offline databases are Unhealthy. Active maintenance can report Degraded with
progress details. Each check evaluates only its engine, or the host accept gate,
without opening or waiting for databases. Stored databases never attempted by this process are
absent from health in every model. Failed stored opens remain Unhealthy through immutable
DatabaseEngine.FailedOpens snapshots until successful open/create/drop, absence or disposal clears
them; an offline instance merges its cause with pending reopen attempts and fault, and an online
instance outranks a stale pending entry. Pending reopens outrank failed-open records (#1790),
which need repair and an explicit open.

The old application model's Database integration, `Database.Hosting.ApplicationModel`
(`builder.Services.AddResource(...)` and its health contributors), was removed in #1869 with the
old model on 2026-11-18.

## Storage corruption diagnostics (#1160)

`DatabaseCorruptionException` with `CK06003` is the area-wide signal for damaged storage,
including corruption wrapped in coded engine exceptions or an `AggregateException`. It names
the database and affected page and retains the storage cause. When open is refused, an engine
also includes its previous model diagnostic as an additional entry: Graph `CG06018`,
Documents `CD06103`, and Blob `CB06004` retain their unrecoverable-files diagnosis. Existing
coded diagnostics are preserved too. Wire consumers can recognize either the common corruption
signal or the model code; a damaged read never becomes a successful result with data omitted.

## Area root, child roots, and model families

`Assimalign.Cohesion.Database` is the **area root**. It holds only what is true of
every model, including the engine, database, session and transaction contracts,
object ownership, value objects and exceptions.
It composes the **child roots** `Types`, `Language`, `Storage`, `Transactions`,
`Indexing`, `Execution`, `Spatial`, `Text`, `Protocol`, and `Security`. The dependency
arrow always points **root → child**; a child root never references the area root.

**A project whose name contains a model segment — `*.Sql.*`, `*.Documents.*`,
`*.Graph.*`, `*.Blob.*`, or `*.KeyValuePair.*` — is a model family member. It owns
its model's vocabulary; engines inherit the area root, while Protocol and language packages remain independent.** Relational tables, document
collections, graph edges, and blob containers live in their model family, never in
the area root.

The root owns the object-ownership contract (`DatabaseObjectOwner`,
`DatabaseObjectLockedException`) shared by four model catalogs. Each model owns
its provisioning vocabulary. [Database.Sql.Schema](Assimalign.Cohesion.Database.Sql.Schema/docs/DESIGN.md)
compiles string-named tables, columns, keys and indexes. One database can declare
`dbo` and several named SQL schemas. The SDK uses the same compiler, canonical
serializer and migration planner without referencing the SQL engine or transports.

[Database.Sql.Schema.Migrations](Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/OVERVIEW.md)
adds the `Schema`, `Domain` and `AllowDestructiveChanges` builder extensions.
Automatic migrations read `dbo.__cohesion_schema` and record the new document
last. They also log the SQL in `dbo.__cohesion_changes` when the plan has work. The SQL engine runs declared scripts in order during Build. Each statement
commits independently. After interruption, supply the same declaration to resume
after the committed prefix. Verify checks the recorded state without executing scripts.
For authored SQL, choose a [change log](Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/OVERVIEW.md#change-log)
to adopt existing objects and run pending changes. A schema alongside the log
checks its result in memory. Both use `dbo.__cohesion_changes` for history.
An older release can [roll back newer changes](Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/OVERVIEW.md#roll-back-to-an-older-release)
by enabling `AllowRollback()` for one start. A missing change blocks startup
if a change still declared without `RunOnChange()` first ran after it.

[Database.Graph.Schema](Assimalign.Cohesion.Database.Graph.Schema/docs/OVERVIEW.md)
turns named nodes, edges, properties and indexes into GQL statements. Choose each
property's type explicitly and use `NotNull()` for required values. Index names
are unique across the graph. The library has no dependency on the Graph engine.
[Database.Graph.Schema.Migrations](Assimalign.Cohesion.Database.Graph.Schema.Migrations/docs/OVERVIEW.md)
compares the declaration with the graph type, indexes and ownership at startup.
It registers one callback and stores no schema history. A named Graph script runs
once, in order with callbacks. Its name and statement digest commit with its changes.
Put a repair before `Schema` so the declaration sees the updated data.

`DatabaseObjectOwner` distinguishes `Schema` objects from `Adhoc` objects. SQL
uses `Schema` for objects created by static and supplied scripts, including scripts
from the add-on. SQL refuses direct ad-hoc changes to those definitions. The [system-view matrix](Assimalign.Cohesion.Database.Sql.Language/docs/DIALECT.md#system-view-matrix-c1)
describes how to inspect ownership and how the check applies to dependent objects.

## Project map

An arrow means "references": `Database.Hosting --> Database` reads
`Database.Hosting` references `Assimalign.Cohesion.Database`.

```mermaid
flowchart LR
    P0["Database — area root"]
    P2["Database.Client"]
    P3["Database.Hosting — runtime module"]
    P4["Database.Testing"]
    HOSTFAM["Assimalign.Cohesion.Hosting family — L2"]
    PRIV["other areas, referenced privately"]
    P0 -->|"private"| PRIV
    P0 --> Spatial["Database.Types.Spatial"]
    P0 --> Types["Database.Types"]
    Spatial --> Types
    P2 --> Wire["Database.Protocol"]
    P2 --> Types
    P3 --> P0
    P3 --> HOSTFAM
    P3 -->|"private"| PRIV
    P4 --> P3
    P4 --> HOSTFAM
    P0 -.->|"COHRES001 ✗"| P3
```

Solid edges are the references this area permits. The dotted edge is the one `COHRES001`
rejects: **the area root and feature libraries may not reference `Database.Hosting`**.
The area root and its feature
libraries likewise reference no `Assimalign.Cohesion.Hosting*` library at all (`COHRES004`).

`Database.Testing → Database.Hosting` uses the area's **single sanctioned exemption**:
the test factory drives the concrete runtime, which cannot
be done through abstractions alone, so the project declares
`CohesionHostingIsolationExemptions` in its own csproj. A second exemption holder needs the
deviation protocol in [deviations.md](../../.claude/rules/deviations.md). Under `COHRES002`, the
hosting module may reference any library in its own area except `Database.Testing`, the two
framework producers (`Database.Refs` and `Database.Runtime`), and test, example, sample and
fixture projects.

The diagram is the area's **spine** — the root, the runtime module, the hosting-family
integrations, and the client and test packages. The area has more
projects than one readable diagram holds; the table below and `docs/DEPENDENCIES.md` carry
them all.

The Graph engine and client share the wire types. The engine and schema library
share the language. The migrations library depends on the engine and the
declaration library.

```mermaid
flowchart LR
    Schema["Database.Graph.Schema"] --> Root["Database"]
    Schema --> Lang["Database.Graph.Language"]
    Schema --> Types["Database.Types"]
    Migrations["Database.Graph.Schema.Migrations"] --> Schema
    Migrations --> Engine["Database.Graph"]
    Engine --> Root
    Engine --> Lang
    Engine --> Wire["Database.Graph.Protocol"]
    Engine --> Types
    Client["Database.Graph.Client"] --> Wire
    Client --> Types
    Client --> Base["Database.Client"]
```

The full reference graph for every Cohesion assembly, including the exact external dependencies
collapsed above, is in [docs/DEPENDENCIES.md](../../docs/DEPENDENCIES.md).

## Layering

In the repo's L1/L2/L3 model (see `docs/programs/DELIVERY_ROADMAP.md`), this area is **L3.2 — Data Platform**: a service platform built on the L1 foundation libraries (`Core`, `Connections`, `Security`) and the L2 `Hosting` family. The application model is being rebuilt under [`fabric/`](../../fabric/README.md). Database ships to consumers through the `Assimalign.Cohesion.Sdk.Database` MSBuild SDK and the `Assimalign.Cohesion.App.Database` shared framework.

## Project catalog

### Kernel (shared by every model)

| Project | Role |
|---|---|
| `Assimalign.Cohesion.Database` | Area root — engine, database, session, transaction and server bases, exceptions, application composition and object ownership. Rolls up the child roots. |
| `Assimalign.Cohesion.Database.Storage` | Child root — pages, buffer pool, free-space map, journal (WAL), recovery and the backup stream |
| `Assimalign.Cohesion.Database.Transactions` | Child root — MVCC snapshots, isolation levels, lock manager, transaction log seam, `TransactionId`/`TransactionState` |
| `Assimalign.Cohesion.Database.Indexing` | Order-preserving key encoding, B+Trees, compressed posting lists, [versioned HNSW graphs](Assimalign.Cohesion.Database.Indexing/docs/DESIGN.md#hnsw-on-versioned-pages-1627) and snapshot cursors (child root; rolled up by the root) |
| `Assimalign.Cohesion.Database.Types` | Child root — shared types, collation, key encoding, geometry and geography values and codecs |
| `Assimalign.Cohesion.Database.Types.Spatial` | Types-only child root for planar and geographic predicates, measurements, validity and [spatial cell keys](Assimalign.Cohesion.Database.Types.Spatial/docs/DESIGN.md#cell-index) ([overview](Assimalign.Cohesion.Database.Types.Spatial/docs/OVERVIEW.md), [design](Assimalign.Cohesion.Database.Types.Spatial/docs/DESIGN.md)) |
| `Assimalign.Cohesion.Database.Types.Text` | Types-only child root for versioned text analysis, immutable vectors and queries, PostgreSQL and Lucene-subset query parsing, matching and document-local ranking ([overview](Assimalign.Cohesion.Database.Types.Text/docs/OVERVIEW.md), [design](Assimalign.Cohesion.Database.Types.Text/docs/DESIGN.md)) |
| `Assimalign.Cohesion.Database.Execution` | Child root — model-neutral request/result families (Types-only dependency) (`DatabaseRequest`, `DatabaseResult`, `DatabaseResultSet`, `DatabaseRow`) |
| `Assimalign.Cohesion.Database.Language` | Child root — shared lexer/parser and diagnostic-production infrastructure; diagnostic value types live in Types |
| `Assimalign.Cohesion.Database.Memory` | **Placeholder** — no storage implementation |

### Model engines

The root session has lifecycle, state and transactions. Sql, Documents and Graph use
`DatabaseLanguageSession<TRequest>`; KeyValuePair uses `DatabaseExecutionSession<KeyValueRequest>`
with an internal wire parser, and Blob has no execute member.

All five engines keep the catalog in `src/Internal/Catalog/` and the storage component in
`src/Internal/Storage/`. Both are internal.
The model namespaces expose `SqlCatalogException`, `KeyValueCatalogException` and
`DocumentConstraintViolationException`. Graph exposes schema definitions through GQL `SHOW` statements.
Each model's Roslyn architecture test enforces engine → Catalog → Storage → shared kernel.
`.Language` (where implemented), `.Protocol`, `.Client`, the SQL and Graph
`.Schema` libraries and the optional `.Tcp` transport are separate projects.

`src/Internal/Engine/Storage/` holds engine persistence composition: storage strategies,
catalog-aware glue, and engine row/entry codecs. These types may use Catalog and engine types.
Transaction record-space adapters and their physical location-packing helpers belong to the
storage layer in `src/Internal/Storage/`. They bind
physical records to the shared transaction kernel without engine dependencies. The architecture
test enforces both adapter and strategy placement across all five implemented models.

The guard also checks each referenced type's containing assembly. Storage permits only the
shared `Database.Storage`, `Database.Transactions`, `Database.Indexing` assemblies
plus the BCL from the actual `Microsoft.NETCore.App` reference pack. Graph Storage also permits
`Database.Types` for index keys, historically reached through Indexing. Catalog permits those plus
the area root and `Database.Types`. Protocol, Language, Schema and Connections remain disallowed. The allowlists were seeded from
the retired Storage/Catalog project references at `a64426436` and checked against current symbol
usages. Engine code has no external-assembly restriction. Cache has no component source, so its
architecture test is deferred until implementation.

| Model | Root project | Notes |
|---|---|---|
| SQL | `Assimalign.Cohesion.Database.Sql` | Ships the SQL engine, declared scripts and recovery, the model's wire-protocol server (`SqlDatabaseServer`), its model builder verbs and a reference to Sql.Protocol for the protocol family; declared dialect in `Sql.Language`; includes its Catalog and Storage components |
| SQL client | `Assimalign.Cohesion.Database.Sql.Client` | SQL commands, typed result sets and affected counts |
| SQL ORM | `Assimalign.Cohesion.Database.Sql.Orm` | Queries and saves an application's [entity classes](Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md) through a context, over the SQL client and the shared [`Assimalign.Cohesion.Orm`](../../libraries/Orm/README.md); NuGet-only |
| SQL language | `Assimalign.Cohesion.Database.Sql.Language` | [Declared SQL dialect](Assimalign.Cohesion.Database.Sql.Language/docs/DIALECT.md), parser, AST and diagnostics |
| TCP composition | `Assimalign.Cohesion.Database.Tcp` | Plain TCP and TLS listeners for all five engines through Connections.Tcp and Connections.Security |
| SQL schema | `Assimalign.Cohesion.Database.Sql.Schema` | Thin SQL schema declarations, compiled relational object shapes, canonical serialization, validation, and migration planning; shared by the migrations add-on and SDK Tasks, with direct references only to the area root, `Database.Sql.Language` (parsing stored DEFAULT text) and `Database.Types` |
| SQL schema migrations | `Assimalign.Cohesion.Database.Sql.Schema.Migrations` | [Builder extensions](Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/OVERVIEW.md) that apply compiled schemas or authored change sets through resumable SQL scripts |
| Documents | `Assimalign.Cohesion.Database.Documents` | Session-bound JSON document engine, OQL query/index-DDL planning and execution, collection ownership, transactional index management and a database-bound wire server; includes its Catalog and Storage components |
| Documents client | `Assimalign.Cohesion.Database.Documents.Client` | NuGet-only pooled OQL rows/documents, versioned CRUD, collection commands and coded diagnostics |
| Documents ORM | `Assimalign.Cohesion.Database.Documents.Orm` | Queries and saves an application's [entity classes](Assimalign.Cohesion.Database.Documents.Orm/docs/OVERVIEW.md) through a context, over the Documents client and the shared [`Assimalign.Cohesion.Orm`](../../libraries/Orm/README.md); NuGet-only |
| Documents language | `Assimalign.Cohesion.Database.Documents.Language` | [OQL queries, mutations, collection and index DDL](Assimalign.Cohesion.Database.Documents.Language/docs/DESIGN.md#supported-clause-matrix), AST, diagnostics and conformance corpus |
| Graph | `Assimalign.Cohesion.Database.Graph` | Durable graph engine, bounded traversal and path execution, database-bound sessions, transport-neutral `GraphDatabaseServer`, and root-builder composition; includes its Catalog and Storage components |
| Graph client | `Assimalign.Cohesion.Database.Graph.Client` | [NuGet-only typed client](Assimalign.Cohesion.Database.Graph.Client/docs/OVERVIEW.md) referencing only Database.Client, Graph.Protocol, Database.Types, Database.Protocol and Connections; scalar GQL results, graph mutations, `SHOW`, and streams of complete graph paths |
| Graph ORM | `Assimalign.Cohesion.Database.Graph.Orm` | Queries and saves an application's [entity classes](Assimalign.Cohesion.Database.Graph.Orm/docs/OVERVIEW.md) as nodes and edges through a context, over the Graph client and the shared [`Assimalign.Cohesion.Orm`](../../libraries/Orm/README.md); NuGet-only |
| Graph language | `Assimalign.Cohesion.Database.Graph.Language` | Executable [ISO/IEC 39075 GQL subset](Assimalign.Cohesion.Database.Graph.Language/docs/DESIGN.md#standard-decision-193), pattern AST, diagnostics and conformance corpus |
| Graph schema | `Assimalign.Cohesion.Database.Graph.Schema` | [C# declarations](Assimalign.Cohesion.Database.Graph.Schema/docs/OVERVIEW.md) of nodes, edges and indexes as ordered GQL statements |
| Graph schema migrations | `Assimalign.Cohesion.Database.Graph.Schema.Migrations` | [Startup comparison](Assimalign.Cohesion.Database.Graph.Schema.Migrations/docs/OVERVIEW.md) of a declaration with live graph definitions and owners |
| Blob | `Assimalign.Cohesion.Database.Blob` | Streaming blob and container API, database-bound sessions, transport-neutral `BlobDatabaseServer`, engine lifecycle, and ownership enforcement over the shared kernel; no `.Language` project; includes its Catalog and Storage components |
| Blob client | `Assimalign.Cohesion.Database.Blob.Client` | [Typed streaming client](Assimalign.Cohesion.Database.Blob.Client/docs/OVERVIEW.md) over shared connection pooling and handshake; bounded upload/download, delete, properties, and prefix listing |
| Blob streaming fixture | `Assimalign.Cohesion.Database.Blob.StreamingFixture` | Non-packable process fixture under `Blob/fixtures/`, exercised by Blob tests to verify bounded-memory streams and crash recovery |
| Blob wire streaming fixture | `Assimalign.Cohesion.Database.Blob.Client.StreamingFixture` | Non-packable process fixture under `Blob.Client/fixtures/`; transfers 256 MiB through the real client/server over InMemory with a 64 MiB managed heap |
| KeyValuePair | `Assimalign.Cohesion.Database.KeyValuePair` | Ordered key space, conditional writes by etag, catalog, storage and `KeyValueDatabaseServer` with an internal [command grammar](Assimalign.Cohesion.Database.KeyValuePair/docs/DESIGN.md#typed-execution-and-the-wire-command-grammar) |
| KeyValuePair client | `Assimalign.Cohesion.Database.KeyValuePair.Client` | Typed entry operations, scans, key-space discovery, function calls and statistics |
| KeyValuePair ORM | `Assimalign.Cohesion.Database.KeyValuePair.Orm` | Finds and saves an application's [entity classes](Assimalign.Cohesion.Database.KeyValuePair.Orm/docs/OVERVIEW.md) by their keys through a context, over the KeyValuePair client and the shared [`Assimalign.Cohesion.Orm`](../../libraries/Orm/README.md); NuGet-only |
| Cache | `Assimalign.Cohesion.Database.Cache` | **Placeholder** — empty `Class1` only |
| Cache client | `Assimalign.Cohesion.Database.Cache.Client` | **Placeholder** — no client implementation |
| Cache language | `Assimalign.Cohesion.Database.Cache.Language` | **Placeholder** — no parser implementation |

### Model wire contracts

| Project | Role |
|---|---|
| `Assimalign.Cohesion.Database.Sql.Protocol` | Single owner of Sql wire messages, codecs, model family and transfer DTOs; independently consumed by engine and client |
| `Assimalign.Cohesion.Database.Graph.Protocol` | Single owner of Graph wire messages, codecs, model family and transfer DTOs; independently consumed by engine and client |
| `Assimalign.Cohesion.Database.Documents.Protocol` | Single owner of Documents wire messages, codecs, model family and transfer DTOs; independently consumed by engine and client |
| `Assimalign.Cohesion.Database.KeyValuePair.Protocol` | Single owner of KeyValuePair wire messages, codecs, model family and transfer DTOs; independently consumed by engine and client |
| `Assimalign.Cohesion.Database.Blob.Protocol` | Single owner of Blob wire messages, codecs, model family and transfer DTOs; independently consumed by engine and client |

DatabaseRow is the shared NVI row boundary: the base checks ordinals after capability checks, and six
sealed model, client and plan-description leaves supply typed cores with their existing
conversions. See [Execution DESIGN](Assimalign.Cohesion.Database.Execution/docs/DESIGN.md#row-access-contract-1264).

Each implemented remote client references its model Protocol and shared Client/Protocol/Types/Connections; Documents.Client also references Execution. No remote client references an engine or the area root. The six client exceptions derive directly from System.Exception and retain local read-only Diagnostics snapshots. COHDBCLIENT001 protects this boundary in both project and resolved-reference layers.

### Service surface, hosting, orchestration

| Project | Role |
|---|---|
| `Assimalign.Cohesion.Database.Protocol` | Child root — framing, handshake, lifecycle, errors, version negotiation, and immutable model-family binding |
| `Assimalign.Cohesion.Database.Client` | Shared client core: connection settings, pooling, handshake, framing, and model-exchange lifetime; model clients materialize results |
| `Assimalign.Cohesion.Database.Security` | Child root — the authentication contract (`DatabaseAuthenticator`, an abstract base the application implements, and its `AllowAll`), which returns the caller as a `ClaimsPrincipal`, and the three roles (`DatabaseRole`) |
| `Assimalign.Cohesion.Database.Hosting` | Composes `Host<TContext>` through `DatabaseApplication.CreateBuilder(args)`. Engine Build opens and provisions declared databases before servers accept. Lifecycle services registered through `builder.Services` start before the optional health listener, reopen service and servers. Servers drain first. The internal admin service privately hosts Web health routes. |
| `Assimalign.Cohesion.Database.Testing` | The area's sole hosting-isolation exemption holder; `DatabaseApplicationTestFactory.FromProgram<Program>()` runs the resource's real entry point |
| `resources/Database/Assimalign.Cohesion.Database.Testing/fixtures/Assimalign.Cohesion.Database.SampleHost` | Non-packable `Sdk.Database` executable with build-time schema compilation; composes a SQL table/index schema and the TCP server in `Program.cs` and runs the schema add-on before accept |
| `Assimalign.Cohesion.Database.Embedded` | In-process consumption facade — how other platform resources embed their data layer |

## Dependencies on other areas

- `libraries/Core` — foundational primitives (everywhere)
- `libraries/Hosting/Assimalign.Cohesion.Hosting` — host lifecycle and background work registered
  through `builder.Services.AddSingleton<IHostService>(...)` in `Database.Hosting`.
  The Database root and feature libraries reference no hosting library (O34).
- `libraries/Connections` — transport drivers for the per-model servers (`Database.Sql`'s `SqlDatabaseServer`, and every future model's server)
- `resources/Web` — private implementation details: the root's existing Web dependency plus
  `Web.Hosting`/`Web.Health` in `Database.Hosting` for HTTP health. The coordinated
  `CohesionPrivateProjectReference`/`CohesionFrameworkPrivateAssembly` path keeps that closure in
  the `App.Database` runtime pack and out of its reference surface.

## Building

The area solution is `Assimalign.Cohesion.Database.slnx`. Individual projects build with `dotnet build <project>` (build `build/Tasks` first in a fresh clone/worktree so the custom MSBuild tasks exist).
