# fabric/

A domain declares a scoped model of typed resources in a library. Its SDK builds a JSON manifest.
A Resource Manager host can load that domain and its program entry points through a marked project
reference. A deployment profile can publish the same model with its program images.
[Domain provider and host setup](Core/Assimalign.Cohesion.Fabric.ResourceManager.Provider/README.md)

## Project map

Names drop the `Assimalign.Cohesion.` prefix.

Active project references point toward the dependency. The diagram groups related resource
models and providers. The table also lists parked and archived projects.

```mermaid
flowchart LR
    Local["Hosting.InProcess"] --> Host["ResourceManager.Hosting"]
    Local --> InProcess["ResourceManager.InProcess"]
    Host --> Manager["ResourceManager.New"]
    Host --> Platforms["Platforms"]
    InProcess --> Manager
    InProcess --> Platforms
    InProcess --> Bases["Storage and Workloads providers"]
    Bases --> Models["Identity, Networking, Storage, Workloads and Web models"]
    Bases --> Manager
    Providers["Identity and Web providers"] --> Models
    Providers --> Manager
    Manager --> Platforms
    Manager --> Core["Fabric Core"]
    Platforms --> Core
    Models --> Core
    Programs["Programs"] --> Core
    Factory["ResourceManager.Provider"] --> Core
```

| Project | Role | State |
| --- | --- | --- |
| `Core/Fabric` | Shared resource model: resources, definitions, bindings, identity, serialization | Shipped |
| `Core/Fabric.ResourceManager.Provider` | A domain's manifest factory and in-process program entry points | Active |
| `Core/Fabric.Platforms` | Platform resource contracts and platform names | Shipped |
| [Core/Fabric.ResourceManager.New](Core/Assimalign.Cohesion.Fabric.ResourceManager.New/docs/OVERVIEW.md) | Provider, access, patch, action and snapshot contracts | Active |
| [Core/Fabric.ResourceManager.Hosting](Core/Assimalign.Cohesion.Fabric.ResourceManager.Hosting/docs/OVERVIEW.md) | Scoped deployment, persistence and HTTP endpoints | Active |
| `_old/` | Previous Application, Application.Hosting, ResourceManager, Client and Hosting projects | Archived |
| `Identity/Fabric.Identity` | Identity, role definition and role assignment resources | Shipped |
| `Identity/Fabric.ResourceManager.Identity` | Identity provider for the resource manager | Shipped |
| `InProcess/Fabric.ResourceManager.Hosting.InProcess` | Composes an in-process AppHost with its resource manager and programs | Shipped |
| `InProcess/Fabric.ResourceManager.InProcess` | Runs program workloads in the current process and applies local volumes | Shipped |
| `Networking/Fabric.Networking` | Networking resource contract | Shipped |
| `Networking/Fabric.ResourceManager.Networking` | Reserved for networking providers | Parked |
| `Programs/Fabric.Programs` | Contracts for project-backed resources. Its package carries the generator and build step that write a project type for each referenced program project | Shipped |
| `Storage/Fabric.Storage` | Storage resource contract | Shipped |
| `Storage/Fabric.ResourceManager.Storage` | Base provider for storage volumes | Shipped |
| `Web/Fabric.Web` | Web resource contract | Shipped |
| `Web/Fabric.ResourceManager.Web` | Plans and reconciles web resources through a program workload | Shipped |
| `Workloads/Fabric.Workloads` | Workloads resource contract | Shipped |
| `Workloads/Fabric.ResourceManager.Workloads` | Resource manager contracts for workloads | Shipped |

## Host and provider dependencies

Each tenant or application deploys one complete Core model (decided 2026-12-16). The
[manager contracts](Core/Assimalign.Cohesion.Fabric.ResourceManager.New/docs/DESIGN.md) depend on
Core and Platforms. Providers in Identity, Storage, Web and Workloads implement those contracts.
The in-process platform groups providers for local execution.

The [manager host](Core/Assimalign.Cohesion.Fabric.ResourceManager.Hosting/docs/DESIGN.md)
owns admission, reconciliation, persistence and HTTP. The in-process host composes that manager
with the platform. The project and shared-source indexes exclude the archive.

## Previous host and provider dependencies

The following graph records the previous host design.

```mermaid
flowchart LR
    Lib["libraries: Core"]
    Host["libraries: Hosting, DependencyInjection"]
    Fabric["Fabric"]
    App["Fabric.Application family"]
    Plat["Fabric.Platforms"]
    RM["Fabric.ResourceManager family"]
    ResourceWeb["resources: Web.Hosting, Web.Routing"]
    Ident["Fabric.Identity family"]
    Net["Fabric.Networking"]
    Prog["Fabric.Programs"]
    Store["Fabric.Storage family"]
    Web["Fabric.Web family"]
    Work["Fabric.Workloads family"]
    InProcess["Fabric.ResourceManager.InProcess"]
    InProcessHost["Fabric.ResourceManager.Hosting.InProcess"]
    Fabric --> Lib
    App --> Fabric
    App --> Host
    Plat --> Fabric
    RM --> Fabric
    RM -->|application contracts| App
    RM --> Plat
    RM --> Host
    RM -->|private, Hosting only| ResourceWeb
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
    InProcess --> Lib
    InProcess --> Plat
    InProcess --> RM
    InProcess --> Store
    InProcess --> Work
    InProcessHost --> Host
    InProcessHost -->|application contracts| App
    InProcessHost --> RM
    InProcessHost --> InProcess
```

In words:

- The tier order is `libraries/`, `resources/`, `fabric/`. COHLIB001 allows only the exact
  Fabric.ResourceManager.Hosting project to reference and resolve `resources/` projects
  (decided 2026-12-09). The host uses private Web.Hosting and Web.Routing references.
