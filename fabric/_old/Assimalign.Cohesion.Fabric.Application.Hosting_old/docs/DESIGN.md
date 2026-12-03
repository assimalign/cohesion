# Assimalign.Cohesion.Fabric.Hosting Design

## Build and execution

`FabricApplicationBuilder` implements `IFabricApplicationBuilder` and derives from the root's
`FabricApplicationResourceCollection`, which registers and validates declarations. The builder owns
the application name and targets and creates its environment and authorization sections using the
collection's protected factories. Area providers register declarations or use `CreateResourceSection`
through the collection's explicit `IFabricApplicationResourceCollection` implementation. The builder
forwards platform-scoped declarations to the same collection.
`Build` closes registration and creates one service provider with build and scope validation and
dynamic code disabled. Hosting uses factory and instance registrations. The first build attempt
closes the builder even when validation fails.

`FabricApplication` derives from `Host<FabricApplicationContext>` and owns the provider through its
context. `IFabricApplication.Context` exposes the same instance through `IFabricApplicationContext`.
Disposal releases factory-owned services. `RunAsync(args)` validates the command line,
returns 2 for a usage mistake, and executes the selected command with the registered
`IFabricApplicationRunner`. When no runner is registered, it prints the resource descriptions captured by `Build` and
returns 0. Command execution ends when the runner returns.

## Configuration and logging

The builder carries a `ConfigurationManager Configuration` and a `LoggerFactoryBuilder Logging`, as
every area's hosting module does. `Build` registers `IConfiguration`, `ILoggerFactory` and
`IHostEnvironment` in `Services`, and the application disposes the provider, then the logger
factory, the configuration manager and the content file system.

Configuration reads, in order, an optional `appsettings.json`, an optional
`appsettings.{environment}.json` from the content root, and `COHESION_CONFIG__` environment
variables; a later source wins. The content root comes from `COHESION_CONTENT_ROOT`, otherwise the
application's base directory. An AppHost can read a value while it declares, for example
`builder.Configuration["Orders:Instances"]`.

There is no command-line source. An AppHost's arguments are its commands (`emit`, `what-if`,
`deploy`), and they reach the application only at `RunAsync`, after `Build` has composed
configuration. `CreateBuilder` keeps the application name and target platforms only.

The logger factory has no provider by default. The printed run is program output written to
standard output by the default runner, not log output, so adding a logging provider never changes
what a run prints.

**Two environments, two names.** `builder.Environment` is the AppHost's declaration section for
parameters, secrets and other applications, and keeps that name. The host environment that selects
`appsettings.{environment}.json` is `app.Context.Environment` (an `IHostEnvironment`, also in
`Services`), named from `COHESION_ENVIRONMENT` and `production` when unset. It is not a member of
the builder, so the two never meet on one name.

## Dependencies

Assimalign.Cohesion.Fabric.Hosting also references the shared Assimalign.Cohesion.Hosting and
Assimalign.Cohesion.DependencyInjection libraries, and Configuration (with its Json and
EnvironmentVariables sources), FileSystem.Physical and Logging. The AppHost declaration projects expose
their contracts independently of the container. AppHosts compose Hosting with the area
ResourceProviders and the chosen platform from the [fabric project map](../../../README.md).
COHFAB003 reserves the shared hosting and dependency-injection assemblies for Fabric.Hosting
and keeps this package out of the other fabric projects' dependency graphs.

## Open questions

- How should the application SDK register its runner without a line in the AppHost? One option
  is an SDK-generated builder façade whose `CreateBuilder` registers the runner factory before
  returning the builder. Another is a compile-time interceptor at the `CreateBuilder` call site.
  Both options avoid reflection.

## Family map

Fabric depends on Fabric.ResourceModel. Fabric.Programs and Fabric.Hosting each depend on Fabric.

| Assembly | Role |
| --- | --- |
| Assimalign.Cohesion.Fabric.ResourceModel | Wire and runtime contracts shared with providers and platforms |
| Assimalign.Cohesion.Fabric | AppHost contracts, declarations, and authorization |
| Assimalign.Cohesion.Fabric.Programs | Project-backed declarations and workload hatches |
| Assimalign.Cohesion.Fabric.Hosting | AppHost composition, configuration, logging, and command execution |

The arrows show the direct references among the Fabric projects.

```mermaid
flowchart LR
    Hosting["Fabric.Hosting"] --> Fabric["Assimalign.Cohesion.Fabric"]
    Programs["Fabric.Programs"] --> Fabric
    Fabric --> Model["Fabric.ResourceModel"]
```
