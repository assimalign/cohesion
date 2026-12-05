# Fabric AppHost lifecycle

Hosting exposes `ApplicationBuilder.Model` for direct declarations in the AppHost. Hosts that compose through the application interface can use `IApplicationBuilder.ConfigureModel((application, model) => ...)` to register declarations with access to the application context. Each build runs those callbacks against a fresh copy of the model builder's registrations.

```csharp
var builder = ApplicationBuilder.Create(tenant, "storefront", runner);

builder.Model.AddExternalModel(_ => catalogModel);
builder.Model.Web.Add<Projects.Storefront>("storefront", (context, web) =>
{
    var catalog = context.RemoteModels.Single(model => model.Application.Name == catalogName);
    var api = catalog.Web.Get(WebResource.GetId("catalog-api"));
    web.Settings.UpstreamUrl = api.ReferenceUrl(catalog.Tenant.Name, catalog.Application.Name);
});

await using var application = builder.Build();
await application.StartAsync();
```

During build, imported models are resolved in registration order before local resource callbacks run. Each successful import is visible to later callbacks through `IResourceModelContext.RemoteModels`. A resource declaration can call `Require<T>()` to read an earlier local declaration and record it as an apply prerequisite.

A bindable resource can attach an `IResourceBinding`. The model builder runs the binding's configuration callback and adds its referenced resource to the model. By default the owner depends on the reference. A binding can put its owner first when the referenced resource needs the owner to exist. Each model entry holds its typed resource and local `DependsOn` IDs.

Identity exposes this through a fluent extension. In a Web declaration, `web.WithIdentity(context, "storefront-operations").RoleAssignments.AddRole("storefront-reader-grant", role, web)` attaches an identity and grants it a role. Each resource can attach one identity, which can receive multiple grants. The Web resource depends on the identity. The grant depends on the identity and the role definition, and carries the Web resource ID as its scope.

The built application retains the resource model and uses its application context to invoke `IApplicationRunner` at startup. A hosting adapter can publish the model to an installed ResourceManager. ResourceManager owns cross-application deployment resolution, provider execution, and applied-state persistence.

## Platform resources and actions

The optional Platforms library lets platform packages declare native resources through `IPlatformResource`. A platform-aware host selects the portable resources and those for its target. ResourceManager validates and orders the selected model. The playground's Kubernetes route requires both its Gateway and Web resources.

The optional Actions library snapshots each resource's declared actions into an `ApplicationActionManifest` at publication. It carries the base resource model and an action catalog keyed by resource ID. The action dispatcher uses the catalog to authorize and invoke the selected provider. It validates proposed spec paths and checks that the deployment revision and resource state are current before committing them. A deploy starts a new revision from the code-first resource model.

The playground demonstrates this flow with a typed CORS action and an in-memory deployment. An HTTP hosting adapter can map `POST …/{resourceId}/actions/{action}` to the same request contract. A provider can forward the request to a running application's handler through its platform transport.
