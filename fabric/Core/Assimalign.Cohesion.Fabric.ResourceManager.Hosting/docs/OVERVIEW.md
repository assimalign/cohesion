# Fabric Resource Manager Hosting

One `ResourceManagerApplication` serves the tenant supplied to `UseTenant`. It accepts one complete
`ResourceModel` for the tenant itself and one for each application. A local call and an HTTP request
both go through the same access checks, admission, provider operations and snapshot store
(decided 2026-12-16).

The host references the [manager contracts](../../Assimalign.Cohesion.Fabric.ResourceManager.New/docs/OVERVIEW.md),
Platforms and the shared Hosting library. It owns the HTTP adapter and privately references Web.Hosting
and Web.Routing. Resource providers can register through `IResourceManagerApplicationBuilder` without a
dependency on the host.

## Deploy a declaration

Supply a platform, the area's providers and the Core converters for the declared resources. With one
registered platform, the host selects it automatically. With several, select the name in
`UsePipeline(pipeline => pipeline.UsePlatform(name))`.

```csharp
await using var manager = ResourceManagerApplication.CreateBuilder()
    .UseTenant(tenant)
    .AddPlatform(platform)
    .AddProvider(provider)
    .UseFileStore(directory)
    .UseHttp(new IPEndPoint(IPAddress.Loopback, 0))
    .Build();

await manager.StartAsync(cancellationToken);
var result = await manager.DeployAsync(model, expectedRevision: 0, cancellationToken);
if (result is ResourceManagerError error)
{
    Console.Error.WriteLine(error.Message);
}
```

Omit `UseHttp` for an embedded manager. Port zero chooses a port at startup, available from
`HttpEndpoint`. Omit `UseFileStore` for an in-memory deployment, or pass an `IResourceManagerStore` to
`UseStore`. With an access provider, make local calls through `manager.AsCaller(credential)` and send
a bearer credential over HTTP.

Use `GetScopeAsync` for the revision and declared resources, `GetResourceAsync` for a detached resource
and `ListScopesAsync` for readable deployments. Supply the revision you read to `ChangeAsync`,
`InvokeActionAsync` or `DeleteAsync` to detect a competing writer. See the [design](DESIGN.md) for
the wire format, permissions, storage and failure behavior.
