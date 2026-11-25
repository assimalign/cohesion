# Assimalign.Cohesion.Fabric.Programs Design

## Program declarations

`IProject<TResource>` constrains the project type accepted by each typed program verb.
`IProjectDeclaration` gives the section a way to assign the selected project. Providers derive
from `ProgramDeclaration` and `TierDeclaration` and select the hatch that exposes their supported
settings. Concrete hatches and mounts support target-typed initialization.

Programs owns `Predefined`, `PlatformNeeds`, `Size`, `Scale`, `WorkloadClass`, and the port
types `ResourcePort`, `PortProtocol`, `PortExposure`, and `PortName`. `Predefined` implements
Authoring's defaults hook. It validates platform requirements before the declaration runs and
initializes the program's declared facts. `ProgramDeclaration` and provider hooks validate
the source, settings, sizing, and port conflicts. At completion Programs claims the physical
name within the application and renders the class or composite label. Tier blocks receive the
tier's defaults at their attachment site.

`PhysicalResource` covers single programs and composites. `ProgramResource.Ports` holds
the effective ports for a single program, including hatch ports. Networking uses those ports
and checks typed `PortName` ownership. Programs supplies extension properties on
`DeclarationContext`, `ResourceIdentity`, and `BlockSite` for providers and platforms that
read scale or program defaults. The platform readbacks use the Fabric contract namespace
so their names do not affect AppHost compiler diagnostics. `WorkloadPort` serves both
the AppHost declaration and the workload wire spec. Mounts use Authoring's `VolumeResource` handle.

## Family map

Authorization builds on Fabric. Authoring builds on both. Programs and Hosting independently build
on Authoring.

| Assembly | Role |
| --- | --- |
| Assimalign.Cohesion.Fabric.ResourceModel | Wire and runtime contracts shared with providers and platforms |
| Assimalign.Cohesion.Fabric.Authorization | Roles, permissions, principals, role assignments, resource locks and role checks |
| Assimalign.Cohesion.Fabric.Authoring | AppHost contracts, declarations, and the authorization section |
| Assimalign.Cohesion.Fabric.Programs | Project-backed declarations and workload hatches |
| Assimalign.Cohesion.Fabric.Hosting | AppHost composition, configuration, logging, and command execution |

The arrows show the family references.

```mermaid
flowchart LR
    Hosting["Fabric.Hosting"] --> Authoring["Fabric.Authoring"]
    Programs["Fabric.Programs"] --> Authoring
    Authoring --> Authorization["Fabric.Authorization"]
    Authoring --> Root["Assimalign.Cohesion.Fabric.ResourceModel"]
    Authorization --> Root
```
