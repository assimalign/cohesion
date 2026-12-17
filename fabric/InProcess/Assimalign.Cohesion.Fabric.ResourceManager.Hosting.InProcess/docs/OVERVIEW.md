# Fabric Resource Manager Hosting InProcess

`InProcessHost` runs one resource manager and its programs in one process for one tenant. The
AppHost registers its area providers with the parent and builds a model with `ResourceModelBuilder`.
`InProcessHost.DeployAsync` starts the parent, submits the model and prints the revision and
diagnostics. It prints the workload URLs after a successful
deployment. A deployment error ends the fixture with exit code 1.

The resource manager waits up to 30 seconds per pending resource by default. The AppHost can
override that timeout with `UseReadinessTimeout` in the builder callback. The same callback
can call `UseHttp`. After startup, use `ResourceManager.HttpEndpoint` to connect an HTTP client.

Disposing the parent stops the resource manager and gives the platform's programs time to drain
in reverse start order. Each program uses its own entry point and loopback endpoints.
The [AppHost fixture](../fixtures/Assimalign.Cohesion.Fabric.InProcess.AppHostFixture/Program.cs) shows the full setup
and applies image references with `ProgramImages.ApplyAsync` in the hosting tests.

```csharp
await using var local = InProcessHost.Create(tenant, Projects.Programs,
    manager => manager.AddProvider(new WebResourceProvider()));
var builder = new ResourceModelBuilder(new ApplicationId(new TenantId(tenant), "storefront"));
builder.Web.AddProject<Projects.Assimalign_Cohesion_Fabric_InProcess_WebFixture>("storefront", static (_, _) => { });
var result = await local.DeployAsync(builder.Build(), cancellationToken: cancellationToken);
if (result is ResourceDeployResult)
{
    await local.Context.WaitForShutdownAsync(cancellationToken);
}
```

An in-process workload runs one instance. Programs share static state and process privileges.
There is no isolation, and a process crash ends every program. Workloads declared from images
are refused.
