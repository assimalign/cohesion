# Fabric AppHost lifecycle

`IApplicationBuilder.AddApplication()` registers a manifest or a callback that supplies one. `Build()` processes these imports in registration order before configuring resources. After each callback returns, the builder appends the manifest to the shared context's read-only `Applications` list. Later callbacks see earlier imports in registration order and can select a manifest by tenant and application ID.

`IApplicationBuilder.AddResource()` registers a typed resource or a callback that configures one. `Build()` processes the resource registrations in order. A resource callback can use `Require()` to get an earlier local resource and record it as a prerequisite. After every declaration succeeds, the builder expands resource bindings and returns an `IApplication` backed by the completed manifest and the same application context. Each manifest entry carries its typed resource and the IDs of its apply prerequisites in that manifest.

Cohesion Hosting drives the application's local lifecycle. Startup awaits the `IApplicationRunner` selected for the application context and passes it the manifest.

Each imported manifest carries its application and tenant so area lookup extensions can use the selected resource to form a scoped output reference.

The playground runner passes the manifest to ResourceManager's in-process planner. A transport adapter can publish the same typed manifest to an installed ResourceManager. Cross-application resolution, provider execution, and applied-state persistence belong to the manager.
