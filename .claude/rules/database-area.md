---
paths:
  - "resources/Database/**"
  - "sdks/Assimalign.Cohesion.Sdk.Database/**"
---

# Database Area (`resources/Database/**`)

Rules specific to the Database resource area. The concrete-first deviation applies only to
projects under `resources/Database/`. This file also loads for `Sdk.Database` because it binds
the area's type names (the extractor's metadata-name strings). Code there keeps the
general rules, interface-first included. The rules here layer on `resource-areas.md`, whose
hosting-isolation rules (COHRES001/002/004) apply here unchanged. The
[Database area record](../../docs/resources/Database/DESIGN.md#concrete-first-owner-decisions)
identifies the decisions under #1255 and O34a.

## The concrete-first rule (owner decision, 2026-10-04)

> **Database public API is sealed concrete types. An abstract base exists only where a real
> variant set exists, where `Database.Hosting` must stay model-agnostic under COHRES002, or where
> a lower assembly drives a seam that a higher assembly or the application implements.
> Interfaces survive only in the five places listed below.**

This replaces two general rules for this area: "Public APIs use interfaces" and "Interface-first
with a guided abstract base" (`general-rules.md`). The owner gave the direction on 2026-10-03.
On 2026-10-04 the owner approved the decision list in #1255, which names this deviation and
scopes it to this area, as `deviations.md` requires. The decision supersedes three earlier
ones: the 2026-10-02 decision that `ISqlDatabaseEngineBuilder` is "meant to be implemented
elsewhere", its 2026-10-03 narrowing, and #1232.

**Why the Database area differs from Web.** A Web feature plugs into one pipeline from many
packages, so the interface is the contract several implementations meet. A database engine is
specific to its runtime: its storage format, transaction kernel and wire protocol. There is no
second `SqlDatabaseEngine` to substitute, so an interface adds a public type and a cast at every
typed call site, and gives nothing in return. ADO.NET has the same shape: abstract bases with
public non-virtual members (`DbConnection`, `DbTransaction`) and sealed provider types
(`NpgsqlConnection`, `NpgsqlTransaction`). The change is about API shape, not speed: under
NativeAOT, the dispatch shape does not move engine throughput (the plan has the measurements).

**New code follows the rule now.** Add no new public interface to any Database project
(owner decision, 2026-10-04). Existing interfaces leave on the plan's schedule. Until a project's
phase lands, its existing interfaces stay, but nothing new is built on them.

## Where interfaces survive

Exactly four. After phase 8, `rg "public interface" resources/Database --glob '**/src/**'` lists
only these.

| Interface | Project | Why it stays |
|---|---|---|
| `IDatabaseApplication` | Database (root) | The cross-area composition seam fixed by O34 for all 18 areas. `DatabaseApplication` already derives from `Host<DatabaseApplicationContext>`, and C# has single inheritance. |
| `IDatabaseApplicationBuilder` | Database (root) | Same seam. Root verbs are explicit-interface shims (`resource-areas.md`). Only its signatures are retyped: `AddEngine(DatabaseEngine)` and `AddEngine(string name, Func<IDatabaseApplicationContext, DatabaseEngine>)`, whose name the hosting layer reserves at registration (owner decision 52 of 2026-10-09). |
| `IDatabaseApplicationContext` | Database (root) | Same seam. `DatabaseApplicationContext` already derives from `HostContext`. |
| `IDatabaseApplicationTestFactory` | Database.Testing | Parity with Web.Testing's `IWebApplicationTestFactory`. It is the test-harness surface, not an engine model. |

`IHostService`, which `Database.Hosting` implements, belongs to `libraries/Hosting`. This rule
covers Database's own API contracts. BCL interfaces such as `IAsyncDisposable`, `IDisposable`
and `IEquatable<T>` on value objects stay.

## Type shape

1. **Sealed by default.** Every public leaf is `sealed`: engines, databases, sessions,
   transactions, servers, builders, catalogs, clients and connections. When an internal
   implementation becomes the public type, it keeps an `internal` constructor. When
   construction must cross an assembly boundary, the type gets a public static factory on
   itself (`SqlClient.Create(...)`). Parameterless construction uses public constructors
   (`new LockManager()`, `new StoragePageLatch()`, owner decision 61). The
   `public static class X` + `public interface IX` + `internal DefaultX` triplet collapses into
   one `public sealed class X`. A factory may also sit on an abstract base and return its
   internal default leaf, the `Aes.Create()` shape (`ProtocolFrameReader.Create(...)`).
2. **Abstract only for a variant set, for Hosting, or for an inverted seam.** A base exists
   when one of three things holds:
   - **variant set:** two or more implementations ship (the root session, transaction and server
     session; `DatabaseExecutionSession<TRequest>` for Sql, Documents, Graph and KeyValuePair,
     with `DatabaseLanguageSession<TRequest>` for the three language models;
     `TransactionRecordSpace`; the protocol frame reader and writer; `DatabaseClient`,
     `DatabaseClientOptions`, `DatabaseConnection` and `DatabaseClientException` for Sql,
     KeyValuePair, Graph, Documents and Blob);
   - **Hosting:** `Database.Hosting` must treat every model alike under COHRES002 (the root
     engine, database, server and engine worker);
   - **inverted seam:** a lower assembly drives the type and a higher assembly or the
     application implements it (an exchange `Database.Client` runs, a record space the
     coordinator drives, an authenticator the servers call, a client observer).

   A single implementation that fits none of the three never gets an abstract base "for later".
   The plan records which case each base meets.
3. **Constructor visibility follows assembly topology.**
   - A base whose leaves live in other shipped assemblies gets a `protected` constructor. That
     applies to the root bases and to child-root seams implemented in model assemblies. It
     cannot be closed, because `InternalsVisibleTo` between shipped libraries is banned
     (`general-rules.md`). Non-virtual members and sealed leaves keep it tight.
   - A base whose leaves all live in one assembly gets a `private protected` constructor. The
     owning project's own test assembly can still derive through its test-only
     `InternalsVisibleTo`; any other assembly fails with CS0122.
   - A base that need not be public at all is `internal abstract` (the storage strategies, the
     transaction log).
4. **Public members are non-virtual (NVI).** Public members own argument validation, disposed and
   state checks, the cancellation fast path, the state machine and telemetry. Each calls a
   `protected abstract …Core` or `…CoreAsync` member with no default body. One kind of public
   member may be abstract: a getter for state the leaf computes or owns
   (`DatabaseServer.Sessions`, `DatabaseServerSession.DatabaseSession`), which leaves override
   covariantly (rule 7). A `Supports*` capability flag is not virtual: it is a non-virtual
   getter over a value the protected constructor sets (rule 6). `protected virtual` is allowed in
   three cases only:
   - the `Core` of an optional capability paired with a public `Supports*` flag. The flag
     defaults to `false`, the public member throws `NotSupportedException` while it is `false`,
     and the `Core`'s default body throws `NotSupportedException` too.
     `DatabaseInstance` has no capability member (owner decision 50 of 2026-10-09, O34a):
     schema provisioning, its one capability until then, belongs to the SQL model. The SQL
     engine provisions the databases its engine builder declares by running their scripts, and
     `Sql.Schema.Migrations` adds `Schema(...)`, `Domain(...)`, `AllowDestructiveChanges()` and
     `AddDatabase(SqlSchema)` to the builders and supplies each schema change as a script through
     `Scripts(...)` (owner decision of 2026-12-20). Schemas are declared by name, with no row
     types and no member selectors (owner decision of 2026-12-28).
   - a lifecycle hook behind a non-virtual public member, such as `DisposeAsyncCore` behind
     `DisposeAsync`, or a worker's trigger wait behind `Run`.
   - an observer hook. Observer hooks are `protected internal virtual` with empty bodies, so the
     owning client fires them and nobody else can.

   A virtual member whose default body falls back to another member is banned. That is the
   `DbConnection.OpenAsync` trap: the default async open calls the synchronous `Open`.
5. **No generic virtual methods.** NativeAOT never devirtualizes them. A generic method lives
   on a sealed type, on a base as a non-virtual method (the protected
   `DatabaseConnection.ExecuteAsync<TResult>`), or in a static extension member
   (`GetEngine<TEngine>`). A generic *type* with virtual members
   (`DatabaseProtocolExchange<TResult>`) is fine.
6. **The base owns state as fields.** Values fixed at construction (name, model, id, isolation
   level, the owning engine or database, a `Supports*` capability) are non-virtual, field-backed
   getters. A value the type learns once after construction is a field-backed getter too, set
   through a protected, non-virtual one-shot setter that throws on a second call: a server
   session exists from accept, before its handshake, so its negotiated protocol version and
   authenticated principal are set this way (owner decision, 2026-10-06; O34a). State changes go
   through protected, non-virtual methods on the base, never through overridable setters. One
   exception: a transaction's isolation level may be replaced until its first data statement,
   because SQL `SET TRANSACTION` configures the transaction `BEGIN` opened. The protected,
   non-virtual `DatabaseTransaction.TryConfigureIsolationLevel` refuses once an operation ran or a
   savepoint exists (owner decision, 2026-11-02; #1012, #1769). A base that owns products filled in
   by a model assembly, such as an engine's workers and servers, accepts them through
   non-virtual `protected` attach methods. Those methods throw `InvalidOperationException` once
   composition is frozen after build.
7. **Typed surface without casts.**
   - A reference fixed at construction stays a base field. The leaf re-exposes it typed with
     `new`, backed by its own typed field: `public new SqlDatabaseEngine Engine => _engine;`.
     Neither path makes a virtual call.
   - A covariant override (`public override SqlDatabaseSession? DatabaseSession`) is for the
     public abstract getters rule 4 allows: computed or leaf-specific state.
   - An async factory cannot be covariant, because `ValueTask<SqlDatabase>` does not convert to
     `ValueTask<DatabaseInstance>`. The leaf declares
     `public new ValueTask<SqlDatabaseSession> CreateSessionAsync(...)`, which awaits the
     **base public NVI member** and casts once. It never calls the `Core` member directly, which
     would skip the state machine and disposed checks. Reviewers check this on every `new`
     member.
8. **A behavior every model shares lives once, in the root base.** Each model used to carry its
   own copy: the explicit-transaction state machine (#1188/#1225), the "transaction already
   active" check, attach and dispose ordering. Each model now supplies only its vocabulary
   (error codes, exception translation) through a protected abstract member.
9. **Diagnostics and other result collections are never null.** They return an empty
   collection when there is nothing to report. `DatabaseResult.Diagnostics` changes in phase 8
   (#1264). A member where `null` means "absent" (an optional syntax-tree list such as
   `SqlInsertExpression.Columns`, an options property such as
   `BTreeIndexManagerOptions.ExistingIndexes`, or the language requests' own `Parameters`) is outside this rule.
10. **Names.** The replacement for `IDatabase` is `DatabaseInstance`, never `Database`. A type
    named `Database` breaks user code in a namespace such as `Acme.Database` with CS0118.
    `Storage.Storage` is the precedent for the pain. Leaves are `SqlDatabase`, `GraphDatabase`,
    and so on.
11. **Folders.** Public abstract bases sit in the `src/` root or a feature folder, never in
    `Abstractions/`. Internal abstract bases go to `Internal/` (`general-rules.md`). A model
    project loses its `Abstractions/` folder with its last interface. A type promoted from
    `Internal/` moves out of it and declares the `RootNamespace`.

## Test doubles

- Hosting and Embedded doubles derive from the root bases and implement only the protected
  cores. This is why the root constructors are `protected`.
- Crash and fault-injection doubles derive from the strategy bases through the owning model's
  test-only `InternalsVisibleTo`.
- A double that was both a `Storage` and a record space is split: a `Storage` subclass plus a
  separate `TransactionRecordSpace`.
- A double that intercepted a non-virtual member by re-implementing an interface (the
  coordinator doubles' `IStorage.Checkpoint`) or by decorating one (`IStorageJournal`) loses
  that seam with the interface. The hook moves to the type that makes the call, as an internal
  member its own test assembly reaches, not to protected surface on the public base. Each
  rewritten test asserts that its hook fired.
- Model behavior tests use real in-memory engines, as RavenDB does (`RunInMemory`), not fakes.
- Application developers lose interface mocking of clients. The substitute is an in-process
  engine, or `EmbeddedDatabase` behind a loopback server, which is also how Npgsql's sealed
  `NpgsqlConnection` is tested.

## Marking the deviation

Every public abstract base the program adds, or strips of its interface (`Storage` included;
P2 sealed `StorageJournal`, which carries none), carries this marker at its declaration. So does
each model engine and each model engine builder, as the model's entry point (`deviations.md`,
step 4). The plan lists them:

```csharp
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
```

Every other sealed leaf needs no marker of its own, because this file covers it. An existing
public abstract type that keeps no interface twin and is only tightened (`DatabaseRow`)
carries none. Every PR in the series carries the line
`Deviates from interface-first (database-area.md)` in its change summary.

## How this relates to the other rules

- **`general-rules.md`, Access modifiers, rule 1** ("implementation classes: internal by
  default") still holds. A sealed public engine, session or client is the API itself, not an
  implementation hidden behind one. Helpers, strategies and per-model plumbing stay `internal`.
  The checklist line "Internal types are `internal`, not `public`" is satisfied the same way.
- **`InternalsVisibleTo` is for tests** applies unchanged. A project may grant only to its own
  test assembly. A foreign test that needs a kernel type uses its public surface, or is
  rewritten (the plan names each one).
- **Folder and namespace rules** apply unchanged. Only `Abstractions/` empties out.
- **`resource-areas.md`** applies unchanged. `Database.Hosting` still references only the area
  root and its own hosting family. The `I<Area>Application` seam (O34) is one of the five kept
  interfaces.
- Changing this rule beyond the plan is an owner decision. Record it in O34a and in this file.
