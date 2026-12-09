# Assimalign.Cohesion.Fabric.Application.Hosting

Builds and runs an AppHost. `ApplicationBuilder` collects the resource declarations of one application, `Build()`
turns them into a resource model, and the built `Application` validates the model and hands it to an
`IApplicationRunner` when it starts. The project implements the contracts of `Assimalign.Cohesion.Fabric.Application`
on the shared host in `Assimalign.Cohesion.Hosting`.

| Type | Role |
| --- | --- |
| `ApplicationBuilder` | The AppHost's builder. It is also the `IResourceModelBuilder`, so area sections are written on it |
| `Application` | The built application, a `Host<ApplicationContext>` |
| `ApplicationContext` | The built model, the runner and the host environment |

## Usage

```csharp
var builder = ApplicationBuilder.Create("contoso", "storefront", runner);

builder.Web.AddProject<Projects.Storefront>("storefront", (context, web) =>
{
    web.Properties.Cors.AllowedOrigins.Add("https://www.contoso.com");
});

await using var application = builder.Build();
await application.RunAsync();
```

`builder.Web` comes from `Assimalign.Cohesion.Fabric.Web`. `Projects.Storefront` implements
`IProgramProject<WebResource>`. The build generates it for the project `Storefront` that the AppHost references
(see [Fabric.Programs](../../../Programs/Assimalign.Cohesion.Fabric.Programs/docs/OVERVIEW.md)).

A start fails with an `InvalidOperationException` that lists every validation error when a definition of the model
reports one, and the runner is not called.

Pass `ResourceManagerClient.Create(endpoint, tenant).AsRunner()` as the runner to deploy over HTTP. Own and
dispose the client alongside the built application.

The build order, bindings and the start are described in [DESIGN.md](DESIGN.md).
