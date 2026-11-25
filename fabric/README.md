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

The arrows show direct project references. Authorization depends on the root. Authoring uses both.
Programs and Hosting depend on Authoring. Workloads and Networking use Programs. Storage uses
Authoring. InProcess uses all three areas. Hosting also references the shared Configuration,
DependencyInjection, FileSystem.Physical, Hosting and Logging libraries.

```mermaid
flowchart LR
    Authoring["Fabric.Authoring"] --> Root["Assimalign.Cohesion.Fabric"]
    Authoring --> Authorization["Fabric.Authorization"]
    Authorization --> Root
    Programs["Fabric.Programs"] --> Authoring
    Hosting["Fabric.Hosting"] --> Authoring
    Hosting --> Dependencies["Configuration, DependencyInjection, FileSystem.Physical, Hosting and Logging"]
    Workloads["Workloads"] --> Programs
    Networking["Networking"] --> Programs
    Storage["Storage"] --> Authoring
    InProcess["Fabric.InProcess"] --> Workloads
    InProcess --> Networking
    InProcess --> Storage
    Workloads -.->|"COHFAB001"| Networking
```

The dotted edge is one that COHFAB001 rejects: a fabric area may not reference another fabric area.

| Project | Role | References |
| --- | --- | --- |
| [`Assimalign.Cohesion.Fabric`](Fabric/Assimalign.Cohesion.Fabric/docs/OVERVIEW.md) | Envelope, references, provider and platform contracts | None |
| [`Assimalign.Cohesion.Fabric.Authoring`](Fabric/Assimalign.Cohesion.Fabric.Authoring/docs/OVERVIEW.md) | Builder interfaces, declarations, authorization section and runner contracts | Fabric, Fabric.Authorization |
| [`Assimalign.Cohesion.Fabric.Authorization`](Fabric/Assimalign.Cohesion.Fabric.Authorization/docs/OVERVIEW.md) | Roles, permissions, principals, assignments, locks, and role checks | Fabric |
| [`Assimalign.Cohesion.Fabric.Programs`](Fabric/Assimalign.Cohesion.Fabric.Programs/docs/OVERVIEW.md) | Project-backed declarations and resources, tiers, hatches, sizing, scale and ports | Fabric.Authoring |
| [`Assimalign.Cohesion.Fabric.Hosting`](Fabric/Assimalign.Cohesion.Fabric.Hosting/docs/OVERVIEW.md) | AppHost builder, application and printing runner | Fabric.Authoring, Configuration, Configuration.EnvironmentVariables, Configuration.Json, DependencyInjection, FileSystem.Physical, Hosting, Logging |
| [`Assimalign.Cohesion.Workloads`](Workloads/Assimalign.Cohesion.Workloads/docs/OVERVIEW.md) | Workload spec, driver contract, capabilities, workload authoring | Fabric.Programs |
| [`Assimalign.Cohesion.Networking`](Networking/Assimalign.Cohesion.Networking/docs/OVERVIEW.md) | Exposure spec and networking authoring | Fabric.Programs |
| [`Assimalign.Cohesion.Storage`](Storage/Assimalign.Cohesion.Storage/docs/OVERVIEW.md) | Volume spec and volume authoring | Fabric.Authoring |
| [`Assimalign.Cohesion.Fabric.InProcess`](InProcess/Assimalign.Cohesion.Fabric.InProcess/docs/OVERVIEW.md) | In-process platform, target, section, and workload block | The three areas |

Out-of-process platforms (`Fabric.<Platform>` contract packages and `Fabric.<Platform>.Drivers`)
live in `cohesion-platforms`; `fabric/` holds no platform client (rule F2).
