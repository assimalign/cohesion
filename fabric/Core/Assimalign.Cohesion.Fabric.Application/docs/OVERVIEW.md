# Assimalign.Cohesion.Fabric.Application

The contracts of an AppHost: the application, its builder, its context and the runner that receives the model. The
project holds four interfaces and no implementation. It references `Assimalign.Cohesion.Fabric` only, so a package
that extends the application builder or supplies a runner takes no hosting dependency.

| Interface | Role |
| --- | --- |
| `IApplicationBuilder` | Registers model configuration and builds the application |
| `IApplication` | A built application that starts and stops |
| `IApplicationContext` | What a built application exposes: its resource model |
| `IApplicationRunner` | Receives the resource model when the application starts |

All four are in the `Assimalign.Cohesion.Fabric` namespace.

## Usage

An AppHost uses the implementation in `Assimalign.Cohesion.Fabric.Application.Hosting`. A runner is what a package
implements from this project:

```csharp
public sealed class DeployRunner : IApplicationRunner
{
    private readonly IResourceManagerClient _client;

    public DeployRunner(IResourceManagerClient client)
    {
        _client = client;
    }

    public async Task RunAsync(ResourceModel model, CancellationToken cancellationToken = default)
    {
        await _client.DeployAsync(model, cancellationToken);
    }
}
```

`IResourceManagerClient` is in `Assimalign.Cohesion.Fabric.ResourceManager`. Use
`ResourceManagerHost.AsRunner()` for an embedded manager or `ResourceManagerClient.AsRunner()` over HTTP.

The design is in [DESIGN.md](DESIGN.md).
