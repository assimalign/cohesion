# Fabric AppHost lifecycle

Hosting exposes `ApplicationBuilder.Model` for direct declarations in the AppHost. `ConfigureModel((application, model) => ...)` registers a deferred step at that point in the declaration order. Each build creates a fresh application context, which exposes the tenant, application, and runner while declarations are configured. The context's `Model` becomes available after the model build succeeds.

```csharp
var builder = ApplicationBuilder.Create(tenant, "storefront", runner);

builder.Model.AddExternalModel(_ => catalogModel);
builder.Model.Web.Add<Projects.Storefront>("storefront", (context, web) =>
{
    var catalog = context.RemoteModels.Single(model => model.Application.Name == catalogName);
    var api = catalog.Web.Get(ResourceId.GetWebAppId("catalog-api"));
    web.Settings.UpstreamUrl = api.ReferenceUrl(catalog.Tenant.Name, catalog.Application.Name);
});

await using var application = builder.Build();
await application.StartAsync();
```

During build, root imports resolve in registration order before local resource callbacks run. Each deferred step runs in source order. After its callback returns, imports registered in the step resolve first, then its local declarations run before the builder continues. Imports are visible through `IResourceModelContext.RemoteModels`. A resource declaration can call `Require<T>()` to read an earlier local declaration and record it as an apply prerequisite.

A resource can attach an `IResourceBinding`. After local declarations finish, the model builder walks the resources in registration order. It snapshots each resource's bindings when expansion of that resource begins, then runs those binding callbacks and registers their references. A newly registered reference is expanded in turn. By default the owner depends on the reference. A binding can put its owner first when the referenced resource needs the owner to exist. Each model entry holds its original resource instance and a snapshot of its local `DependsOn` IDs. Changes to the resource's own settable state are visible across builds when the caller reuses that instance.

Identity exposes this through a fluent extension. In a Web declaration, `web.WithIdentity(context, "storefront-operations").RoleAssignments.AddRole("storefront-reader-grant", role, web)` attaches an identity and grants it a role. Each resource can attach one identity, which can receive multiple grants. The Web resource depends on the identity. The grant depends on the identity and the role definition, and carries the Web resource ID as its scope.

The built application retains the resource model and uses its application context to invoke `IApplicationRunner` at startup. A hosting adapter can publish the model to an installed ResourceManager. ResourceManager owns cross-application deployment resolution, provider execution, and applied-state persistence.

**The application validates before it deploys** (decided 2026-12-08). At startup, before it calls the runner, the application calls `ValidateAsync` on every definition of the model, each with a fresh `ResourceValidationContext`. If any diagnostic is an error, the start fails with an `InvalidOperationException` that lists each error on its own line as `resource id: code at path: message` (without `at path` when the diagnostic has none), and the runner is not called. Warnings do not stop the start. The checks a resource manager runs at deploy time still run there; this check makes an AppHost fail on its own machine first.

## Platform resources

The optional Platforms library lets platform packages declare native resources through `IPlatformResource`. A platform-aware host selects the portable resources and those for its target. ResourceManager validates and orders the selected model.
