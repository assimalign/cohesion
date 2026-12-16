# Assimalign.Cohesion.Fabric.Web

The Web area of the application model: a Web application declared as a resource that runs a program project. The
project references `Assimalign.Cohesion.Fabric.Programs`, and through it `Assimalign.Cohesion.Fabric`.

| Type | Role |
| --- | --- |
| `WebResource` | A Web application. Category `cohesion.web/app` |
| `WebResourceProperties` | Its desired properties: the program it runs, its cross-origin settings and an optional upstream URL |
| `WebCorsProperties` | The cross-origin settings, also accepted as the typed value of a `cors` change |
| `WebResourceDefinition` | The resource's definition: the rules its properties must meet, and the one property a change through the resource manager may replace |
| `builder.Web` | The area's section of a model builder, a `ProgramResourceBuilder<WebResource, WebResourceProperties>` |
| `ResourceCategory.WebApp`, `ResourceId.GetWebAppId(name)` | The category and the ID of a Web application |

The resource types are in the `Assimalign.Cohesion.Fabric.Web` namespace. `builder.Web`, `ResourceCategory.WebApp`
and `ResourceId.GetWebAppId` are in `Assimalign.Cohesion.Fabric`, so they appear wherever the model is imported.

## Usage

Declare a Web application from its project. `Projects.Storefront` is the type the build generates for a referenced
project named `Storefront` that `Assimalign.Cohesion.Sdk.Web` built. It implements `IProgramProject<WebResource>`
and carries the project's path:

```csharp
builder.Web.AddProject<Projects.Storefront>("storefront", (context, web) =>
{
    web.Properties.Cors.AllowedOrigins.Add("https://www.contoso.com");
    var upstream = new ApplicationId(new TenantId("contoso"), "catalog");
    web.Properties.UpstreamUrl = WebResource.ReferenceUrl(upstream, "catalog-api");
});
```

The project's path and assembly name are set on `web.Properties.Program` before the callback runs. `UpstreamUrl`
takes a literal URL or, as here, a reference to the `url` output of a Web resource. Use its owning tenant or
application as the scope. The model stores the address and output name.

`web.Properties.Program.Image` can hold a published image with or without a project path. Validation reports
`WebProjectPathMissing` if both are absent and `WebCorsOriginInvalid` for an origin that is not an absolute
HTTP or HTTPS origin with a host and an optional port.

A resource manager runs a Web application through `Assimalign.Cohesion.Fabric.ResourceManager.Web`.

The design is in [DESIGN.md](DESIGN.md).
