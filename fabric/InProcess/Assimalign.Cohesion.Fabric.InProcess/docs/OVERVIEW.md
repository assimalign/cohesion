# Assimalign.Cohesion.Fabric.InProcess

The `inprocess` platform runs local workloads inside one process. The application supplies a map
from program names to generated `ProgramBridge.RunTierAsync` delegates when it constructs
`InProcessPlatform`.

- `InProcessPlatform` registers the workload driver, workload options reader, and fault
  classifier. The workload driver starts and observes programs through reconcile and asks them
  to stop when scaled to zero or released.
- `InProcessWorkloadOptions`, the AppHost initializer and typed options at `spec.platforms.inprocess`.
- `InProcessFaultReasons`, the reasons the platform reports.

The shared `Assimalign.Cohesion.Fabric.Providers` namespace exposes `Platforms.InProcess`,
`app.InProcess`, and the options extensions. The target section
uses the same declaring verbs and overloads as the area sections. Nested target sections and
options assigned directly to a program declaration produce ordinary compiler errors.
A fabric analyzer will restore the tailored messages.
Accessing the section requires the application to target `Platforms.InProcess`.
The concrete options type supports a target-typed initializer. The platform attaches options through
`IPlatformOptionsCollection`.

References Fabric.Workloads.ResourceProvider, Fabric.Networking.ResourceProvider, and Fabric.Storage.ResourceProvider
for the declaration verbs, Fabric.Workloads.ResourceModel for the workload contracts, and Core for the runtime scope. See [DESIGN.md](DESIGN.md) for the workload lifecycle and observations.
