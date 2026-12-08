# fabric/

The application model. An application is declared as a model of typed resources; the application
side reads that model at startup, and a resource manager plans and applies it to a platform.
`fabric/` holds the shared model, the application and resource manager contracts and their hosts,
and one folder per resource area. The rules are in
[`.claude/rules/fabric.md`](../.claude/rules/fabric.md).

## Project map

Names drop the `Assimalign.Cohesion.` prefix.

| Project | Role | State |
| --- | --- | --- |
| `Core/Fabric` | Shared resource model: resources, definitions, bindings, identity, serialization | Shipped |
| `Core/Fabric.Application` | Application, builder, context and runner contracts | Shipped |
| `Core/Fabric.Application.Hosting` | Builds and runs an application on the shared host | Shipped |
| `Core/Fabric.Platforms` | Platform resource contracts and platform names | Shipped |
| `Core/Fabric.ResourceManager` | Resource manager, provider, platform and plan contracts | Shipped |
| `Core/Fabric.ResourceManager.Hosting` | Runs the resource manager on the shared host | Shipped |
| `Identity/Fabric.Identity` | Identity, role definition and role assignment resources | Shipped |
| `Identity/Fabric.Identity.ResourceManager` | Identity provider for the resource manager | Shipped |
| `Networking/Fabric.Networking` | Networking resource contract | Shipped |
| `Networking/Fabric.Networking.ResourceManager` | Reserved for networking providers | Parked |
| `Programs/Fabric.Programs` | Contracts for project-backed resources | Shipped |
| `Storage/Fabric.Storage` | Storage resource contract | Shipped |
| `Storage/Fabric.Storage.Application` | Declares storage volumes in the model builder | Shipped |
| `Storage/Fabric.Storage.ResourceManager` | Base provider for storage volumes | Shipped |
| `Web/Fabric.Web` | Web resource contract | Shipped |
| `Web/Fabric.Web.Application` | Web resource declarations for an application | Shipped |
| `Web/Fabric.Web.ResourceManager` | Plans and reconciles web resources through a program workload | Shipped |
| `Workloads/Fabric.Workloads` | Workloads resource contract | Shipped |
| `Workloads/Fabric.Workloads.ResourceManager` | Resource manager contracts for workloads | Shipped |

## Dependencies

An arrow means "references". Each box is a project family; the table above lists its members.

```mermaid
flowchart LR
    Lib["libraries: Core"]
    Host["libraries: Hosting, DependencyInjection"]
    Fabric["Fabric"]
    App["Fabric.Application family"]
    Plat["Fabric.Platforms"]
    RM["Fabric.ResourceManager family"]
    Ident["Fabric.Identity family"]
    Net["Fabric.Networking"]
    Prog["Fabric.Programs"]
    Store["Fabric.Storage family"]
    Web["Fabric.Web family"]
    Work["Fabric.Workloads family"]
    Fabric --> Lib
    App --> Fabric
    App --> Host
    Plat --> Fabric
    RM --> Fabric
    RM --> Plat
    RM --> Host
    Ident --> Fabric
    Ident --> RM
    Net --> Fabric
    Prog --> Fabric
    Store --> Fabric
    Store --> RM
    Work --> Fabric
    Work --> Prog
    Work --> RM
    Web --> Fabric
    Web --> Prog
    Web --> Ident
    Web --> Work
    Web --> RM
```

In words:

- Today no fabric project may reference `resources/` (COHLIB001), and none does. The decided order
  (2026-12-07) is `libraries/`, `resources/`, `fabric/`: the resource manager side of fabric may
  reference `resources/` once a rule allows it.
- `Core/Fabric` references no other fabric project. An area model (`Fabric.<Area>`) references
  only `Core/Fabric` and other area models.
- The other `Core/` projects reference fabric projects under `Core/` only.
- Only Fabric.Application.Hosting and Fabric.ResourceManager.Hosting may reference the shared
  host and dependency injection. No shipped project references Fabric.Application.Hosting.
- No project under `resources/` references `fabric/`. COHRES005 still names exemptions from the
  earlier design, and nothing uses them.

## Resource shape

The Web, Storage, Networking and Workloads resources share one shape (decided 2026-12-08). Each takes its
name in its constructor and holds a `Properties` object with settable members. Each writes and reads
itself through the resource model document, where unknown fields are refused. Each returns its own
definition, which reports a broken rule as an error diagnostic with a code and a property path
instead of throwing when the resource is built.

A `ResourceDiagnostic` names its resource in `Resource` and the property inside that resource in `Path`
(decided 2026-12-08). A definition leaves `Resource` unset; whoever runs the validation sets it. Every
diagnostic the resource manager returns from a deploy or a change carries it, and a resource a provider
set is kept.

## Parked

These projects stay in the tree and in both solution files as solution items. Each is written
against the removed AppHost surface, is not built, and is not run by CI.

- `Networking/Fabric.Networking.ResourceManager`, source and tests.
- The Programs tests, `Assimalign.Cohesion.Fabric.ResourceModel.Programs.Tests`.

## Not here yet

- No application runner outside tests: nothing in this repository implements
  `IApplicationRunner` except test doubles.
- No platform implementation in this repository. Platforms live in `cohesion-platforms`.
- No local platform. The in-process platform project was removed on 2026-12-07 because it was
  written against the removed model and did not build. A local platform is to be written again on
  this model at a later date (decided 2026-12-07).

## Design

The resource provider design is in
[`docs/programs/APPLICATION_MODEL_RESOURCE_PROVIDERS.md`](../docs/programs/APPLICATION_MODEL_RESOURCE_PROVIDERS.md).
