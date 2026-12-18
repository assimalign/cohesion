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
using Assimalign.Cohesion.Hosting;

var builder = DatabaseApplication.CreateBuilder(args);
builder.AddSql("orders-sql", sql =>                        // the engine name, written once
{
    sql.Options.RootPath = builder.Configuration["Orders:DataPath"] ?? "data";
    sql.AddDatabase("orders", database => database.Schema(schema =>
        schema.Table<Order>("orders", table => table.Key(order => order.Id))));
    sql.AddServer(server => server.Listen(new Uri("cohesion-db://localhost:5740")));
});

await using var app = builder.Build();                     // engines built; deferred plan tables reserved
SqlDatabaseEngine orders = app.Context.GetEngine<SqlDatabaseEngine>("orders-sql");
await app.RunAsync();                                      // services start, then servers accept
```

Model verbs (`AddSql`, `AddDocuments`, `AddGraph`, `AddKeyValue`, `AddBlob`) take an engine name
and a callback over its engine builder, on the builder (`builder.AddSql(...)`) or, as component
integrations, on its services (`builder.Services.AddSql(...)`). Either registers a
`DatabaseEngineRegistration` in `Services`, the one registry the builder keeps, as Web's does. Names
are checked before factories run. Model builders
declare servers, workers and databases; Build opens or creates the databases before servers accept.
SQL defers the complete plan when any populated-table work needs its provisioning worker
(#1778), reserving affected tables before returning. Health remains responsive during recovery and reports Degraded with the current step
and row progress through the root instance's model-neutral observation. Failed joint preparation
keeps the old schema online and reports CS03402; independent storage-safety latches still take
the database offline. An inline failure disposes the already-built owned products.

The concrete builder's `Build(CancellationToken)` passes its caller's shutdown token into SQL
construction and recovery. The root `IDatabaseApplicationBuilder.Build()` remains parameterless
and forwards with no token, matching the cross-area composition seam.
There is no construction timeout (`StartupTimeout` bounds service start only), and the host's
runtime shutdown lifecycle begins after Build. There is no application-level AddServer, AddDatabase
or Use composition method. Direct model `Create(name, options)` remains available for standalone use.

The concrete hosting builder supplies the host-level pieces `WebApplicationBuilder` does, as concrete types: `Environment` (`HostEnvironment`), `Configuration` (`ConfigurationManager`), `Logging` (`LoggerFactoryBuilder`) and `Services` (`ServiceProviderBuilder`); a build-aware `AddEngine(name, factory)` whose `DatabaseApplicationBuildContext` carries their built counterparts (the environment, the configuration, the `ServiceProvider` and the `LoggerFactory`); additional lifecycle services, registered in `Services` as `IHostService` and started in registration order. The application's own health contribution is unhealthy while any engine reports an offline database (`DatabaseEngine.OfflineDatabases`: a failed durable flush, #1243, drain of a journal's append buffer, #1252, or file header write, #1268, or an engine that gave up on a database after a background worker kept failing on it, owner decision 25), naming each with its `StorageOfflineCause` and its reopen attempts, until it is open again, degraded while an engine reports a worker that keeps failing (the description names each failing worker and the type of its last failure, never its message, since the health endpoint is unauthenticated and a message can carry file paths; the data carries `engine.N.worker.M.fault`, `.consecutiveFailures` and `.failureCount`, #1268), and unhealthy for a disposed engine. Services start before servers; servers drain first. The root's kept seams (`IDatabaseApplicationBuilder`, `IDatabaseApplicationContext`, `IDatabaseApplication`) name the root bases (`DatabaseEngine`, `DatabaseServer`) and expose no configuration or DI types. Runtime context includes all engines, their nested servers, configuration and services.

Journal admission pauses also report Degraded while the database stays online (#1283),
with journalAdmissionPauseCode=CK06006 and the paused database count and names. A checkpoint
clears the pause without a reopen. Reads retain ordinary snapshot and locking rules.

While the application runs it reopens an offline database by itself (owner decision 22): through the engine's own `OpenDatabaseAsync`, with exponential backoff and jitter from `Options.ReopenInitialDelay` (one second) up to `Options.ReopenMaximumDelay` (one minute), until the reopen succeeds or the application stops, side by side (one hung reopen holds back no other database), keeping the backoff of a database that goes offline again soon after its reopen (within its engine's `WorkerFailureWindow`, plus the longest interval among its workers that can take a database offline, plus `ReopenMaximumDelay`, 460 s at the defaults, and only while it is the instance the service reopened; owner decision 48 as its review revised it, pending the owner's acceptance), letting go of one reopened elsewhere, never reopening a database that was dropped, and never holding up Stop; `Options.ReopenOfflineDatabases = false` turns it off. Each finding, attempt and outcome is an event of the `Assimalign.Cohesion.Database.Hosting` event source, which an application's logging receives through `Assimalign.Cohesion.Logging.EventSource`.

Instance engines and services remain caller-owned. Factory products belong to the application; engines own their nested servers/workers. Application disposal stops the host, disposes its owned services and engines, then its provider, logger factory, configuration and configuration file system. `DatabaseApplicationOptions` carries host policy only (timeouts, the reopen policy); engines and services register on the builder. Each application supports one start lifecycle.

`CreateBuilder(args)` loads the default configuration when it creates the builder, as Web's does: optional base/environment JSON, `COHESION_CONFIG__` environment variables and the arguments; providers added later win. `CreateBuilder()` and `new DatabaseApplicationBuilder(options)` start with an empty configuration. Unlike Web, there is no `CreateBuilder(options)` (owner decision 54): pass host settings with `new DatabaseApplicationBuilder(options)`. The environment and content root are read when the builder is created (`AppContext.BaseDirectory` for the files of `CreateBuilder(args)`; from `Options` for the other overloads), and Build's options snapshot takes both from `Environment`. Build creates the one provider and logger factory: building `Services` or `Logging` directly yields a separate instance the application never uses, and building `Logging` makes the application's Build fail, as with Web's builder. Services use the Cohesion interpreted resolver (`EnableDynamicCode = false`) on both JIT and NativeAOT, with scope validation and explicit closed factories/instances; Build registers the environment, configuration and logger factory, plus the application context as DatabaseApplicationContext and IDatabaseApplicationContext through one factory, in the provider. See [DESIGN.md](DESIGN.md) for ordering, rollback, isolation and ownership details.

The runtime references the area root and non-area infrastructure, never Database model packages.

The concrete builder's `AddHealthEndpoint(Uri)` configures an owned HTTP health listener. The
last call supplies the bind address. The listener binds before model servers start and stays
available until they drain. Each model server requires its own configured listener.

Use `/healthz` for the full report. Web.Health selects the two Ready checks for `/readyz` and the
one Live check for `/livez`. Other paths return 404.

- `database` aggregates engine and database health. `database.accepting` requires the outer host
  to reach `Started` after every server binds. The lower of the two statuses determines readiness.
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
