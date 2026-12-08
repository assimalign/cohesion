# Assimalign.Cohesion.Fabric.Programs Design

> **Status, 2026-12-07.** Parts of this document describe the removed AppHost surface. The code they describe is kept under `Compile Remove` as reference and is not built. `fabric/README.md` lists what ships.

## Typed program resources

`ProgramResource` supplies the common desired state for a project-backed Fabric resource. It carries the project path and assembly name alongside the resource ID, category, and bindings. Programs depends on base Fabric. Web adds its own desired settings by deriving from `ProgramResource`.

AppHost sections use `IProgramProject<TResource>` to select a project and queue the resource configuration with the application builder. The AppHost supplies a typed project descriptor that reads that metadata. The manifest carries the project metadata as data.

## Earlier declaration scaffold

The following sections describe the earlier program declaration, port, and workload types retained in this folder.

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
the effective ports for a single program, including hatch ports. Fabric.ResourceManager.Networking uses those ports
and checks typed `PortName` ownership. Providers and platforms call `GetScale` on
`IResourceDeclarationContext` or `ResourceIdentity` and `GetProgramDescriptor` on
`PlatformOptionsContext` to read program facts. Method names keep the `Scale` property lookup on the AppHost surface unchanged.
`ProgramPort` describes a port declared by an AppHost. Fabric.Workloads owns the stored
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

Fabric.Programs depends on Fabric. Fabric.Workloads, Fabric.Web and Fabric.ResourceManager.Web reference Fabric.Programs.
The [fabric project map](../../../README.md) shows the complete set of references.

| Assembly | Role |
| --- | --- |
| Assimalign.Cohesion.Fabric | Shared resource model |
| Assimalign.Cohesion.Fabric.Programs | Project-backed declarations and workload hatches |

The arrows show the direct references among the Fabric projects.

```mermaid
flowchart LR
    Programs["Fabric.Programs"] --> Fabric["Assimalign.Cohesion.Fabric"]
    Workloads["Fabric.Workloads"] --> Programs
    Web["Fabric.Web"] --> Programs
```
