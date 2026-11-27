# Assimalign.Cohesion.Fabric Design

## Design intent

Fabric defines the contracts that an AppHost, a resource provider, and a platform use to
record declarations before the application runs. Declarations and authorization share one
assembly because `ResourceDeclaration` carries `Lock` and `RoleAssignments` directly.

## Declaration lifecycle

`ResourceSection` offers an initializer and a synchronous callback overload. The shared
AppHost declarations, handles, and sections use `Assimalign.Cohesion.Fabric`.
Area sections declare resources through `IFabricApplicationResourceCollection.Declare`. Provider
hooks validate references and record declaration facts. `DeclarationCallback` accepts the initializer or
runs the callback, then closes the declaration.

`IResource` defines the handle contract. Providers
derive from `Resource`, `FabricResource` or `VolumeResource` and use those bases in the
declaration signatures. `Declaration` implements `IDeclaration`, and `ResourceDeclaration`
implements the common access controls on `IResourceDeclaration`. `BindableDeclaration`
adds binding grants to the declarations that support them. Concrete initializer types
and value conversions remain part of the declaration syntax.

`FabricApplicationResourceCollection` implements `IFabricApplicationResourceCollection` and owns
the registered resources, pending declarations, and name and port claims. It creates the internal
declaration context, which reaches providers and platforms as `IResourceDeclarationContext`.
The collection uses the application name, targets, and authorization section supplied by the derived
builder to validate declarations. It provides protected factories for the environment and authorization
sections and gives Hosting formatted declaration snapshots.

An environment application depends on `AppHostProject`. Volumes use `ByteSize`.
`IFabricApplicationResourceCollection.Declare` takes a resource type, name, declaration, and optional
`IResourceDeclarationInitializer` hook. A `FabricApplicationTargetSection` also supplies the target and whether
it can satisfy elevated requirements. The hook runs before the declaration validates its settings.
A declaration can register a completion hook to validate the result and supply its description
label. `PlatformOptionsCollection` stores one options object per target. Platform packages can derive
from `PlatformOptions` and override `OnDeclare` to validate or report their settings. They receive the
target, location, and any declaration data in `PlatformOptionsContext`.

`ResourceIdentity` carries the address, owning application, target restriction, and provider tags. The runner receives the
application identity, command, platforms, and resource identities with their formatted
descriptions through `FabricApplicationDefinition`.

## Provider and platform authoring

`IFabricApplicationResourceCollection` is implemented explicitly by
`FabricApplicationResourceCollection` and `FabricApplicationTargetSection`. Its `Declare` and
`CreateResourceSection` methods preserve the scope of the section. Cast an `ExternalApplication`
to `IExternalApplicationResourceCollection` for `Reference` and `CreateExternalResourceSection`.
The section factories supply the scope required by the internal constructors. A generated project
catalog can return an `AppHostProject` using a private derived type with the project's path.

Use `IDeclarationMap<T>.Freeze` and `Entries` for a `DeclarationMap<T>`, including `Settings`.
Validate a supplied map with `FabricDeclarationException.ThrowIfNullDeclarationMember` before
freezing it. `IPlatformOptionsCollection.SetPlatformOptions` attaches the options and
`SealPlatformOptions` closes the collection. `IDeclaredValue<T>` gives providers the value, source,
and formatted description of a `PortableValue<T>` or `SettingValue`. `IDeclaredReference` gives
providers the reference and optional source of an `Output<T>` or `Parameter`. Platforms
publish targets with `FabricApplicationTarget.Create` and read `ByteSize.Bytes` when
validation needs to compare byte counts.

## Authorization lifecycle

`AuthorizationSection` creates one opaque owner token per application collection and accepts a `RoleDefinition`. A custom role captures that
token and its application name. The root checks ownership, duplicate assignments, and resource
eligibility as the AppHost declares them. Build checks that application assignments reach declared
resources. The ResourceManager decides whether the deploy sender can grant the resolved rights.

The constructor and formatter for `CustomRole`, the reserved-name check on `PredefinedRole`,
and the assignment checks are internal. The runner can enumerate the resulting role descriptions
through `FabricApplicationDefinition`.

`PredefinedRole` exposes `Owner`, `Contributor`, `Reader`, and `Operator`. Each provider supplies
area-prefixed static extension members on `PredefinedRole` or `Permission` from its own package.
For example, `PredefinedRole.WorkloadsOperator` uses `PredefinedRole.Create(area, name)` to form
`Cohesion.Workloads Operator`. `Permission.NetworkingGatewayRead` uses
`Permission.Create(type, name, isSensitive)` to join the resource type and catalog path with `/`.
The permission factory defaults `isSensitive` to `false`.

## Errors and AOT

Assignable declaration properties expose only a setter or init accessor. AppHosts write lists with
collection expressions and maps with indexer initializers. Unsupported spellings produce ordinary
compiler errors. A fabric analyzer will restore the tailored messages.

`DeclarationName` and `DeclarationHostName` hold the name grammars. The shared declaration
checks throw `FabricDeclarationException`, derived from the Fabric root `FabricException`, with
messages from `Properties/ErrorMessages.resx`. This includes the guidance for explicitly assigning
null to a declaration member. `DeclarationTextMarker` encodes rendered references so the literal
check can identify them. Callbacks and typed provider hooks run directly. Roles and permissions are
values compared by name.

## Open points

An AppHost can target a name that no registered platform serves, and the built-in runner does not check for platform coverage.
An AppHost can also build a predefined role or a permission with `PredefinedRole.Create` or `Permission.Create`: Build refuses one whose area or type the application does not declare, but accepts an unknown role or permission name inside a declared area or type, and nothing checks either against what a provider ships.

## Family map

Fabric depends on Fabric.ResourceModel. Fabric.Programs and Fabric.Hosting each depend on Fabric.
Fabric.Storage.ResourceProvider uses Fabric directly. The Workloads and Networking providers reach it
through Fabric.Programs. See the [fabric project map](../../../README.md) for the area packages
and the InProcess platform.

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

The AppHost references [Fabric.ResourceModel](../../Assimalign.Cohesion.Fabric.ResourceModel/docs/DESIGN.md#area-driver-registration), which owns the platform registry and driver registration contracts.
