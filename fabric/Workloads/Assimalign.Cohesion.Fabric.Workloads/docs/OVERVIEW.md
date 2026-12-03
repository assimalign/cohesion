# Assimalign.Cohesion.Fabric.Workloads.ResourceModel

`WorkloadSpec` describes the program or image, replicas, ports, settings, mounts, and readiness.
`IWorkloadDriver<TExtension>`, `WorkloadView<T>`, `WorkloadObservation`, and `WorkloadCapabilities`
define the platform driver contract. Capabilities use `WorkloadSupport`, `WorkloadSupportLevel`,
and `WorkloadIsolation`. `WorkloadsJsonContext` reads and writes the portable spec and capabilities.

The project references Fabric.ResourceModel. The [Workloads provider](../../Assimalign.Cohesion.Fabric.Workloads.ResourceProvider/docs/OVERVIEW.md)
owns AppHost declarations. InProcess uses this project's workload capabilities and resource type.
See [DESIGN.md](DESIGN.md).
