# Assimalign.Cohesion.Workloads Design

## Design intent

The local environment, and portability in general, exist because a few things can be said once
and run anywhere: what to run, ports, replicas, settings, probes. This area is that small portable
core for workloads, plus the contract a platform implements to run one. Everything else about a
workload can be supplied as a typed block under `spec.platforms.<platform>`. The area also
owns the AppHost entry points for low-level workload declarations. Fabric.Programs supplies
predefined program declarations, sizing, scale, placement classes, ports, and hatches.

## Validation flow

The diagram shows the contract's validation and driver sequence. Capability checks evaluate
the spec for a selected platform and environment policy. A runtime can then use the driver's
pure `Validate`, live `PreflightAsync` before the first apply, and `ReconcileAsync` to observe
the result. AppHost declaration checks run earlier, when a declaration is added.

```mermaid
flowchart TD
    Spec["WorkloadSpec"] --> Check["WorkloadCapabilities.Check"]
    Check --> Validate["IWorkloadDriver.Validate, pure"]
    Validate --> Preflight["IWorkloadDriver.PreflightAsync, live"]
    Preflight --> Reconcile["IWorkloadDriver.ReconcileAsync"]
    Reconcile --> Observation["WorkloadObservation with faults"]
```

## Decisions

- **Capabilities make degradation loud.** Every portable field resolves to Native, Emulated, or
  Unsupported. Unsupported is always an error. Emulated is an error unless the environment's
  policy allows emulation, and a warning when it does. A value limit is a capability too:
  `MaxReplicas`.
- **The spec grows; the driver contract does not.** `WorkloadSpec` uses init properties, so a field
  can be added. `IWorkloadDriver<T>` is pinned across repositories by `cohesion-platforms`, so it
  stays small. A T1 field moves into the spec once two drivers implement it natively.
- **Mounts reach Storage by `$ref`.** `WorkloadMount.Volume` is a `FabricRef`, so the area does
  not reference Storage (rule F4).
- **A source names exactly one of a program or an image.** The factories enforce it; a source read
  from JSON can break it, and `Check` reports `WorkloadSourceAmbiguous`. A program source may
  also name its tier. Omitting the tier selects the program's primary entry.
- **Revision and workload-hash logic stays in the driver.** Deciding create, update, or nothing is
  each platform's business (today's platform rule 3), not this contract's.

## AppHost declarations

- **One import for the authoring vocabulary.** `WorkloadsSection`, `ExistingWorkloadsSection`,
  `Workload`, `WorkloadDeclaration`, `ProgramDeclaration`, `Mount`, the hatch types, and the
  workload authorization catalogs live in `Assimalign.Cohesion.Fabric.Providers`. AppHosts get
  their extensions through the same import as the fabric builder. The driver, spec, and capability
  contracts retain the assembly's namespace under the
  [namespace rule](../../../../.claude/rules/general-rules.md#every-project-pins-its-rootnamespace-and-code-declares-it).
- **Typed sections, handles, and initializers.** Concrete sections and handles expose the
  verbs and outputs specific to workloads. Concrete declarations, hatches, mounts, and ports
  support target-typed construction. This is the authoring exception to interface-first.
  Predefined program providers derive from `ProgramDeclaration` and `TierDeclaration` and
  select the hatch that exposes the settings their type allows. Hidden provider hooks include
  the protected `DeclaredSize` and `DeclaredHatch` accessors on `TierDeclaration`. The low-level
  declaration's hidden `Storage` and `OperableSettings` members are compiler-error diagnostics.
- **Two overloads per source.** `AddWorkload<TProject>(name, declaration)` and
  `AddWorkload<TProject>(name, configure)` use a project marker implementing
  `IProject<Workload>`. `AddWorkload(name, declaration)` and
  `AddWorkload(name, image, configure)` use an image. Both callbacks are optional and synchronous.
  Each form funnels into the same scope declaration checks.
- **One workload port type.** The authoring `WorkloadPort` replaces the old spec-only type.
  `WorkloadSpec.Ports` and its JSON context use that class, which validates the name and port
  number at construction and keeps the wire key `port` for `Number`.
- **Types catch shape errors and the line checks meaning.** The compiler rejects a project
  marker for another resource type, a non-volume mount target, and hatch properties owned by
  the predefined type. The declaration call checks program versus image, stateful class and
  scale combinations, state required by mounts, duplicate mount paths and ports, and the
  settings rules. A mount continues to cross the area boundary through the root's
  `VolumeResource` in the AppHost and a `$ref` in the spec.

## Driver registration

`IWorkloadDriver<TExtension>` identifies `Cohesion.Workloads/workloads` through `IFabricDriver`.
A platform registers its implementation with `AddDriver<IWorkloadDriver<TExtension>>(driver)`.
This puts the driver in the platform registration under `WorkloadResourceTypes.Workloads`.
Creating a platform registration with that resource type in its required list fails if the
platform has no workload driver. See the [fabric root design](../../../Fabric/Assimalign.Cohesion.Fabric/docs/DESIGN.md).

## Later stages

The workload resource provider belongs to the later ResourceManager work.

## AOT posture

Source-generated JSON only (`WorkloadsJsonContext`), with the fabric root's closed converters.

## Non-goals

Platform implementations, exposure, and storage have their own packages.
