# Assimalign.Cohesion.Fabric.ResourceManager.Web

Lets a resource manager run a Web resource. It holds one type, `WebResourceProvider`, the provider for the
`cohesion.web/app` category. The provider runs no process itself: it plans a workload as a child of the Web
resource, and the platform's workload provider runs that workload.

The project references `Assimalign.Cohesion.Fabric`, `Fabric.ResourceManager`, `Fabric.Web`, `Fabric.Workloads`,
`Fabric.Programs` and `Fabric.Identity`. The type is in the `Assimalign.Cohesion.Fabric.ResourceManager.Web`
namespace.

## Usage

Add the provider to a resource manager beside a platform that operates workloads:

```csharp
ResourceManagerHost manager = ResourceManagerBuilder.Create()
    .UseTenant("contoso")
    .AddPlatform(platform)
    .AddProvider(new WebResourceProvider())
    .Build();

ResourceDeployResult result = await manager.DeployAsync(model);
var address = new ResourceAddress(model.Application, ResourceId.GetWebAppId("storefront"));
ResourceReadResult read = await manager.GetResourceAsync(address);
```

For a Web resource named `storefront` the deploy then does three things, in this order:

1. It plans the Web resource, which yields one child: a workload named `storefront` that runs the Web resource's
   program or its published image, listens on the port `http` (8080) and runs as the identity attached to the Web
   resource, if there is one. The workload source exposes the image reference to the platform.
2. It reconciles the workload through the platform's workload provider.
3. It reconciles the Web resource, which publishes the workload's `url` output as its own `url` output.

A platform may supply the provider itself in its `Providers` list; then `AddProvider` is not needed, and adding it
twice is refused when the resource manager is built.

The design is in [DESIGN.md](DESIGN.md).
