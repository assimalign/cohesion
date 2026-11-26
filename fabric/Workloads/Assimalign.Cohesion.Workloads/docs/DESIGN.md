# Assimalign.Cohesion.Workloads Design

## Design intent

This project owns the AppHost entry points for low-level workload declarations. Fabric.Programs
supplies program declarations and descriptors, sizing, scale, placement classes, ports, and hatches.
[Workloads.ResourceModel](../../Assimalign.Cohesion.Workloads.ResourceModel/docs/DESIGN.md) holds
the portable spec and driver contract.

The diagram shows the AppHost references and the resource model's shared dependency.

```mermaid
flowchart LR
    Workloads["Assimalign.Cohesion.Workloads"] --> Programs["Fabric.Programs"]
    Workloads --> Model["Workloads.ResourceModel"]
    Model --> Root["Fabric.ResourceModel"]
```

## AppHost declarations

- **AppHost namespaces.** `WorkloadsSection`, `ExternalWorkloadsSection`, `Workload`,
  `WorkloadDeclaration`, and the workload authorization catalogs use
  `Assimalign.Cohesion.Fabric.Providers`. The shared `ProgramDeclaration`, `Mount`, and
  hatch types use `Assimalign.Cohesion.Fabric` under the
  [namespace rule](../../../../.claude/rules/general-rules.md#every-project-pins-its-rootnamespace-and-code-declares-it).
- **Typed sections, handles, and initializers.** Concrete sections and handles expose the
  verbs and outputs specific to workloads. Concrete declarations, hatches, mounts, and ports
  support target-typed construction. This is the declaration exception to interface-first.
  Program providers derive from `ProgramDeclaration` and `TierDeclaration` and
  select the hatch that exposes the settings their type allows. Hidden provider hooks include
  the protected `DeclaredSize` and `DeclaredHatch` accessors on `TierDeclaration`. The low-level
  declaration's hidden `Storage` and `OperableSettings` members are compiler-error diagnostics.
- **Two overloads per source.** `AddWorkload<TProject>(name, declaration)` and
  `AddWorkload<TProject>(name, configure)` use a project marker implementing
  `IProgramProject<Workload>`. `AddWorkload(name, declaration)` and
  `AddWorkload(name, image, configure)` use an image. Both callbacks are optional and synchronous.
  Each form funnels into the same resource collection checks.
- **AppHost ports.** Fabric.Programs supplies `ProgramPort` and its declaration validation.
  `WorkloadSpec.Ports` uses the portable `WorkloadPort` in Workloads.ResourceModel.
- **Types catch shape errors and the line checks meaning.** The compiler rejects a project
  marker for another resource type, a non-volume mount target, and hatch properties owned by
  the program descriptor. The declaration call checks program versus image, stateful class and
  scale combinations, state required by mounts, duplicate mount paths and ports, and the
  settings rules. A mount continues to cross the area boundary through the root's
  `VolumeResource` in the AppHost and a `$ref` in the spec.

## Later stages

Stage 2B adds registration for the workload driver and its in-process implementation.
The workload resource provider belongs to the later ResourceManager work.
See the [fabric root design](../../../Fabric/Assimalign.Cohesion.Fabric.ResourceModel/docs/DESIGN.md).

## Non-goals

Platform implementations, exposure, and storage have their own packages.
