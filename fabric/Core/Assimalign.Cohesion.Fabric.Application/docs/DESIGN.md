# Fabric application contracts design

## Design intent

The project separates what an AppHost is from how it is hosted. The contracts sit here and the host sits in
`Assimalign.Cohesion.Fabric.Application.Hosting`, the same split every resource area makes between its root and its
hosting module.

The diagram shows the direction of the references.

```mermaid
flowchart LR
    Hosting["Fabric.Application.Hosting"] --> Contracts["Fabric.Application"]
    Hosting --> Host["libraries: Hosting"]
    Contracts --> Fabric["Fabric"]
```

`Fabric.Application.Hosting` references this project and the shared hosting library. This project references the
root model only.

## Decisions

**The application is a host like every area's** (decided 2026-11-24). An AppHost creates a builder, builds an
application and starts it, as a Web or Database program does. `IApplication` therefore has `Context`, `StartAsync`
and `StopAsync` and nothing that names a deployment.

**The runner is the one seam for what happens with the model.** `IApplicationRunner.RunAsync(model)` receives the
built `ResourceModel` at startup. Deploying to a resource manager, writing the document to a file and running
locally are all runners, so the application contract does not grow a method for each. The resource manager host
and HTTP client supply runners that deploy a model and report the revision and diagnostics. The rejected alternative was a
`DeployAsync` on the application: it would have tied this project to the resource manager's contracts.

**Model configuration that needs the application is a deferred step.** `IApplicationBuilder.ConfigureModel` takes a
callback over the application context and a model builder. It runs during `Build()`, at the place where it was
registered. Declarations that need nothing from the application are written on the builder directly, because the
hosting implementation is itself an `IResourceModelBuilder`.

**The context exposes the model and nothing else.** `IApplicationContext.Model` is the built model. The hosting
implementation adds the environment and the runner on its concrete context, where this contract does not need them.

## Lifecycle

`Build()` builds the resource model and returns the application. `StartAsync` passes the model to the runner.
`StopAsync` stops the local application. The implementation's rules (validation before the runner is called, what a
second build does) are in the hosting project's
[DESIGN.md](../../Assimalign.Cohesion.Fabric.Application.Hosting/docs/DESIGN.md).

## Tests

The project has no test project, because it has no behaviour to test. `ApplicationContractTests`, in the tests of
the hosting project, holds the builder and the application by these interfaces only and checks what they promise.

## Non-goals

- No implementation. The project compiles interfaces only.
- No dependency injection, configuration or logging contract. Those belong to the hosting project.
- No runner. A runner belongs to the package that knows where the model goes.
