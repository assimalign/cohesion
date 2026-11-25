# Assimalign.Cohesion.Fabric.InProcess

The `inprocess` platform runs local workloads inside one process. The application supplies a map
from program names to generated `ProgramBridge.RunTierAsync` delegates when it constructs
`InProcessPlatform`.

- `InProcessPlatform` registers the workload driver, typed workload extension, and fault
  classifier. The workload driver starts and observes programs through reconcile and asks them
  to stop when scaled to zero or released.
- `InProcessWorkload`, the AppHost initializer and typed block at `spec.platforms.inprocess`.
- `InProcessFaultReasons`, the reasons the platform reports.

The shared `Assimalign.Cohesion.Fabric.Providers` namespace brings `Platforms.InProcess`,
`app.InProcess`, and the block extensions into scope with the builder. The platform section
uses the same declaring verbs and overloads as the area sections. The compiler refuses
nesting platform sections or setting an in-process block directly on a predefined program.
Accessing the section requires the application to target `Platforms.InProcess`.
The concrete block supports a target-typed initializer and uses Authoring's public,
IntelliSense-hidden platform authoring hooks.

See [DESIGN.md](DESIGN.md) for the workload lifecycle and observations.
