# Cohesion Database Studio (throw-away)

A MAUI desktop editor for exercising the Cohesion Database engines **as a consumer** while the query
languages grow: type SQL / OQL / GQL, browse catalogs, and work the key-value and blob stores. It is
not a product: no docs, no tests, not in any solution, CI workflow, or release inventory, and
`IsPackable=false`. Windows only (`net11.0-windows10.0.19041.0`, unpackaged).

Studio keeps each model session typed: SQL, Documents and Graph execute through their language
capabilities; KeyValuePair sends typed requests; Blob uses its container API. Result display
uses `DatabaseResultReader` over the model-neutral `DatabaseResult` family.

Embedded and remote workspaces share the DTOs owned by Graph.Protocol, Documents.Protocol and
Blob.Protocol. Studio references those assemblies directly alongside its engines and clients.
Remote client exceptions derive from `System.Exception` and retain their own diagnostics.

## Run

```powershell
# once per fresh worktree: the repo build tasks
dotnet build build/Tasks/Assimalign.Cohesion.Build.Tasks.csproj
dotnet build tooling/Studio/Assimalign.Cohesion.Database.Studio/Assimalign.Cohesion.Database.Studio.csproj
dotnet run --project tooling/Studio/Assimalign.Cohesion.Database.Studio   # or double-click the exe under bin/Debug/.../win-<arch>/
```

Headless smoke run (engines in a temp folder unless you pass one; a `smoke` database is dropped and
recreated in each model):

```powershell
& .\Assimalign.Cohesion.Database.Studio.exe --smoke [dataRoot] | Out-Host   # piping makes PowerShell wait for the WinExe
```

