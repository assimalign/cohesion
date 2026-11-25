# Assimalign.Cohesion.Fabric.Authoring Design

## Declaration boundaries

`ResourceSection` offers an initializer and a synchronous callback overload. AppHost
declarations, handles, and sections share the `Assimalign.Cohesion.Fabric.Providers` namespace.
The scope exposes the declaration operation through `IResourceScope.Declare`. Hidden provider
hooks validate references and record declaration facts without exposing assignable values.

An environment application depends on `AppHostProject`. Volumes use `ByteSize`. The declaration
context owns the typed defaults, effective ports, class, size, and scale that provider and platform
hooks consume. The runner receives the application identity, command, platforms, and declared
resource identities through `FabricApplicationDefinition`.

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
