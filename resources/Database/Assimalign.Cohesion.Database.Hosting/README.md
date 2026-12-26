# Assimalign.Cohesion.Database.Hosting

The Database area's runtime composition root. `DatabaseApplication` hosts the
registered database servers and additional host services.

Enable the HTTP listener with `AddHealthEndpoint(Uri)`. Configure the orchestrator to
**restart on `/livez` and route traffic on `/readyz`**.

- `/readyz` combines engine and database health (`database`) with the accept gate
  (`database.accepting`). An offline database, a failed open or a failed listener returns 503.
- `/livez` runs only `database.process`. It stays Healthy through startup and orderly shutdown
  and fails only if the outer host fails or finishes disposal. It does not track worker progress.
- `/healthz` reports all three checks with their diagnostic details. Other paths return 404.

A restart cannot repair a damaged file and discards the in-memory offline record. Using
readiness for restarts can therefore cause a restart loop. See the
[hosting design](docs/DESIGN.md#http-health-listener).

The module provisions nothing and knows no schema. A model's engine builder declares
the databases its engine owns (`sql.AddDatabase("orders", ...)` inside `AddSqlEngine`), and
the engine's own build opens or creates and provisions them before it returns, inside
the application's `Build()`; servers start only when the application starts, so
provisioning still precedes accept.

Every composition input is a registration in `Services`, as in `WebApplicationBuilder`.
An engine is a `DatabaseEngineRegistration` singleton instance carrying its name:
`builder.AddSqlEngine(name, ...)`, `AddEngine(name, factory)`, `AddEngine(engine)` and the
model packages' component integrations (`builder.Services.AddSqlEngine(name, ...)`,
`AddDocumentsEngine`, `AddGraphEngine`, `AddKeyValueEngine`, `AddBlobEngine`) all register one. A builder verb
refuses a duplicate name at registration; Build refuses one registered through
`Services` before any engine is built.
Register a lifecycle service instance or factory with
`builder.Services.AddSingleton<IHostService>(...)`. A factory can resolve the final
`DatabaseApplicationContext` from the provider.
The root builder contract exposes no hosting types or background-work registration (O34).
Build resolves the engines first, then the lifecycle services in registration order,
then appends the health listener, the reopen service and servers. Stop reverses that
complete order, draining servers first; the provider disposes services before engines. Every StartingAsync finishes before any StartAsync.
Concurrent service start/stop options are rejected at construction and lifecycle
settings are snapshotted, so retained mutable options cannot bypass this ordering.

`CreateBuilder()` and `new DatabaseApplicationBuilder(options)` start with an empty
configuration; `CreateBuilder(args)` loads the default sources.

`DatabaseApplicationBuilder` exposes the host-level pieces `WebApplicationBuilder`
does, created the same way: `Environment` (`HostEnvironment`), `Configuration`
(`ConfigurationManager`), `Logging` (`LoggerFactoryBuilder`) and `Services`
(`ServiceProviderBuilder`). Build registers the environment, the configuration and
the logger factory in the one provider, and an owned engine factory
(`AddEngine(name, factory)`) receives their built counterparts in
`DatabaseApplicationBuildContext`. The root `IDatabaseApplicationBuilder` carries
none of them (COHRES004). `Build` closes configuration provider registration,
logging and service registration before engine factories run. The application exposes
the environment, configuration manager, logger factory and service provider as
`Environment`, `Configuration`, `Logging` and `Services`. Building `Services` or
`Logging` directly first prevents application construction.

While the application runs, its own reopen service (owner decision 22) reopens a
database an engine reports offline through the engine's `OpenDatabaseAsync`, with
exponential backoff and jitter (`Options.ReopenInitialDelay`, one second, up to
`Options.ReopenMaximumDelay`, one minute; `Options.ReopenOfflineDatabases = false`
turns it off). The `database` check stays Unhealthy, naming each offline database with its cause
and its failed reopen attempts, until the reopen succeeds; a dropped database is
never reopened, and Stop never waits for an attempt. Databases are reopened side by
side, and one that goes offline again soon after its reopen keeps its backoff:
within its engine's `WorkerFailureWindow`, plus the longest interval among its
workers that can take a database offline, plus `Options.ReopenMaximumDelay` (460 s
at the defaults), and only while it is the instance the service reopened (owner
decision 48, as its review revised it; the formula awaits the owner's acceptance).
Every finding, attempt and
outcome is an event of the `Assimalign.Cohesion.Database.Hosting` event source
(`docs/DESIGN.md`, "Reopening offline databases" and "Diagnostics").

The private cross-area `Web.Hosting` and `Web.Health` references implement the
HTTP delivery seam without exposing Web types from Database public APIs. Model
wire protocols remain independent and are still composed through
`DatabaseServer`.
