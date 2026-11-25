# Assimalign.Cohesion.Fabric.Programs Design

## Program declarations

`IProject<TResource>` constrains the project type accepted by each typed program verb.
`IProjectDeclaration` gives the section a way to assign the selected project. Providers derive
from `ProgramDeclaration` and `TierDeclaration` and select the hatch that exposes their supported
settings. Concrete hatches and mounts support target-typed initialization.

`PhysicalResource` covers single programs and composites. `ProgramResource` gives a single
program typed access to its effective ports. `WorkloadPort` serves both the AppHost declaration
and the workload wire spec. Mounts use Authoring's `VolumeResource` handle.

## Family map

Authoring builds on Fabric. Programs and Hosting independently build on Authoring.

| Assembly | Role |
| --- | --- |
| Assimalign.Cohesion.Fabric | Wire and runtime contracts shared with providers and platforms |
| Assimalign.Cohesion.Fabric.Authoring | AppHost contracts, declarations, and authorization |
| Assimalign.Cohesion.Fabric.Programs | Project-backed declarations and workload hatches |
| Assimalign.Cohesion.Fabric.Hosting | AppHost composition and command execution |

The arrows show the family references.

```mermaid
flowchart LR
    Hosting["Fabric.Hosting"] --> Authoring["Fabric.Authoring"]
    Programs["Fabric.Programs"] --> Authoring
    Authoring --> Root["Assimalign.Cohesion.Fabric"]
```
