# fabric/

The application model's root. An application is itself a resource, run by an ARM-style
ResourceManager (one per environment) with opt-in providers. `fabric/` holds what that model is
made of, independent of any resource area and any out-of-process platform:

- **The fabric family** (`Core/`) includes the shared wire and provider contracts, the AppHost
  declarations, authorization and program vocabulary, and the hosting project that builds and runs an AppHost.
- **The fabric areas** (`Workloads/`, `Networking/`, `Storage/`) each have a ResourceModel for
  their portable spec and runtime vocabulary, and a ResourceProvider for their AppHost sections,
  declarations, handles, roles, permissions, and extensions.
- **The in-process platform** (`InProcess/`): local development through the same platform contract
  as the Docker and Kubernetes platforms in `cohesion-platforms`. It owns the AppHost platform
  application target, target section, and in-process workload options. Its workload driver runs programs through generated bridges.

The Fabric root and Fabric.Programs declare `Assimalign.Cohesion.Fabric`. The concrete AppHost
builder, application, and context declare `Assimalign.Cohesion.Fabric.Hosting`. Area and InProcess
AppHost types use `Assimalign.Cohesion.Fabric.Providers`. The resource models and InProcess
runtime types use their assembly namespaces.

## Layering

`fabric/` sits between `libraries/` and `resources/`: it may reference `libraries/`, never
`resources/`, and inside `resources/` only the ResourceManager's hosting module and an area's
`<Area>.ResourceProvider` may reference it. Fabric projects may reference peer areas within
the layering and hosting boundaries. Resource documents use `$ref` for relationships between
resource instances. The rules are in
[`.claude/rules/fabric.md`](../.claude/rules/fabric.md) and are enforced by the build.

`COHFAB002` keeps the shared Fabric resource model independent of other Fabric projects.
Area models may depend on the shared model and peer area models. Other projects under
`fabric/Core/` stay within that folder for their Fabric dependencies.
The rule checks both project paths and the resolved assembly closure. Harness projects are exempt.

`COHFAB003` reserves `Assimalign.Cohesion.Hosting`, its `Hosting.*` assemblies, and
`Assimalign.Cohesion.DependencyInjection` within `fabric/` for `Assimalign.Cohesion.Fabric.Hosting`.
Shipped Fabric projects cannot depend on Fabric.Hosting. Both clauses check project references and
the resolved assembly closure. The `tests`, `examples`, `samples`, and `fixtures` folders are
exempt. The rule has no opt-out.

The arrows show the direct references among the 11 fabric projects. InProcess composes the
three area providers and uses the workload model directly for the driver contract, capabilities, and options.
The table also lists references to libraries outside fabric.

```mermaid
flowchart LR
    Fabric["Assimalign.Cohesion.Fabric"] --> Model["Fabric.ResourceModel"]
    Programs["Fabric.Programs"] --> Fabric
    Hosting["Fabric.Hosting"] --> Fabric
    Workloads["Fabric.Workloads.ResourceProvider"] --> Programs
    Workloads --> WorkloadModel["Fabric.Workloads.ResourceModel"]
    Networking["Fabric.Networking.ResourceProvider"] --> Programs
    Networking --> NetworkModel["Fabric.Networking.ResourceModel"]
    Storage["Fabric.Storage.ResourceProvider"] --> Fabric
    Storage --> StorageModel["Fabric.Storage.ResourceModel"]
    WorkloadModel --> Model
    NetworkModel --> Model
    StorageModel --> Model
    InProcess["Fabric.InProcess"] --> Workloads
    InProcess --> Networking
    InProcess --> Storage
    InProcess --> WorkloadModel
```

| Project | Role | References |
| --- | --- | --- |
| [`Assimalign.Cohesion.Fabric.ResourceModel`](Core/Assimalign.Cohesion.Fabric.ResourceModel/docs/OVERVIEW.md) | Envelope, identity, references, faults, diagnostics, `IFabricResourceProvider`, `FabricResourceProvider`, `IFabricDriver`, and `IFabricPlatformRegistry` | None |
| [`Assimalign.Cohesion.Fabric`](Core/Assimalign.Cohesion.Fabric/docs/OVERVIEW.md) | Builder interfaces, declarations, runner contracts, roles, permissions, assignments, and locks | Fabric.ResourceModel |
| [`Assimalign.Cohesion.Fabric.Programs`](Core/Assimalign.Cohesion.Fabric.Programs/docs/OVERVIEW.md) | Project-backed declarations and resources, tiers, hatches, sizing, scale and ports | Fabric |
| [`Assimalign.Cohesion.Fabric.Hosting`](Core/Assimalign.Cohesion.Fabric.Hosting/docs/OVERVIEW.md) | AppHost builder, application and printing runner | Fabric, Configuration, Configuration.EnvironmentVariables, Configuration.Json, DependencyInjection, FileSystem.Physical, Hosting, Logging |
| [`Assimalign.Cohesion.Fabric.Workloads.ResourceProvider`](Workloads/Assimalign.Cohesion.Fabric.Workloads.ResourceProvider/docs/OVERVIEW.md) | AppHost workload declarations | Fabric.Programs, Fabric.Workloads.ResourceModel |
| [`Assimalign.Cohesion.Fabric.Workloads.ResourceModel`](Workloads/Assimalign.Cohesion.Fabric.Workloads.ResourceModel/docs/OVERVIEW.md) | Workload spec, driver contract, capabilities, and JSON context | Fabric.ResourceModel |
| [`Assimalign.Cohesion.Fabric.Networking.ResourceProvider`](Networking/Assimalign.Cohesion.Fabric.Networking.ResourceProvider/docs/OVERVIEW.md) | AppHost networking declarations | Fabric.Programs, Fabric.Networking.ResourceModel |
| [`Assimalign.Cohesion.Fabric.Networking.ResourceModel`](Networking/Assimalign.Cohesion.Fabric.Networking.ResourceModel/docs/OVERVIEW.md) | Exposure spec, visibility, and JSON context | Fabric.ResourceModel |
| [`Assimalign.Cohesion.Fabric.Storage.ResourceProvider`](Storage/Assimalign.Cohesion.Fabric.Storage.ResourceProvider/docs/OVERVIEW.md) | AppHost volume declarations | Fabric, Fabric.Storage.ResourceModel |
| [`Assimalign.Cohesion.Fabric.Storage.ResourceModel`](Storage/Assimalign.Cohesion.Fabric.Storage.ResourceModel/docs/OVERVIEW.md) | Volume spec, access mode, and JSON context | Fabric.ResourceModel |
| [`Assimalign.Cohesion.Fabric.InProcess`](InProcess/Assimalign.Cohesion.Fabric.InProcess/docs/OVERVIEW.md) | In-process platform, target, section, workload options, and driver | Fabric.Workloads.ResourceProvider, Fabric.Networking.ResourceProvider, Fabric.Storage.ResourceProvider, Fabric.Workloads.ResourceModel, Core |

The build-time [Fabric authoring analyzer](../analyzers/Assimalign.Cohesion.SourceGeneration.Fabric/docs/OVERVIEW.md)
adds AppHost spelling diagnostics alongside compiler errors. Fabric test projects load it as a compiler analyzer.

Out-of-process platforms (`Fabric.<Platform>` contract packages and `Fabric.<Platform>.Drivers`)
live in `cohesion-platforms`; `fabric/` holds no platform client (rule F2).
