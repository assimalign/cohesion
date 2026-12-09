# Assimalign.Cohesion.Fabric.ResourceManager.Hosting

Runs a resource manager. `ResourceManagerBuilder` composes one tenant, one platform, the providers added beside it and an optional
access provider. The built `ResourceManagerHost` deploys application models, holds each application's deployed state,
and serves reads, property changes and actions. The project implements the contracts of
`Assimalign.Cohesion.Fabric.ResourceManager` on the shared host in `Assimalign.Cohesion.Hosting`.

| Type | Role |
| --- | --- |
| `ResourceManagerBuilder` | Composes a resource manager. `Build()` can be called once |
| `ResourceManagerHost` | Implements `IResourceManager` and `IResourceManagerClient`. `AsRunner()` supplies the application runner |
| `ResourceManagerContext` | The tenant the manager serves, its platform and its host environment |

## Usage

```csharp
ResourceManagerBuilder builder = ResourceManagerBuilder.Create().UseTenant("contoso").AddPlatform(platform);
builder.AddIdentityProvider(identityProvider);

ResourceManagerHost manager = builder.Build();

ResourceDeployResult deployed = await manager.DeployAsync(model);

IResource web = await manager.GetResourceAsync(new ResourceAddress(model.Application, ResourceId.GetWebAppId("api")));
```

`platform` implements `IResourceManagerPlatform` and brings the providers for the categories it can apply.
`AddIdentityProvider` comes from `Assimalign.Cohesion.Fabric.ResourceManager.Identity`. It extends
`IResourceManagerBuilder` and returns that interface, whose `Build()` returns an `IResourceManager`. It is called as
a statement here so that `Build()` is the concrete builder's and returns the `ResourceManagerHost`.

A caller that must be checked goes through `AsCaller`, which needs an access provider:

```csharp
IResourceManagerClient client = manager.AsCaller(credential);
await client.ChangeAsync(new ResourceChangeRequest(address, deployed.Revision, changes));
```

`DeployAsync` reports a model it cannot apply as diagnostics on the result, with the revision unchanged.
A deploy or change waits for pending resources and their plan children. To change the two-minute per-resource
default, call `UseReadinessTimeout` on the concrete builder before `Build()`.
A deploy stores resource metadata for reads. Every successful change advances the application's revision by one.
State is held in memory, so it is lost when the process stops.

An AppHost that embeds a resource manager can supply `manager.AsRunner()` to `ApplicationBuilder.Create`.
The runner starts the host as needed, deploys the model, prints the revision and diagnostics, and throws
`InvalidOperationException` on an error diagnostic. Use `await using` on the manager to dispose it with the AppHost.

The deploy, the change and the checks are described in [DESIGN.md](DESIGN.md).
