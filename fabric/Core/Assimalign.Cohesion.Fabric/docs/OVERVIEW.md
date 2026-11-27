# Assimalign.Cohesion.Fabric

Shared AppHost declarations, builder interfaces, and authorization. Providers extend
`IFabricApplicationBuilder` or `IFabricApplicationResourceCollection` to expose typed sections. `IFabricApplication`
represents the built application, and `IFabricApplicationRunner` executes the selected command.
The three area ResourceProviders supply the typed AppHost sections in the
[fabric project map](../../../README.md).

The package also holds callbacks, sealing collections, portable values, environment references,
resource identities, roles, permissions, principals, assignments, and resource locks. Resource
kinds can supply a declaration hook and a description label.

Use `Authorization.AddRoleDefinition` with a declaration object or a description and an
optional synchronous callback. `AddRoleAssignment` takes a role and a principal.
Use `PredefinedRole.Reader` for a built-in role. Providers add static members such as
`PredefinedRole.WorkloadsOperator` and `Permission.NetworkingGatewayRead` using the
`PredefinedRole.Create` and `Permission.Create` factories.

Unsupported AppHost spellings produce ordinary compiler errors. A fabric analyzer will restore
the tailored messages.

The package declares `Assimalign.Cohesion.Fabric` and references Fabric.ResourceModel.
See [DESIGN.md](DESIGN.md) for the declaration and authorization lifecycle.
