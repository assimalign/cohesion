# Assimalign.Cohesion.Database.Hosting

`DatabaseApplication.CreateBuilder(args)` composes a complete Database host through dependency-free model intent, one-shot Build, then ordinary engine access or the Hosting Run extensions. Engines are operational at Build; optional nested servers begin listening at Start.

In `Local`, a program with an IP listener appears in the IDE under **Running locally**.
Hosting writes [database.json](DESIGN.md#development-files) and `manifest.json` in a folder
under `~/.cohesion/run/` after the servers bind and removes the folder on stop. To opt out, set `Cohesion:DevelopmentFiles`
to `false` or use `COHESION_CONFIG__Cohesion__DevelopmentFiles=false` with the default sources.

```csharp
using Assimalign.Cohesion.Database;                      // GetEngine<TEngine>
using Assimalign.Cohesion.Database.Hosting;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
using Assimalign.Cohesion.Hosting;

var builder = DatabaseApplication.CreateBuilder(args);
builder.AddSqlEngine("orders-sql", sql =>                        // the engine name, written once
{
    sql.Options.RootPath = builder.Configuration["Orders:DataPath"] ?? "data";
    sql.AddDatabase("orders", database => database.Schema(schema =>
        schema.Table("orders", table =>
        {
            table.Column("Id").IntType().NotNull();
            table.Constraint("PK_orders").PrimaryKey("Id");
        }))));
    sql.AddServer(server => server.Listen(new Uri("cohesion-db://localhost:5740")));
});

await using var app = builder.Build();                     // declared scripts completed
SqlDatabaseEngine orders = app.Context.GetEngine<SqlDatabaseEngine>("orders-sql");
await app.RunAsync();                                      // services start, then servers accept
```

The example accepts any claimed principal on loopback (`localhost`, `127.0.0.0/8`
or `::1`). To listen on a different TCP address, including `0.0.0.0` or `[::]`,
set `server.Authenticator` in the `AddServer` callback, or `server.AcceptPasswords` with a TLS
listener. Otherwise `Build()` fails with `CK07103` before binding.
Set `server.Authenticator = DatabaseAuthenticator.AllowAll`
only if you intend to accept every caller without verifying their identity: each of them is an owner
of the database. With another authenticator or with passwords, declare who may use the database with
[`database.AddPrincipal(...)`](../../Assimalign.Cohesion.Database.Security/docs/OVERVIEW.md#principals-of-a-database)
in the `AddDatabase` callback. A caller without a principal is refused.

Model verbs (`AddSqlEngine`, `AddDocumentsEngine`, `AddGraphEngine`, `AddKeyValueEngine`, `AddBlobEngine`) take an engine name
and a callback over its engine builder, on the builder (`builder.AddSqlEngine(...)`) or, as component
integrations, on its services (`builder.Services.AddSqlEngine(...)`). Either registers a
`DatabaseEngineRegistration` in `Services`, the one registry the builder keeps, as Web's does. Names
are checked before factories run. Model builders
declare servers, workers and databases; Build opens or creates the databases before servers accept.
SQL executes declared scripts in Build. The `Schema` extension used above supplies one
script for a changed declaration. A failure disposes already-built owned products.
Committed statements survive. Restart with the same declaration to resume the script.
Health observes model-neutral progress including physical SQL table rewrites. Independent
storage-safety latches take the database offline.

The concrete builder's `Build(CancellationToken)` passes its caller's shutdown token into SQL
construction and recovery. The root `IDatabaseApplicationBuilder.Build()` remains parameterless
and forwards with no token, matching the cross-area composition seam.
There is no construction timeout (`StartupTimeout` bounds service start only), and the host's
runtime shutdown lifecycle begins after Build. There is no application-level AddServer, AddDatabase
or Use composition method. Direct model `Create(name, options)` remains available for standalone use.

The concrete builder exposes `Environment`, `Configuration`, `Logging` and `Services`.
`Build` closes provider registration on the configuration manager, builds the logger
factory and closes the service container before running engine factories. A factory
registered with `AddEngine(name, factory)` receives those instances through
`DatabaseApplicationBuildContext`. The built application exposes the same environment,
configuration manager, logger factory and provider under the four names above.
The root application contracts remain independent of configuration and DI.

Register lifecycle services with `builder.Services.AddSingleton<IHostService>(...)`.
A factory can call `services.GetRequiredService<DatabaseApplicationContext>()` to
access the final engine and server registries. Services start in registration order
before servers. Servers drain first at shutdown.

The application's own health contribution is unhealthy while any engine reports an offline database (`DatabaseEngine.OfflineDatabases`: a failed durable flush, #1243, drain of a journal's append buffer, #1252, or file header write, #1268, a page of a rolled-back change that could not be restored, or an engine that gave up on a database after a background worker kept failing on it, owner decision 25), naming each with its `StorageOfflineCause` and its reopen attempts, until it is open again, degraded while an engine reports a worker that keeps failing (the description names each failing worker and the type of its last failure, never its message, since the health endpoint is unauthenticated and a message can carry file paths; the data carries `engine.N.worker.M.fault`, `.consecutiveFailures` and `.failureCount`, #1268), and unhealthy for a disposed engine.

Journal admission pauses also report Degraded while the database stays online (#1283),
with journalAdmissionPauseCode=CK06006 and the paused database count and names. A checkpoint
clears the pause without a reopen. Reads retain ordinary snapshot and locking rules.

While the application runs it reopens an offline database by itself (owner decision 22): through the engine's own `OpenDatabaseAsync`, with exponential backoff and jitter from `Options.ReopenInitialDelay` (one second) up to `Options.ReopenMaximumDelay` (one minute), until the reopen succeeds or the application stops, side by side (one hung reopen holds back no other database), keeping the backoff of a database that goes offline again soon after its reopen (within its engine's `WorkerFailureWindow`, plus the longest interval among its workers that can take a database offline, plus `ReopenMaximumDelay`, 460 s at the defaults, and only while it is the instance the service reopened; owner decision 48 as its review revised it, pending the owner's acceptance), letting go of one reopened elsewhere, never reopening a database that was dropped, and never holding up Stop; `Options.ReopenOfflineDatabases = false` turns it off. Each finding, attempt and outcome is an event of the `Assimalign.Cohesion.Database.Hosting` event source, which an application's logging receives through `Assimalign.Cohesion.Logging.EventSource`.

Callers own the engine and service instances they register. Engines own their nested
servers and workers. Application disposal stops the host, then disposes the provider
and its factory products, the logger factory, configuration and configuration file
system. `DatabaseApplicationOptions` carries host policy only. Each application supports
one start lifecycle.

`CreateBuilder(args)` loads optional base and environment JSON files under
`AppContext.BaseDirectory`, `COHESION_CONFIG__` environment variables and the arguments.
Providers added before `Build` take precedence. Later `AddProvider` calls throw
`InvalidOperationException` and existing values remain readable.
`CreateBuilder()` and `new DatabaseApplicationBuilder(options)` start with an empty
configuration. The builder reads the environment and content root when created and
copies both from `Environment` at build time.

Let `Build` create the service provider and logger factory. Building either directly
first prevents the application from building. The provider uses the interpreted resolver
(`EnableDynamicCode = false`) on JIT and NativeAOT, with scope validation and closed
factories or instances. `Build` registers the environment, configuration and logger factory
alongside the context as both `DatabaseApplicationContext` and `IDatabaseApplicationContext`.
See [DESIGN.md](DESIGN.md) for ordering, rollback, isolation and ownership details.

The runtime references the area root and non-area infrastructure, never Database model packages.

The concrete builder's `AddHealthEndpoint(Uri)` configures an owned HTTP health listener. The
last call supplies the bind address. The listener binds before model servers start and stays
available until they drain. Each model server requires its own configured listener.

Use `/healthz` for the full report. Web.Health selects the two Ready checks for `/readyz` and the
one Live check for `/livez`. Other paths return 404.

- `database` aggregates engine and database health. `database.accepting` requires the outer host
  to reach `Started` after every server binds, and every server's listener to keep accepting. The
  lower of the two statuses determines readiness.
- `database.process` reports Unhealthy only if the outer host has failed or completed disposal
  while HTTP still answers. It stays Healthy during startup and orderly drain. Liveness does
  not measure worker progress.

Configure the orchestrator to restart on `/livez` and route traffic on `/readyz`. A restart
discards the in-memory offline record and cannot repair a damaged file, so the next open can
fail again. See the [HTTP health listener](DESIGN.md#http-health-listener).

The model server options take `IDuplexConnectionListener`; client composition supplies an `IDuplexConnectionFactory` for the shared database pool.

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.


## Health-check builder construction (#1470)

Composition uses the public sealed `HealthChecksBuilder` in `Assimalign.Cohesion.Web.Health`,
with its public parameterless constructor. The standalone `HealthChecks.CreateBuilder()` factory
is removed. Existing `IHealthChecksBuilder` adapters, duplicate-name checks and immutable service
snapshots are preserved; Database's admin endpoint uses the same public constructor. No Database
interface, protocol, format, diagnostic code, event or counter is added or changed.

The rules audit aligns private test identifiers while preserving health checks, reopen behavior and hosted-service ownership. No runtime composition or public contract changes follow from those test naming edits.


## Debugger inspection (#1470)

Eligible concrete source types use private nested debugger views of reviewed public/protected
state; existing inherited display/proxy pairs are reused. See the shared
[debugger convention](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md#debugger-inspection).
Views return stored composition references and identity only; synchronized host state, callbacks, lifecycle operations and service resolution are omitted.
Runtime APIs, methods, allocation budgets, persistent formats and wire behavior are unchanged.
