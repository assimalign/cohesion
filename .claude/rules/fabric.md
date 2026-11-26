# Fabric (`fabric/**`)

`fabric/` is the application model's root: the resource envelope, `$ref`, the fault, provider,
and platform contracts, plus the AppHost family (`fabric/Fabric/`), the fabric areas (`fabric/Workloads/`,
`fabric/Networking/`, `fabric/Storage/`), and the in-process platform (`fabric/InProcess/`). The
v2 application model design is approved, including decisions 2, 4, and 9 in §15. Read
`fabric/README.md` and the project's `docs/DESIGN.md` before changing a fabric project.

## Layout

```
fabric/
├── Directory.Build.props / .targets      same defaults as libraries/ (AOT, net10.0)
├── Fabric/
│   ├── Assimalign.Cohesion.Fabric.ResourceModel/  shared resource model
│   ├── Assimalign.Cohesion.Fabric/            AppHost declarations and authorization
│   ├── Assimalign.Cohesion.Fabric.Hosting/    AppHost composition
│   └── Assimalign.Cohesion.Fabric.Programs/   program vocabulary
├── Workloads/Assimalign.Cohesion.Workloads/
├── Workloads/Assimalign.Cohesion.Workloads.ResourceModel/
├── Networking/Assimalign.Cohesion.Networking/
├── Networking/Assimalign.Cohesion.Networking.ResourceModel/
├── Storage/Assimalign.Cohesion.Storage/
├── Storage/Assimalign.Cohesion.Storage.ResourceModel/
└── InProcess/Assimalign.Cohesion.Fabric.InProcess/
```

Fabric references Fabric.ResourceModel and owns AppHost declarations, role definitions, assignments, and locks.

Each project has `{src,tests,docs}` like a library, resolves by name through
`CohesionProjectReference` and `CohesionSharedSource` (both index `fabric\**`), and is built by
its own `.github/workflows/fabric-<name>.yml` and listed in `scripts/modules/CohesionPackaging.psm1`.

## Rules

| Rule | Says | Enforced by |
| --- | --- | --- |
| **F1** | `fabric/` never references `resources/`; it may reference `libraries/` | **COHLIB001**, whose scope includes `fabric/**` |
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

- **COHFAB001** treats every folder under `fabric/` as an area except `Fabric/` (the resource model, root,
  Programs, and Hosting, which reference no area) and `InProcess/` (a platform,
  which implements all of them). A new platform folder under `fabric/` needs the same carve-out
  in the rule.
- **COHFAB002** enforces three boundaries. Fabric.ResourceModel cannot reference any fabric/ project.
  Each area ResourceModel can reference only Fabric.ResourceModel within fabric/. Projects in
  fabric/Fabric/ cannot reference another fabric/ folder. The same boundaries apply to the
  resolved assembly closure, including package and HintPath references.
- **COHFAB003** allows only `Assimalign.Cohesion.Fabric.Hosting` under `fabric/` to resolve
  `Assimalign.Cohesion.Hosting`, `Assimalign.Cohesion.Hosting.*`, or
  `Assimalign.Cohesion.DependencyInjection`. It also bars shipped fabric projects from referencing
  `Assimalign.Cohesion.Fabric.Hosting`. Both clauses apply to the project-reference graph and the
  resolved assembly closure.
- **COHRES005** also exempts the ResourceManager area's own framework producers by exact identity,
  because its runtime framework carries `ResourceManager.Hosting` and with it the fabric closure.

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
