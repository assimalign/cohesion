# Assimalign.Cohesion.Fabric.InProcess

The `inprocess` platform exposes the contract and AppHost surface for local development
inside one process. Program execution arrives with the stage 2B driver and bridge.

- `InProcessPlatform`, a `FabricPlatform` that registers its fault classifier and its typed
  workload extension, and publishes `WorkloadCapabilities`.
- `InProcessWorkload`, the AppHost initializer and typed block at `spec.platforms.inprocess`.
- `InProcessFaultReasons`, the reasons the platform reports.

The shared `Assimalign.Cohesion.Fabric.Providers` namespace brings `Platforms.InProcess`,
`app.InProcess`, and the block extensions into scope with the builder. The platform section
uses the same declaring verbs and overloads as the area sections. The compiler refuses
nesting platform sections or setting an in-process block directly on a predefined program.
Accessing the section requires the application to target `Platforms.InProcess`.
The concrete block supports a target-typed initializer and uses Authoring's public,
IntelliSense-hidden platform authoring hooks.

References the three fabric areas. See [DESIGN.md](DESIGN.md).
