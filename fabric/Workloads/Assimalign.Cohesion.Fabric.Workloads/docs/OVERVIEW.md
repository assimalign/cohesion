# Assimalign.Cohesion.Fabric.Workloads

> **Status, 2026-12-07.** Parts of this document describe the removed AppHost surface. The code they describe is kept under `Compile Remove` as reference and is not built. `fabric/README.md` lists what ships.

`WorkloadSpec` describes the program or image, replicas, ports, settings, mounts, and readiness.
`IWorkloadDriver<TExtension>`, `WorkloadView<T>`, `WorkloadObservation`, and `WorkloadCapabilities`
define the platform driver contract. Capabilities use `WorkloadSupport`, `WorkloadSupportLevel`,
and `WorkloadIsolation`. `WorkloadsJsonContext` reads and writes the portable spec and capabilities.

The project references Fabric and Fabric.Programs. The [Workloads provider](../../Assimalign.Cohesion.Fabric.Workloads.ResourceManager/docs/OVERVIEW.md)
owns AppHost declarations.
See [DESIGN.md](DESIGN.md).