It prints one `PASS`/`FAIL`/`SKIP` line per step, mirrors them to `studio-smoke.log` next to the
exe, and exits non-zero when a step fails. It covers, per model, the declared `studio` database
(listed after the engine's build, its drop refused, opened), create/insert/query embedded and
over loopback TCP, transactions, the catalog, and every Samples script; for SQL also the declared
database's provisioned schema and its CHECK, and the registered functions embedded and over the
wire; and, on a scratch root of its own, that a declaration failing its build stops only its own
model. A run over a fresh temporary root gives 104 passed, 0 failed, 0 skipped, including Documents TCP OQL, whole documents, versioned CRUD, collection/catalog reads and reusable coded failures.
The splitter smoke cases pin SQL/OQL comment boundaries and GQL left-arrow boundaries, statement
text and editor offsets. A refused `MATCH (a)<-->(b) RETURN a;` followed by `RETURN 1;` must still
execute the independent second statement with `StopOnError=false` (#1647).
Unhandled MAUI crashes are logged to `studio-crash.log` next to the exe; the UI marks them handled and keeps
running.

## Engines

`StudioEngines` composes one engine per model through its model's builder, as a `Program.cs`
does: `XDatabaseEngine.CreateBuilder("studio-<model>")`, `Options.RootPath` set to
`<data root>\<model>`, and `AddDatabase("studio")`, so every engine opens or creates a `studio`
database while it is built and refuses to drop it. It holds each engine typed
(`SqlDatabaseEngine`, `DocumentDatabaseEngine`, `GraphDatabaseEngine`, `KeyValueDatabaseEngine`,
`BlobDatabaseEngine`), and each model's workspace overrides `Engine` and `Session` with its typed
engine and session, so nothing in the Studio casts from the root `DatabaseEngine` or
`DatabaseSession`.

The declared database is opened or provisioned inside the build, so stored files can fail it. A
model whose declaration fails its build is built again without the declaration: the log and the
model's status on the Workspace page say so, and the other four models start as usual.

The SQL engine also gets the Studio's own extension (`StudioSqlExtensions`), written the way an
application packages one, as extension members on `SqlDatabaseEngineBuilder`:

- `AddStudioFunctions()` registers `studio_initials(TEXT) -> TEXT` (immutable: the upper-case first
  letter of each word) and the aggregate `studio_product(BIGINT) -> BIGINT` through
  `sql.Functions`, the collection the built-ins are registered in.
- `AddStudioDatabase("studio")` uses `Database.Sql.Schema.Migrations` to declare the
  `notes` table (`Id`, `Title`). The engine executes the generated script during Build.
  Its CHECK `ck_notes_initials` calls the registered `studio_initials` function.
  The add-on stores each applied revision in the visible table `dbo.__cohesion_schema`.

## Modes (Workspace page)

One engine per model runs in-process under `<data root>\<model>` (default
`%LOCALAPPDATA%\CohesionStudio\data`). **Apply** disposes everything and rebuilds.

| Mode | What the page talks to |
| --- | --- |
| Embedded | The engine through its concrete model session for execution; `DatabaseSession` supplies explicit Begin/Commit/Rollback with an isolation level. |
| Wire (loopback) | The Studio starts that model's server on `127.0.0.1:<port>` (0 = OS-assigned) over the same engine and uses the real client (`Sql/Graph/KeyValuePair/Blob.Client`). Database list/create/drop, KEYSPACES and blob containers still go through the engine: the wire has no management verbs. |
| Wire (external) | The real client against an already-running server (for example the SampleHost fixture). Type the database name; nothing can be listed or created. |

The Documents diagnostics sample uses USE KEYS, which remains unsupported through T1 and yields CK00001.

The Documents editor remains **embedded only**. Its smoke run separately exercises the shipped Documents server/client over TCP; editor connection-mode integration is a later UI task.

## Pages

- **SQL / Documents (OQL) / Graph (GQL)**: editor (F5 or Ctrl+Enter runs the selection, or
  everything), statement-by-statement execution (the script is cut at each `;` the engines' shared
  `TokenLexer` reads, so comments and quotes end where the engines end them, and the text is sent as
  typed, CR line breaks included; GQL enables left-arrow recognition while SQL/OQL retain the
  default comment boundaries), result grid (tap a row for full values, Copy TSV),
  Messages with status, affected count, elapsed ms and every diagnostic (click one to select it in the
  editor), catalog explorer (click a highlighted entry to insert a query; SQL also lists the
  registered functions from `COHESION_SCHEMA.FUNCTIONS`), session history, Samples (SQL's
  "Registered functions" calls them over the sample tables).
  Diagnostics come from the engine and from a local parse with the language package, because
  `ExecuteAsync(string)` throws on the first parse error. SQL over the wire sends BEGIN/COMMIT/ROLLBACK
  for the transaction buttons. Graph **Auto** mode sends `MATCH ... RETURN <one variable>` through
  `ExecutePaths` and renders `(a:Label {..})-[:TYPE]->(b ...)`.
- **Documents** also has collection tools (create/drop collection, put/get/delete a document, seed
  sample data), because OQL has no data-mutation syntax.
- **Key-Value**: get / put (unconditional, if absent, if ETag matches) / delete / exists, prefix or
  range scans with a limit, KEYSPACES. Keys and values as UTF-8 text or hex.
- **Blob**: containers, blob listing with a prefix, upload (file picker), download to a folder,
  delete, properties, container ownership.

## Known gaps (Studio)

- Wire (external) cannot list/create/drop databases, run KEYSPACES, or manage blob containers.
- The declared `studio` database cannot be dropped: its engine's builder declares it. Remove the
  declaration in `StudioEngines.Create` first.
- A declared `studio` database that cannot be opened or provisioned (an older catalog format after
  a format bump, or a `studio` SQL database written before P7 whose `notes` table the declaration
  did not create, or a SQL or Key-Value `studio` directory written before #1392, which holds
  `studio.dat` instead of `sql.dat`/`keyvalue.dat` and is refused as a leftover) leaves its model
  running without it. Delete `<data root>\<model>\studio`, which holds the database's catalog set
  (`catalog.dat`/`.log`/`.bak`) too, and any `studio.catalog` directory an older run left beside
  it, or pick another data root on the Workspace page and Apply, to get the declared database back.
- No statement parameters; no cancellation of a statement the engine does not observe.
- Graph index creation is only `GraphSchema.CreateIndexAsync`, not exposed here (GQL has no index DDL).
- Settings are not persisted between runs.

## Engine/client gaps found while building it

- `session.ExecuteAsync(string)` throws `DatabaseParseException` carrying only the first error for SQL,
  OQL and GQL (`FromSql`/`FromOql`/`FromGql` throw); a `SqlQueryRequest` built from the parser's
  statement instead returns every diagnostic in `DatabaseResult.Diagnostics`.
- `SqlConnection.QueryAsync` drops the affected count and `ExecuteAsync` drops rows, so a consumer
  has to know the statement kind in advance. The wire client reports no diagnostics, only
  `SqlClientException` kind/code/message. `GraphConnection.QueryAsync` returns both.
- A missing database over the wire is reported nondeterministically: the servers write
  `DatabaseNotFound` and then close, and the client sometimes surfaces that code and sometimes
  `Internal: The server closed the connection mid-exchange`. Seen for SQL, Graph and Key-Value
  across runs (smoke step `unknown-database (observation)` prints what each client said).
- SQL and Key-Value `GetDatabasesAsync` list only databases opened in this process; Documents, Graph
  and Blob enumerate storage. The Studio's "Discover on disk" opens each folder to compensate.
- `KeyValueScanRange` / `KeyValueScanOptions` use `ReadOnlyMemory<byte>?`: assigning a null `byte[]`
  yields an empty but *present* bound, which then trips "A prefix scan cannot combine with explicit
  start/end bounds".
- No KEYSPACES verb on `KeyValueConnection`; no container verbs on `BlobConnection`.
- OQL `COUNT(*)` is typed `Decimal`, while SQL `COUNT(*)` is `Int64`.

## Repository conventions audit

Workspace refusals and smoke assertion templates use the build-generated internal ErrorMessages
accessor from Properties/ErrorMessages.resx. Existing exception types, messages, model diagnostics
and smoke pass/fail decisions are preserved. Extension containers are partial. The documented
throw-away layout, documentation and MAUI dependency exceptions still apply; this tool is excluded
from the repository debugger-proxy rule. No runtime Database error identity is added for a Studio
assertion.

The Studio project generates that accessor before WinUI's early C# XamlPreCompile pass. WinUI
otherwise reaches that pass before ordinary resource generation, leaving the internal accessor
unavailable. The local target runs PrepareResourceNames and ResGen directly, preserving the
resource text and avoiding a cycle through PrepareResources.
