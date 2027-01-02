# Assimalign.Cohesion.Database — Design

## Open database inventory (#1790)

DatabaseEngine.OpenDatabases is a public non-virtual, synchronous snapshot over a protected
abstract core. Every model supplies its existing published GetInstanceSnapshot. The root copies
it to a new read-only list, excludes closing instances as TryGetDatabase does, retains offline
open instances, and returns empty after disposal. It takes no engine lock, does no I/O and never
opens, reopens or waits for a database. OfflineDatabases still names offline open instances.
GetDatabasesAsync has one rule in every model (#1091): it opens every stored database through
recovery, skips only a name whose open throws DatabaseNotFoundException, and returns each database
once in ordinal name order ignoring case. Any other open failure propagates and is recorded in
FailedOpens. The Key-Value model also skips the unfinished creation of a database that no
declaration names, and records it in FailedOpens (#2277). Health reads OpenDatabases,
pending reopens and FailedOpens in every model. A stored database never attempted by this process
is absent; a failed open of stored data remains Unhealthy until successful open/create/drop,
DatabaseNotFoundException or engine disposal clears its record (#1790).

FailedOpens is a non-virtual lock-free read of an immutable snapshot of DatabaseOpenFailure values:
name, structured code when present, exception type name, UTC failure time and consecutive attempts.
No exception or message is retained. Code selection reads structured carriers and coded causes,
including aggregate branches, preserving CK06003 over additional model diagnostics. Name-validation
ArgumentException (ParamName "name", excluding ArgumentOutOfRangeException) and any failure while
the caller's token is cancelled leave existing records unchanged. Engine disposal prevents
publication and clears records; absence clears the name. Internal argument errors
and another object's ObjectDisposedException are recorded. The model open cores
validate existence before storage open, and their DatabaseNotFoundException distinguishes absence.
Documents, Graph and Blob enumeration already routes each stored open through this base path.

### One operation per database name

`DatabaseOperations` (internal) is the table of the creates, opens and drops that run in an engine.
At most one runs for a name, and different names run side by side, so a long recovery of one
database delays no other one. The base owns the table, and a model's core knows nothing of it: it
is alone with its name and may run beside the cores of other names.

- **A create and a drop run on their caller's thread.** They take the name, run the core and give
  the name back. When the name is taken they wait for the end of the operation that has it, with
  the caller's token.
- **An open runs on a thread of its own, and its callers share it.** An open blocks on files and
  can recover for minutes, so it takes no thread of the pool. The thread has 16 MiB of stack,
  because SQL reads the deepest expressions of its catalog back there, whatever stack the caller
  has. It keeps the execution context of the first caller. Every caller that asks for the name
  meanwhile waits for the same open with its own token, and gets the same instance or the same
  failure, which `FailedOpens` counts once. `DatabaseOperationFailed` is written for each caller,
  because each call failed. A caller that leaves does not disturb the others. The
  last one that leaves cancels the open, and its call ends once the open has let go of the files,
  so it can open the name again at once. Nobody joins a cancelled open. An open that succeeds in
  spite of the cancellation keeps its database, and the last caller gets it.
- **An open of a database that is open takes neither the name nor a thread.** It looks the instance
  up and allocates nothing. For an instance that closes it waits for the close. An offline instance
  is replaced by an open of its own.
- **At most as many opens run at once as the machine has processors, and at least two.** The rest
  wait in the order they came. Each recovery reads a journal and fills a buffer pool, so an
  unlimited number would compete for memory and disk. A create and a drop do not count.
  Measured on four processors: eight graphs of 176 MiB with a journal of 320 MiB each open in
  4.0 s together and in 8.5 s one after the other, and the process peaks at 1,000 MiB and 730 MiB.
  Eight SQL databases of 107 MiB with a journal of 85 MiB take 2.4 s and 3.4 s, 550 MiB and 480 MiB.
- **The replacement of an offline instance starts after the old one has closed.** Both belong to
  the one operation of the name, so the new instance never meets the old one on the files. The open
  lets the old instance go before it closes it. A caller therefore reads the offline error before
  it looks the instance up, so it never takes the old one for an online database.
- **The disposal ends every operation before the workers stop.** It refuses new operations, fails
  the opens that wait for their turn with `ObjectDisposedException`, cancels the ones that run, and
  waits for all of them, creates and drops too. An operation that ends then either registered its
  database, which the disposal closes, or closed it itself. The wait stands before the workers'
  end because a create commits through the write-ahead flusher.

The table has one lock. No core, file, event or continuation runs under it, and a deferred core
that completes under a lock of its leaf resumes its caller elsewhere. A leaf's registry has a lock
of its own, which covers a lookup or a change of the set of open databases: no leaf opens, reads,
closes or deletes a file under it, and none disposes a database under it.

Two names can reach one directory through a link. The table does not see that. The lease of the
files refuses the second one with `CK06008`, whether the first one is open or still opens.

An operation publishes its outcome in `FailedOpens` before it gives the name back, so the snapshot
follows the order of the operations of each name. A lock of its own covers the change of the
snapshot, and the disposal's empty snapshot always wins. A core returning a closing instance is not
a successful open: a caller that leaves while it waits for that close keeps a prior record.
Failure publishes a new read-only collection, and clearing copies only when the name has a record.

A core must not create, open or drop its own name through the engine: that call would wait for the
core itself. An open must not wait for the open of another name either. That one waits for a turn,
and when every running open does this, none ends.

PostgreSQL recovers the whole cluster before it accepts connections
(`src/backend/access/transam/xlog.c`, `StartupXLOG`). RavenDB loads its databases side by side and
limits how many load at once (its setting `Databases.MaxConcurrentLoads`); the others wait for a
turn there too.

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
recognized by name in every model. Sql also recognizes its configured temp directory and
ancestors under the root, using Path.GetRelativePath's platform comparison; the other four
models have no configurable temp directory.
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

## Named savepoint admission (#1726, XT-4)

The protected non-virtual session controls CreateSavepointAsync, ReleaseSavepointAsync and
RollbackToSavepointAsync use the owning root transaction. Its name stack allocates only on first
SAVEPOINT. Its name stack shares the former failure reference because abort discards all
names. Kernel bindings move from the five leaves into the root, preserving unmarked real
transaction object sizes and allocation counts. Names compare ordinally after language normalization, and reverse lookup chooses the
newest duplicate. RELEASE removes the target and descendants without undo; ROLLBACK TO removes
descendants and retains the target, including after an incomplete physical undo. The root's
kernel-bound protected constructor and UpdateSavepointContext retain the current context across
early isolation replacement. HasSavepoints closes configuration while a named scope is active.
The stateless shared engine classifier also translates CK04 undo/compensation failures into
structured root diagnostics, retaining their causes. No public interface, virtual control, shipped friend assembly or new control frame is introduced.

Controls take session operation admission, then the transaction end gate, then root state. The
root monitor is released before kernel manager admission/context end latch and ledger/lock-table
work; no root monitor spans storage/page/index latches or awaits. A negative existing operation
count excludes typed statement admission during the control. The finally path restores admission
and releases the end gate after success, failure or cancellation. Root rollback, disposal and
session teardown drain an admitted control through that gate. End cleanup discards names
without calling leaf code from the gate-release finally, while preserving an abort cause. The source states this lock order.

Incomplete undo leaves the kernel Active and exposes Faulted session status, with CK04009 for
reads, writes, BEGIN, RELEASE, SAVEPOINT and COMMIT. Commit refuses before claiming the end.
Only ROLLBACK TO its retained target or an outer scope, or whole ROLLBACK, recovers it. Ordinary
Graph/Documents statement failure still aborts the whole transaction: ROLLBACK TO cannot recover
that failure (owner decision, 2026-10-25), unlike PostgreSQL aborted subtransactions. The read
fence uses a volatile read of the existing kernel admission flags, adding no monitor or allocated
object to a transaction that never creates a savepoint. CK04012 requires an explicit bound
transaction; CK04013 denotes an absent name. The coordinator notifies the owning rollback attempt
when it discards descendants. The root consumes that attempt-local state once; no exception Data
is read or written and public kernel callers retain no token through a failure. A refused or
canceled pre-admission retry cannot trim live inner names. Unexpected cancellation after admission
is CK04009 with the original cancellation as its cause.
UpdateSavepointContext requires the admitted configuration callback and the exact current kernel
handle by reference identity. TransactionContext.Current reuses the existing lifecycle drain
reference for replacement identity, including while an end drains applies; validation adds no
monitor, snapshot copy or unmarked field. RunningOperations hides control/configuration sentinels.
Offline propagation runs outside the root monitor because it may wait on storage latches. A
disposed database precedes a live undo fence on direct controls, refusals and commit as well as
model statements; ordinary aborted/ended and corruption precedence remains intact.
All three language clients use the Ready status (I/T/E) to roll back open
transactions on pool return.

PostgreSQL references rechecked in the local clone: src/backend/access/transam/xact.c:4426-4498
(definition and explicit-block admission), 4511-4607 (newest-name lookup and descendant release),
4620-4733 (rollback, descendant discard and target restart). No reference code is copied.

## Early transaction configuration (#1012)

The protected TryConfigureIsolationLevel operation owns the root's mutable effective isolation
and excludes operation admission and every end state transition under its state monitor. The
model supplies synchronous configuration that can refuse and never waits for engine locks. Only
a successful context replacement publishes the level. There is no new public interface or virtual
hook. SQL supplies its early-statement policy; other model behavior remains unchanged. Lock order
is root state, manager registration, context end latch. End cores run outside root state. Identity remains fixed throughout configuration. This intentionally deviates from database-area.md rule 6 (state fixed at construction): SQL SET TRANSACTION may change isolation before the first data statement (#1012), signed off by the owner on 2026-11-02 as rule 6's one exception (#1769). The protected seam stays non-virtual and field-backed; other construction state remains fixed.

## Returned language results (#1789)

ExecuteAsync XML states the caller's obligation to dispose result sets even after enumeration
completes or is cancelled. SQL spilled results retain temporary files until disposal or
session close; the SQL design records its bounded result and reader ownership.

## A result can be blocked on

A developer may block on what a session, a database, a collection or a stream returns, as in
`session.ExecuteAsync(...).GetAwaiter().GetResult()`. A write often completes later than its call,
because it waits for the journal flush of another client. A task of a pooling builder
(`PoolingAsyncValueTaskMethodBuilder`) throws `InvalidOperationException` when a caller blocks on
it before it completes. So no method whose task reaches the developer uses that builder, and that
includes the wrappers of traced calls. The engines pool the state of a waiting write only where
their own code awaits it.

## Shared row and language bases (#1264)

Database.Execution owns the non-virtual ordinal row guards and protected typed cores used by
all six sealed row leaves, including plan descriptions and the remote Documents row.
See the [row access contract](../../Assimalign.Cohesion.Database.Execution/docs/DESIGN.md#row-access-contract-1264)
for ordinal checks and conversions. [Parser and analyzer entry points](../../Assimalign.Cohesion.Database.Language/docs/DESIGN.md#parser-and-analyzer-type-shape-audit-1264)
cover model serialization, source retention and the `SqlQueryParserOptions` subtype.

## Shared plan-description contract (#1522)

SQL, Documents and Graph retain the same eight-column DatabasePlanDescription contract owned by
Database.Execution. Optional estimates and actual candidate counts belong to each model. Plain
EXPLAIN never executes its described statement. SQL alone supports SELECT-only EXPLAIN ANALYZE;
it executes before returning measured counts through the existing nullable Int64 columns.
Documents and Graph continue to reject their ANALYZE prefixes. Cross-model contract tests verify
column names, types, order, nullability and SQL's measured SELECT/TableScan counts.

## Shared-source authoring modules (#1705)

Each `CohesionSharedSource` declaration names its owner and required `Module`. Database's engine
helpers live in `shared/Engine/`, with the model projects selecting `Module="Engine"`. Other
Database owners expose `Diagnostics`, `Parameters`, `Encoding`, `Types`, `Defaults` and Storage's
`JournalFormat` modules. `JournalFormat` owns the journal's CRC-32C and the header slot layout and
verifier. Only Storage decodes a journal.
The move preserves helper contents and their internal, assembly-local type identities. Test-only
linked support remains ordinary Compile items. Every project ItemGroup contains one item type,
preserving declaration metadata and evaluation order when groups split during integration.

## Shared statement store (#1538)

`shared/Engine/DatabaseStatementCache.cs` keeps what a model knows about the statements of one open
database. A model derives its entry from `DatabaseStatementEntry`, which has the text and a weight.
SQL keeps bound plans and adds the parameter types and the catalog generation to the key. Graph
keeps plans too and adds the parameter kinds and the version of its catalog. Documents keeps parsed
statements under the text alone.

The hash of the text selects one of eight buckets. A bucket is an immutable array, so a reader takes
no lock. A writer builds a new array and publishes it with one compare-exchange. A writer that loses
gives up, and the next execution of its text adds the entry.

A bucket holds at most 16 entries and 2 MiB of estimated weight, and a text over 40,960 characters
is not kept. When a new entry does not fit, the entries whose last use is the oldest leave. Time is
the number of added entries. A use therefore writes to an entry only when another entry came in
since its last use, and a database that repeats the same statements writes nothing shared. A
statement in use stays while texts that run once pass through its bucket.

## Engine failure diagnostics (#1247, #1364)

An engine error code always appears in `Diagnostics`. Embedded and wire messages both carry plain explanatory text.
Classification searches inner exceptions and every aggregate branch. Both `IOException` and
`UnauthorizedAccessException` count as I/O, even when access denial has no inner exception.
Corruption takes precedence over I/O, and existing coded failures are retained.
`DatabaseCorruptionException.Create` also accepts the genuine index-corruption variant:
it retains the `IndexCorruptionException` and page, leads with `CK06003`, and carries
`CK06102` plus the engine's model code as additional diagnostics. This owning-root operation
serves every B-tree model without a new child-to-root dependency or visibility grant.
The stateless shared `DatabaseFailure` walker avoids allocation for unwrapped failures.

`DatabaseTransactionAbortedException` accepts the same copied, ordered diagnostic carrier
as `DatabaseException`. Models can retain a retryable abort's exception kind and its plain
message while attaching the model code.
The abort remains a base because the shipped deadlock exception derives from it.
`DatabaseTransactionDeadlockException` accepts the same diagnostic carrier. SQL supplies
`CS04065`, mapped to SQLSTATE `40P01`, through embedded and wire failures.
Under statement atomicity a hard deadlock refuses the statement; the explicit victim
transaction stays active with earlier work and locks until its caller rolls it back.

### Create and open failures

The same rules apply to direct calls, databases declared on the builder and opens during
enumeration. Each model calls the shared `DatabaseFailure` translator after releasing its
registry lock and cleaning up the failed attempt. The model supplies the diagnostic codes
and the mapping for catalog failures that do not carry a database diagnostic themselves.

| Cause | `CreateDatabaseAsync` | `OpenDatabaseAsync` |
|---|---|---|
| Invalid argument, cancellation, disposed engine, occupied or absent name | Keep the operation's own exception | Keep the operation's own exception |
| Coded refusal, including unfinished creation, busy files, unsafe directory, unsupported format or malformed catalog | Keep the refusal | Keep the refusal |
| Damaged page, record or index | `DatabaseCorruptionException` with `CK06003` | `DatabaseCorruptionException` with `CK06003` |
| Other I/O, `StorageException` or `IndexException`, direct or wrapped | `DatabaseException` with the model's storage code and advice to create again | `DatabaseException` with the model's storage code and advice to retry `OpenDatabaseAsync` |
| Storage went offline, with or without a written commit record | Same storage failure as above | `DatabaseOfflineException` with the model's offline code |
| Any other failure, including a programming error or memory exhaustion | Propagate unchanged | Propagate unchanged |

An I/O failure inside a catalog or index-registration wrapper keeps the storage code.
The storage diagnostic names the database and the failed operation. Its exception retains
the cause. Once the condition is resolved, a fresh create can report an unfinished creation
with its own remedy. Reopening lets recovery decide which commits survived. The distinction
between a refused statement and an unconfirmed commit applies to work on a published database.

At login, a missing database gets `DatabaseNotFound`. For any other `DatabaseException` on
open, or an offline refusal when creating the session, the server sends `Unavailable` and
the engine's diagnostics only after authentication succeeds. A failed authentication reveals
no reason for the refusal. A database that is still being opened at the login's deadline is refused
the same way ([The open of a database at login](#the-open-of-a-database-at-login)). The server
removes the text of each `IOException` and `UnauthorizedAccessException` from the client's message
and diagnostics because the runtime can include a server path. The in-process exception and the
`DatabaseOperationFailed` event keep the full open failure. `HandshakeRefused` records the server's
message with file details, subject to its 1024-character limit.

## Storage corruption (#1160)

Storage corruption is `CK06003` (#1160). The engine translates a
`StorageCorruptionException` into `DatabaseCorruptionException`, retaining the storage
cause and page id, naming the database and page, and advising restoration from a verified
backup. Its structured diagnostic crosses the existing wire execution-failure path; a
failed read never becomes an absent row, document, node, key or blob. Legitimate slot
reclamation still reads as absence. Create/open failures receive the same translation
from the root lifecycle after the model has released its resources. Storage format 7
reserves zero headers for entirely zero pages and identifies reclaimed pages separately.

Corruption translation searches coded inner exceptions and every aggregate branch with
`StorageCorruptionException.Find`; an existing `DatabaseCorruptionException` is retained.
This applies to read/statement and transaction failures as well as synchronous and deferred
create/open failures. A failed create or open retains existing model diagnostics in addition to the
outer `CK06003`; Graph, Documents and Blob also carry their unrecoverable-files diagnostic
(`CG06018`, `CD06103` and `CB06004` respectively). The original storage exception remains
the inner cause, preserving its page context. Graph sends the cause diagnostics after
the transaction diagnostic. Source offsets belong only to the original failed statement.
Lifecycle translation removes an existing `CK06003` from the carried diagnostics before
adding the common corruption diagnostic, so coded and aggregate wrappers report it once.

Lifecycle integrity translation preserves synchronous core throws and returns successful
completed value tasks unchanged. Only a pending or faulted operation uses the async
translation continuation; the existing zero-allocation creation contract stays intact.

## Provisioning observations and construction cancellation (49a)

The root base instance exposes a nullable immutable `DatabaseProvisioningProgress` through
`Provisioning`, with a protected publisher for its model. The observation names the model's
operation/object, step position/total, running state, row counts where available and failure code.
DatabaseProvisioningProgress.Detail optionally carries the model's refusal explanation.
Hosting can report physical table rewrite progress without
knowing the model; the root worker inventory includes `DatabaseEngineWorkerKind.Provisioning`.

The root `IDatabaseApplicationBuilder.Build()` stays parameterless, like every area's builder
seam (O34; owner decision 2026-10-11). The concrete hosting
`DatabaseApplicationBuilder.Build(CancellationToken cancellationToken = default)` propagates
construction cancellation through `IDatabaseApplicationContext.BuildCancellationToken` to owned engine factories. This token is
supplied by the caller because the host runtime's shutdown lifecycle begins after construction.
The explicit interface Build forwards to the concrete member with no token, so its factories
observe `CancellationToken.None`. There is no added interface, model-shaped root member, or
default interface implementation.

The area root (architecture: [docs/resources/Database/DESIGN.md](../../../../docs/resources/Database/DESIGN.md)).
The lifecycle and composition bases serve all five data models. Execution capability
bases serve their real variant sets: four typed models and three language models.
Model requests, parsers and servers belong in their model packages. Hosting composes
any engine through the common root; execution callers use the concrete model session.

The root is also the area's **rollup**: it references all ten child roots — the
independently consumable base components a database is made of (`Database.Types`,
`Database.Language`, `Database.Storage`, `Database.Transactions`,
`Database.Execution`, `Database.Indexing`, `Database.Types.Text`, `Database.Types.Spatial`, `Database.Protocol`,
`Database.Security`) — so one reference to the root delivers the whole base
surface. Child roots never reference the root.

## Phase 29 composition contract (current)

The approved [hosting composition](../../../../docs/programs/DATABASE_HOSTING_DESIGN.md) supersedes the historical builder/worker descriptions below. `IDatabaseApplicationBuilder` exposes exactly borrowed `AddEngine(DatabaseEngine)`, owned and named `AddEngine(string name, Func<IDatabaseApplicationContext, DatabaseEngine>)`, and one-shot `Build()`. The owned overload names the engine as its first argument, so the hosting layer reserves the name, and refuses a duplicate, when a model verb registers the engine, before any factory runs (owner decision 52 of 2026-10-09): a model's factory can open and provision databases, which a duplicate engine must never reach. The nameless factory overload is deleted. There is no builder engine enumeration, application-level AddServer, or Use stage. `IDatabaseApplication` inherits `IAsyncDisposable`; its context observes every engine (`IReadOnlyList<DatabaseEngine> Engines`), nested servers (`IReadOnlyList<DatabaseServer> Servers`), and ordinal `GetEngine(name)` lookup, which returns the root base; the static extension `GetEngine<TEngine>(name) where TEngine : DatabaseEngine` (`Extensions/DatabaseApplicationContextExtensions.cs`) returns a model's engine typed, refusing an engine of another type with `InvalidOperationException`. These three application interfaces and the Database.Testing factory are the area's four public interfaces. All four named engine operations use the existing `DatabaseName` value object; its implicit string conversions preserve straightforward callers while implementations use the typed contract.

Each model ships a sealed engine builder (`SqlDatabaseEngineBuilder` and its siblings) with typed `AddWorker(Func<TEngine, DatabaseEngineWorker>)` and `AddServer(Func<TEngine, DatabaseServer>)`. Shared construction/rollback source is owned in this project's `shared/Engine/` (`DatabaseEngineBuilderState<TEngine>`) and compiled by each model through `CohesionSharedSource`. Since B3 of the engine extensibility design the state also holds the databases a non-SQL builder declares (`AddDatabase(name, configure)`) with their principals, hands them to the built engine and opens or creates each before the build returns, disposing the engine on a failure; `shared/Engine/DatabaseDeclarations.cs` words the duplicate-declaration and drop refusals for all five models (the SQL builder keeps its richer declarations), `shared/Engine/DatabaseEngineOptionChecks.cs` makes each model's option checks name the engine (`{Model} engine '{name}': {Option} …`), and `shared/Engine/DatabaseFileNames.cs` maps validated names to directories and file sets. The rule itself lives in `Database.Types/shared/DatabaseNames` (see "A database's name maps to its files", below). No model options type carries an engine name: the name is the builder's, or `Create(name, options)`'s. No separate generic application composition algorithm consumes arbitrary model options. The 2026-10-02 ruling that omitted typed worker/server factory overloads is superseded (D5): since step P4.0 the shared build state is typed over each model's engine, and since phase 4 each model's sealed builder offers typed `AddWorker` and `AddServer` ("Root bases", below).

Workers remain scheduled and quiesced by their engine. Every worker derives from `DatabaseEngineWorker`, whose non-virtual `Run(CancellationToken)` is the pump the engine runs on the thread it owns. `DatabaseEngine.Servers` enables hosting to discover nested servers. Engines own factory-produced workers and servers; hosting snapshots servers for lifecycle only. Application-created engines are disposed by the application; instance-registered engines remain caller-owned.

```mermaid
classDiagram
    IDatabaseApplicationBuilder --> IDatabaseApplication : Build
    IDatabaseApplication --> IDatabaseApplicationContext : Context
    IDatabaseApplicationContext --> DatabaseEngine : Engines
    SqlDatabaseEngineBuilder --> SqlDatabaseEngine : Build
    DatabaseEngine <|-- SqlDatabaseEngine
    DatabaseEngine --> DatabaseServer : Servers
    DatabaseEngine --> DatabaseEngineWorker : Workers
```

## Root bases (concrete-types plan, phases 3 and 6, #1259 and #1262)

Hosting and Embedded use the same abstract bases as the five models. Public non-virtual members
own the lifecycle checks and invoke protected model cores. The three root interfaces describe
application composition under [O34a](../../../../docs/DEVELOPER_EXPERIENCE_DESIGN.md#4-decisions-in-force).

| Base | Replaced (deleted in phase 6) | The leaf supplies | The base owns |
|---|---|---|---|
| `DatabaseEngine` | `IDatabaseEngine` | the database cores (create, open, drop, list, try-get), forgetting a database a holder closed (`ForgetClosedDatabaseCore`), `OfflineDatabases`, an offline database's storage error (`GetOfflineErrorCore`), taking a database offline it gave up on (`TakeDatabaseOfflineCore`, owner decision 25), and closing its databases (`DisposeAsyncCore`) | name and model, the worker failure window, its minimum of passes and the clock that measures it (owner decision 42), the worker and server inventories, attach and its freeze, the worker pump, the state fold and its per-database part (`HasFailingWorker`, `HasEngineWideFailure`, owner decision 42), the disposal order, the open's wait for a holder's close, giving up on a database for its workers |
| `DatabaseInstance` | `IDatabase`, `IDatabaseSchemaProvisioner` | the session core and disposal cores | name, engine, the disposed flag, the close's completion and the engine notice it sends (no capability member since owner decision 50 of 2026-10-09) |
| `DatabaseSession` | `IDatabaseSession` | the begin core and ending its running operations | lifecycle, state, the session's transaction, the one "already active" check, the operation hold, the teardown order; no execute member |
| `DatabaseExecutionSession<TRequest>` | Added 2026-10-16 (#1578) | the typed execute core; Sql, Documents, Graph and KeyValuePair variants | typed execution validation and tracing |
| `DatabaseLanguageSession<TRequest>` | Added 2026-10-16 (#1578) | the text execute core; Sql, Documents and Graph variants | text execution validation and tracing, plus a typed forwarder through the public NVI |
| `DatabaseTransaction` | `IDatabaseTransaction` | the kernel state, commit and rollback cores with their own exception translation, the offline refusal, the coded aborted error | identity and isolation level, the end gate and the whole end state machine |
| `DatabaseServer` | `IDatabaseServer`, `IDatabaseServerContext` | start and stop cores, and `Sessions` | the engine (the context's `Engine`), the bound `EndPoint`, the lifecycle state machine |
| `DatabaseServerSession` | `IDatabaseServerSession` | the engine session and disposal | the session's ID, the negotiated version, the authenticated principal with its role, the check of the role before a request |
| `DatabaseEngineWorker` | `IDatabaseEngineWorker` | the per-pass work and, when signal-driven, the trigger wait | name, kind and interval (since phase 3), the pump loop and failure record (#1268), the escalation to the owning engine once a database's failures last its window across its minimum of passes (owner decisions 25 and 42) |

The engine builders' `IDatabaseEngineBuilder` went in phase 6 too; each model's sealed builder
replaced it in phase 4 (row 6). Each base lists the BCL disposal interfaces the deleted interface
carried: `DatabaseEngine` and `DatabaseInstance` are `IAsyncDisposable` and `IDisposable`;
`DatabaseSession`, `DatabaseTransaction`, `DatabaseServer` and `DatabaseServerSession` are
`IAsyncDisposable`; `DatabaseEngineWorker` is neither (its release belongs to its engine, below).

- **NVI and typed accessors.** Public members validate arguments, check disposal, take the
  cancellation fast path and run the state machine, then call a `protected abstract …Core` member.
  The only abstract public members are getters for state the leaf computes or owns
  (`DatabaseEngine.OfflineDatabases`, `DatabaseServer.Sessions`,
  `DatabaseServerSession.DatabaseSession`). References fixed at construction (an instance's
  engine, a session's database, a server's engine) are base fields; a leaf re-exposes them typed
  with `new` over a typed field of its own, and re-exposes a typed async factory with a `new`
  member that awaits the base's public member, never its core. The only `protected virtual`
  members are lifecycle hooks, one of the cases rule 4 allows (the session's and transaction's
  empty `DisposeAsyncCore`, the worker's `WaitForTrigger` and its empty `DisposeAsyncCore`). The
  optional-capability case is unused: `DatabaseInstance` had one capability, schema provisioning
  (`SupportsSchemaProvisioning` over a virtual `ApplySchemaCoreAsync`), which owner decision 50 of
  2026-10-09 deleted with the root's schema types.
- **Explicit model creation state** (#1349 review). The public, non-virtual
  `CreateDatabaseAsync(DatabaseName, CancellationToken)` forwards null to the protected,
  non-virtual overload `CreateDatabaseAsync(DatabaseName, object?, CancellationToken)`. That
  overload owns the common name/disposal/cancellation checks and root telemetry, and passes
  the opaque state unchanged to the protected abstract
  `CreateDatabaseCoreAsync(DatabaseName, object?, CancellationToken)`. The model validates
  its state and interprets it; the root never stores transient per-call state. All persistent
  lifecycle state remains in the base's fields. SQL passes its existing `Collation` reference;
  other models use null/defaults. Neither path needs an options wrapper or generic virtual
  dispatch, and the default handoff allocates nothing. First-chance exception callbacks and
  listeners can re-enter creation without inheriting another call's state.
- **Engine composition is attached, then frozen.** A leaf's constructor attaches
  its built-in workers and its build path attaches the composed workers and servers through the
  protected, non-virtual `AttachWorker` and `AttachServer`, then calls `CompleteComposition()`;
  an attach after that throws `InvalidOperationException` (`ObjectDisposedException` after
  disposal). An attached worker starts pumping at once on a dedicated thread, worker names are
  unique within the engine, no product is attached twice, and a server must front its engine.
  The pump frame and the state fold are the ones every model compiled from
  `shared/DatabaseEngineWorkerPump.cs` since #1268's review. Every model engine derives from the
  base since phase 4, so the last model's PR (Sql) deleted that shared copy and the
  `COHESION_DATABASE_ENGINE_PUMP_IN_BASE` constant the adopted models defined to compile it to
  nothing.
- **The shared build state composes through the leaf** (plan step P4.0, §6.5). Every model's
  builder compiles `shared/Engine/DatabaseEngineBuilderState<TEngine> where TEngine : DatabaseEngine`
  (phase 6 collapsed its former `<TEngine, TWorker, TServer>` and fixed the products to the
  bases), which runs typed factories (`Func<TEngine, DatabaseEngineWorker>`,
  `Func<TEngine, DatabaseServer>`) and hands their products to the
  leaf's internal compose method as lazy sequences, one factory per product requested, so a
  factory still sees the products attached before it. The leaf attaches each product through
  `AttachWorker` and `AttachServer` and then calls `CompleteComposition()`. The state makes none of
  the attach checks: it refuses a null product, and when the compose method fails it disposes the
  product being attached unless the engine already owns it (the base refuses a repeated product
  like any other, and the engine disposes what it owns), then disposes the engine. That disposal
  rests on the compose method's contract (each sequence read once and to the end, workers before
  servers, each product attached before the next is requested), so the state checks it as the
  compose method reads and fails the build with `InvalidOperationException`, the unattached
  product disposed, when a compose method breaks it, instead of leaking products or dropping
  factories. A rejected server or engine is disposed through its public disposal; a rejected
  worker, which has none, is released through the release the leaf hands `Complete` beside its
  compose method (below), and one an engine owns is left to that engine. Until a model's engine
  derived from the base, its builder composed through a bridge overload that adapted the
  engine's own two attach members; each model's phase-4 PR moved its builder to the compose
  method (KeyValuePair's `KeyValueDatabaseEngine.Compose` first, then Graph's, Documents', Blob's
  and Sql's, each state then typed `<…DatabaseEngine, DatabaseEngineWorker, DatabaseServer>`), and
  the last one (Sql) deleted the bridge. Phase 6 fixed the products to the bases and constrained
  the engine to `DatabaseEngine`: a rejected worker goes to the leaf's release, a rejected server
  or engine to its public `DisposeAsync`, with no type test left.
- **Engine disposal has one order:** the servers (last attached first), then every worker pump is
  stopped and joined, then the workers (last attached first, each through its release hook: the
  lane workers join the work they left running), then the leaf closes its databases
  (`DisposeAsyncCore`). Every step runs whatever an earlier one threw, and the failures are
  reported together in one `AggregateException`. Built-in lane workers wait for either their
  work signal or the engine stop token's wait handle, with the usual per-pass timeout.
  The stop handle stays signaled through all pump joins, so cancellation wakes a worker
  even when it arrives just before the worker enters its trigger wait.
- **A worker belongs to one engine and is released once, by its owner.** `DatabaseEngineWorker` has a `protected virtual DisposeAsyncCore`
  release hook with an empty default, the second lifecycle hook beside `WaitForTrigger`, and no
  public disposal: it is neither `IAsyncDisposable` nor `IDisposable`. `AttachWorker` claims the
  worker before it starts the pump and refuses one that is not free (another engine owns it, or
  it was released), so no worker is pumped by two engines or after its release. The owning
  engine runs the hook through the worker's internal entry point once it stopped the pump. A
  worker no engine owns, a product a builder refused, is released through the base's
  `protected static ReleaseUnownedWorkerAsync`, which does nothing on a worker an engine owns;
  the shared builder state, compiled into the model assemblies, cannot reach the root's
  internals, so each model engine re-exposes it as an internal `ReleaseRefusedWorkerAsync` and
  its builder passes that to `Complete` beside its compose method. Outside code holding
  `DatabaseEngine.Workers` cannot release a worker at all. The hook runs once whichever path
  reaches it. It replaced the engines' `IAsyncDisposable`/`IDisposable` type tests; the shared
  `DatabaseCheckpointWorker`'s `Dispose` (its lanes) became its override. As first landed the
  worker was `IAsyncDisposable` with a public, ownership-guarded `DisposeAsync`, on the reading
  that only an internal entry could keep it off the public surface; the review applied the
  protected-static shape instead, which needs no grant.
- **The explicit-transaction state machine lives once, in `DatabaseTransaction`** (#1188,
  #1225, #1226). Graph, Documents, Blob and KeyValuePair each carried a copy. One end
  gate serializes commit, rollback, disposal, an abort for a failed operation (`AbortAsync`) and
  the session's teardown (`CloseAsync`). `AbortAsync` is `protected`: no root type calls it, and a
  model session reaches it through its own leaf either way. `IsOpen`, `IsUsable`, `CreateRefusal`
  and `CloseAsync` are `protected internal`, because the root's `DatabaseSession` reads or calls
  them. A token is observed only before an end starts; the cores take none, because a started
  rollback must end the transaction and a canceled commit could only abort work the caller asked
  to keep (PostgreSQL holds interrupts through `AbortTransaction`). A
  transaction that did not commit accepts any number of rollbacks; a commit ends it whatever its
  outcome, and one after an abort completes the rollback and fails with the model's coded error
  (`CG04007`, `CD04101`, `CB04001`, `CV04101` in the models' vocabularies; SQL, which
  never aborts, refuses work on a transaction the kernel ended with `CS04005`). `State`
  reports `Faulted` while an operation's failure or the kernel ended the transaction under its
  caller, until the caller ends it. A commit is refused while an operation of the transaction
  runs (`TryBeginOperation`/`EndOperation`). An offline database (#1243) refuses a commit and a
  rollback before they start, and the teardown, an abort and disposal touch nothing on it. Which
  failures abort stays per model: Graph, Documents and Blob abort on a failed statement; SQL and
  key-value statements are statement-atomic and never call `AbortAsync`.
- **One "already active" check, with one message** ("A transaction or operation is already active
  on this session."), in `DatabaseSession`. Five sessions carried it with three messages. BEGIN is
  refused while the session's transaction is usable, while another BEGIN runs, or while the leaf
  holds the session for an operation (`TryEnterOperation`, for models whose sessions run one
  operation at a time); while the session's transaction refuses work, BEGIN gets that
  transaction's coded refusal instead, as in PostgreSQL's failed transaction block. Disposal
  closes the session, lets the leaf end its running operations, then ends the open transaction as
  the teardown ("The session closed before the transaction ended." is the cause a later commit
  names). Both steps run whatever the first threw, and any failure is reported in one
  `AggregateException` ("The session failed to close."), as the engine reports its own.
- **A database closed outside its engine is forgotten** (owner decision 33 of 2026-10-06, #1289;
  rule 8: one mechanism in the bases, not five copies). Until it, a database a holder disposed
  stayed registered until it was dropped, and every later open handed back the disposed instance
  or refused it. Now `DatabaseInstance` disposal completes a close task once its core ends and
  then tells its engine, which calls the leaf's `protected abstract ForgetClosedDatabaseCore`;
  each leaf removes the instance under the lock of its registry, so the next
  `OpenDatabaseAsync` opens the database again from its files. The rules that make it race-free:
  - **The leaf keeps tracking the database until its close ends**, so every worker's closed-database
    skip (the `IsClosed` guards) still covers the window between the close and the forget.
  - **Nothing reuses the files under a running close.** The base's `OpenDatabaseAsync` loops: when
    the open core returns an instance whose close has started, it awaits that close (honoring its
    token) and calls the core again, and it throws `InvalidOperationException` if the same
    instance comes back, a leaf that never forgets, rather than spinning. `TryGetDatabase` does not
    report a closing database. A second `Dispose` or `DisposeAsync` waits for the close in flight
    instead of returning early, so a drop, an offline reopen and the engine's disposal, which
    dispose the database, wait for a close a holder started.
  - **The forget removes only the instance that closed.** A drop, an offline reopen and the
    engine's disposal remove the database from the registry before they close it, and by the time a
    close ends the name can have a new instance. No leaf closes a database while it holds the lock
    of its registry, so the forget can wait for that lock.
  - **The close chain never captures a synchronization context.** A second `Dispose` blocks on
    the close in flight, and the engines' drop and offline reopen call `Dispose`, so every await
    from a leaf's `DisposeAsyncCore` down to the storage streams uses
    `ConfigureAwait(false)` (`Storage.DisposeAsync` and `StorageStream.DisposeAsync` included).
    One continuation posted to a desktop program's UI context would deadlock a drop made on that
    thread while a holder's close runs.
  - **A stalled close holds back its own database.** A drop and an offline reopen wait for a
    holder's close. When that close stalls (a data fsync that does not answer), every create, open
    and drop of this name waits, and so does the engine's disposal. Other databases, lookups and
    handshakes go on. The drop's token is not observed while its core waits.
  - **Engine-initiated closes are unchanged**: a drop, an offline reopen and the engine's disposal
    remove the database first, so its forget finds nothing to do.
  - **A client's session ends with its database.** A server session holds the closed instance and
    can never serve the reopened one. At the next request, or in the middle of a running one, the
    client gets `Unavailable` with `CK07006` and the connection closes. The server writes no
    error event, only `SessionClosed` with the reason `DatabaseClosed`. A client that connects
    again gets the reopened database, or `DatabaseNotFound` after a drop. A failure that already
    has a code, such as a commit of an aborted transaction, is answered as before. The engines
    raise `ObjectDisposedException` in process, and the filter asks for a closed database too, so
    a disposed object of the server itself stays a fault.

  In-memory databases reopen with their data too (#1272): `shared/Engine/DatabaseMemoryFiles` keeps each
  in-memory file set's streams until it is dropped or the engine is disposed (the disposal
  releases every file set, so a disposed engine still referenced holds none of its databases), and
  an open copies the closed streams' bytes into new streams outside its lock, each allocated once
  at its final size (a `MemoryStream` keeps its buffer after it closes), and runs the same
  recovery a file reopen runs; it refuses a file set whose storage still has a stream open.
  Every model checks the recovered pages in the open itself (#1744, #2277). The root suite pins the
  base's part with a test leaf (`TestEngine`) whose close a gate holds: an open, a canceled open,
  a drop and the engine's disposal during a holder's close, the refusal of a leaf that never
  forgets, and a second disposal that waits.
- **A database's name maps to its files through one shared function** (#1392):
  `shared/Engine/DatabaseFileNames`, compiled into each model assembly beside `DatabaseMemoryFiles`.
  `DatabaseName` compares ordinally ignoring case, so the mapping has to give every spelling the
  same files on a case-sensitive file system too.
  `DatabaseName` rejects null, empty or white-space names and names with invalid UTF-16.
  - **The rule.** 1 to 128 ASCII letters, digits, `_`, `-` and `.`; no leading, trailing or
    doubled dot; no Windows device name (`CON`, `PRN`, `AUX`, `NUL`, `COM0`–`COM9`,
    `LPT0`–`LPT9`) before the first dot. It is a fixed set, not `Path.GetInvalidFileNameChars`,
    which holds only NUL and `/` on Linux, so a name valid on one OS is valid on every one.
    The engines compile the storage mapping alongside the internal rule and messages in
    `Database.Types/shared/DatabaseNames`. The SDK, IDE database tool, SQL schema library and client link only
    the rule module. `GetRefusalMessage` joins the rule and the specific reason for a refusal.
    Create, open, drop, builder declarations, compiled schemas and client settings all report
    that sentence. The SDK reports it under `COHDBSDK102`. Servers send it in the existing
    `DatabaseNotFound` startup error before authentication. After version negotiation,
    engine-wide unavailability takes precedence over this check. A default or empty name
    gets the shared empty-name sentence on instance construction and all engine entry
    points. A `TryGetDatabase` lookup returns false for other invalid names.
  - **The directory.** `GetStorageName` is the invariant lower case of the name, and
    `GetDirectory(root, name)` is that under the engine's root. The file strategy resolves the
    absolute root at engine construction. A change of working directory leaves the database
    paths fixed. The options retain the caller's spelling. The rule admits ASCII only, so
    lower-case equality is `DatabaseName` equality, with no culture or Unicode folding in play.
    Nothing scans the root to find a database; `IsStorageName` is what a listing accepts as one.
  - **The file set.** `GetFiles(directory, set)` gives `{set}.dat`, `{set}.log` and `{set}.bak`
    inside the directory, named for the model. SQL stores its catalog, rows and indexes
    in `sql.dat`. KeyValuePair stores entries, statistics, catalog and index in `keyvalue.dat`.
    `DatabaseMemoryFiles` keys in-memory files by storage name and set.
  - **The reported name.** `GetOpenedName` returns the spelling the data set's storage header
    kept from the create, whatever spelling opened the database, so the name a database reports
    never depends on its caller. The header holds 128 bytes of name, which every valid name fits.
  - <a id="interrupted-create"></a>**An interrupted create.** A declared build can
    start over only when the directory contains nothing except a subset of the
    database's three regular files. The journal and backup must be empty or absent.
    The primary must be absent or at most two pages long, with every existing byte
    after the header of page 1 zero. A verified slot in a shortened file rules out
    restart. With both pages present, the highest generation a restart allows
    depends on the model.

    - Blob, Documents and Graph allow no verified slot (generation limit 0).
      Generation 1 completes creation and open checkpoints before a session can commit.
    - SQL and KeyValuePair allow generation 1. The header can verify even if the
      second creation sync failed. Starting over writes both pages under a new
      storage id before the model commits anything.

    To finish creation, declare the database (use Apply mode for SQL and Graph). To start
    over, call `DropDatabaseAsync` and then `CreateDatabaseAsync` on an engine without that
    declaration. On a declared restart, open signals absence to the builder and create
    rechecks the directory. It removes the sidecars first and the primary last. Every subset
    left by an interruption meets the restart rule.

    With surviving journal or backup bytes and no data file, finish a known drop with
    `DropDatabaseAsync` on an engine that does not declare the database. Then start the
    declaring engine again. Otherwise preserve all files and restore a complete backup.

    SQL and KeyValuePair resume a valid creation prefix in place only on a
    declaration. Journal bytes or a third page establish that both creation
    syncs succeeded under durable policies. `DatabaseCreation` checks both slots
    and counts creation commits. A checkpoint frame can precede the slot that
    publishes it, so it requires the final SQL marker or KeyValuePair registration.
    The model checks its own records and required commit count. A generation
    above one proves that the creation checkpoint finished and rules out resumption.
    The [file ownership rules](#file-ownership) govern
    whether a restart may remove files.

  A case-variant directory made outside the engine (`Sales` for `sales`) is outside the contract:
  Linux ignores it, while Windows and macOS resolve the lower-case path to it, so an open finds it
  and a create refuses it. The area design (`docs/resources/Database/DESIGN.md`, §3.3) records the rejected alternatives.
- **The server lifecycle Sql, KeyValuePair and Graph carried** lives in `DatabaseServer`: a server
  is created inert, starts once, and a failed start or any stop is terminal (a start after it
  throws `ObjectDisposedException`); stop is idempotent and runs for a server that never started,
  so the leaf releases its listener either way; disposal stops. One gate serializes start and
  stop. Blob's server differed on one path until its phase-4 PR moved it onto the base (below).
- **Server session identity.** The base creates the ID on accept. Protected one-shot setters
  record the version negotiated during the handshake and the principal authenticated by the
  server (owner decision 30, 2026-10-06), together with its role
  ([Principals and roles](#principals-and-roles)). Each session visible in
  `DatabaseServer.Sessions` already exposes its own pump's completion to the model. Disposing the
  session waits for the pump to finish teardown, including removal from the registry and the
  `SessionClosed` event.
- **Shared lifecycle behavior.** The following checks and outcomes apply across the models.
  - the messages above, the session-disposal shape (always an `AggregateException` named "The
    session failed to close.": Graph, Documents and Blob change only the message, while SQL and
    KeyValuePair, whose teardown let the transaction's failure out unwrapped, gain the wrapper) and
    the engine-disposal message ("One or more components of engine '{name}' failed to close.");
  - the order of BEGIN's refusals: every model refused an unsupported isolation level and an
    offline database before its "already active" check, and the base runs that check first;
  - the engine's guards: `GetDatabasesAsync` checks disposal and the token when called, not at
    the first `MoveNextAsync`; the guards run name, disposal, token in that order; and the
    constructor rejects a blank engine name, which every model's options accept today;
  - the transaction state machine for SQL, which gains the end gate, the repeatable rollback and
    a coded aborted error, observes a commit's token only before the commit starts, reports
    `Faulted` for a transaction the kernel ended under its caller, and ends the open transaction
    at session disposal with the teardown cause;
  - Blob's server, whose start refused while its engine is not running left the server inert (a
    later start could retry, and a later stop disposed the listener): under the base that start is
    terminal, so its start core disposes the listener before it rethrows (owner decision 31, 2026-10-06);
  - the worker-name uniqueness check for the models that did not check it, and the engine disposal
    order for SQL and KeyValuePair (all workers last attached first, instead of the checkpointer
    first);
  - engine composition through the compose method (plan step P4.0): SQL's and KeyValuePair's
    attach-time refusal of a blank worker name is gone, because the worker's constructor rejects
    the name inside the factory, and the pump threads are named for their workers, where Graph,
    Documents and Blob named them `{engine}/{kind}`.

  Each model's PR runs its #1188, #1225 and #1226 suites in process and over the wire.

### File ownership

An engine holds the data file, journal and backup until the database closes or the process exits.
An open by another engine or process fails immediately with `CK06008`, even during a declared build.
Two engines can open different databases under one root. An explicit create of a complete database gives `CK03001`.

On Windows the engine uses `FileShare.Read`. Others can read the files if they share write access.
On Unix the engine requests an exclusive `flock` with `FileShare.None`. A .NET reader of even one file
counts as a user of the database, including `File.Copy`. The tools `cp` and `tar` take no such lock.
There is no protection on Unix if the file system lacks `flock` or .NET file locking is disabled.
A network file server can retain a lost machine's lock until its lease expires.

Only `FileNotFoundException` and `DirectoryNotFoundException` indicate absence. On Windows an open must
confirm a missing path because an attribute lookup can give the same answer behind a looping link.
Create, open and drop refuse a failed lookup, a non-directory at the database path or an unresolved link
with `CK06004`. Listing looks for a data file under each valid storage name. It skips entries without one,
including files, links to files and dangling links. A failed lookup gives `CK06004`. All four operations leave
the files in place for a retry on inspection failure. Drop closes the database first, so a refusal leaves it closed.

A complete database can coexist with unrelated entries and open through a linked directory, journal or backup.
A linked data file gives `CK06004`. A link has both `ReparsePoint` and a non-null `LinkTarget`.
For a regular primary of at most two pages with empty or absent sidecars, the first look reads page 0 and,
if needed, the body of page 1. It shares reading, writing and deletion. A conflict gives `CK06008`.
Other read errors give no grounds for restart. An ordinary open needs only the directory listing to refuse
an established database with a missing sidecar.

Inspection of an incomplete set, restart and drop refuse linked directories, links inside
them and non-file entries. On Windows the inspection lease reads with
`FileShare.Read | FileShare.Delete`. On Unix it takes an exclusive lock and tests each file
with the engine's own writer access and sharing. If the probe cannot prove exclusion, the
engine releases the handles and classifies a fresh listing. Only automatic removal requires
that proof. Without it, restart keeps all files and reports `CK06004`. After ruling out other
users, call `DropDatabaseAsync` on an engine that does not declare the database. Then start the
declaring engine again. Resuming a creation relies on file locks.

The engine rechecks the directory, lengths and [restart conditions](#interrupted-create) under the lease.
If another creator finished, the complete database opens. Restart deletes the primary last. Explicit drop
deletes it first and can proceed without locks. Directory removal is nonrecursive so a new entry survives.
Failure to inspect or clear the directory safely gives `CK06004`.

## Why-this-not-that decisions

- **Child roots roll up under the root; they never reference it** (owner
  decision, 2026-07-13 — inverts the earlier Protocol→root and Transactions→root
  references). Unlike the Web area, a database has a vast base-component surface;
  the child roots exist to break it out for separation of concerns and
  testability, and each must stay *independently consumable* — a tool that only
  speaks the wire protocol, or a storage engine experiment, should not drag the
  area contracts in. That is only true if the dependency arrow points root →
  child. The rejected alternative — child roots referencing the root for shared
  vocabulary (`DatabaseException` ancestry, `TransactionId`, `ProtocolVersion`) —
  made two children (`Protocol`, `Transactions`) unaggregatable and forced the
  hosting module into a COHRES002 exemption for the server's own machinery. With
  the inversion, vocabulary lives with its owning child (`ProtocolVersion` in
  `Protocol`, `TransactionId`/`TransactionState` in `Transactions`), the root
  consumes it through its child-root references, and consumers reach it
  transitively through the root. `Database.Indexing` joined the child
  roots on 2026-07-13 (owner direction): its only root coupling was exception
  ancestry, re-rooted onto its own `IndexException` — index infrastructure is a
  base component like storage and transactions.

- **Engine → database → session → transaction as four contracts**, not one god
  interface. Each has a distinct lifetime and threading model: engines are
  process-long and thread-safe; databases are shared handles; sessions are
  cheap, single-threaded execution scopes; transactions are explicit ACID
  brackets inside a session. Collapsing them (an `ExecuteAsync` on the engine,
  say) would smuggle session state into a shared object.
- **Engines are data machines — create → use → dispose, no lifecycle members**
  (owner decision, 2026-07-13 — **reverses the #903 decision** that put
  `StartAsync`/`StopAsync` on the root engine contract, and supersedes the
  short-lived `IDatabaseEngineLifecycle` segregation from earlier the same day,
  which was deleted before it ever shipped in a release). The new information
  that changed the calculus: once servers became per-model (below), "running"
  had an owner — the server fronts the engine on the network and is the thing
  that starts and stops — and the engine's start/stop ceremony was revealed as
  accidental service-shape, not data-machine substance. An engine is fully
  operational from creation (its background workers spawn with it) and disposal
  is its one transition: quiesce workers → durable flush → close databases.
  What #903 actually needed — a host that can *align* engine durability with
  its own lifecycle — is satisfied by disposal alone: the composition root that
  created the engine disposes it, and committed work is durable when
  `DisposeAsync` completes. The rejected alternative (keeping idempotent
  start/stop for restartability) bought a restartable engine object nobody
  needed — a "restart" is creating a fresh engine over the same storage root,
  which the recovery path already makes correct — at the cost of a
  four-state machine on every engine and a start-order protocol between host
  and composition root.
- **A minimal observational `State` stays on the engine** (judgment call,
  recorded): the approved data-machine contract needs no state machine, but
  worker-fault reporting needs *somewhere* to surface — the old contract threw
  the recorded fault from `StopAsync`, and with stop gone the only alternatives
  were throwing from `DisposeAsync` (hostile to `await using`, masks in-flight
  exceptions) or silence. `EngineState` therefore shrank from a six-state
  lifecycle enum to three observational conditions: `Running` (from creation),
  `Faulted` (a background-worker fault was recorded; the engine keeps serving —
  grouped commits self-help, checkpoints stop retiring journal pieces — but the owner
  should learn it runs degraded), `Disposed`. The default control-plane health
  aggregate delivered by #973 reads this surface; nothing drives transitions
  from outside. Since #1268 `Faulted` means a worker *holds a failure it has not
  worked off*: the guided base keeps a failure record per database
  (`DatabaseEngineWorker.Fault`, `ConsecutiveFailures`, `FailureCount`), and a
  database's record ends with the first pass that finishes that database's work, so a
  transient fault does not leave the engine `Faulted` for good, and one database's
  deferred or busy work never keeps another database's resolved failure reported. Every
  worker derives from the base since phase 6 deleted `IDatabaseEngineWorker`, whose
  implementations could let their loop end early; the engine's pump still records a `Run`
  that throws or returns before its engine stopped it, and reports `Faulted` until disposal,
  but the base's loop lets nothing escape, so no worker reaches that frame (the hosting
  health description no longer names the case).
Persistent purge refusals use the same per-database failure record and WorkerFailed event,
but report with countsTowardOffline false (#1277, owner default). Their observational fault
clears with completed work; they never start the offline window or increment its minimum-pass
count. An observation-only completed pass ends an earlier operational streak; subsequent
operational failures start their own count and window. Observational records do not make
HasFailingWorker true, so clients remain served. Fault publication always retains a whole-pass,
give-up or operational database fault ahead of an observation, including when a pass is
cancelled before settlement. Ordinary
ReportFailure callers retain the existing give-up policy. The shared checkpointer and the
statement-deferred checkpoint hand-off treat ForeignStorage as an operational failure; only
ordinary storage transaction contention is retried as busy.

- **A worker failure never ends a worker, and one database's failure slows no other
  (#1268 and its review).** `DatabaseEngineWorker.Run` is a non-virtual loop over the
  non-virtual pass `RunIteration` and the protected `void RunIterationCore`. A pass
  visits the engine's databases one by one: it asks `BeginDatabase(name)` first, and
  catches and reports a database's failure (`ReportFailure(name, exception)`) before
  going on to the next database. A database whose failure was reported is skipped by
  later passes until `DatabaseEngineWorker.FailureBackoff` (one second) has passed,
  while every other database keeps the worker's full pace; work a pass leaves for later
  without failing (a busy storage, a checkpoint deferred to a running statement, an undo
  still deferred) is reported with `ReportUnfinished(name)`, which keeps an earlier
  failure of that database recorded until the work is done. A database a pass does not
  begin (dropped, closed, offline) has its record forgotten. Only a pass that fails as a
  whole (its work threw, or its trigger wait did) makes the loop sleep the backoff, so it
  cannot spin. The version-purge workers report an undo failure with no extra backoff
  (`ReportFailure(name, exception, TimeSpan.Zero)`): the coordinator already paces each
  retry, about 100 ms after the deferral and then doubling (#1226). Passes never
  overlap; a test that calls `RunIteration` beside the worker's thread waits for the
  running pass. Only cancellation and `OutOfMemoryException` leave the loop. The
  engine's pump (the `DatabaseEngine` base's since phase 3; every model's since phase 4, when
  the last model deleted the shared copy, `shared/DatabaseEngineWorkerPump.cs`) also runs a
  worker's `Run` again after the backoff if it ever throws or returns early. A worker's name,
  kind and cadence are fixed by its constructor since phase 3 (#1259): they used to be abstract
  getters, so the cadence of the
  built-in workers was read from the engine's options object on every trigger wait, and a change
  to that object after the engine was created changed it; now the value the engine was created
  with holds for the worker's life. This is PostgreSQL's recovery for its background
  writer, checkpointer and WAL writer, which catch an error per cycle, report it,
  release what the cycle held and sleep a second before the loop continues ("A write
  error is likely to be repeated", `src/backend/postmaster/bgwriter.c:154-205`,
  `checkpointer.c:286-346`, `walwriter.c:147-193`); Neo4j's checkpoint scheduler
  likewise counts consecutive failures and clears them on the next success
  (`community/kernel/src/main/java/org/neo4j/wal/checkpoint/CheckPointScheduler.java:51-84`).
  A PostgreSQL checkpointer serves one cluster, so its sleep holds back no other
  database; a worker here serves every database of its engine, which is why the
  backoff is per database. Before the review the backoff was the worker's: while one
  database kept failing, every other database got at most one checkpoint a second (a
  probe measured 6 truncations in 6 s instead of 458, and a journal peak of 700-884
  times the size trigger).
  A failure the worker cannot recover from is not the worker's: a failed durable flush
  (#1243), drain of the journal's append buffer (#1252), header slot write (#1268) or restore
  of a rolled-back page takes the database offline, the workers skip it, and
  `OfflineDatabases` reports it. A drain
  fails on whichever thread needs the records on the file, a worker's group flush,
  checkpoint or page write-back included, and its cause is `StorageOfflineCause.JournalFlush`
  like the fsync's. Before #1268 the engines' pumps caught outside
  `Run`'s loop, so one unexpected exception (a page write the checkpoint could not
  make) ended a checkpoint, write-back or flush worker for the life of the engine.
- **A checkpoint that hangs or crawls holds back its own database only.** The per-database
  backoff above bounds how often a failing database is tried, not how long one try takes:
  the checkpoint worker used to run every database's checkpoint on its own thread, so a
  device that took seconds to answer an fsync, or to fail a write, stopped every other
  database's journal recycling for as long (a hung data-file fsync in one database left
  the other with no checkpoint at all in five seconds of writes). The engines' checkpointer
  is now one shared copy, `shared/Engine/DatabaseCheckpointWorker.cs`, that runs each database's
  checkpoint on a lane (`shared/Engine/DatabaseWorkerLanes.cs`): a dedicated lane thread,
  at most one checkpoint per database at a time. If the apply gate is busy, the
  holder appends the checkpoint record as it releases the gate and signals the lane.
  The lane collects that BEGIN even if it cleared the size trigger. It writes pages
  and publishes the header beside the writers. The pass waits for the lane while no
  other database needs the worker, so a checkpoint that ends is settled by the pass that
  started it, as before. Once another database's journal reaches its size (the engine's
  checkpoint signal), or the poll interval passes, the pass leaves the checkpoint running
  alone; later passes skip that database, keeping a failure recorded for it, until the
  checkpoint ends, and the pass that finds it ended settles it. Engine disposal waits for
  a checkpoint left running before it closes the storages. This is the isolation Neo4j
  gets from one checkpoint job per database, each rescheduled only after its run ended
  (`community/kernel/src/main/java/org/neo4j/kernel/database/Database.java:1155-1157`,
  `community/kernel/src/main/java/org/neo4j/wal/checkpoint/CheckPointScheduler.java:51-84`),
  and PostgreSQL from one checkpointer per cluster and WAL
  (`src/backend/postmaster/checkpointer.c:5`). Page write-back, WAL flush, purge and index
  maintenance now use these same typed lanes (#1279), admitting 64 non-stuck operations per engine
  and worker kind under a hard ceiling of 128 dedicated threads. Excess work reports an
  observational failure; idle runners retire after 30 seconds. The worker pump alone
  collects and settles outcomes. Provisional SQL/Key-Value file sets also flush on lanes.
  Purge retry/refusal state is pump-owned and full passes becoming due during a running
  lane remain owed and wake the pump promptly after collection. Collected WAL flushes recheck
  later registrations in that pass, including provisional file sets, before the group window.
  Disposal waits for active and parked runners before storage close.
- **Storage errors and memory exhaustion on worker threads.** A page write that throws
  leaves its page dirty. The write-back lane returns the exception to the pump, which
  reports it against that database and applies the failure window. The worker keeps
  serving its other databases. A storage safety failure such as a failed durable flush
  still takes the affected storage offline immediately.
  An `OutOfMemoryException` that reaches the pump or a dedicated maintenance lane
  deliberately escapes the thread and terminates the process. The runtime
  may be unable to allocate even the failure record or queue the offline transition,
  and memory exhaustion cannot safely be attributed to one database's device.
- **Lane-worker pass observations (#1284, #1279).**
  The opt-in internal record describes visits, after lane cleanup and before the root's
  `SettlePass` failure settlement. `PassThrew` means non-cancellation pass work threw; a database
  failure is recorded on its visit. Typed visit reasons distinguish interruption from cancellation. Due evidence retains
  the closed and due flags used by the model predicate, plus the sampled journal
  length and threshold. An attempted due visit and a collected
  lane outcome are explicit. Progress requires END, including for a BEGIN run by
  a statement.
  When a pass collects a detached checkpoint and finds no further work due, the visit keeps
  the collected reason (`Completed` or `Deferred`). The due flag describes the recheck.
  An idle visit with nothing to collect reports `NotDue`.
  Give-up requests and the database's sampled offline state are separate, because taking a
  database offline is queued. `_giveUpFaultPass` and its settlement policy are unchanged.
  #1277's observational purge refusals remain the purge worker's reporting policy; observations do not change it.

  Pump backoff is nullable: absent means the root delay hook was not attached. The test-only
  linked adapter uses `UnsafeAccessor`, with no test-to-test reference or new visibility grant.
  Trigger timing covers the actual outer trigger call, including a pause before its signal wait;
  the record also says whether `Set()` woke it and whether that outer timing hook was attached.
  A failed trigger is measured before its recovery backoff; the delay is accounted separately.
  A separate elapsed inter-pass wait ends at the next pass entry, including settlement and
  pauses on either side of the trigger call.
  Lane timing includes monitor acquisition and runner dispatch, including a late parking runner.
  The failing-checkpoint pace helper (#1284) includes each healthy attempted visit, including a visit left running;
  request counts and requested durations remain strictly bounded per visit.
  The failing-checkpoint helper requires at least twelve signalled trigger waits and healthy
  attempted visits, four completed due batches, two failing attempts and three backing-off visits
  under a 30-second hang guard. Trigger request counts and totals, lane request counts and totals,
  pump backoff requests and runner availability at completion publication decide correctness.
  Recorded elapsed times are diagnostics only; a delayed test observer exercises scheduler pauses.
  A completion records runner availability in the publication critical section, before Park can
  conceal late availability. Additional pump pauses use the existing observed delay operation;
  signal pauses use the observed signal-wait operation. No embedded source guard decides these tests.
  Deferred-undo tests require a collected undo-only completion, a positive-work DeferredUndoCompleted
  event, an empty pending-undo set and a released writer independently of the hour-long maintenance
  interval, under 30-second hang guards. Failed undo attempts are counted from passes to check
  requested waits against the configured doubling backoff; scheduler latency is not an input.

  Pending waits belong to their pump thread. Thread-local state is created on first attachment,
  and no record, history, per-pass allocation or process-wide atomic is added when unobserved.
  The lane delegate is created only for due work; an unobserved idle visit allocates nothing.
  Observer callbacks run outside lane/failure monitors; callback exceptions are retained for the
  test to assert and cannot fail a pass or kill the pump. Cancellation keeps the same break path
  with or without observation. DatabaseLaneWorker now owns publication and trigger/delay accounting for all lane workers;
  DatabaseWorkerPass carries the common identity, typed database outcome and lane wait evidence
  (#1279). Checkpoint due-state evidence remains optional checkpoint-specific data. Hung-work
  tests require K = 4 healthy positive-work completions while exactly one runner stays held,
  assert lane-wait counters, then release the gate and require the held worker to complete.
  Completion and violation evidence is cumulative; only the last 64 diagnostic passes are retained,
  so skipped-work spin loops cannot grow the observer history or erase recorded progress.
  Page-write setup gates dispatch before dirtying and arming device I/O, preventing a foreground
  writer from waiting on its own deliberately stalled page. Their 30-second ceilings are hang guards;
  elapsed durations are diagnostic only. A legitimate
  stuck-lane advisory may appear while held, but operational failures/offline visits are refused
  and collection must clear the advisory after release. The #1284
  failing-checkpoint helper likewise uses requested waits and completed work. Root pump isolation likewise counts
  healthy visits and database skips and rejects pump-wide backoff requests instead of a rate ratio.
  Cancellation gates the observed backoff request, cancels it, and requires pump exit without a retry;
  delayed observation cannot turn cancellation into a latency failure. There are no per-pass
  process-wide atomics. The root failure ordering and _giveUpFaultPass retention
  are unchanged; purge refusals retain their observation-only reporting. Lane threads start
  without caller ExecutionContext and restore their clean context after each job, preventing an
  apply-gate reentrancy flag or other AsyncLocal state from crossing databases. Detached outcomes carry
  the originating pass cancellation state, so a later collecting pass cannot report cancellation
  as a new operational failure.
- **Collecting a deferred checkpoint rechecks due work in the same pass (#1283).** A lane
  that ended without finishing no longer consumes a size wake and leaves the due journal until
  the next poll: after settling it, the worker checks the backoff and due state, and attempts at
  most one new checkpoint. Failures still return for their retry delay, cancellation and shutdown
  retain their lane ownership, and busy storage still waits for the next pass. Unfinished work
  is reported once per database per pass. This closes the consumed-wake gap; the observed 544 MB
  growth remains unattributed, and #1283 stays open while outside-gate storage brackets and
  checkpoint flush duration are investigated.
- **A failure that persists takes its database offline (owner decision 25 of 2026-10-06).**
  Until the decision a page write the checkpoint could never make was retried every second
  for as long as the process ran, its database's journal grew until the fault cleared or the
  disk filled, and the engine stayed `Faulted`. That is PostgreSQL's behavior: its
  checkpointer keeps retrying (`src/backend/postmaster/checkpointer.c:286-345`), its
  `max_wal_size` is a soft limit (`doc/src/sgml/config.sgml:4010-4014`), and it stops only
  when a WAL write fails on the full device (`src/backend/access/transam/xlog.c:2529-2532`).
  The engines now escalate the way Neo4j does, which panics a database through its
  `DatabaseHealth` once its checkpoint failed ten times in a row
  (`community/kernel/src/main/java/org/neo4j/wal/checkpoint/CheckPointScheduler.java:41-75`,
  `community/monitoring/src/main/java/org/neo4j/monitoring/DatabaseHealth.java:74-85`), but per
  database and through the #1243 offline machinery instead of a process-wide panic:
  - *The failure window (owner decision 42 of 2026-10-07).* A database's failures are a streak
    in the worker base's failure record, from the first failed pass to the pass that finishes
    its work; the record counts the streak's failed passes (several reports in one
    pass count once) and times it from its first failed pass on the owning engine's
    clock. When a checkpoint, page write-back, write-ahead flush or version-purge worker's
    streak on one database has lasted the engine's `WorkerFailureWindow` and spans at least its
    `WorkerFailureMinimumPasses` failed passes (engine options; `DatabaseEngine.DefaultWorkerFailureWindow`
    = 100 s, positive and at most `MaximumWorkerFailureWindow`, `int.MaxValue` milliseconds;
    `DefaultWorkerFailureMinimumPasses` = 3, at least one), the base asks the owning engine to
    give up on it (internal `DatabaseEngine.GiveUpOnDatabase`, then the leaf's
    `protected abstract TakeDatabaseOfflineCore`). The leaf finds the database in its
    lock-free published snapshot and takes its
    storage offline with `Storage.TakeOffline(StorageOfflineCause, string, Exception)`;
    the storage's `OnOffline` hook ends the database's lock waits. The cause names the worker:
    `CheckpointFailures`, `PageWriteBackFailures`, `WriteAheadFlushFailures` or
    `VersionPurgeFailures`, and the storage's message names the worker instance, the passes and
    how long they lasted ("… on 3 passes in a row over 100 s, at least the engine's window of
    100 s"). Index-maintenance workers never escalate: their work costs space, not durability.
    The window is Neo4j's: Neo4j panics after ten failed checkpoints (`failure_tolerance`,
    `community/kernel/src/main/java/org/neo4j/wal/checkpoint/CheckPointScheduler.java:41-42`)
    and checks for a checkpoint every ten seconds by default (`DEFAULT_CHECKING_FREQUENCY_MILLIS`,
    `community/kernel/src/main/java/org/neo4j/wal/checkpoint/CheckPointThreshold.java:40`), so
    its ten failures span about a hundred seconds. A device that stops answering for less than
    that (a storage path failover) leaves its databases online; one that stays silent longer
    takes them offline, and a hosted application reopens each once the device answers. An
    engine that must ride out longer outages widens its window, and one that must give up
    sooner narrows it.
  - *Why time, not a count.* Decision 25 landed a count of failed passes (ten, Neo4j's count),
    and owner decision 35 of 2026-10-07 raised it to a hundred to keep Neo4j's window at the
    one-second worker backoff. A count is a window only at one worker's pace: a version purge's
    full pass, once per `MaintenanceInterval`, took about a hundred minutes to give up, and a
    rolled-back writer's deferred undo, retried at its coordinator's 100 ms doubling up to that
    interval (#1226), about 92 minutes while the writer kept its locks (the P6 review). Decision
    42 measures the window instead, so every worker gives up about the window after its first
    failure. The minimum of passes is for the slow ones: a worker that visits a failing
    database seldom, or whose one attempt outlasted the window (a checkpoint that hung on its
    lane), would otherwise give up after one or two failures; three mean the failure was
    retried twice. A busy, deferred or still-running pass neither ends the streak nor stops its
    clock: a pass that reports the database's work unfinished without a failure (a storage busy
    with a transaction, a checkpoint deferred to a running statement or still on its lane) keeps
    the record, and the window runs from the streak's first failed pass, so one failure, a long
    busy stretch and two more failures give up on the third, where decision 35 needed a hundred
    (`ReportUnfinished_BetweenFailures_ShouldKeepTheStreaksClockRunning`; the decision 42 review
    kept it and recorded it for owner review). A version purge's full pass keeps its streak across
    the deferred-undo retries between full passes: those passes do not redo the full pass's work,
    so each model's purge worker reports a database whose last full pass failed unfinished until
    a full pass completes it (before the review such a retry ended the streak as recovered, so a
    full pass that kept failing never reached the window while another database deferred an
    undo). Since owner decision 46 of 2026-10-08 a failed full pass is retried for its database
    alone a `FailureBackoff` after the failure, not at the next `MaintenanceInterval`, so a full
    pass that keeps failing gives up at about the window like every other worker (101 s, where
    waiting for the next interval took 120 s), and one whose fault cleared ends its record, and
    Blob's refusal of its database, within a backoff instead of an interval. The purge workers
    schedule full passes and their retries on the engine's clock, the one the window is timed on;
    a retry runs the coordinator's whole pass, deferred undo included, so while a full pass keeps
    failing its database's deferred undo is retried at least once a backoff. At the defaults:

    | Worker | Visits a failing database | Gives up (decisions 42 and 46) | Was (decision 35, 100 passes) |
    |---|---|---|---|
    | Checkpoint | every poll, once a second, after the one-second backoff | at about 100 s, on about its 101st failed pass | about 100 s, more when each attempt took time |
    | Page write-back | every `PageWriteBackInterval` (1 s) after the backoff | at about 100 s | about 100 s |
    | Write-ahead flush | when a commit wakes it or its window (the group-commit window, else 1 s) passes, after the backoff | at about 100 s while commits stay pending | about 100 s while commits stay pending |
    | Version purge, full pass | once per `MaintenanceInterval` (60 s); after a failure, a backoff later (decision 46) | at about 101 s, on about its 101st failed pass (120 s, its third, before decision 46) | about 100 minutes |
    | Version purge, deferred undo (#1226) | at its coordinator's retry, 100 ms doubling up to `MaintenanceInterval` | at 102.2 s, its tenth retry | about 92 minutes |

    The measured clock is a `System.TimeProvider` the engine owns: `TimeProvider.System` unless
    the leaf passes one to the protected constructor. The model engines pass their options'
    internal `TimeProvider`, which only each model's own test assembly sets, so the tests cross
    the window on a clock they move by hand and never wait for it (`DatabaseWorkerFailureWindowTests`
    and each model's `*WorkerResilienceTests`). The worker's backoff between retries stays on
    the monotonic clock: it paces the work, not the give-up. The worker's `Fault` is set from the
    first failure, so the engine is `Faulted`, Hosting's health is `Degraded` and names the
    worker, and every failure is written to the event source for the whole window; Blob's
    server refuses only the failing database meanwhile ("A failing worker refuses its database
    alone", below).
  - *Journal admission (#1283).* The limit still defaults to 4x CheckpointJournalSize
    (1 GiB at the default trigger, or with the trigger off). Before publishing a database,
    each model calls `ConfigureJournalAdmission(database, journalSizeLimit, storage)`.
    The database and the engine's weak-key registry share the storage's checkpoint interlock.
    `IsJournalAdmissionPaused` reads its live pause state without starting a pause.
    The ordinary trigger counts bytes since BEGIN. Admission and the limit count
    bytes after the durable checkpoint until END publishes its replacement.
    Reaching half the limit requests a checkpoint even with the size trigger off. SQL statements
    wait for it before starting a write bracket. They may keep model grants, a snapshot pin, the DDL
    definition lease and a script's apply lease. They release catalog locks and any publication gate
    before waiting. Only the statement deadline reports CK04014 for this wait. LockTimeout bounds
    individual lock waits. Undo and nested scopes drain. Readers retain ordinary snapshot
    and locking rules. The root disables
    the backstop before server disposal or worker joins, then before individual database cleanup.
    Engine entry points reject new work while model operations and unpublished
    intent discard drain before storage disposal.
    Closing a database removes its entry. Weak keys let the engine release unpublished
    instances after a construction failure. Registration during engine close disables
    pausing immediately. When admission is enabled, the interlock wraps the storage's
    offline hook to wake paused callers before the model ends lock waits. Undo can drain. Checkpoint
    failures and page write-back failures count toward the existing offline window while paused too.
    Persistent failures take the database offline at the window; the two-failure journal-cap path
    remains for a single admitted bracket that crosses J. The offline transition wakes all parked
    writers with the existing cause. A successful checkpoint inside the window resumes admission.
    HasFailingWorker reads only the lock-free worker snapshot and retains Blob refusal for the
    failing database, including while admission is paused. A non-failing pending pause never
    takes the database offline, however long it lasts. Transactions DESIGN records exact counters,
    lock order, CK04014 deadline and CK06006 health reason. One huge admitted bracket and mandatory
    undo retain #1270's overshoot residual. No format change.
  - *The give-up never runs on a worker's thread.* Taking a storage offline latches its
    journal under the journal's lock, which a durable flush holds through its fsync. A worker
    that gave up on its own thread would wait out a hung fsync of that database, and so would
    every other database the worker serves, the stall the checkpoint lanes isolate (#1268).
    `GiveUpOnDatabase` therefore queues the leaf's `TakeDatabaseOfflineCore` to the thread pool,
    at most one per database at a time, and the pass goes on; until the database is offline the
    worker's record of it still backs it off. A failure of the leaf's core is recorded on the
    worker (`Fault`, until a pass begun after the failure runs to its end) as that database's
    failure, not the worker's own: the database's record stays and names it, `HasEngineWideFailure` does not read
    it (owner decision 42 review), and the database's next failure asks again. The engine's
    disposal waits for a give-up still running before the leaf closes its databases.
    The failure records the pass current when it arrived, so settlement of that already-running
    pass cannot erase it. Tests await the engine's internal give-up completion task before reading
    the fault, per-database health or state, and force completion both before and after the
    queuing pass settles.
  - *What does not count.* A failure of a database already offline or closed (the workers
    skip both, and the leaf refuses them), a worker no engine owns, and an engine whose
    disposal started. Only the failing database goes offline; the workers keep serving the
    engine's other databases. Once the leaf took the database offline the engine ends every
    worker's failure record of it (internal `DatabaseEngineWorker.ForgetDatabase`), and it does
    the same whenever a database of the engine closes (`ForgetClosedDatabase`, whoever closed
    it: a holder, a drop, a reopen after going offline, the engine's disposal). The engine
    reports `Running` again at once, and a reopened database starts a new streak, with a new
    window: before the review a record outlived the reopen, so the engine stayed `Faulted`
    (hosted health `Degraded`) after a successful reopen, and the reopened database went offline
    on its first transient failure. A record a pass no longer visits still ends with that pass.
    Each give-up is written to the event source (event 3, "Diagnostics" below).
  - *A failing worker refuses its database alone (owner decision 42 of 2026-10-07).* A worker
    failure is one database's (its record, and a give-up of it the leaf could not complete) or
    the worker's own (a pass that failed before it settled its databases, a trigger wait that
    failed). The engine reports the two apart, beside the `Faulted` state that folds them:
    `DatabaseEngine.HasFailingWorker(name)` is true while a worker whose failures can take a
    database offline (not an index-maintenance worker, whose failures cost space only and would
    otherwise refuse a database for as long as they lasted) holds a record of that database, and
    `HasEngineWideFailure` while a worker holds a failure of its own or a worker's loop escaped.
    Both are non-virtual reads over the workers' records (internal
    `DatabaseEngineWorker.HoldsFailure`, `TakesDatabasesOffline` and `HoldsOwnFailure`; a worker
    holding no database record answers without its lock), and neither checks disposal, so a
    server's gate can read them beside the state. A record ends at once when the engine gives up
    on the database or the database closes; a database a failure of its own storage took
    offline keeps it until the worker's next pass, so a gate checks that the database is online
    first and the offline refusal wins. Blob's server, the one model server that gated on the
    engine's state, refused every start, connection, handshake and exchange while the engine was
    not `Running`, so one database's failing checkpoint made the whole server unavailable for
    the window; it now refuses a database's handshakes and exchanges with `Unavailable` and
    `CB06003` while that database has a failing worker, serves the others, and refuses
    everything only while the engine is disposed or has an engine-wide failure (Blob
    `DESIGN.md`). The Sql, KeyValuePair and Graph servers never gated on the engine's state (a
    session limit, shutdown, an idle timeout and an offline database's refusal are their only
    refusals), and Documents has no server, so they needed no change.
  - *Each worker reports under the database's name in the engine.* The Blob, Documents and
    Graph write-back and flush workers visited the engine's storages and reported under the
    storage's name, which a storage reads from its file header: a database opened from a copied
    file set carries the original's, so its persistent failures took the original offline. They
    visit the engine's open databases now, as the Sql and KeyValuePair workers do.
  - *The way back.* `OpenDatabaseAsync` reopens the database, whose recovery reads its
    journal. A hosted engine's database is reopened by `Database.Hosting` with backoff (owner
    decision 22; Hosting `DESIGN.md`, "Reopening offline databases").
- **An offline database is reported beside the state, not in it** (#1243 review).
  A database whose fsync (#1243), drain of a journal's append buffer (#1252) or header slot
  write (#1268) failed refuses every request while its engine keeps
  serving the others, so `EngineState` does not change; `DatabaseEngine.OfflineDatabases`
  lists the open databases that are offline, and the hosting health aggregate
  reports the application unhealthy while the list is not empty. Before this an
  offline database left health `Healthy`, so neither an operator nor an
  orchestrator acting on health learned of it. `DatabaseEngine.GetOfflineError(name)` (NVI over
  `protected abstract GetOfflineErrorCore`, owner decision 22) returns the storage error that
  took an open database offline, so health names the `StorageOfflineCause` beside each offline
  database without parsing a message.
- **The application exposes its composition through `IDatabaseApplicationContext`,
  and the context is plural** (owner direction, 2026-07-13 — the Database
  instance of the Web area's `IWebApplicationContext` pattern, converged with
  Web's shape). The context carries `Servers` (registration order — plural
  because servers are per-model, so one application may front SQL and Documents
  engines through two servers) and `Engines` (the server-less, embedded
  registrations; an engine fronted by a server is reachable through that
  server's `Engine`). `IDatabaseApplication` is the Web shape exactly: `Context`
  plus `StartAsync`/`StopAsync` (the loose `Engines` member it briefly carried
  is gone). Deferred composition callbacks on the builder receive the context —
  `AddServer(Func<IDatabaseApplicationContext, IDatabaseServer>)`, mirroring
  Web — replacing the earlier engine-list-receiving factory: the context view
  lets a factory observe servers registered ahead of it, not just engines, and
  keeps the callback signature stable as the context grows. An earlier cut of
  this contract (same day, superseded before merge) exposed a single nullable
  `Server`; per-model servers made plurality structural, not optional.
- **Execution belongs to session capabilities (owner reversal, 2026-10-16; #1576).**
  The earlier decision put two execute members on every `DatabaseSession` to serve one
  shared network front-end. Per-model servers replaced that front-end, removing its reason:
  Blob has no execution language, and KeyValuePair's command grammar is an internal wire
  encoding. The root session now owns lifecycle, state and explicit transactions only.
  `DatabaseExecutionSession<TRequest>` adds typed execution; Sql, Documents and Graph
  derive `DatabaseLanguageSession<TRequest>` for typed and text execution. KeyValuePair
  derives only the typed base, and Blob directly derives `DatabaseSession`.
  Both bases constrain requests to `DatabaseRequest`, validate in public non-virtual
  members, and call protected abstract cores. A foreign-model request fails compilation.
  The language base's typed forwarder is declared before its text member and calls the
  public typed NVI, so the compiler names the model's request type in its diagnostic.
- **The isolation-level seam consumes the Transactions child's enum directly**
  (2026-07-13, with the MVCC-integration design — area DESIGN.md §3.8).
  `DatabaseSession.BeginTransactionAsync(IsolationLevel, …)` and
  `DatabaseTransaction.IsolationLevel` speak `Database.Transactions`'
  `IsolationLevel` — the same pattern as `TransactionId`/`TransactionState`:
  post-inversion, the root consumes child vocabulary rather than duplicating
  it. The rejected alternative — a root-owned isolation enum mapped onto the
  child's — would create two vocabularies for one concept and a translation
  layer with no owner. The contract deliberately allows engines to run
  *stronger* than requested (the SQL engine's page-grain serialization today),
  never weaker, so the seam could land ahead of the MVCC session binding
  without lying about semantics. No speculative MVCC contracts were added to
  the root: the manager's contracts already live in the Transactions child
  root, and the binding is a model-engine concern (the design doc explains the
  placement).
- **`DatabaseParseException` as a first-class error category.** Parse failures
  and execution failures have different wire error codes (`ParseFailure` vs
  `ExecutionFailure`) and different caller responses (fix the text vs inspect
  the data). A subtype of `DatabaseException` keeps existing `catch` blocks
  working while giving the server an exact mapping — better than string-matching
  messages or per-model exception knowledge in the server.
- **`DatabaseRequest`/`DatabaseResult` live in `Database.Execution`, not here.** The
  root aggregates the execution family rather than owning it: execution is its
  own child root for model-neutral request/result contracts. It references only
  `Database.Types`; the unused shared pipeline was removed in #1257. The same holds for the other child-root vocabularies the
  root's contracts speak: `TransactionId`/`TransactionState` live in
  `Database.Transactions` (`DatabaseTransaction` consumes them), and
  `ProtocolVersion` lives in `Database.Protocol` (`DatabaseServerSession`
  consumes it).
- **Background workers are engine-owned, unconditionally — the claim handshake
  is gone** (owner decision, 2026-07-13; supersedes the #902 claim model). The
  engine spawns its worker loops at creation — the latency-critical flusher and
  write-back loops on dedicated threads the engine itself owns, satisfying the
  Lane-H dedicated-thread guardrail with no host involvement — and quiesces
  them on dispose. `IDatabaseEngineWorker` shrank to an **observational**
  contract (name, kind, cadence — what a diagnostics or health surface needs);
  the pump machinery (`Run`/`RunIteration`/`WaitForTrigger`) lives on the
  guided base `DatabaseEngineWorker` for the owning engine's internal use only.
  Phase 6 of the concrete-types plan deleted the interface: the observational
  members are the base's non-virtual `Name`, `Kind` and `Interval`.
  The rejected (previous) design — `TryClaim`/`Release` plus host worker slots
  mapping claimed workers onto the hosting execution menu — existed to let a
  host own worker scheduling; per R10 the engine had to own the *work* anyway,
  so the handshake bought configurability nobody used at the price of a
  two-owner protocol whose failure modes (claim races, disabled slots,
  half-claimed inventories) all had to be designed away. One owner, no
  handshake: a worker can never run twice because exactly one engine-internal
  scheduler exists. Workers remain synchronous by design — every body is
  storage I/O (fsync, page writes, checkpoint), which has no async fast path.
- **Server *contracts* live here — and they are the only area-wide server
  requirement; servers are per-model, each model package carrying its own copy
  of the session machinery** (owner decision 2026-07-14, settled on review of
  the second model server's extraction evidence). A server fronts exactly
  **one** engine — `DatabaseServer.Engine` is singular — so
  model-specific wire behavior has a home. Each model ships its own
  `DatabaseServer` and `DatabaseServerSession` leaves (the
  `IDatabaseServer`/`IDatabaseServerContext`/`IDatabaseServerSession` implementations until
  phase 6 of the concrete-types plan) in its model package (`SqlDatabaseServer` in `Database.Sql`,
  `KeyValueDatabaseServer` in `Database.KeyValuePair`), with the machinery
  (session state machine and frame pump, guardrails) internal to that package.
  [The login](#the-login-of-a-server-session) and
  [the accept loop with the two-phase drain](#a-listener-that-fails-under-a-running-server-2316)
  are shared source. The placement history is deliberate
  evidence discipline: the shared base that briefly existed at n=1 was folded
  into `Database.Sql` with an extraction trigger recorded; the second model
  server fired it and the proven core was extracted into a shared
  `Database.Server` — and the owner then reviewed that evidence and chose
  per-model duplication anyway (model independence over shared code; drift
  cost accepted; wire parity held by the protocol contract and per-model E2Es —
  the preserved prediction-vs-evidence table lives in the area DESIGN §3.10).
  The contracts stay here for the same COHRES001 reason as before: feature
  libraries (quotas #167, health, `Database.Testing`) must be
  able to name the server without referencing any runtime. The server's
  observational members (`Engine` and `Sessions`, the server context the interfaces carried
  until phase 6) sit beside its lifecycle (`StartAsync`/`StopAsync`) on the one base.
- **The application builder is a root seam; the implementation is not** (owner
  direction, 2026-07-13). `IDatabaseApplicationBuilder`/`IDatabaseApplication`
  live here so **model packages register their engines and servers without
  knowing the hosting implementation**: `Database.Sql` ships `AddSqlDatabase(...)` and
  `AddSqlServer(...)` as `extension(IDatabaseApplicationBuilder)` members and
  never references `Database.Hosting` (COHRES001 intact); the hosting module
  ships the implementation (`DatabaseApplicationBuilder`) and the creation
  entry point (`DatabaseApplication.CreateBuilder()`). Applications register lifecycle
  service instances or factories with `builder.Services.AddSingleton<IHostService>(...)`.
  Factories can resolve `DatabaseApplicationContext` from the provider. Services start
  before servers and stop after them in reverse order. The root references no hosting library and
  exposes no service-registration verb (O34). Multiple `AddServer` registrations are
  allowed — servers are per-model. This mirrors the Web area's placement
  (the root seam `IWebApplicationBuilder` in the `Web` root, the creation entry
  point `WebApplication.CreateBuilder()` in `Web.Hosting`, and registration
  verbs with the feature package, `AddAuthentication` in `Web.Authentication`;
  Web's are `builder.Services` component integrations since #1380, while
  Database's stay `extension(IDatabaseApplicationBuilder)` members) — and the
  pattern is the **cross-area expectation**: every area root provides
  `I<Area>ApplicationBuilder`, and feature/model registration verbs ship with
  their feature package (see `.claude/rules/resource-areas.md`). The rejected
  alternative — a builder type in the hosting module — would force every model
  package that wants a registration verb to reference the composition surface,
  which is precisely what the hosting-isolation rule forbids.
- **Schemas and their provisioning belong to the model** (owner decisions 49 to 51 of
  2026-10-09). The root holds no
  schema type. It used to carry a model-agnostic `CompiledSchema` identity (format, name, engine
  model, canonical document and its hash), a `SchemaMigrationResult` value, and a
  `DatabaseInstance` capability (`SupportsSchemaProvisioning`, `ApplySchemaAsync`) that a hosting
  service called before servers accepted. Only the SQL model ever provisioned, so the capability
  was a SQL seam wearing a root name. Now `Database.Sql.Schema` owns the declaration, its
  compilation, canonical document, hash, migration planner and SQL renderer.
  `Database.Sql.Schema.Migrations` supplies a computed script to `Database.Sql`.
  The engine executes declared scripts before its builder returns.
- **Object ownership separates code-first provisioning from ad-hoc statements.**
  `DatabaseObjectOwner.Adhoc` objects remain fully mutable through session
  statements. SQL scripts can change `DatabaseObjectOwner.Schema` objects. A live session
  attempting to alter or drop one receives `DatabaseObjectLockedException` identifying the object, its
  `OwningSchema`, and the operation. `OwningSchema` is provisioning identity,
  distinct from any model-specific namespace such as a SQL table's `Schema`.
  Model catalogs persist ownership and model engines enforce it. Neither the
  ownership contract nor the exception requires a relational object shape, and four model
  catalogs (Blob, Documents, Graph, Sql) persist it, which is shared behavior the root keeps
  (owner decision 51): `DatabaseObjectOwner` sits in the `src` root (moved out of
  `Provisioning/`, namespace unchanged) beside `DatabaseObjectLockedException`. A second
  constructor takes the message, for an owner that is not a compiled schema and a remedy the
  standard "alter the schema" text would get wrong: the SQL engine's declared database, which its
  builder's declaration owns (owner decision 56), uses it for `DROP DATABASE` and `APPLY SCHEMA`.
- **`ProtocolVersion` lives in `Database.Protocol`, and the root consumes it.**
  The struct is wire vocabulary, so it lives with the wire implementation —
  `ProtocolVersion.Current` ("the version this assembly implements") is a plain
  static property on the struct, with the claim and the implementation that
  makes it true in one assembly. The struct spent a period in the root with
  `Current` grafted on from `Protocol` as a C# 14 static extension member — an
  arrangement that existed *only* because `Protocol` referenced the root, which
  made root → `Protocol` impossible. The child-root inversion removed that
  constraint, so the split was collapsed back into the protocol package.

## Diagnostics carrier and executable functions (#1103)

Every `DatabaseException` carries at least one diagnostic. Each diagnostic must have a
nonblank code from the [error registry](ERROR-CODES.md).
`Diagnostics` is a read-only snapshot, ordered stably by start offset with unlocated entries
last. The diagnostic, severity and location types live in `Database.Types`.

`DatabaseObjectLockedException` supplies CK03003, the refusal text and Error severity
when the model omits these fields. Models can supply their own codes and source locations.

SQL, OQL and GQL text factories, including `GraphPathsQueryRequest.FromGql`, retain their
first-error Message and carry every diagnostic on `DatabaseParseException`. A session rejects
the same parsed typed statement with the identical exception contract; no error AST executes.
The documented SQL/GQL parser-out-of-stack translations remain engine complexity failures.
Planner rejections carry stable codes and AST offsets where available; codes are separate from
the in-process message. The wire carries the same codes in structured diagnostic fields.

`QueryLanguageProfile.Functions` is the executable built-in set. Recognized non-executing
functions live in each language's unsupported vocabulary and report CK00001 at parse time.
The single function guard in each engine's execution-conformance suite requires live evidence
for every declared name and rejects evidence for undeclared names. OQL's
[temporary exemptions were removed by #1126](../../Assimalign.Cohesion.Database.Documents.Language/docs/DESIGN.md#function-declaration-and-diagnostic-delivery-1103).

## Error model

The public exception leaves `DatabaseNotFoundException`, `DatabaseOfflineException`,
`DatabaseParseException`, `DatabaseTransactionCommitUnconfirmedException` and
`DatabaseTransactionDeadlockException` are sealed (#1264). Their shared exception bases
remain available for the existing variant families.

`DatabaseException` (inherits `Exception` per the area-scoped exception rule) is
the root for **the contract root and everything built *above* it**: the model
engines and their satellites (including `SqlCatalogException` and `KeyValueCatalogException`),
the server, and `Database.Embedded`. Client exceptions derive directly from `Exception`
and expose a protocol error code and a separate diagnostics collection.
The root defines semantic subtypes, each because the distinction is part
of a public contract: `DatabaseNotFoundException` is the exact absence signal
from `DatabaseEngine.OpenDatabaseAsync` (so provisioning and server binding do
not confuse an operational failure with a missing database),
`DatabaseParseException` distinguishes fix-the-text from fix-the-data failures
(the wire's `ParseFailure`), and the retryable-abort pair
`DatabaseTransactionAbortedException` / `DatabaseTransactionDeadlockException`
(the model-boundary surface of the transaction kernel's aborts: a write-write
conflict or deadlock victim is retryable by construction, and in-process
consumers deserve to catch that kind precisely rather than parse messages; on
the wire both remain `ExecutionFailure` with a precise message).
`DatabaseTransactionCommitUnconfirmedException` is the non-retryable outcome of a
commit whose record was written but whose fsync failed: the work may have committed,
so retrying it could apply it twice. On a published database, `DatabaseOfflineException`
(#1243) is what every later operation gets after such a failure, or after any failed
fsync of the journal or data file. The storage stops writing. Its `StorageOfflineException`
(`CK06002`) is the inner exception. The database refuses further operations until
`DatabaseEngine.OpenDatabaseAsync` reopens it and recovery decides the unconfirmed
commit — PostgreSQL's `PANIC` on a failed WAL fsync, scoped to one database instead of
the process. Its diagnostic carries the model code in `Diagnostics[0].Code`, one of `CS04004`,
`CV06102`, `CD06102`, `CG06012`, `CB06002`. Every wire server reports it as
`Unavailable`. `DatabaseOfflineException.Create` builds it from the storage error, and its
message names what failed from the storage's typed `StorageOfflineException.Cause`
(`JournalFlush`, `DataFlush`, `HeaderWrite`, `PageRestore` for a device operation;
`CheckpointFailures`,
`PageWriteBackFailures`, `WriteAheadFlushFailures`, `VersionPurgeFailures` and
`JournalSizeLimit` when the engine gave up on the database, owner decision 25: "its
checkpoints kept failing and its engine gave up on it (…)"; the root words each cause itself,
so callers tell the causes apart by the enum, never by the text). An
operation on a published database that committed by itself (a self-committing statement such as
SQL DDL that committed a durable bracket of its own, or a storage bracket whose commit record
was written before the flush failed, `StorageOfflineException.CommitRecordWritten`) is
reported as unconfirmed because its work can survive the reopen. An operation that committed
nothing is refused. SQL records each durable self-commit per statement (#1272).
`DatabaseTransactionCommitUnconfirmedException` has two factories, and every unconfirmed commit
in every model goes through one of them, so its Diagnostics always carry the model's code
(owner decision 24 of 2026-10-06, #1272): `Create(code, database, StorageOfflineException)` for
an operation that met the offline storage ("… went offline while the operation was committing
…"), and `Create(code, database, TransactionCommitUnconfirmedException)` for a transaction whose
commit record the kernel wrote but could not make durable ("… went offline while a transaction
was committing …"), the explicit commit and an automatic statement's own commit alike, with the
kernel's exception as the inner exception.

**Child roots own independent exception roots** — `StorageException`,
`DatabaseTypeException`, `ProtocolException`,
`TransactionAbortedException` all inherit `Exception` directly. This is the
point of the child-root inversion: a child root must be independently
consumable, so its error surface cannot depend on the area contracts. (Storage
and Types were always shaped this way; Protocol and Transactions joined them when
their root references were inverted, 2026-07-13. Execution has no exception root of its
own since its unused pipeline was deleted, #1257.)

The consequence, deliberately accepted: `catch (DatabaseException)` does **not**
catch child-root failures. The layer that owns both vocabularies translates at
its boundary — the server session pump maps `ProtocolException` to
`ProtocolViolation` in a dedicated handler and the client core wraps it in
`DatabaseClientException`. A model engine that surfaces a child-root failure
(storage conflict, transaction abort) through the session contract is
responsible for wrapping it in a `DatabaseException` at the model boundary; a
child-root exception that escapes raw reaches the wire as the `Internal` error
(and closes the session), which is the pre-existing behavior for
`StorageException` — the SQL engine's statement-level failures already surface
as `DatabaseException`, so the inversion changed no live wire mapping.

## Lifecycle pattern

- Engines: **no lifecycle members** (the data-machine decision above). An engine
  is operational from creation — background workers pumping, databases
  creatable — and disposal (`IAsyncDisposable` + `IDisposable`, idempotent) is
  its one transition: quiesce workers → durable flush → close every open
  database. Committed work is durable when `DisposeAsync` completes. `State` is
  observational only (`Running`/`Faulted`/`Disposed`).
- Servers: `StartAsync`/`StopAsync` on `DatabaseServer` — "running" lives on
  the per-model server (and the application composing servers), never on the
  engine. Stop drains gracefully within the server's drain budget; disposal
  stops the server. A listener that fails under a running server is final
  ([below](#a-listener-that-fails-under-a-running-server-2316)).
- Sessions: disposing rolls back any active transaction (owned by the
  `DatabaseSession` base; sessions must never commit implicitly on dispose).
- Transactions: disposing an uncommitted transaction rolls it back.

## Maintenance admission and thread cost (#1279)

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

With 70 blocked databases followed by 30 healthy ones, the first pass admits 64 blocked
lanes. The first pass after all 64 reach the stuck threshold has room for the remaining
six and all 30 healthy databases, even if every operation needs a separate thread.
A detached checkpoint is collected on the first visit after it finishes. The threshold
uses elapsed time, so there is no fixed count of passes before slots become available.

Idle visits check pending grouped commits, the constant-time dirty-page count, deferred undo,
owed purge work and waiting index leaves on the pump. They allocate nothing and dispatch no lane.
The purge worker revisits a database after 25 ms while a row round is open or, after its first full
pass, while pages are left to search for old deletions. A failed continuation owes a full pass after
the worker backoff.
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

Fast devices generally reuse about one runner per active kind. Slow devices need min(N, 64)
runners per kind before recovery, so 1/10/100 databases use up to 1/10/64 runners for each kind.
The engines have 24 built-in lane kinds (five each for SQL, Key-Value, Documents and Graph, four
for Blob), so 100 slow databases can use 1,536 runners before replacement, plus pumps, with a hard
budget of 3,072. Operations arriving more often
than the 30-second retirement timeout keep their runners alive. These are OS threads, not
thread-pool jobs; stack reservations and scheduling cost are material. The cap limits the uncapped checkpointer's former thread growth while the recovery
budget keeps the 70-hung/30-healthy case progressing. Review the defaults before deployment.

PostgreSQL instead has one cluster checkpointer (src/backend/postmaster/checkpointer.c:5),
a configured general-worker slot array (bgworker.c:186,203), and separate configured autovacuum
slots (autovacuum.c:125). Its launcher recycles a stuck *starting* worker slot with a WARNING
(autovacuum.c:715–727) and schedules databases by adl_next_worker (autovacuum.c:758–775).
Here the scheduling principles apply to running I/O without canceling that I/O; no reference
implementation code is copied. Idle checks and interval pacing follow the purpose of PostgreSQL's
walwriter hibernation (walwriter.c:72–81,258–260) and bgwriter pacing (bgwriter.c:298–301).

Durability remains inside the storage gate: commit acknowledgement follows durability
(Storage.cs:921), and the write-ahead gate runs before data writes (Storage.cs:1696–1700 at the
pre-fix revision). At saturation a grouped committer waits its full group window, then self-flushes;
capacity never acknowledges an undurable commit. _giveUpFaultPass retention and #1277's purge
reporting remain intact. Shared helpers remain model-local. The public surface grows by four members
because the model engines live in other assemblies and cannot reach internals: `Storage.HasPendingCommits`
and `Storage.DirtyPageCount` (the pump's idle due checks), and `DatabaseEngineWorker.ReportLaneDelay` and
`ReportLaneDisposalWait` (protected, raising events 35 and 36). There is no new type or interface, no
shipped-assembly visibility grant, no project-reference change and no NativeAOT-specific runtime mechanism.

## Diagnostics

The root raises its own events through one internal event source, named for the assembly:
`Assimalign.Cohesion.Database` (`src/Internal/EventSource/DatabaseEventSource.cs`). A behavior every model
shares lives once in the root bases (`database-area.md`, rule 8), so its events are written once,
here: every model's engine, worker, server, server session, session and explicit transaction
derives from these bases, and the one source covers all five models (#1343 D1). The model
sources carry only what a model owns (its server's accept loop and sessions, Graph and Documents
index recovery); the kernel children (`Database.Storage`, `Database.Transactions`,
`Database.Indexing`) and the wire and client packages have sources of their own
([area Diagnostics](../../../../docs/resources/Database/DESIGN.md#diagnostics-one-event-source-per-assembly)).

Levels follow `event-source.md` rule 7: `Error` is an operation that failed, `Warning` degraded but
recovered, `Informational` lifecycle, `Verbose` per-operation detail. `Start`/`Stop` pairs are only
for work that begins and ends on one flow (a statement, a worker pass, the engine's disposal);
lifetimes that cross flows use `Created`/`Opened`/`Closed`/`Begun` (rule 8).

**Keywords.** Each family of high-volume `Verbose` events has one, so a tool can take one family
without the rest: `Workers` = `0x1`, `Sessions` = `0x2`, `Statements` = `0x4`, `Transactions` =
`0x8`. Events without a keyword (every `Informational`, `Warning` and `Error` event) are eligible
whenever the level is enabled. The in-process forwarder enables every keyword of a source it
forwards, so keywords scope out-of-process tools only.

| Id | Event | Level | Keyword | Payload | Written by |
| --- | --- | --- | --- | --- | --- |
| 1 | `WorkerFailed` | Warning | — | `workerName`, `workerKind`, `database` (empty for a failure of the whole pass or of its trigger wait), `exceptionType` (full name), `exceptionMessage`, `consecutiveFailures` (episode pass count, including report-only passes; the offline minimum counts only operational failures) | `DatabaseEngineWorker`: a reported failure, a pass or trigger wait that threw, a give-up the leaf failed |
| 2 | `WorkerRecovered` | Informational | — | `workerName`, `workerKind`, `database` (empty for the worker's passes), `failures` | `DatabaseEngineWorker`, the pass that finished the failed work |
| 3 | `DatabaseTakenOffline` | Error | — | `engineName`, `database`, `cause` (the `StorageOfflineCause` name), `workerName`, `workerKind`, `exceptionType` (full name of the worker's last failure), `exceptionMessage` | `DatabaseEngine`, the queued give-up (owner decision 25) |
| 4 | `EngineCreated` | Informational | — | `engineName`, `model`, `workerFailureWindowMilliseconds`, `workerFailureMinimumPasses` | the `DatabaseEngine` constructor every leaf reaches |
| 5 | `EngineComposed` | Informational | — | `engineName`, `model`, `workerCount`, `serverCount` | `CompleteComposition`, its first call |
| 6 | `EngineDisposeStart` | Informational | — | `engineName`, `model` | `DatabaseEngine.DisposeAsync`, after the once-only exchange |
| 7 | `EngineDisposeStop` | Informational | — | `engineName`, `model`, `status` (`Success`; `Error` when a component failed to close, or for an `OutOfMemoryException` no step catches), `failureCount`, `durationMilliseconds` | the same, on every path, from a `finally` |
| 8 | `WorkerLoopFaulted` | Error | — | `engineName`, `workerName`, `workerKind`, `exceptionType`, `exceptionMessage` | the engine's pump, when a worker's `Run` returned before the engine stopped it or threw (the base's loop allows neither; the frame and its event are kept so the pump never ends silently) |
| 9 | `DatabaseCreated` | Informational | — | `engineName`, `model`, `database`, `durationMilliseconds` | `CreateDatabaseAsync`, including SQL's collation overload through this same NVI; event 13 follows the same path, with no model-side duplicate writer |
| 10 | `DatabaseOpened` | Informational | — | `engineName`, `model`, `database`, `waitedForClose`, `durationMilliseconds` | `OpenDatabaseAsync`, once per instance an open made: an open that returns the instance the leaf already held writes nothing, and concurrent first opens of a closed database, which share one instance, write it once |
| 11 | `DatabaseDropped` | Informational | — | `engineName`, `model`, `database` | `DropDatabaseAsync` |
| 12 | `DatabaseClosed` | Informational | — | `engineName`, `model`, `database` | First close of an instance handed out by create, open, `TryGetDatabase` or `OpenDatabases`. Cleanup of an unpublished instance emits no close. |
| 13 | `DatabaseOperationFailed` | Error | — | `engineName`, `model`, `database`, `operation` (`Create`, `Open`, `Drop`), `exceptionType`, `exceptionMessage` | the three members above; never for a cancellation, nor for `DatabaseNotFoundException` on open, which a server's database resolution expects |
| 14 | `WorkerPassStart` | Verbose | `Workers` | `workerName`, `workerKind`, `pass` | `DatabaseEngineWorker`, every pass |
| 15 | `WorkerPassStop` | Verbose | `Workers` | `workerName`, `workerKind`, `pass`, `status` (`Success`; `Error` for a pass that threw, reported a failure or escaped; `Cancelled` for a pass the engine's stop cancelled, whether it threw the cancellation or saw the stop and returned, which `SettlePass` reads the same way), `durationMilliseconds` | the same pass, on every path, from a `finally` |
| 16 | `WorkerDatabaseUnfinished` | Verbose | `Workers` | `workerName`, `workerKind`, `database` | `ReportUnfinished`: a busy pass (owner decision 45) |
| 17 | `WorkerGiveUpFailed` | Error | — | `workerName`, `workerKind`, `database`, `exceptionType`, `exceptionMessage` | `RecordGiveUpFailure`: the leaf's `TakeDatabaseOfflineCore` threw (event 1 is written too, as before) |
| 18 | `ServerStarted` | Informational | — | `engineName`, `model`, `serverType` | `DatabaseServer.StartAsync` |
| 19 | `ServerStartFailed` | Error | — | `engineName`, `model`, `serverType`, `exceptionType`, `exceptionMessage` | the terminal failed start: a bind failure, Blob's engine-wide refusal; never for a canceled start, which leaves the server stopped as well |
| 20 | `ServerStopped` | Informational | — | `engineName`, `model`, `serverType`, `durationMilliseconds` | `DatabaseServer.StopAsync` of a server that ran, also when the stop throws; one that never started stops silently |
| 21 | `ServerSessionNegotiated` | Verbose | `Sessions` | `sessionId`, `protocolVersion` | `DatabaseServerSession.SetNegotiatedVersion` |
| 22 | `ServerSessionAuthenticated` | Informational | — | `sessionId`, `principal` (the name of the caller's identity, or the name from the startup frame when it has none; cut to 256 characters and marked `...`, because an accepting authenticator need not bound it, and the servers cut the claimed name the same way), `role` (`DatabaseRole` name) | `DatabaseServerSession.SetAuthenticatedPrincipal` |
| 23 | `SessionOpened` | Verbose | `Sessions` | `engineName`, `database`, `sessionNumber` | the `DatabaseSession` constructor |
| 24 | `SessionClosed` | Verbose | `Sessions` | `database`, `sessionNumber`, `failed` | `DatabaseSession.DisposeAsync`, its first call |
| 25 | `StatementStart` | Verbose | `Statements` | `database`, `sessionNumber`, `requestKind` (the request type's name, or `Text`) | `DatabaseExecutionSession<TRequest>.ExecuteAsync` and `DatabaseLanguageSession<TRequest>.ExecuteAsync`, outermost call only; KeyValuePair wire requests use the parsed verb request type |
| 26 | `StatementStop` | Verbose | `Statements` | `database`, `sessionNumber`, `status` (`DatabaseResultStatus` name; `Error` or `Cancelled` for a core that threw), `affectedCount` (`-1` for a core that threw), `durationMilliseconds` | the same, only for a statement whose `StatementStart` was written (`System.Net.Http`'s `RequestStop` shape); events 27 and 28 are independent of the start |
| 27 | `SlowStatement` | Warning | — | `engineName`, `model`, `database`, `sessionNumber`, `requestKind`, `status`, `durationMilliseconds`, `thresholdMilliseconds` | the same, when the statement ran at least `SlowStatementThresholdMs` |
| 28 | `StatementFailed` | Error | — | `database`, `sessionNumber`, `requestKind`, `code`, `exceptionType`, `durationMilliseconds`, `suppressedCount` (int) | the same: for an `Error` result, `code` is its first error diagnostic's code (its first diagnostic's when it holds no error; empty when it holds none) and `exceptionType` is empty; for a core that threw, `exceptionType` is the exception's full type name and `code` is selected from `DatabaseException.Diagnostics` by the same first-error rule, empty when absent; never the message, which can quote the statement; never for a cancellation |
| 29 | `TransactionBegun` | Verbose | `Transactions` | `database`, `sessionNumber`, `transactionId`, `isolationLevel` | `DatabaseSession.BeginTransactionAsync`, once the transaction is the session's |
| 30 | `TransactionCommitted` | Verbose | `Transactions` | `transactionId`, `durationMilliseconds` (the commit's own) | `DatabaseTransaction.CommitAsync` |
| 31 | `TransactionRolledBack` | Verbose | `Transactions` | `transactionId`, `cause` (`Rollback`, `Dispose`, `SessionClosed`) | `RollbackAsync`, `DisposeAsync` and the session's teardown, when a kernel rollback ran |
| 32 | `TransactionAborted` | Verbose | `Transactions` | `transactionId`, `exceptionType` (the cause's; not its message, which can quote the statement) | `AbortAsync`, for the failure that aborted the transaction (the statement's own failure is event 28) |
| 33 | `TransactionCommitFailed` | Error | — | `transactionId`, `exceptionType` (never the message: a commit is an operation, and the model's refusal of an aborted transaction's commit repeats the operation's message), `suppressedCount` (int) | `CommitAsync`: an offline refusal, a refused or aborted commit, a kernel commit that threw; never for a cancellation before the commit started |
| 34 | `EngineDisposeFailed` | Error | — | `engineName`, `model`, `failureCount`, `exceptionType`, `exceptionMessage` (the first failure collected) | `DatabaseEngine.DisposeAsync`, before event 7 |
| 35 | `WorkerLaneDelayed` | Warning | — | `workerName`, `workerKind`, `database`, `reason`, `elapsedSeconds` | Stuck admission slot or capacity deferral; at most once per second per database |
| 36 | `WorkerLaneDisposalWaiting` | Warning | — | `workerName`, `workerKind`, `database`, `elapsedSeconds` | Once per second for each running lane while disposal joins it |
| 37 | `PrincipalUndeclared` | Warning | — | `engineName`, `model`, `database`, `principal`, `role` | A stored principal of a declared database has neither a current declaration nor the runtime management mark. It keeps its role |
| 38 | `ServerListenerFailed` | Error | — | `engineName`, `model`, `serverType`, `exceptionType`, `exceptionMessage` | `DatabaseServer.ReportListenerFailure`, once: the listener of a running server failed, or was released under it |

`consecutiveFailures` counts failed passes of that database since owner decision 25: a pass that
reports several failures of one database counts once, and the count is what
the engine's `WorkerFailureMinimumPasses` is compared with (owner decision 42; the window is
timed, not counted, and is in the give-up's reason).

**Payloads.** The same names appear across Database sources: `engineName`, `model` (the `EngineModel` name), `database`, `sessionNumber`,
`transactionId`, `workerName`, `workerKind`, `exceptionType`, `exceptionMessage`,
`durationMilliseconds`. `sessionNumber` is a process-wide sequence the base gives a session the
first time an event needs it (no public surface). No payload carries statement text, parameter
values, keys, values or authentication evidence (rule 11, #1343 Q3): a
statement is located by its session, its request kind, its status and its diagnostic code, and a
principal's name is an identifier (#1343 Q4), cut to 256 characters because the peer sent
it. The area's one failure rule
([`docs/resources/Database/DESIGN.md`](../../../../docs/resources/Database/DESIGN.md#diagnostics-one-event-source-per-assembly))
applies: an operation's failure (a statement, an aborted transaction, a commit) is written by its
code and exception type only, never a message, because the message can quote the statement: a
parser quotes the token it stopped at, string literals included (`SqlQueryParser.DescribeToken`,
`OqlQueryParser`), and every model's aborted-transaction refusal repeats the failed operation's
message. So `StatementFailed` writes a diagnostic code and an exception type, `TransactionAborted`
and `TransactionCommitFailed` their exception's type. Lifecycle and infrastructure failures (events
1, 3, 8, 13, 17, 19 and 34) keep the type and the `Message`.

**Endings.** Every `Stop` here carries `status`, a `DatabaseResultStatus` name, and is written on every
path that leaves its work: `StatementStop` (the returned `DatabaseResultStatus`, including `Timeout`; an exception
becomes `Error` or `Cancelled`), `WorkerPassStop` (`Success`, `Error`, or `Cancelled` for a pass the engine's stop
cancelled) and `EngineDisposeStop` (`Success`, or `Error` after `EngineDisposeFailed`), the last two
from a `finally`.

**Statements and re-entry.** The capability bases share the root session's
`private protected` tracing tail. Typed calls use their request type name; language text
calls use `Text`. Graph and Documents can re-enter typed execution after parsing text;
events 25–28 are written only for the outermost call. The session remains single-threaded.
Graph's server calls its internal `ExecuteStatementAsync` entry and reports wire parse
failures through Graph event 12. KeyValuePair's server calls internal
`ExecuteCommandTextAsync`: closed, blank, canceled, offline and refusing-transaction
checks precede parsing, then the parsed request enters the public typed NVI. A successful
wire call therefore reports the verb request type, not `Text`. Parse failure writes
KeyValuePair event 10 before the `ParseFailure` frame. Offline and transaction refusals
before parsing write no root statement event. Event 10 is throttled to one per second,
with `suppressedCount`; its occurrence counter includes suppressed and disabled reports.
Blob has no execute member; its operations use kernel, server and client events.

The source reports `StatementFailed` (28) and `TransactionCommitFailed` (33)
at most once per second per event, with the suppressed count on the next report.
The final `suppressedCount` field saturates at `int.MaxValue`. Failed results and thrown
failures share event 28's interval. When the source is enabled at Error or a more verbose
level at completion, `total-failed-statements` includes both reported and suppressed
failures. The disabled source neither observes nor counts statement failures.
With the `Statements` keyword enabled at Verbose throughout the statement, each
suppressed failure is still visible in `StatementStop`
(26) with status `Error`. Suppression leaves `SlowStatement` (27) independent.

**Shared throttle.** The root, Graph, Sql, Blob and KeyValuePair each compile the root's
`shared/EventThrottle` module. Each source owns one `DatabaseEventThrottle` per throttled
event id. Shared source keeps the timestamp comparison and count reset consistent while
keeping the helper internal. Instances stay in their assembly, so the helper needs no
public API and each source retains its own identity and counters.

**Cost while nobody listens** (rule 9; #1343 D5). Every write is behind
`IsEnabled(level, keywords)`, and every string a payload needs is computed inside that check. The
members that time their work (both `ExecuteAsync` overloads, `CreateDatabaseAsync`,
`OpenDatabaseAsync`, `DropDatabaseAsync`) return their core directly while the source is disabled.
While it is enabled at `Error` or a more verbose level they call the core the same way and enter an
`async` wrapper only for a core that has not completed successfully, so a core that throws
synchronously throws from the call whether or not anyone listens, and an already faulted or
pending core's task carries the same exception (`event-source.md`, rule 12). The open is
asynchronous untraced too, so its traced form is one wrapper. A failure is captured by an exception
filter that catches nothing and written from the `finally` that follows, after the core's own
`finally` blocks released what they held: a filter runs before them, so writing from it would run
every listener and forwarded logger under the leaf's registry lock or the transaction's lock and end
gate. Timestamps are taken only inside an enabled check. A traced open first reads the leaf's
`TryGetDatabaseCore` for the instance it holds; a lookup that throws reads as none, and the open's
core then decides. The instances whose open was reported sit in a weak table the first traced open
creates, so concurrent opens that share an instance write it once. The allocation checks in
`tests/DatabaseEventSourceTests.cs` measure the statement path: with no listener, the public member
allocates exactly what its core does (0 bytes for a synchronous core); under a `Warning` listener
(an application that forwards at `Information`), it allocates nothing for a synchronous core in an
optimized or an unoptimized build.

**Arguments.** `SlowStatementThresholdMs` sets how long a statement runs before event 27 reports it,
in milliseconds; the default is 1000 (#1343 Q2). Each enabling session sets
it, to its argument or, when it passes none or one that is not a finite non-negative number, to the
default, so the last session to enable the source wins. A session that disables the source
restores the default, so a brief tool session's threshold never outlives it; another session that
set its own loses it then too. The in-process forwarder passes no arguments and gets the default:
`dotnet-trace collect --providers "Assimalign.Cohesion.Database:0x4:4:SlowStatementThresholdMs=250"`.

**Counters.** `current-sessions` ("Current Sessions", a gauge): sessions constructed and not yet
closed, process-wide. The `DatabaseSession` constructor counts a session in and its one close
transition counts it out, whether or not anyone listens, so a tool that attaches late reads the exact
value. Counters are created on the first enable command. No per-statement counter is kept (#1343 D6,
a process-global `Interlocked` on every statement is a contention point); throughput is the kernel's
`transactions-per-second`, since every autocommit statement is one kernel transaction.

`total-failed-statements` counts every failed statement that completes while the source
is enabled at Error or a more verbose level, even if event 28 is suppressed. While the source
is disabled, it neither observes nor counts statement failures. The failed-statement total
costs one interlocked increment on failure and nothing on success.
`total-failed-commits` counts every failed explicit commit with or without a listener,
including failures whose event 33 was suppressed. Cancellations increment neither total.

A worker's counts are on the worker (`FailureCount`, `ConsecutiveFailures`), and the hosting health
aggregate reports them. The health output names a failing worker and the type of its failure only,
because the health endpoint is unauthenticated and an exception's message can carry file paths; the
event carries the message. An engine that gives up on a database (owner decision 25) writes event 3
once, from the root engine base, on the thread-pool thread that took the database offline: the
worker's failures lasted the engine's window across its minimum of passes, or the checkpointer found
the journal past the cap on a second failed checkpoint in a row. A give-up the leaf fails is written
as event 1 of the worker that asked and as event 17, with the database's name. A database a device
failure took offline is not a root event: the engines report it through
`DatabaseEngine.OfflineDatabases` and health, every refusal carries the failure that took it offline
(`DatabaseOfflineException`'s inner `StorageOfflineException`, its `Cause` and its I/O error), and
the storage that went offline reports it in its own source: Storage's `StorageOffline` (event 10,
Error, with the cause and the device failure's type and message;
[Storage `DESIGN.md`](../../Assimalign.Cohesion.Database.Storage/docs/DESIGN.md#diagnostics)) is the
record of every device-failure offline transition, and the Transactions source's
`LockWaitsAbandoned` follows it from the same hook. The root cannot write that transition without breaking the
event-source convention: an engine model sees it in its storage's `OnOffline` hook, outside the
root, and the root may expose no public entry point into this internal source
(`.claude/rules/event-source.md`, rule 2). The hosting module's source reports the application's
reopen of such a database (`Assimalign.Cohesion.Database.Hosting`, owner decision 22).

The SQL model reports [script completion](../../Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#diagnostics).
Physical rewrites publish model-neutral provisioning progress.

## AOT posture

Contracts, enums, value objects, and canonical-document hashing only. The root does not inspect
model schemas or discover types dynamically. The event source writes only strings, integers,
doubles, booleans and GUIDs, which bind to the trim-safe `WriteEvent` overloads
(`EventSourcePrimitive`); a request kind or server type is a type's `Name`, read only while the
source is enabled; a NativeAOT application receives its events
only with `<EventSourceSupport>true</EventSourceSupport>`, and nothing depends on delivery. SQL declaration compilation and source-generated
JSON serialization live in `Database.Sql.Schema`.

## Non-goals

- No connection/network concepts (that is the per-model server machinery in
  the model packages — `SqlDatabaseServer` in `Database.Sql` — and
  `Database.Client`).
- No DI, configuration, or `Assimalign.Cohesion.Hosting*` reference. Background-work
  registration and hosting implementation remain in `Database.Hosting` (O34).
- No model-specific request or result types — models subclass the
  `Database.Execution` family in their own packages.

## Diagnostic ordering (#1103 review)

The exception carrier snapshots diagnostics and sorts first by whether Start is absent,
then by Start. Located diagnostics precede unlocated ones even at int.MaxValue; ordering
within each equal-start group and among unlocated entries is stable.

## Absence diagnostics (#1158)

DatabaseNotFoundException preserves structured diagnostics from an inner DatabaseException.
An incomplete file set can therefore keep precise absence semantics for provisioning while
its allocated model diagnostic remains available through Diagnostics.

## Model architecture test support

The root test project owns the stateless ModelArchitecture helper, linked into the five implemented model test assemblies by the Database-scoped ModelArchitecture.targets. Cache has no component source and no architecture test until implementation. Each model build exports actual compiler inputs, including generated sources, references and conditional symbols; the test reconstructs a complete Roslyn compilation and rejects Storage-to-Catalog/engine and Catalog-to-engine symbol references by source folder. Manifest copying asks the referenced model project for its evaluated IntermediateOutputPath. The query removes the test executable's RuntimeIdentifier, matching SDK library references, while preserving the model's own RID and custom intermediate paths (#1809).

The guard checks owner.ContainingAssembly against per-layer external allowlists seeded with git show from the retired satellite csprojs at a64426436. Storage permits Database.Storage, Transactions and Indexing; Catalog also permits the Database root and Types. The BCL allowance is the exact assembly-name set in the compiler's Microsoft.NETCore.App reference-pack inputs, never a System.* wildcard. Graph Storage additionally permits Types for index-key encoding, already in its old Indexing reference closure. Protocol assemblies remain disallowed in both constrained layers; the current Protocol imports in Documents Catalog resolve no used types. Current model symbol checks validate these limits; engine code is unrestricted. The seed Storage projects referenced shared Storage (all five), Transactions (Blob/Documents/Graph) and Indexing (Graph); Catalog referenced the root and model/shared Storage, plus Transactions (Blob/Documents/Graph), Types (Sql/KeyValuePair/Documents/Graph) and Indexing (Sql/KeyValuePair/Documents). The layer-wide sets preserve this kernel vocabulary without admitting the root's other transitive dependencies.

The guard checks the shared modules of Indexing, Transactions and Storage's `JournalFormat` as
Storage, including their own dependencies. A negative probe for each verifies that a call from
the module into the engine layer fails the check.

Engine-owned strategies and catalog-aware persistence composition live under Internal/Engine/Storage. Every TransactionRecordSpace implementation and physical location-packing helper belongs to Storage, including nested adapters; the test enforces adapter and strategy placement. Resource accessors and assembly metadata are common infrastructure. Negative probes cover aliases, generic arguments, inheritance, member calls, a disallowed external assembly with a System namespace in both constrained layers, unrestricted engine usage, and misplaced adapters/strategies. This is test-only support and adds no model dependency to the shipped root assembly.

## Structured failure-event codes (#1350)

Thrown failures use the existing non-null `DatabaseException.Diagnostics` carrier. Statement
failure event 28 applies the same selection as an Error result: the first Error diagnostic,
otherwise the first diagnostic, otherwise an empty code. It writes the exception type and
never reads Message to discover a code. Graph parse event 12 and KeyValuePair parse event 10
use the same rule; cancellation remains outside these failure events. No payload field, event
identifier or counter changes. PostgreSQL likewise keeps the code independently of detail
text (`src/backend/utils/error/elog.c:875-884`, local reference clone); no code is copied.

Offline refusals and both unconfirmed-commit factories populate the existing carrier with
an Error diagnostic. Their Message is unprefixed detail from root resx resources, and their
original inner exception survives. Callers read the model code from `Diagnostics[0].Code`.
Servers send structured diagnostics and plain error messages. The model codes remain
CS04004, CV06102, CD06102, CG06012 and CB06002. SQL division by zero remains
CS02001 / SQLSTATE 22012; Graph syntax remains CG00008. Error locations come from the
existing carriers and are not synthesized by tracing.

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

Reference consulted: RavenDB test/StressTests/Voron/InvalidReleasesOfScratchPages.cs:39–68 and :71–103 use LongRunning stress drivers. No code was copied.

## Cross-model index-purge conformance (#1195)

The root integration suite proves SQL, KeyValuePair, Documents and Graph compose the shared
coordinator's bounded index-prune callback against real storage. SQL's probe attaches to a
published SQL index's physical pages, preserving coverage when its internal logical directory
composes separately owned trees (#1777). Documents and Graph tests
reattach their index managers before the pass, covering replacement after DDL rollback.
The coordinator owns the horizon/apply gate; models supply their current manager without new
interfaces, model-specific vacuum loops or root access to index-page internals. Blob has no
B-tree manager. Indexing DESIGN owns the physical rollback decision #1393 and pruning details.

## Explicit server listeners

Server creation snapshots the options, validates the timer and session limits, and refuses a
missing listener with `CK08001`. Call `server.Listen(endpoint)` for plain TCP or
`server.Listen(endpoint, tlsOptions)` for TLS. For another transport, supply a compatible
listener. The server binds, drains and disposes the listener. Multiple servers need distinct bind
addresses. A duplicate bind reports `AddressAlreadyInUse`, and host startup rolls back the bind
that succeeded.

All five servers call `DatabaseServerOptions.ValidateCommon` at creation, immediately
before binding and immediately after binding. The options snapshot retains the listener,
whose address can change before bind. An inherited socket reveals its address only when
the listener adopts it. The TLS layer forwards that address.

An unset authenticator selects `DatabaseAuthenticator.AllowAll` on IP loopback
(`IPAddress.IsLoopback`) and on listeners without a network address (in-memory, named
pipe, Unix domain socket), unless the server accepts passwords. A non-loopback `IPEndPoint`
or any `DnsEndPoint` requires an explicit authenticator or `AcceptPasswords`. Otherwise the
server refuses it with [CK07103](ERROR-CODES.md#kernel). A DNS name alone cannot establish
loopback.

`AcceptPasswords` brings two checks of its own. On such an address the listener has to report
TLS in its capabilities, or the server refuses it with `CK07109`
([why](#passwords-of-principals)). `AllowAll` cannot stand beside passwords (`CK07108`),
because it would make every caller an owner without one.

After binding, `DatabaseServer.SetEndPoint` refuses a remaining `FileHandleEndPoint`
with [CK07105](ERROR-CODES.md#kernel), even with an authenticator. Hand over a listening
TCP or Unix domain socket. If an address check fails during startup, the server disposes
the listener and stays stopped with a null `EndPoint`.

The server records the bound address once, before accepting connections. Hosting can
read `DatabaseServer.EndPoint` to find the port assigned to a TCP listener configured
with port zero. The setter rejects null and a second assignment. The address remains
available after the server stops.

## A listener that fails under a running server (#2316)

A listener recovers by itself from what passes: a client that reset its queued connection, or a
process without a free file descriptor. An exception that escapes `AcceptAsync` therefore means
that the listener accepts nothing more. So does an accept that ends with a cancellation or an
aborted connection while nobody stopped the server: someone released the listener under it.

- **The server keeps the failure.** `DatabaseServer.Fault` is null until then and never changes
  back. Hosting reads it for `database.accepting`, so a server that accepts nothing is not ready.
- **Event 38 (`ServerListenerFailed`)** gives the reason when it happens, not at the stop.
- **The accepted sessions keep running.** Their connections do not need the listener.
- **Nothing restarts the listener.** A server owns one listener that the application created, and
  cannot create another. A restart of the application binds again.
- **The stop is complete.** `StopAsync` ends the sessions within the drain time, releases the
  listener and writes event 20. Then it throws `Fault`, once. A later stop returns.

`shared/Engine/DatabaseServerAcceptLoop.cs` holds the accept loop and the two-phase drain, which
every model needs in the same form. The model's server supplies what differs: how it takes over a
connection, which work is open, and how it aborts its sessions. The leaf reports a failure
through the protected `ReportListenerFailure`. A cancellation becomes a
`ConnectionAbortedException` there, so the stop that throws it does not look canceled.

## The login of a server session

`shared/Engine/DatabaseModelServerSession.cs` holds the handshake of all five servers. Each model
compiles the same file and derives its server session from the class in it.

- **The login is a chain of steps:** the startup frame, the open of the database, the
  authentication, the admission. A step that ends the login has told the peer and the log why, and
  the later ones do not run.
- **Only the admission decides about an authenticated caller:** whether its database can be used,
  which role it has there, and with which engine session it goes on. From the earlier steps a peer
  learns only whether a database exists and, on a server with passwords, whether it is open.
- **A server that accepts passwords names its login methods** in the first challenge, and the client
  answers with one of them. The challenge of any other server is empty. Its authenticator gets the
  whole answer, because it alone knows what the bytes mean.
- **A database that closes during its login** is refused by the admission with `Unavailable` and
  `CK07006`, the answer of a session that lives when its database closes. The engine no longer
  has the instance that the login found. That tells this case apart from a fault of the server.
- **One deadline covers the steps.** It is `AuthenticationTimeout`, and a slow open gives it once
  more ([below](#the-open-of-a-database-at-login)). A peer that is late is dropped without an error
  frame.
- **The model supplies what differs:** how it reads and writes a frame, its events, the texts of its
  refusals, its principals and its engine session. Blob also refuses a database that one of its
  workers fails on, after the role is known.
- **Why once.** The order of these steps decides what a stranger can learn. With five copies, a
  change to the order had to be right five times. The request loops of the models differ and stay
  in the models.

The contract test `DatabaseContractTests.HandshakeRecord.cs` holds every byte and every event of
twenty-five logins and compares the five servers with it. A login with a password has random bytes,
so `DatabaseContractTests.Passwords.cs` checks those with a calculation of its own.

## The open of a database at login

A login names a database, and the server opens it when the engine does not have it open. That open
belongs to the server, not to the login (`shared/Engine/DatabaseServerOpens.cs`).

- **One open for every login that waits.** The engine opens the files on a thread of their own
  ([One operation per database name](#one-operation-per-database-name)). A login for the same
  name, in any case, waits for the task that already runs. A login that leaves or reaches its
  deadline ends its own wait and nothing else. Only the end of the server cancels an open.
- **Why.** Recovery after a crash can take longer than `AuthenticationTimeout`. If a login's
  deadline ended the open, the next login would start recovery from the beginning, and such a
  database would never open over the network.
- **The answer at the deadline.** The login gets `Unavailable` with
  [CK06009](ERROR-CODES.md#kernel), which says that the database is still being opened. Only an
  authenticated caller may learn that. The login therefore gets `AuthenticationTimeout` once more,
  to authenticate, and can hold its session for twice that time. A caller who is not authenticated
  hears the same as for an open database.
- **The role comes after the open.** The principals are in the database, so the server cannot look
  up the caller before that. A caller that no principal stands for hears `CK06009` as well, and
  `CK07107` at the next login.
- **A password needs the open database**, because it is stored there. When the open has failed or
  still runs at the deadline, a client with a password gets `Unavailable` without a reason. It has
  proven nothing, so only the server's log says why the database is not open.
- **A failed open is not kept.** Every login that waits hears the same failure. The next login
  starts a new open.
- **The end of the server.** The stop cancels the running opens and waits for their tasks after the
  last session has ended. An open ends early only where the model looks at the token, so a stop can
  take as long as the rest of an open. Afterwards nothing of the server runs in the engine.
- **Other databases do not wait.** A login for a database that is open gets in while another one
  still opens. Opens of several databases run side by side, up to the engine's limit.

## Shared server options and TCP composition (#1391, D7 B)

The five sealed model server-options types derive from root DatabaseServerOptions. The base owns
Listener, Authenticator, AcceptPasswords (off by default), MaxSessions, AuthenticationTimeout,
IdleTimeout and ShutdownDrainTimeout.
Defaults stay 100 sessions, ten seconds for authentication, thirty minutes idle and thirty seconds
for shutdown. TerminalDrainLinger remains on the model leaves, default two seconds. Each model
still snapshots every value before validation and owns the transferred listener through stop.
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

## Memory of request values

A frame holds at most 16 MiB, but the values in it can need far more once they are decoded: an
array of NULL cells takes one bit for a cell on the wire and up to 24 bytes in memory. A server
therefore estimates the decoded size from the lengths, counts and tokens of a request, and
refuses the request over its limit before it decodes a value.

| Model | What is measured | Limit | Code |
| --- | --- | --- | --- |
| SQL | parameters of Execute | `StatementMemoryBudget` | `CS05067` |
| Graph | parameters of Execute and QueryPaths | `QueryMemoryBudget` | `CG05020` |
| Documents | parameters of Execute, content of Put | `StatementMemoryBudget` | `CD05018` |
| Key-Value | parameters of Execute | 64 MiB, as for its text | `CV05005` |

- The limit is never below 1 MiB, so that a small budget still lets a statement start.
- The connection stays usable. An explicit transaction is treated like after any other statement
  that fails on memory: it stays active in SQL and is aborted in the other models that have one.
- The allowance is separate from those for parsing and for execution.
- The estimate counts the names, the decoded values and their containers. It leaves out the encoded
  bytes, which the frame bounds, and short-lived copies of the JSON parser. With those copies, the
  largest accepted Documents parameters take about 240 MiB for a moment under the default limit of
  64 MiB.
- A request smaller than 1/256 of the limit cannot exceed it and is not measured.
- `shared/Engine/DatabaseRequestMemory` measures the framing and the scalar encoding that SQL, Graph
  and Key-Value have in common. SQL adds the objects in which a statement holds the cells of an
  array. Graph adds its lists, maps and points. Documents counts JSON tokens and, for a stored
  document, the names that the check for repeated names holds at once. Blob requests carry no
  values.

## Principals and roles

The handshake sets the authenticated caller (`ClaimsPrincipal`) and its `DatabaseRole` together.
Until login the role is `None`. A role claim says what the issuer thinks about the caller, so
nothing here asks `ClaimsPrincipal.IsInRole`. The database assigns the role from its own
principals. The session keeps that role for its lifetime.

- **Each request needs a minimum role.** SQL checks the parsed statement and protects sequence
  writes and reads of user metadata at execution. The other models require `Owner` for every
  request. An unclassified statement requires `Owner` so a missing rule can refuse too much,
  never too little. Pings and termination need no role. The server's `ThrowIfNotPermitted` reports
  `CK07106` with the principal and both roles. This is an ordinary `ExecutionFailure`. A SQL
  session and its open transaction can continue. Blob ends its session after any failed request.
- **A change can end a SQL login.** Before Execute or CopyTo the server compares the principal
  image with the one it checked. If the reference differs, it finds the highest external role
  again. For a password login it checks the stored name, role and verifier identity against the
  principal that supplied the challenge. Recreating a name makes a fresh verifier. A missing or
  changed grant ends the session with `NotAuthorized` and `CK07110`. The session rolls back
  any open transaction. The client must connect again.
- **`DatabaseAuthenticator.AllowAll` grants ownership.** An application using it trusts everyone
  who can connect. The server recognizes the authenticator instance itself. A wrapper returning
  the very same caller still needs a matching principal.
- **A session the program creates directly has full rights.** Code in the engine's own process
  can already reach its memory and files.

### Principals stored in a database

Each database stores its own principals. A principal has a name, one role, and either an origin or a
[password](#passwords-of-principals). An origin is a subject or a group of an outside issuer, and an
authenticator proves that a caller has it. The principals say what a caller may do in this database,
and they do not hold for any other. The five engines compile the same source for it
(`shared/Engine/DatabasePrincipal*.cs`).

- **Three facts about an outside caller count:** its subject, its groups and the issuer of each. The
  subject is the claim `sub`, or `ClaimTypes.NameIdentifier` without one. A group is a claim
  `groups` or `ClaimTypes.GroupSid`, one claim for each group. The issuer is the one that the claim
  names (`Claim.Issuer`). A claim that was made without an issuer has the runtime's
  `LOCAL AUTHORITY`. Only the claims of the caller's primary identity are read, because that is the
  one that an authenticator has to authenticate. The name of the caller gives no role, because the
  client chooses it.
- **The highest role wins.** A caller has the highest role of the principals that stand for its
  subject or for one of its groups. Issuer, subject and group must be equal in every character.
- **A caller that no principal stands for is refused at the login**, with `CK07107` and the wire
  code `NotAuthorized`. The message names the caller and the database. The issuer, the subject and
  the number of groups are only in the server's `HandshakeRefused` event.
- **A program declares its principals in code**, with `AddPrincipal` on the builder of a database. A
  build stores them before a server starts, so the code decides about each principal that it names.
  A second declaration with the same name or the same origin is refused. A declared principal also
  takes the place of a stored one that has another name and the same origin. Otherwise a principal
  that got a new name and a lower role would keep the higher role through its old name.
- **A declaration protects a name.** SQL owners can create, alter and drop users. Both Apply and
  Verify protect the program's declarations from ALTER and DROP. Removing a declaration leaves
  the stored principal and its role in place. Event 37 identifies these entries on each build of
  the declared database. `DROP USER` removes one and `ALTER USER` marks it as managed at runtime.
  A database created at runtime starts empty. The program or an `AllowAll` connection can create
  its first SQL user.
- **One record holds each principal.** The owner is `ulong.MaxValue - 255` in every model. A zero
  version stamp occupies the first 16 bytes. The name, role and origin kind follow in index key
  encoding, then either issuer and subject or group, or salt, rounds and two keys. Only a record
  managed at runtime ends with an extra Int8 of 1. The mark participates in equality. An identical
  declaration in Apply therefore replaces the record and clears the mark. Event 37 skips marked
  users. The journal and backups cover these records.
- **Publication is atomic.** One physical transaction writes a build's changes or a single SQL
  change. A writer constructs a frozen image of the records, origin roles and declared names
  before commit and publishes it with one volatile assignment after confirmation. A login reads
  one image. A build that changes nothing writes nothing.
- **An open reads all principals, and a login reads memory only.** A record that cannot be decoded
  fails the open with `CK06003`, as a damaged catalog does. So do two records with one name or one
  origin. A database never opens with a part of its principals.

The names and the split between database and login follow Azure SQL, where
`CREATE USER ... FROM EXTERNAL PROVIDER` maps an outside identity or group to a principal of one
database, and `CREATE USER ... WITH PASSWORD` makes one that exists in this database only. Two
things differ. The issuer is part of the origin here, because a server can accept callers of several
issuers. And a principal has exactly one role.

### Passwords of principals

A server with `AcceptPasswords` lets a client log in with the name and the password of a principal.
The two sides run SCRAM-SHA-256 (RFC 5802 and RFC 7677), as PostgreSQL does. The
[Protocol design](../../Assimalign.Cohesion.Database.Protocol/docs/DESIGN.md#login-methods) has the
messages.

- **During login the password never leaves the client, and no database stores it.** Setting a
  password with `CREATE USER` or `ALTER USER` sends its text to the server. The principal's record
  holds a verifier with a random salt, the number of rounds and two derived keys. The keys can
  check a login. They cannot log in. Somebody who has the files can try passwords against the keys,
  and each try costs 600,000 rounds of PBKDF2 with HMAC-SHA-256, the number that OWASP recommends.
- **The client does the slow calculation.** The server needs a few hashes for a login, so nobody can
  keep it busy with false passwords.
- **Outside loopback a server with passwords needs TLS.** Somebody who reads a login can try
  passwords against it in the same way, without asking the server.
- **An unknown name gets the same answers as a known one.** The server makes up a salt from the name
  and the random identity of the storage, so the salt is the same at every try. It makes up keys
  that no password has. It does both for every name, because the time would tell too. The client
  only hears that the authentication failed. The server's log says whether the name is unknown, has
  no password or was not proven.
- **The role is that of the principal whose password was proven.** Claims take no part in it. The
  caller of the session is a `ClaimsPrincipal` with one claim `sub`. Its value is the stored
  spelling of the name, and its issuer is the name of the database.
- **A password has 15 to 1,024 Unicode characters, and there is no other rule.** NIST SP 800-63B-4
  asks for 15 where a password is the only proof. Its UTF-8 bytes count as they are typed. RFC 5802
  normalizes the text first. The runtime does not normalize in invariant globalization mode, so a
  client and a server could disagree about one password.
- **A build compares each declared password with the stored one.** It writes nothing for the same
  password and replaces another one. In Verify mode SQL and Graph refuse a password that is not the
  stored one. The comparison is the slow calculation, so it costs some hundred milliseconds for each
  password at every start.
- **A password is a `string` in the API and no value object.** A generated value object prints its
  text in messages, logs and the debugger. No exception, event or debugger view of the database
  shows a password, a salt or a key.

The SQL engine uses the same builder validation as a declaration and derives the verifier before
acquiring DDL or storage locks. Login throttling and SCRAM-SHA-256-PLUS are outside this contract.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.
The [error-code registry](ERROR-CODES.md) assigns two-character model prefixes and five decimal digits. Existing SQLSTATE classifications are preserved. PostgreSQL `src/backend/utils/errcodes.txt:52-62` informs the separation of stable classes from detailed conditions; no code is copied.

The convention review also inspected Neo4j `community/common/src/main/java/org/neo4j/kernel/api/exceptions/Status.java:877-886` (portable classification/category/title identities) and RavenDB `src/Raven.Client/Exceptions/RavenException.cs:26-29` (exception-owned construction). Cohesion keeps the approved short numeric identities and generated resources; neither engine's code or naming scheme is copied.

## Shared validation message completion (#1470)

Engine option requirements and portable database-name refusal reasons, including their rule
text, resolve through each consuming model's generated internal resources. Valid name checks
still avoid resource lookup; the engine-description template is cached for construction.
Existing message text, parameter names, refused values and pre-I/O validation order remain
unchanged. No public API, error identity, SQLSTATE, storage or wire format, event or counter changes.
Local predicate guards remain with the policies they validate; reusable unconditional catalog
throws use exception-type extension members. Private cold comparison and location-attachment
paths retain their allocation and exception-identity behavior.

The existing portable-name policy was rechecked against RavenDB src/Raven.Client/Util/ResourceNameValidator.cs:55-71 (length and reserved-name refusals) and Neo4j community/common/src/main/java/org/neo4j/kernel/database/NormalizedDatabaseName.java:27-30 (root-locale normalization). This change preserves Cohesion's existing ASCII policy and only moves its messages; no reference code is copied.

The [convention audit](CONVENTIONS.md) records the reusable-throw migration, retained local
guards and shared-source resource ownership.

## Structured lifecycle refusals (rules audit)

Root-owned session and transaction refusals carry unlocated Error diagnostics while retaining
exact exception kinds, explanatory messages and state transitions. CK04004 identifies an already
active transaction; CK04005 an ended transaction; CK04006 an end in progress; CK04007 an operation
that prevents commit; CK07003 overlapping session operations; and CK07004 a closed session.
A model's coded abort, original cause and disposal abort-reason instance remain unchanged. The
normal session-teardown reason reuses a cached resource string. Successful operations gain no
allocation, counter or process-wide atomic.

`DatabaseNotFoundException` takes a message, the absence diagnostics and an explicit cause
that may be null. When an incomplete file set signals absence, the engine passes the original
failure's diagnostics and retains the failure as the cause. Shared Engine extensions are
internal to each model assembly.

All models attach CK03001 to duplicate logical database/storage creation and CK03002 to ordinary
logical absence. With no data file, sidecar bytes or foreign entries give CK06004 in every
model. An empty directory or only empty sidecars signal unfinished creation (CS03401 in SQL,
CV06106 in KeyValuePair, CB06004 in Blob, CD06103 in Documents and CG06018 in Graph).
A direct open of absent physical storage in SQL or KeyValuePair gives CK06005.
See [file ownership](#file-ownership)
for CK06008 and the cleanup uses of CK06004. Code identities belong to the carrier, never a second message prefix. Protocol
message kinds and layouts, SQLSTATEs, public interface count and on-disk formats do not change.
Existing statement writers may now deliver these previously missing codes through their existing
structured diagnostic and single-prefix paths; absence handshakes retain their existing mapping.

Lower child roots retain their typed exception contracts: ProtocolException maps to the existing
ProtocolViolation category at the model/client boundary; storage and transaction types map to
existing coded model failures. Public arbitrary-message constructors and BCL invariant guards
remain unchanged. Execution's parameterless InvalidOperationException/Convert row failures retain
their BCL kinds; adding a root carrier there would create a dependency cycle and expand the
deferred #1264 P8 result contract. This audit introduces no such result API change.

## Debugger inspection (#1470)

Eligible concrete source types use private nested debugger views of reviewed public/protected
state; existing inherited display/proxy pairs are reused. See the shared
[debugger convention](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md#debugger-inspection).
Only stored fields and reviewed pure getters are projected; inspection does not execute queries, enumerate results, invoke clocks or mutate lifecycle state.
Runtime APIs, methods, allocation budgets, persistent formats and wire behavior are unchanged.

## TCP delivery completion (#1391)

The shared abstract DatabaseServerOptions carries the concrete-first deviation marker because it
represents the five sealed model options. The release inventory, Database CI project matrix and
solution entries name Database.Tcp. SDK smoke watches its source, and the Linux NativeAOT job
publishes and runs its five-model handshake/Ping guard with compiler and trimming warnings refused.
The SDK fixture uses only framework references. It serves KeyValuePair, Graph and Blob
over plain TCP and Documents over TLS.

## Savepoint conformance assertions (#1726)

The shared test support requires an explicit expected Ready status per wire exchange and adds
late adapter fault stages reached after real undo brackets commit. The Transactions design lists
covered cells and justified transport exclusions. Test-only accessors keep shipped boundaries intact.
