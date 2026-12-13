# Fabric Resource Manager Hosting InProcess

`InProcessHost` runs one resource manager and its programs in one process for one tenant. The
AppHost registers its area providers with the parent and gives `Runner` to `ApplicationBuilder`.
When the application starts, the runner starts the parent and uses the resource manager's runner to
deploy the model and print the revision and diagnostics. It prints the workload URLs after a successful
deployment. A deployment error fails application startup.

The resource manager waits up to 30 seconds per pending resource by default. The AppHost can
override that timeout with `UseReadinessTimeout` in the builder callback. The same callback
can call `UseHttp`. After startup, use `ResourceManager.HttpEndpoint` to connect an HTTP client.

Disposing the parent stops the resource manager and gives the platform's programs time to drain
in reverse start order. Each program uses its own entry point and loopback endpoints.
The [AppHost fixture](../fixtures/Assimalign.Cohesion.Fabric.InProcess.AppHostFixture/Program.cs) shows the full setup
and exercises `Projects.WithImages` in the hosting tests.

```csharp
await using var local = InProcessHost.Create(tenant, Projects.Programs,
    manager => manager.AddProvider(new WebResourceProvider())
        .AddResourceConverters(new ResourceModelSerializerOptions().AddWebConverters()));
var builder = ApplicationBuilder.Create(tenant, "storefront", local.Runner);
builder.Web.AddProject<Projects.Assimalign_Cohesion_Fabric_InProcess_WebFixture>("storefront", static (_, _) => { });
await using var app = builder.Build();
await app.RunAsync(cancellationToken);
```

An in-process workload runs one instance. Programs share static state and process privileges.
There is no isolation, and a process crash ends every program. Workloads declared from images
are refused.
