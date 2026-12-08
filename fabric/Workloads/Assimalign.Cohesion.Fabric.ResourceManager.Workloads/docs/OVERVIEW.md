# Assimalign.Cohesion.Fabric.ResourceManager.Workloads

Lets a platform operate workloads for a resource manager. It holds one type, the abstract
`WorkloadResourceProvider`, the provider for the `cohesion.workloads/workload` category. The portable workload
itself is in the [Workloads model](../../Assimalign.Cohesion.Fabric.Workloads/docs/OVERVIEW.md).

The project references `Assimalign.Cohesion.Fabric.ResourceManager` and `Assimalign.Cohesion.Fabric.Workloads`. The
type is in the `Assimalign.Cohesion.Fabric.ResourceManager.Workloads` namespace.

## Usage

A platform derives from the provider and implements three operations:

```csharp
public sealed class ContainerWorkloadProvider : WorkloadResourceProvider
{
    protected override Task<ResourcePlan> PlanAsync(WorkloadResource workload, CancellationToken cancellationToken)
    {
        // Decide what the platform will create for the workload. A plan with no children is enough here.
        return Task.FromResult(new ResourcePlan());
    }

    public override ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context,
        CancellationToken cancellationToken = default)
    {
        // Start or update the workload, then report its state and its outputs.
        var outputs = new Dictionary<string, string> { ["url"] = "http://storefront:8080" };
        return ValueTask.FromResult(new ResourceReconcileResult { State = ResourceReconcileState.Ready, Outputs = outputs });
    }

    public override ValueTask<bool> ReleaseAsync(ResourceOperationContext context,
        CancellationToken cancellationToken = default)
    {
        // Stop and remove the workload. Return false when the removal has not finished.
        return ValueTask.FromResult(true);
    }
}
```

The platform lists the provider in its `Providers`, or a resource manager adds it with `AddProvider`. The base
class sets the category and checks that the resource handed to `PlanAsync` is a `WorkloadResource`, so the platform
plans a typed workload.

`Fabric.ResourceManager.Web` reads the output `url` from the workload it plans for a Web resource, so a provider
that runs a Web application publishes the workload's base URL under that name.

The design is in [DESIGN.md](DESIGN.md).
