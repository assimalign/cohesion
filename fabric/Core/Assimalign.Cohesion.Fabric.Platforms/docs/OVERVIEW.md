# Assimalign.Cohesion.Fabric.Platforms

Lets a platform package declare resources that only its platform can apply, and selects the resources of one platform
from a model. The project references `Assimalign.Cohesion.Fabric` only.

| Type | Role |
| --- | --- |
| `PlatformName` | Names a deployment platform. Names compare without regard to case |
| `IPlatformResource` | A resource that names the one platform able to apply it |
| `ResourceModel.SelectPlatform(platform)` | Returns a model with the portable resources and those of the named platform |

The types are in the `Assimalign.Cohesion.Fabric.Platforms` namespace.

## Usage

A platform package marks its own resource type:

```csharp
public sealed class IngressClassResource : Resource<IngressClassProperties>, IPlatformResource
{
    public PlatformName Platform => "kubernetes";

    // Name, Category and the constructor as on any resource.
}
```

A resource manager selects before it deploys:

```csharp
ResourceModel selected = model.SelectPlatform("kubernetes");
```

`SelectPlatform()` with no argument keeps the portable resources only. An AppHost does not call it: the resource
manager's host selects with its own platform's name on every deploy.

The design is in [DESIGN.md](DESIGN.md).
