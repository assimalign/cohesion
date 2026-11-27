# Assimalign.Cohesion.Fabric.Programs Design

## Program declarations

`IProgramProject<TResource>` constrains the project type accepted by each typed program verb.
`IProgramDeclaration` gives the section a way to assign the selected project.
`ProgramDeclaration` forwards that contract to its protected project hook. Providers derive
from `ProgramDeclaration` and `TierDeclaration` and select the hatch that exposes their supported
settings. Concrete hatches and mounts support target-typed initialization.

Programs owns `ProgramDescriptor`, `ProgramPrivileges`, `Size`, `Scale`, `WorkloadClass`, and the port
types `ProgramPortDescriptor`, `PortProtocol`, `ProgramPortExposure`, and `PortName`. `ProgramDescriptor`
implements `IResourceDeclarationInitializer`. It validates platform requirements before the declaration runs and
initializes the program's declared facts. `ProgramDeclaration` and provider hooks validate
the source, settings, sizing, and port conflicts. At completion Programs claims the physical
name within the application and renders the class or composite label. Platform options on a tier
receive its descriptor through `PlatformOptionsContext`.

`IProgramResource` describes a single-program resource; `PhysicalResource` implements `IResource` and `INetworkEndpointResource` directly.
`PhysicalResource` covers single programs and composites. `ProgramResource.Ports` holds
the effective ports for a single program, including hatch ports. Fabric.Networking.ResourceProvider uses those ports
and checks typed `PortName` ownership. Providers and platforms call `GetScale` on
`IResourceDeclarationContext` or `ResourceIdentity` and `GetProgramDescriptor` on
`PlatformOptionsContext` to read program facts. Method names keep the `Scale` property lookup on the AppHost surface unchanged.
`ProgramPort` describes a port declared by an AppHost. Fabric.Workloads.ResourceModel owns the stored
`WorkloadPort` record and its `WorkloadPortProtocol` enum.
Mounts use Fabric's `VolumeResource` handle.

## Provider and platform authoring

Providers create a sealed `ProgramSection` with `CreateProgramSection<TDeclaration, TResource>`
on `IFabricApplicationResourceCollection`. `ProgramPortDescriptor.Create` converts an AppHost-added
`ProgramPort` to a descriptor with `ProgramPortExposure.WhenNamed`. Read settings through
`IDeclarationMap<SettingValue>` and `IDeclaredValue<string>`, and seal a program or tier hatch through
`IPlatformOptionsCollection`. Composite providers read explicitly supplied tier values through
`ProgramPlatformExtensions.GetDeclaredSize` and `GetDeclaredHatch`.

## Family map

Fabric depends on Fabric.ResourceModel. Fabric.Programs and Fabric.Hosting each depend on Fabric.
Fabric.Workloads.ResourceProvider and Fabric.Networking.ResourceProvider reference Fabric.Programs.
The [fabric project map](../../../README.md) shows the complete set of references.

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
