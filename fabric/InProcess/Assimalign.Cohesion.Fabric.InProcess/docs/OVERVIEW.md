# Assimalign.Cohesion.Fabric.InProcess

The `inprocess` platform exposes the contract and AppHost surface for local development
inside one process. Program execution arrives with the stage 2B driver and bridge.

- `InProcessPlatform`, a `FabricPlatform` that registers its fault classifier and its typed
  workload extension, and publishes `WorkloadCapabilities`.
- `InProcessWorkloadOptions`, the AppHost initializer and typed options at `spec.platforms.inprocess`.
- `InProcessFaultReasons`, the reasons the platform reports.

The shared `Assimalign.Cohesion.Fabric.Providers` namespace exposes `Platforms.InProcess`,
`app.InProcess`, and the options extensions. The target section
uses the same declaring verbs and overloads as the area sections. The compiler refuses
nesting target sections or setting in-process options directly on a program that takes a hatch.
Accessing the section requires the application to target `Platforms.InProcess`.
The concrete options type supports a target-typed initializer and uses Fabric's public,
IntelliSense-hidden platform declaration hooks.

References Fabric.Workloads.ResourceProvider, Fabric.Networking.ResourceProvider, and Fabric.Storage.ResourceProvider
for the declaration verbs, and Fabric.Workloads.ResourceModel for the workload contracts. See [DESIGN.md](DESIGN.md).
