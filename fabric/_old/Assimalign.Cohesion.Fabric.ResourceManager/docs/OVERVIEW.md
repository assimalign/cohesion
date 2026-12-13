# Assimalign.Cohesion.Fabric.ResourceManager

The contracts of a resource manager that serves one tenant and applies its application models to one platform.
A provider package and a platform package implement these contracts. A caller deploys and changes resources
through the client. The project holds no host. It references `Assimalign.Cohesion.Fabric` and
`Assimalign.Cohesion.Fabric.Platforms`.

| Contract | Role |
| --- | --- |
| `IResourceManagerProvider` | Plans, reconciles and releases the resources of one category |
| `IResourceActionProvider` | Declares and runs the actions of one category. A provider implements it beside the first |
| `IResourceManagerPlatform` | Names a platform and brings its providers |
| `IResourceAccessProvider` | Decides whether a credential's holder has a permission on an application or a resource |
| `IResourceManagerClient` | Deploys a model, lists applications and resources, reads or changes a resource, and invokes an action |
| `IResourceManagerBuilder`, `IResourceManager`, `IResourceManagerContext` | Compose, start and stop a resource manager. Set its tenant with `UseTenant` and read it through `Context.Tenant` |

The records that travel through them are `ResourcePlan`, `ResourceOperationContext`, `ResourceReconcileResult`,
`ResourceDeployResult`, `ResourceChangeRequest`, `ResourceActionRequest`, `ResourceActionContext`,
`ResourceActionResult` and `ResourceActionDefinition`. `ResourceManagerManifest` puts a model in apply order.

## Usage

A provider for one category:

```csharp
public sealed class QueueProvider : IResourceManagerProvider
{
    public ResourceCategory Category => ResourceCategory.MessagingQueue;

    public Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default)
        => Task.FromResult(new ResourcePlan());

    public ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new ResourceReconcileResult { State = ResourceReconcileState.Ready });

    public ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);
}
```

`ResourceCategory.MessagingQueue` stands for a category an area package declares. A caller reaches a running
resource manager through `IResourceManagerClient`. The host exposes it in process and
`Fabric.ResourceManager.Client` implements it over HTTP:

```csharp
ResourceDeployResult result = await client.DeployAsync(model);
```

The host that implements the builder, the client and the deploy is `Assimalign.Cohesion.Fabric.ResourceManager.Hosting`.
The design is in [DESIGN.md](DESIGN.md).
