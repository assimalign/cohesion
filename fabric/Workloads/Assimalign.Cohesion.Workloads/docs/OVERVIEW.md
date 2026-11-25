# Assimalign.Cohesion.Workloads

The Workloads fabric area: `Cohesion.Workloads/workloads`, something to run.

- `WorkloadSpec`, the portable core (tier T0): source (program or image), replicas, ports,
  settings (literal or `$ref`), stateful, one-shot, mounts (by `$ref` to a Storage volume),
  readiness probe, and the typed platform blocks (tier T1) by platform.
- `IWorkloadDriver<TExtension>`, the contract each platform implements, with `WorkloadView<T>` and
  `WorkloadObservation`.
- `WorkloadCapabilities`, `Support`, `SupportLevel`, `Isolation`: what a platform does with each
  portable field, and `WorkloadCapabilities.Check`, which turns that into validation findings.
- `WorkloadsJsonContext`, the source-generated JSON contract.

## AppHost authoring

`WorkloadsSection` provides `AddWorkload<TProject>` for a program and `AddWorkload` for an image.
Each accepts a `WorkloadDeclaration` object or an optional synchronous callback. The image
callback form also takes the image name. Both return a typed `Workload` handle.
`ExistingWorkloadsSection` looks up a workload in a referenced application, and
`Permissions.Workloads` and `Roles.Workloads` supply the area's authorization names.

The shared `Assimalign.Cohesion.Fabric.Providers` namespace puts those extensions in scope with
the builder. Fabric.Programs holds `ProgramDeclaration`, `Predefined`, `Size`, `Scale`, and the hatches used by
predefined programs. The same `WorkloadPort` type serves authoring and `WorkloadSpec.Ports`.
The compiler checks project and mount types. The declaration call checks the chosen source,
state and scale, mount paths, and settings.
Concrete declarations and hatches support target-typed initializers. Predefined program
providers can read the declared tier size and hatch through IntelliSense-hidden accessors.

References Fabric.Programs. See [DESIGN.md](DESIGN.md).
