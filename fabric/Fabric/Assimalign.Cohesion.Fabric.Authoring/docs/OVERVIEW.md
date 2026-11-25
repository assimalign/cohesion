# Assimalign.Cohesion.Fabric.Authoring

Shared AppHost declarations and interfaces. Providers extend `IFabricApplicationBuilder` or
`IResourceScope` to expose typed sections. `IFabricApplication` represents the built application.

The package also holds callbacks, sealing collections, portable values, environment references,
authorization, kind-neutral resource handles, and the runner contract.

Use `Authorization.AddRoleDefinition` with a declaration object or a description and an
optional synchronous callback. `AddRoleAssignment` takes a role and a principal.

References Fabric.

See [DESIGN.md](DESIGN.md).
