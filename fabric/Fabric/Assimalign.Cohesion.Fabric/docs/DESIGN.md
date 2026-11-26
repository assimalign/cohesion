# Assimalign.Cohesion.Fabric Design

## Design intent

Fabric defines the contracts that an AppHost, a resource provider, and a platform use to
record declarations before the application runs. Declarations and authorization share one
assembly because `ResourceDeclaration` carries `Lock` and `RoleAssignments` directly.

## Declaration lifecycle

`ResourceSection` offers an initializer and a synchronous callback overload. The shared
AppHost declarations, handles, and sections use `Assimalign.Cohesion.Fabric`.
The scope exposes the declaration operation through `IResourceScope.Declare`. Hidden provider
hooks validate references and record declaration facts without exposing assignable values.

`IResource`, `IFabricResource` and `IVolumeResource` define the handle contracts. Providers
derive from `Resource`, `FabricResource` or `VolumeResource` and use those bases in the
authoring signatures. `CallbackOptions` implements `IDeclaration`, and `ResourceDeclaration`
implements the common access controls on `IResourceDeclaration`. `BindableDeclaration`
adds binding grants to the declarations that support them. Concrete initializer types
and value conversions remain part of the authoring syntax.

`FabricApplicationBuilderBase` owns the registration and validation state. It creates the
internal declaration context, which reaches providers and platforms as
`IResourceDeclarationContext`. The base also creates the environment and authorization
sections and supplies Hosting with formatted declaration snapshots.

An environment application depends on `AppHostProject`. Volumes use `ByteSize`.
`IResourceScope.Declare` takes a resource type, name, declaration, and optional
`IResourceDeclarationDefaults` hook. A platform section also supplies its platform and whether
it can satisfy elevated requirements. The hook runs before the declaration validates its settings.
A declaration can register a completion hook to validate the result and supply its description
label. Platform blocks can carry declaration-specific data through `BlockSite`.
Platform authors can derive from `PlatformBlock` and override `OnDeclare` when a block
needs to validate or report its settings.

`ResourceIdentity` carries the address, scope, and provider tags. The runner receives the
application identity, command, platforms, and resource identities with their formatted
descriptions through `FabricApplicationDefinition`.

## Authorization lifecycle

`AuthorizationSection` creates one opaque owner token per builder. A custom role captures that
token and its application name. The root checks ownership, duplicate assignments, and resource
scope as the AppHost declares them. Build checks that application assignments reach declared
resources. The ResourceManager decides whether the deploy sender can grant the resolved rights.

The constructor and formatter for `CustomRole`, the name check on `Roles`, and the assignment
checks are internal. The runner can enumerate the resulting role descriptions through
`FabricApplicationDefinition`. Each area supplies its role and permission groups in its own
package until provider catalogs can generate them.

## Errors and AOT

Declaration refusals use the shared `Properties/ErrorMessages.resx`. Callbacks and typed provider
hooks run directly. Roles and permissions are values compared by name.

## Family map

Fabric depends on Fabric.ResourceModel. Fabric.Programs and Fabric.Hosting each depend on Fabric.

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
