# fabric/

The application model's root. An application is itself a resource, run by an ARM-style
ResourceManager (one per environment) with opt-in providers. `fabric/` holds what that model is
made of, independent of any resource area and any out-of-process platform:

- **The fabric root** (`Fabric/`): the resource envelope and identity, structural `$ref` values, the
  platform-neutral fault contract, the resource-provider contract, and the compile-time platform
  contract. It also holds the AppHost builder, declaration infrastructure, role and permission
  vocabulary, and runner seam.
- **The fabric areas** (`Workloads/`, `Networking/`, `Storage/`): the small portable core every
  platform implements, emulates, or rejects: what to run, ports, replicas, exposure, volumes.
  Each area also owns its AppHost section, declaration types, and resource handles.
- **The in-process platform** (`InProcess/`): local development through the same platform contract
  as the Docker and Kubernetes platforms in `cohesion-platforms`. It owns the AppHost platform
  target, platform section, and in-process workload block. Its program driver comes in stage 2B.

The v2 application model design is approved. Stage 2A adds the AppHost authoring surface to the
five existing projects. AppHosts import `Assimalign.Cohesion.Fabric.Providers` to use the builder,
typed sections, and extensions from the assemblies they reference. Each assembly keeps its own
namespace for its existing contracts. The project design docs describe the stage 2B and later work.

## Layering

`fabric/` sits between `libraries/` and `resources/`: it may reference `libraries/`, never
`resources/`, and inside `resources/` only the ResourceManager's hosting module and an area's
`<Area>.ResourceProvider` may reference it. The fabric areas meet through `$ref` values in the
resource document, never through a type reference. The rules are in
[`.claude/rules/fabric.md`](../.claude/rules/fabric.md) and are enforced by the build.

The project map below shows what references what. The fabric root references no area; each area
references only the root; the in-process platform references all three areas.

```mermaid
flowchart LR
    Root["Assimalign.Cohesion.Fabric — root"]
    Workloads["Assimalign.Cohesion.Workloads — area"] --> Root
    Networking["Assimalign.Cohesion.Networking — area"] --> Root
    Storage["Assimalign.Cohesion.Storage — area"] --> Root
    InProcess["Assimalign.Cohesion.Fabric.InProcess — platform"] --> Workloads
    InProcess --> Networking
    InProcess --> Storage
    Workloads -.->|"COHFAB001 ✗"| Networking
```

The dotted edge is one that COHFAB001 rejects: a fabric area may not reference another fabric area.

| Project | Role | References |
| --- | --- | --- |
| [`Assimalign.Cohesion.Fabric`](Fabric/Assimalign.Cohesion.Fabric/docs/OVERVIEW.md) | Root contracts, AppHost builder, authorization, runner seam | Nothing |
| [`Assimalign.Cohesion.Workloads`](Workloads/Assimalign.Cohesion.Workloads/docs/OVERVIEW.md) | Workload spec, driver contract, capabilities, workload authoring | Fabric root |
| [`Assimalign.Cohesion.Networking`](Networking/Assimalign.Cohesion.Networking/docs/OVERVIEW.md) | Exposure spec and networking authoring | Fabric root |
| [`Assimalign.Cohesion.Storage`](Storage/Assimalign.Cohesion.Storage/docs/OVERVIEW.md) | Volume spec and volume authoring | Fabric root |
| [`Assimalign.Cohesion.Fabric.InProcess`](InProcess/Assimalign.Cohesion.Fabric.InProcess/docs/OVERVIEW.md) | In-process platform, target, section, and workload block | The three areas |

Out-of-process platforms (`Fabric.<Platform>` contract packages and `Fabric.<Platform>.Drivers`)
live in `cohesion-platforms`; `fabric/` holds no platform client (rule F2).
