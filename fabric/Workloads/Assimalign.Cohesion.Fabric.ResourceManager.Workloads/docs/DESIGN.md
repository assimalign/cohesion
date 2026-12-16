# Assimalign.Cohesion.Fabric.ResourceManager.Workloads design

## Design intent

A workload is the portable description of something a platform runs: an image or a program, with its replicas,
ports, settings, mounts, probe and identity. Running it is different on every platform, so this project holds only
the seam a platform implements, `WorkloadResourceProvider`. Other providers reach a platform through it without
knowing the platform: the Web provider plans a workload as a child, and whichever workload provider the resource
manager has runs it.

## Family map

The diagram shows the project's references. An arrow means "references".

```mermaid
flowchart LR
    RmWorkloads["Fabric.ResourceManager.Workloads"] --> Rm["Fabric.ResourceManager"]
    RmWorkloads --> Workloads["Fabric.Workloads"]
    Workloads --> Programs["Fabric.Programs"]
    Workloads --> Fabric["Fabric"]
    Rm --> Fabric
```

No fabric project references this one. A platform package references it to implement the provider.
`Fabric.ResourceManager.Web` references the Workloads model, not this project: it creates a workload and never
calls a workload provider.

## The provider

`WorkloadResourceProvider` implements `IResourceManagerProvider` for one category and leaves the platform three
members.

| Member | The base class does | The platform does |
| --- | --- | --- |
| `Category` | Returns `cohesion.workloads/workload` | Nothing |
| `PlanAsync(IResource)` | Refuses `null` and a resource that is not a `WorkloadResource`, then calls the typed overload | Implements `PlanAsync(WorkloadResource, CancellationToken)` |
| `ReconcileAsync(context)` | Nothing; it is abstract | Starts or updates the workload and reports its state and outputs |
| `ReleaseAsync(context)` | Nothing; it is abstract | Removes the workload and reports whether the removal finished |

**Why an abstract class.** The category and the type check are the same on every platform, and a platform that
forgot either would be found only at a deploy. The base class fixes both, and the compiler requires the rest.

**Why only the plan is typed.** `ReconcileAsync` and `ReleaseAsync` receive the resource manager's
`ResourceOperationContext`, which carries the resource as `IResource` together with its address, its plan and the
outputs recorded so far. A platform casts `context.Resource` where it needs the workload's properties. A release
may run for a workload the current model no longer declares, so it must not depend on the model.

**One workload type.** A workload declared from an image and one declared from a project are the same resource
type (decided 2026-12-08), so one provider operates both. A platform reads the workload's `Source` to learn which
it has.

## Outputs

A provider publishes outputs from `ReconcileAsync`. The Web provider reads the output `url` of the workload it
planned and publishes it as the Web resource's own. That name is a convention today: no contract in
`Fabric.Workloads` names the outputs a workload publishes.

## Workload environment

`WorkloadEnvironment.Create` sets `COHESION_RESOURCE` to the full address, including the tenant.
It sets `COHESION_APPLICATION` to the application name only for an application scope (decided 2026-12-16).

## Error model

| Condition | Result |
| --- | --- |
| `PlanAsync` with `null` | `ArgumentNullException` |
| `PlanAsync` with a resource that is not a `WorkloadResource` | `ArgumentException` naming the resource |
| The platform cannot run the workload | The platform returns `ResourceReconcileState.Failed` with diagnostics |
| The platform has not finished removing the workload | The platform returns `false` from `ReleaseAsync` |

The rules of a workload's own properties, such as exactly one of an image and a program, are reported by the
workload's definition before any provider is called.

## AOT posture

No reflection and no serializer.

## Not here yet

- No workload provider ships in this repository. Platforms live in `cohesion-platforms`.
- The folders `src/Declarations`, `src/Extensions`, `src/Resources` and `src/Sections`, and the tests written for
  them, are excluded from the build. They belong to the removed AppHost surface and are kept as reference.

## Non-goals

- No process, container or image handling.
- No exposure and no storage. Networking and Storage have their own areas.
