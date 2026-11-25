# fabric/

The application model's root. An application is itself a resource, run by an ARM-style
ResourceManager (one per environment) with opt-in providers. `fabric/` holds what that model is
made of, independent of any resource area and any out-of-process platform:

- **The fabric family** (`Fabric/`) includes the shared wire and provider contracts, the AppHost
  authoring, authorization and program vocabulary, and the hosting project that builds and runs an AppHost.
- **The fabric areas** (`Workloads/`, `Networking/`, `Storage/`): the small portable core every
  platform implements, emulates, or rejects: what to run, ports, replicas, exposure, volumes.
  Each area also owns its AppHost section, declaration types, and resource handles.
- **The in-process platform** (`InProcess/`): local development through the same platform contract
  as the Docker and Kubernetes platforms in `cohesion-platforms`. It owns the AppHost platform
  target, platform section, and in-process workload block. Its program driver comes in stage 2B.

AppHosts import `Assimalign.Cohesion.Fabric.Providers` to use the builder, typed sections, and
extensions from their referenced packages. Each assembly keeps its own namespace for its
other contracts.

## Layering

`fabric/` sits between `libraries/` and `resources/`: it may reference `libraries/`, never
`resources/`, and inside `resources/` only the ResourceManager's hosting module and an area's
`<Area>.ResourceProvider` may reference it. The fabric areas meet through `$ref` values in the
resource document, never through a type reference. The rules are in
[`.claude/rules/fabric.md`](../.claude/rules/fabric.md) and are enforced by the build.

`COHFAB002` keeps the resource models below the AppHost and platform projects. Fabric.ResourceModel
has no fabric dependencies. Each area resource model can depend on Fabric.ResourceModel within
`fabric/`. Projects under `fabric/Fabric/` stay within that folder for their fabric dependencies.
The rule checks both project paths and the resolved assembly closure. Harness projects are exempt.

The arrows show how the AppHost projects use the shared model and how each area uses its own
resource model. InProcess references the three area projects. The table lists the direct
references in full.

```mermaid
flowchart LR
    Authoring["Fabric.Authoring"] --> Root["Fabric.ResourceModel"]
    Authoring --> Authorization["Fabric.Authorization"]
    Authorization --> Root
    Programs["Fabric.Programs"] --> Authoring
    Hosting["Fabric.Hosting"] --> Authoring
    Workloads["Workloads"] --> Programs
    Workloads --> WorkloadModel["Workloads.ResourceModel"]
    Networking["Networking"] --> Programs
    Networking --> NetworkModel["Networking.ResourceModel"]
    Storage["Storage"] --> Authoring
    Storage --> StorageModel["Storage.ResourceModel"]
    WorkloadModel --> Root
    NetworkModel --> Root
    StorageModel --> Root
    InProcess["Fabric.InProcess"] --> Workloads
    InProcess --> Networking
    InProcess --> Storage
```

| Project | Role | References |
| --- | --- | --- |
| [`Assimalign.Cohesion.Fabric.ResourceModel`](Fabric/Assimalign.Cohesion.Fabric.ResourceModel/docs/OVERVIEW.md) | Envelope, identity, references, faults, diagnostics, `IFabricResourceProvider`, `FabricResourceProvider`, and `IFabricPlatformRegistry` | None |
| [`Assimalign.Cohesion.Fabric.Authoring`](Fabric/Assimalign.Cohesion.Fabric.Authoring/docs/OVERVIEW.md) | Builder interfaces, declarations, authorization section and runner contracts | Fabric.ResourceModel, Fabric.Authorization |
| [`Assimalign.Cohesion.Fabric.Authorization`](Fabric/Assimalign.Cohesion.Fabric.Authorization/docs/OVERVIEW.md) | Roles, permissions, principals, assignments, locks, and role checks | Fabric.ResourceModel |
| [`Assimalign.Cohesion.Fabric.Programs`](Fabric/Assimalign.Cohesion.Fabric.Programs/docs/OVERVIEW.md) | Project-backed declarations and resources, tiers, hatches, sizing, scale and ports | Fabric.Authoring |
| [`Assimalign.Cohesion.Fabric.Hosting`](Fabric/Assimalign.Cohesion.Fabric.Hosting/docs/OVERVIEW.md) | AppHost builder, application and printing runner | Fabric.Authoring, Configuration, Configuration.EnvironmentVariables, Configuration.Json, DependencyInjection, FileSystem.Physical, Hosting, Logging |
| [`Assimalign.Cohesion.Workloads`](Workloads/Assimalign.Cohesion.Workloads/docs/OVERVIEW.md) | AppHost workload authoring | Fabric.Programs, Workloads.ResourceModel |
| [`Assimalign.Cohesion.Workloads.ResourceModel`](Workloads/Assimalign.Cohesion.Workloads.ResourceModel/docs/OVERVIEW.md) | Workload spec, driver contract, capabilities, and JSON context | Fabric.ResourceModel |
| [`Assimalign.Cohesion.Networking`](Networking/Assimalign.Cohesion.Networking/docs/OVERVIEW.md) | AppHost networking authoring | Fabric.Programs, Networking.ResourceModel |
| [`Assimalign.Cohesion.Networking.ResourceModel`](Networking/Assimalign.Cohesion.Networking.ResourceModel/docs/OVERVIEW.md) | Exposure spec, visibility, and JSON context | Fabric.ResourceModel |
| [`Assimalign.Cohesion.Storage`](Storage/Assimalign.Cohesion.Storage/docs/OVERVIEW.md) | AppHost volume authoring | Fabric.Authoring, Storage.ResourceModel |
| [`Assimalign.Cohesion.Storage.ResourceModel`](Storage/Assimalign.Cohesion.Storage.ResourceModel/docs/OVERVIEW.md) | Volume spec, access mode, and JSON context | Fabric.ResourceModel |
| [`Assimalign.Cohesion.Fabric.InProcess`](InProcess/Assimalign.Cohesion.Fabric.InProcess/docs/OVERVIEW.md) | In-process platform, target, section, and workload block | The three areas |

Out-of-process platforms (`Fabric.<Platform>` contract packages and `Fabric.<Platform>.Drivers`)
live in `cohesion-platforms`; `fabric/` holds no platform client (rule F2).
