# Assimalign.Cohesion.Fabric.Workloads.ResourceProvider Design

## Design intent

This project owns the AppHost entry points for low-level workload declarations. Fabric.Programs
supplies program declarations and descriptors, sizing, scale, placement classes, ports, and hatches.
[Fabric.Workloads.ResourceModel](../../Assimalign.Cohesion.Fabric.Workloads.ResourceModel/docs/DESIGN.md) holds
the portable spec and driver contract.

## Family map

The diagram shows the AppHost references and the resource model's shared dependency.

```mermaid
flowchart LR
    Workloads["Assimalign.Cohesion.Fabric.Workloads.ResourceProvider"] --> Programs["Fabric.Programs"]
    Workloads --> Model["Fabric.Workloads.ResourceModel"]
    Model --> Root["Fabric.ResourceModel"]
```

| Assembly | Role |
| --- | --- |
| Assimalign.Cohesion.Fabric.Workloads.ResourceProvider | AppHost workload declarations, handles, roles, and permissions |
| Assimalign.Cohesion.Fabric.Workloads.ResourceModel | Portable workload spec and driver contract |
| Assimalign.Cohesion.Fabric.Programs | Shared program declarations, descriptors, and hatches |
| Assimalign.Cohesion.Fabric.ResourceModel | Shared wire and runtime contracts |

## AppHost declarations

- **AppHost namespaces.** `WorkloadsSection`, `ExternalWorkloadsSection`, `Workload`,
  `WorkloadDeclaration`, and `WorkloadsAuthorizationExtensions` use
  `Assimalign.Cohesion.Fabric.Providers`. The shared `ProgramDeclaration`, `Mount`, and
  hatch types use `Assimalign.Cohesion.Fabric` under the
  [namespace rule](../../../../.claude/rules/general-rules.md#every-project-pins-its-rootnamespace-and-code-declares-it).
- **Typed sections, handles, and initializers.** Concrete sections and handles expose the
  verbs and outputs specific to workloads. Concrete declarations, hatches, mounts, and ports
  support target-typed construction. This is the declaration exception to interface-first.
  Program providers derive from `ProgramDeclaration` and `TierDeclaration` and
  select the hatch that exposes the settings their type allows. Composite providers inspect those
  assignments through `ProgramPlatformExtensions.GetDeclaredSize` and `GetDeclaredHatch`.
  Assigning `Storage` or `OperableSettings` on a low-level workload
  produces an ordinary compiler error. A fabric analyzer will restore the tailored messages.
- **Two overloads per source.** `AddWorkload<TProject>(name, declaration)` and
  `AddWorkload<TProject>(name, configure)` use a project marker implementing
  `IProgramProject<Workload>`. `AddWorkload(name, declaration)` and
  `AddWorkload(name, image, configure)` use an image. Both callbacks are optional and synchronous.
  Each form funnels into the same resource collection checks.
- **AppHost ports.** Fabric.Programs supplies `ProgramPort` and its declaration validation.
  The provider uses `ProgramPortDescriptor.Create` for extra ports. `WorkloadSpec.Ports` uses the
  portable `WorkloadPort` in Fabric.Workloads.ResourceModel.
- **Provider registration.** The section registers through `IFabricApplicationResourceCollection`
  and looks up external workloads through `IExternalApplicationResourceCollection`. Settings use
  `IDeclarationMap<SettingValue>` and `IDeclaredValue<string>`.
- **Types catch shape errors and the line checks meaning.** The compiler rejects a project
  marker for another resource type, a non-volume mount target, and hatch properties owned by
  the program descriptor. The declaration call checks program versus image, stateful class and
  scale combinations, state required by mounts, duplicate mount paths and ports, and the
  settings rules. A mount continues to cross the area boundary through the root's
  `VolumeResource` in the AppHost and a `$ref` in the spec.

`WorkloadsAuthorizationExtensions` adds `PredefinedRole.WorkloadsOperator` using
`PredefinedRole.Create` with `Cohesion.Workloads` as the area. It adds static members such as
`Permission.WorkloadsRestart` using `Permission.Create` with the workload resource type.

## Later stages

The [workload driver contract and its registration](../../Assimalign.Cohesion.Fabric.Workloads.ResourceModel/docs/DESIGN.md#driver-registration) are defined in Fabric.Workloads.ResourceModel.
The emit stage produces the stored workload spec. ResourceManager reconciliation comes later.
See the [shared resource model design](../../../Core/Assimalign.Cohesion.Fabric.ResourceModel/docs/DESIGN.md).

## Non-goals

Platform implementations, exposure, and storage have their own packages.
