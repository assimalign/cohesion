# Fabric AppHost lifecycle

`ApplicationBuilder` is the AppHost's model builder. It implements `IResourceModelBuilder`, so an area's section is written on it directly (`builder.Web`, `builder.Identity`), and it has no `Model` member. `ConfigureModel((application, model) => ...)` registers a deferred step at that point in the declaration order; it is an explicit member of `IApplicationBuilder`. Each build creates a fresh application context, which carries the runner. The context's `Model` throws until the model build succeeds.

```csharp
var builder = ApplicationBuilder.Create("playground", "storefront", runner);

builder.AddExternalModel(_ => Task.FromResult(catalogModel));

var reader = builder.Identity.AddRoleDefinition("storefront-reader", (context, role) =>
{
    role.Properties.Permissions.Add(new RoleDefinitionPermission { Value = "cohesion.web/app/read" });
});

builder.Web.AddProject<Projects.Storefront>("storefront", (context, web) =>
{
    var api = context.Require<WebResource>("playground", "catalog", ResourceId.GetWebAppId("catalog-api"));
    web.Properties.UpstreamUrl = api.ReferenceUrl("playground", "catalog");
    web.WithIdentity("storefront-operations").AddRoleAssignment(reader, web.Id);
});

((IApplicationBuilder)builder).ConfigureModel((application, model) =>
{
    model.Web.AddProject<Projects.Admin>("admin", (context, web) => { });
});

await using var application = builder.Build();
await application.RunAsync();
```

`Projects.Storefront` and `Projects.Admin` implement `IProgramProject<WebResource>`. The build generates one such type for each program project the AppHost references; `Assimalign.Cohesion.Fabric.Programs` carries the generator.

## Build order

`Build()` runs in four passes:

1. Every deferred step runs, in source order, and its declarations take the place where the step was registered. A step runs only inside `ApplicationBuilder.Build()`: calling `IResourceModelBuilder.Build()` on the builder throws when a step exists.
2. Every remote model resolves, in that order. A callback that supplies one sees no local resource yet.
3. Every local resource callback runs, in that order. It sees all remote models of the build through `IResourceModelContext.RemoteModels`, including one that a later step adds. `Require` reads an earlier local declaration and records it as an apply prerequisite. The overload that names a tenant and an application reads a resource of a remote model and records nothing.
4. Bindings expand, below.

A second `Build()` creates a new context and runs every callback again. A build that is already in progress refuses a second one.

## Bindings

A resource can attach an `IResourceBinding`. After the local declarations finish, the model builder walks the resources in registration order. It snapshots each resource's bindings when expansion of that resource begins, then runs those binding callbacks and registers their references. A newly registered reference is expanded in turn. A binding's order says which side is applied first: `ReferenceFirst`, the default, makes the owner depend on the reference, and `OwnerFirst` makes the reference depend on the owner. A resource that gains or loses a binding while bindings expand fails the build. Each definition holds its original resource instance and a snapshot of its local `DependsOn` IDs.

Identity is built on bindings. In the example, `web.WithIdentity("storefront-operations").AddRoleAssignment(reader, web.Id)` attaches an identity and grants it a role on the Web resource. A resource attaches at most one identity, which can receive several assignments. The Web resource depends on the identity. The assignment depends on the identity and the role definition, and carries the Web resource's ID as its scope, which adds no prerequisite.

## Start

The built application keeps the resource model and passes it to its `IApplicationRunner` at startup. The runner
from `ResourceManagerHost.AsRunner()` deploys to an embedded resource manager. The runner from
`ResourceManagerClient.AsRunner()` deploys over HTTP. The manager validates the model again, plans it with its
providers and stores what it applied.

**The application validates before it deploys** (decided 2026-12-08). At startup, before it calls the runner, the application calls `ValidateAsync` on every definition of the model, each with a fresh `ResourceValidationContext`. If any diagnostic is an error, the start fails with an `InvalidOperationException` that lists each error on its own line as `resource id: code at path: message` (without `at path` when the diagnostic has none), and the runner is not called. Warnings do not stop the start. The checks a resource manager runs at deploy time still run there; this check makes an AppHost fail on its own machine first.

## Platform resources

The Platforms library lets a platform package declare its own resources through `IPlatformResource`. `ResourceModel.SelectPlatform(platform)` keeps the portable resources and those of the named platform. A resource manager's host calls it with its own platform on every deploy, before it validates and orders the model, so an AppHost does not filter its model.
