# Assimalign.Cohesion.Fabric.Workloads

`WorkloadResource` describes a workload: a container image or a program, with its replicas, ports,
settings, mounts, readiness probe and identity. It takes a name, and its `Properties` hold every
setting:

```csharp
builder.Workloads.Add("jobs", "example.com/jobs:1", (context, workload) =>
{
    workload.Properties.Replicas = 2;
    workload.Properties.Ports.Add(new WorkloadPort("http", 8080));
});
builder.Workloads.AddProject<JobsProject>("worker", (context, workload) => workload.Properties.Tier = "batch");
```

`Source` reports the image and, when available, the program and its tier. It names the program by
assembly name first and falls back to the project path.
The rules on the properties run when the definition is validated, not when the workload is built.
The section records the volumes a workload mounts and the local resources its settings read as
prerequisites. A platform implements `WorkloadResourceProvider` from the
[Workloads provider](../../Assimalign.Cohesion.Fabric.ResourceManager.Workloads/docs/OVERVIEW.md).

The project references Fabric and Fabric.Programs. See [DESIGN.md](DESIGN.md).
