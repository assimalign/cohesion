# Assimalign.Cohesion.Workloads.ResourceModel

`WorkloadSpec` describes the program or image, replicas, ports, settings, mounts, and readiness.
`IWorkloadDriver<TExtension>`, `WorkloadView<T>`, `WorkloadObservation`, and `WorkloadCapabilities`
define the platform driver contract. `WorkloadsJsonContext` reads and writes the portable spec.

The project references Fabric.ResourceModel. The [Workloads AppHost project](../../Assimalign.Cohesion.Workloads/docs/OVERVIEW.md)
uses these contracts for declarations. See [DESIGN.md](DESIGN.md).