- `Core/Fabric` references no other fabric project. An area model (`Fabric.<Area>`) references
  only `Core/Fabric` and other area models.
- The other `Core/` projects reference fabric projects under `Core/` only.
- Only Fabric.Application.Hosting, Fabric.ResourceManager.Hosting and
  Fabric.ResourceManager.Hosting.InProcess may reference the shared host and dependency injection.
  COHFAB003 allows their exact project paths. No shipped project references Fabric.Application.Hosting.
- No project under `resources/` references `fabric/`. COHRES005 still names exemptions from the
  earlier design, and nothing uses them.

## Resource shape

The Web, Storage, Networking and Workloads resources share one shape (decided 2026-12-08). Each takes its
name in its constructor and holds a `Properties` object. The resource's converter maps getters and
setters for both model documents and change requests. A full document can also carry get-only
collections, and the reader rejects unknown fields. A resource definition reports broken rules as
error diagnostics with codes and property paths.

A `ResourceDiagnostic` names its resource in `Resource` and the property inside that resource in `Path`
(decided 2026-12-08). A definition leaves `Resource` unset; whoever runs the validation sets it. Every
diagnostic the resource manager returns from a deploy or a change carries it, and a resource a provider
set is kept.

## Deployment readiness

The resource manager reconciles plan children before their owner and prerequisites before their
dependents. It polls a provider that returns `Pending`, using the same context until the result is
ready, failed or timed out (decided 2026-12-09). Only ready results publish outputs. The per-resource
timeout defaults to two minutes. `InProcessHost` sets a 30-second default before the AppHost's builder
callback runs. A timed-out resource reports `ReconcileTimedOut` and the deployment keeps its previous revision.

Submit a model to `ResourceManagerApplication.DeployAsync` or POST the same Core document to its
scope path. `InProcessHost.DeployAsync` starts the parent on demand, deploys through the manager,
and prints the revision, diagnostics and ready workload URLs for that scope.

## Area surface

Every area model shows itself the same way (decided 2026-12-08), from one class,
`src/Extensions/<Area>ResourceExtensions.cs`, in the `Assimalign.Cohesion.Fabric` namespace:

- A category is a static extension property on `ResourceCategory`.
- A resource ID helper is a static extension method on `ResourceId`.
- The area's section is an extension property on `IResourceModelBuilder`. A program resource's section is a
  `ProgramResourceBuilder<TResource, TProperties>`; an area whose resources are not programs returns its own
  section type. Workloads has its own section, because a workload declared from an image has no program, and
  declares a project with the same method name, `AddProject`.
- A category member and its helper are named for the area and then the type (`StorageVolume`,
  `GetStorageVolumeId`), and say it once where the two repeat (`Identity`, `Workload`).

```csharp
builder.Web.AddProject<Projects.Storefront>("storefront", (context, web) =>
{
    web.Properties.Cors.AllowedOrigins.Add("https://shop.example.com");
});
builder.Storage.AddVolume("orders-data", "10Gi");

var volume = ResourceId.GetStorageVolumeId("orders-data");   // cohesion.storage/volume, orders-data
var category = ResourceCategory.WebApp;                      // cohesion.web/app
```

`Projects.Storefront` is not written by hand (decided 2026-12-08). A project built with
`Assimalign.Cohesion.Sdk.Web` says it backs a Web resource, and the build of a project that references it
generates the type: see `Programs/Assimalign.Cohesion.Fabric.Programs/docs/DESIGN.md`.

| Area | Category member | Category | ID helper | Section |
| --- | --- | --- | --- | --- |
| Identity | `Identity` | `cohesion.identity/identity` | `GetIdentityId` | `builder.Identity` |
| Identity | `IdentityRoleDefinition` | `cohesion.identity/roleDefinition` | `GetIdentityRoleDefinitionId` | |
| Identity | `IdentityRoleAssignment` | `cohesion.identity/roleAssignment` | `GetIdentityRoleAssignmentId` | |
| Networking | `NetworkingExposure` | `cohesion.networking/exposure` | `GetNetworkingExposureId` | `builder.Networking` |
| Networking | `NetworkingGateway` | `cohesion.networking/gateway` | `GetNetworkingGatewayId` | |
| Networking | `NetworkingEgressGateway` | `cohesion.networking/egressGateway` | `GetNetworkingEgressGatewayId` | |
| Networking | `NetworkingEgressRule` | `cohesion.networking/egressRule` | `GetNetworkingEgressRuleId` | |
| Storage | `StorageVolume` | `cohesion.storage/volume` | `GetStorageVolumeId` | `builder.Storage` |
| Web | `WebApp` | `cohesion.web/app` | `GetWebAppId` | `builder.Web` |
| Workloads | `Workload` | `cohesion.workloads/workload` | `GetWorkloadId` | `builder.Workloads` |

The resource manager side of an area is `Fabric.ResourceManager.<Area>` (decided 2026-12-08): the folder, the
project, the assembly, the namespace and the package. A provider file there needs no import for the resource
manager contracts or the shared model, because its namespace nests under both.

## Parked

These projects stay in the tree and in both solution files as solution items. Each is written
against the removed AppHost surface, is not built, and is not run by CI.

- `Networking/Fabric.ResourceManager.Networking`, source and tests.
- The Programs tests, `Assimalign.Cohesion.Fabric.ResourceModel.Programs.Tests`.

## Not here yet

- Container platforms live in `cohesion-platforms`.

## Design

The resource provider design is in
[`docs/programs/APPLICATION_MODEL_RESOURCE_PROVIDERS.md`](../docs/programs/APPLICATION_MODEL_RESOURCE_PROVIDERS.md).
