# Assimalign.Cohesion.Fabric.Workloads.ResourceProvider

The AppHost surface for `Cohesion.Workloads/workloads`. The [resource model](../../Assimalign.Cohesion.Fabric.Workloads.ResourceModel/docs/OVERVIEW.md)
holds the portable workload spec, driver contract, capabilities, and JSON context.

## AppHost declarations

`WorkloadsSection` provides `AddWorkload<TProject>` for a program and `AddWorkload` for an image.
Each accepts a `WorkloadDeclaration` object or an optional synchronous callback. The image
callback form also takes the image name. Both return a typed `Workload` handle.
`ExternalWorkloadsSection` looks up a workload in a referenced application, and
`Permission.WorkloadsRestart` and `PredefinedRole.WorkloadsOperator` are examples of the area's
static authorization members.

The shared `Assimalign.Cohesion.Fabric.Providers` namespace makes those extensions available to the
builder. Fabric.Programs holds `ProgramDeclaration`, `ProgramDescriptor`, `Size`, `Scale`, and the
hatches used by provider-defined programs. `ProgramPort` describes an AppHost port declaration.
The compiler checks project and mount types. The declaration call checks the chosen source,
state and scale, mount paths, and settings.
Concrete declarations and hatches support target-typed initializers. Program providers can read the declared tier size and hatch through IntelliSense-hidden accessors.

References Fabric.Programs and Fabric.Workloads.ResourceModel. See [DESIGN.md](DESIGN.md).
