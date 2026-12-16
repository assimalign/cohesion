# Assimalign.Cohesion.Fabric.ResourceManager.Web design

## Design intent

A Web resource says what to run. A workload says how a platform runs something. This project is the one place that
turns the first into the second, so that no platform has to know what a Web resource is: a platform that can run a
workload can run a Web application (decided 2026-12-07).

## Family map

The diagram shows the project's references. An arrow means "references".

```mermaid
flowchart LR
    RmWeb["Fabric.ResourceManager.Web"] --> Web["Fabric.Web"]
    RmWeb --> Rm["Fabric.ResourceManager"]
    RmWeb --> Workloads["Fabric.Workloads"]
    RmWeb --> Identity["Fabric.Identity"]
    RmWeb --> Programs["Fabric.Programs"]
    RmWeb --> Fabric["Fabric"]
```

It references the Workloads model, not `Fabric.ResourceManager.Workloads`: it creates a workload resource and
never calls a workload provider. It references `Fabric.Identity` to read the identity attached to a Web resource.
No fabric project references this one.

## A Web resource is a workload's owner

`PlanAsync` returns a plan with one child, a `WorkloadResource`. The resource manager's host plans and reconciles
a child through the provider of the child's own category, before the owner.

| The workload's | Comes from |
| --- | --- |
| Name | The Web resource's name. The IDs differ because the categories differ |
| `Program` | A copy of the Web resource's `Program`, including the published image |
| `Ports` | One port, `http` on 8080 |
| `Identity` | The ID of the identity attached with `WithIdentity`, or none |

**Why a child and not a second resource in the model.** An application declares a Web application, not the
process that serves it. A child exists only in the plan: it is not in the model document, and it is released
when its owner is. A platform is free to change how it runs the workload without a
change to any model.

**Why the provider is sealed and not a base class.** Nothing about the translation depends on the platform. What
differs per platform is running the workload, and that seam is `WorkloadResourceProvider`.

## Reconcile and release

`ReconcileAsync` looks up the planned child's `url` by its ID and the Web resource's owning tenant or application
scope. When it finds the output, it publishes it as the Web resource's own `url` output. That is the output
`WebResource.ReferenceUrl` refers to.
It then reports `Ready`. It reports `Ready` without a `url` output when the workload published none.

`ReleaseAsync` returns `true` and does nothing: the Web provider created nothing on the platform. The host releases
the child workload after its owner, through the workload provider.

## Error model

| Condition | Result |
| --- | --- |
| `PlanAsync` with `null` | `ArgumentNullException` |
| `PlanAsync` with a resource that is not a `WebResource` | `ArgumentException` naming the resource |
| `PlanAsync` for a Web resource with no project path | `InvalidOperationException` naming the resource |
| `ReconcileAsync` or `ReleaseAsync` with a `null` context | `ArgumentNullException` |
| A cancelled token | `OperationCanceledException` |

A deploy never reaches the third row: the host validates every definition before it plans, and the Web
definition reports `WebProjectPathMissing` when the project path and image are both absent. The exception protects a caller
that plans a resource it has not validated.

Deployed Web resources can be read through the resource manager client with their current
application revision. The host serializes the desired resource as a model document entry.

## AOT posture

No reflection and no serializer.

## Known gaps

- The plan carries the program, one port and the identity only. `Cors` and `UpstreamUrl` of the Web resource do
  not reach the workload, so nothing applies them yet.
- The port, `http` on 8080, is fixed. A Web resource cannot declare another.
- The `url` output is a convention between this provider and a platform's workload provider. No contract in
  `Fabric.Workloads` names the outputs a workload publishes.
- A reconcile reports `Ready` even when the workload reported `Pending`.

## Non-goals

- The platform runs the workload and can read the published reference from `WorkloadResource.Source.Image`.
- No HTTP behavior. Routes, middleware and listeners belong to the Web application's own program.
