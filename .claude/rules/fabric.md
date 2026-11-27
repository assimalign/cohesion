# Fabric (`fabric/**`)

`fabric/` is the application model's root: the resource envelope, `$ref`, the fault, provider,
and platform contracts, plus the AppHost family (`fabric/Core/`), the fabric areas (`fabric/Workloads/`,
`fabric/Networking/`, `fabric/Storage/`), and the in-process platform (`fabric/InProcess/`). The
v2 application model design is approved, including decisions 2, 4, and 9 in §15. Read
`fabric/README.md` and the project's `docs/DESIGN.md` before changing a fabric project.

## Layout

```
fabric/
├── Directory.Build.props / .targets      same defaults as libraries/ (AOT, net10.0)
├── Core/
│   ├── Assimalign.Cohesion.Fabric.ResourceModel/  shared resource model
│   ├── Assimalign.Cohesion.Fabric/            AppHost declarations and authorization
│   ├── Assimalign.Cohesion.Fabric.Hosting/    AppHost composition
│   └── Assimalign.Cohesion.Fabric.Programs/   program vocabulary
├── Workloads/Assimalign.Cohesion.Fabric.Workloads.ResourceModel/
├── Workloads/Assimalign.Cohesion.Fabric.Workloads.ResourceProvider/
├── Networking/Assimalign.Cohesion.Fabric.Networking.ResourceModel/
├── Networking/Assimalign.Cohesion.Fabric.Networking.ResourceProvider/
├── Storage/Assimalign.Cohesion.Fabric.Storage.ResourceModel/
├── Storage/Assimalign.Cohesion.Fabric.Storage.ResourceProvider/
└── InProcess/Assimalign.Cohesion.Fabric.InProcess/
```

Fabric references Fabric.ResourceModel and owns AppHost declarations, role definitions, assignments, and locks.
Each area's ResourceModel owns the stored spec and runtime vocabulary. Its ResourceProvider owns the
AppHost section, declarations, handles, roles, permissions, and extensions. The Workloads and
Networking providers reference their own ResourceModel and Fabric.Programs. The Storage provider
references its own ResourceModel and Fabric. InProcess references all three providers and
Fabric.Workloads.ResourceModel.

Each project has `{src,tests,docs}` like a library, resolves by name through
`CohesionProjectReference` and `CohesionSharedSource` (both index `fabric\**`), and appears in
`scripts/modules/CohesionPackaging.psm1`. Each `.github/workflows/fabric-<area>.yml` builds and
tests both projects in its area.

## Rules

| Rule | Says | Enforced by |
| --- | --- | --- |
| **F1** | `fabric/` never references `resources/`; it may reference `libraries/` | **COHLIB001**, which includes `fabric/**` |
| **F2** | `fabric/` holds no platform client and no out-of-process driver; only the in-process platform | Review |
| **F3** | Inside `resources/`, only `Assimalign.Cohesion.ResourceManager.Hosting` and an area's `Assimalign.Cohesion.<Area>.ResourceProvider` may resolve a `fabric/**` assembly | **COHRES005** |
| **F4** | Fabric areas do not reference each other; they meet through `$ref` | **COHFAB001** |
| **F5** | A platform contract package never references a platform client | `cohesion-platforms` (not yet written) |
| **F6** | The shared and area resource models sit below AppHost composition and platforms. The Fabric family has no dependency on other fabric folders | **COHFAB002** |
| **F7** | Within `fabric/`, only Fabric.Hosting may depend on shared Hosting, Hosting.* or DependencyInjection. Shipped fabric projects cannot depend on Fabric.Hosting | **COHFAB003** |
| — | An `<Area>.ResourceProvider` resolves no `Hosting*` assembly and not its own area root | **COHRES006** (area root); COHRES001 and COHRES004 already refuse hosting assemblies to it |

All are in `build/Targets/Build.Rules.targets` and check two layers: the project-reference graph
by the referenced project's path, then the resolved assembly closure by name, which catches a
package-delivered or `HintPath` copy. Harness folders (`tests`, `examples`, `samples`, `fixtures`)
are exempt. None has an opt-out property.

- **COHFAB001** treats every folder under `fabric/` as an area except `Core/` (the resource model, root,
  Programs, and Hosting, which reference no area) and `InProcess/` (a platform,
  which implements all of them). The ResourceModel and ResourceProvider in one folder share the
  same area identity. An area provider may reference its own ResourceModel. A new platform folder
  under `fabric/` needs the same carve-out in the rule.
- **COHFAB002** enforces three boundaries. Fabric.ResourceModel cannot reference any fabric/ project.
  Each area ResourceModel can reference only Fabric.ResourceModel within fabric/. Projects in
  fabric/Core/ cannot reference another fabric/ folder. The same boundaries apply to the
  resolved assembly closure, including package and HintPath references.
- **COHFAB003** allows only `Assimalign.Cohesion.Fabric.Hosting` under `fabric/` to resolve
  `Assimalign.Cohesion.Hosting`, `Assimalign.Cohesion.Hosting.*`, or
  `Assimalign.Cohesion.DependencyInjection`. It also bars shipped fabric projects from referencing
  `Assimalign.Cohesion.Fabric.Hosting`. Both clauses apply to the project-reference graph and the
  resolved assembly closure.
- **COHRES005** also exempts the ResourceManager area's own framework producers by exact identity,
  because its runtime framework carries `ResourceManager.Hosting` and with it the fabric closure.

## Declaration glossary

