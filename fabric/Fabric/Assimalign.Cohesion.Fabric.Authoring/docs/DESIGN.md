# Assimalign.Cohesion.Fabric.Authoring Design

## Declaration boundaries

`ResourceSection` offers an initializer and a synchronous callback overload. AppHost
declarations, handles, and sections share the `Assimalign.Cohesion.Fabric.Providers` namespace.
The scope exposes the declaration operation through `IResourceScope.Declare`. Hidden provider
hooks validate references and record declaration facts without exposing assignable values.

An environment application depends on `AppHostProject`. Volumes use `ByteSize`.
`IResourceScope.Declare` takes a resource type, name, declaration, and optional
`IResourceDeclarationDefaults` hook. A platform section also supplies its platform and whether
it can satisfy elevated requirements. The hook runs before the declaration validates its settings.
A declaration can register a completion hook to validate the result and supply its description
label. Platform blocks can carry declaration-specific data through `BlockSite`.

`ResourceIdentity` carries the address, scope, and provider tags. The runner receives the
application identity, command, platforms, and resource identities with their formatted
descriptions through `FabricApplicationDefinition`.

## Family map

Authorization builds on Fabric.ResourceModel. Authoring builds on both. Programs and Hosting independently build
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
