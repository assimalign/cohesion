# Assimalign.Cohesion.Fabric.Authoring

Shared AppHost declarations and interfaces. Providers extend `IFabricApplicationBuilder` or
`IResourceScope` to expose typed sections. `IFabricApplication` represents the built application.

The package also holds callbacks, sealing collections, portable values, environment references,
the authorization section, resource identities, and the runner contract. The authorization
vocabulary (roles, permissions, principals, assignments and locks) is in Fabric.Authorization. Resource kinds can supply a
declaration hook and a description label.

Use `Authorization.AddRoleDefinition` with a declaration object or a description and an
optional synchronous callback. `AddRoleAssignment` takes a role and a principal.

References Fabric.ResourceModel and Fabric.Authorization.

See [DESIGN.md](DESIGN.md).
