# Assimalign.Cohesion.Fabric.ResourceManager.Workloads

> **Status, 2026-12-07.** Parts of this document describe the removed AppHost surface. The code they describe is kept under `Compile Remove` as reference and is not built. `fabric/README.md` lists what ships.

The AppHost surface for `Cohesion.Workloads/workloads`. The [resource model](../../Assimalign.Cohesion.Fabric.Workloads/docs/OVERVIEW.md)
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
Concrete declarations and hatches support target-typed initializers. Program providers can read a
tier's declared size and hatch through `ProgramPlatformExtensions`.

References Fabric.ResourceManager and Fabric.Workloads. See [DESIGN.md](DESIGN.md).