| Term | Use in Fabric |
| --- | --- |
| Application target | `FabricApplicationTarget` identifies a platform selected by the application. `Platforms` supplies targets. `FabricApplicationTargetSection` declares resources for one target. |
| Resource collection | `IFabricApplicationResourceCollection` registers declarations and creates typed sections in the application or target scope. |
| Network endpoint resource | `INetworkEndpointResource` identifies a resource that can participate in networking declarations. |
| Platform options | `IPlatformOptions` and `PlatformOptions` define the platform hook. Name concrete types `<Platform><Kind>Options`, such as `InProcessWorkloadOptions`. |
| Platform options collection and context | `PlatformOptionsCollection` holds one options object per target. `PlatformOptionsContext` carries the target, location, and declaration data used to apply the options. |
| External application and resource section | `ExternalApplication`, `ExternalResourceSection<T>`, and `External<Area>Section` provide typed references to resources in another application. |
| Declaration and initializer | `Declaration` implements `IDeclaration`. `DeclarationCallback` applies an object or synchronous callback. An `IResourceDeclarationInitializer` supplies initial facts before resource validation. |
| Program descriptor | `ProgramDescriptor` holds fixed program facts, including `ProgramPrivileges` and `ProgramPortDescriptor` entries with a `ProgramPortExposure`. An AppHost adds a `ProgramPort`, and the workload wire contract stores a `WorkloadPort`. |
| Declaration collections | `IDeclarationMap<T>` reads and freezes `DeclarationMap<T>` and `Settings`. `DeclarationListFactory.Create` supports list collection expressions. |
| Refusals and declaration names | Shared declaration checks throw `FabricDeclarationException`. `DeclarationName` and `DeclarationHostName` validate the two declaration grammars. `Assimalign.Cohesion.SourceGeneration.Fabric` reports `COHFAB101`–`COHFAB104` alongside compiler errors for unsupported AppHost spellings. |

The Fabric root keeps interfaces in `Abstractions/`, the target and guided options in `Platforms/`,
declarations and provider hooks in `Declarations/`, and maps and factories in `Collections/`.
Declaration refusals belong in `Exceptions/` and name grammars in `ValueObjects/`.
Use `<Area>FabricApplicationExtensions` for section extensions and
`<Area>AuthorizationExtensions` for static extensions on `PredefinedRole` and `Permission`.
Prefix each authorization member with its area, as in `PredefinedRole.WorkloadsOperator` and
`Permission.NetworkingGatewayRead`. Providers create the values with `PredefinedRole.Create`
and `Permission.Create`.

## Provider and platform authoring

- Use `IFabricApplicationResourceCollection.Declare` or `CreateResourceSection` for the application
  or a target section. Fabric.Programs adds `CreateProgramSection<TDeclaration, TResource>` on
  the same interface. Use `IExternalApplicationResourceCollection.Reference` or
  `CreateExternalResourceSection` for lookups in another application.
- Cast to `IDeclarationMap<T>` to call `Freeze` and `Entries`, and to
  `IPlatformOptionsCollection` to call `SetPlatformOptions` and `SealPlatformOptions`.
  `IDeclaredValue<T>` exposes `Value`, `Source`, and `Describe` on portable and setting values.
  `IDeclaredReference` exposes `Ref` and `Source` on outputs and parameters.
- Platform packages publish a named target using `FabricApplicationTarget.Create`.
  Generated project catalogs expose their private `AppHostProject` derivatives through
  properties typed as `AppHostProject`. Use `ProgramPortDescriptor.Create` for an AppHost-added
  program port and read `ByteSize.Bytes` when platform validation needs a byte count.
- State provider contracts through explicit interface implementations on write-only declarations
  and handles. Keep protected hooks available to derived types. Fabric does not use
  `EditorBrowsableAttribute`.

## Code rules specific to fabric

- **Unknown fields are fatal.** Every JSON contract is a source-generated `JsonSerializerContext`
  with `UnmappedMemberHandling = Disallow`, camelCase names, and string enums. A fabric area ships
  its own context for its spec types.
- **A `$ref` is structural.** Spec values that may point at another resource are `FabricRef` or
  `FabricValue<T>`, never a string the ResourceManager interpolates. A literal platform object
  name is refused where a reference belongs.
- **Specs grow; contracts stay small.** Spec types (`WorkloadSpec`, `ExposureSpec`, `VolumeSpec`)
  are init-property records so portable fields can be added. Driver and provider contracts
  (`IFabricResourceProvider`, `IWorkloadDriver<T>`, `IFabricPlatform`, `IFabricPlatformRegistry`)
  are a cross-repository API that `cohesion-platforms` pins. Providers can use the guided
  `FabricResourceProvider` base. Platforms register typed options readers through `AddOptionsReader`.
- **Platforms add reasons, never fault codes.** `FaultCode` is closed.
- **Identity is the uid.** Store an edge by `ResourceUid`, never by `ResourceId`.
- **Build what the current step of the build-out asks for.** A piece a later step brings stays
  absent rather than guessed, and the project's `docs/DESIGN.md` says that it is absent and what brings it.
- The Fabric root and Programs use `Assimalign.Cohesion.Fabric`. The concrete AppHost builder,
  application, and context use `Assimalign.Cohesion.Fabric.Hosting`. Area and InProcess AppHost
  types use `Assimalign.Cohesion.Fabric.Providers`. Resource models and InProcess runtime types
  use their assembly namespaces. See the [namespace rule](general-rules.md).
- Each ResourceModel owns its wire enums. Networking and Storage ResourceProviders own their
  AppHost enums and map them to the stored enums for the emit stage.
