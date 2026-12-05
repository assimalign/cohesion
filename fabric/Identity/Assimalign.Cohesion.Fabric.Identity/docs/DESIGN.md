# Assimalign.Cohesion.Fabric.Identity design

Identity owns the application identity, role definition, and role assignment resources, and the
declarations that attach them to other resources. Other areas reference no Identity type: a
resource gains an identity only through `WithIdentity`, which this package adds to every
`IBindableResource`.

## Resources and apply order

```mermaid
flowchart LR
    Identity["IdentityResource"] --> Owner["Owner resource"]
    Identity --> Assignment["IdentityRoleAssignmentResource"]
    Role["IdentityRoleDefinitionResource"] --> Assignment
```

Arrows point from a prerequisite to the resource applied after it.

- `WithIdentity` binds one identity to a resource with `ReferenceFirst`, so the identity is
  applied before the resource that runs as it. A repeated `WithIdentity` with the same name returns
  the attached identity; another name throws. `WithIdentity` returns the identity, so a grant
  chains on it: `web.WithIdentity("ops").AddRoleAssignment(...)`. A repeated
  `AddRoleAssignment` with the same name, role and scope keeps the existing grant; the same name with
  a different role or scope throws. Both are safe in a callback that runs on every build.
- `AddRoleAssignment` binds the assignment to its identity with `OwnerFirst` and requires the role
  definition, so the assignment follows both. The scope is stored as a resource ID and adds no
  prerequisite, which keeps a grant on the owner from forming a cycle with the identity.
- `AddIdentity` declares a standalone identity on a model builder.

## Principal IDs

A principal ID is the deterministic GUID of `{tenantId}/{applicationId}/{resourceId}`
(`IdentityId.FromResource`). It is assigned during model build, from the build's tenant and
application, so the same identity name in another tenant or application gets another principal.
The build assigns it only to an identity declared through `AddIdentity`, `WithIdentity` or a role
assignment. An identity added with the base `AddResource` and no grant builds without a principal,
and reading `IdentityResourceProperties.IdentityId` throws, before or after a build, with a message
that names the three declarations. Closing that gap needs a hook in base Fabric, which is left to
a separate decision.

## Absent pieces

- Role definition IDs are still derived from the role's category and name only, so the same role
  name in two applications has the same `RoleId`. Scoping them is a separate decision.
- `ResourceLock` is declared but nothing applies it yet.
- Validation of identity resources waits for the package validator contract.
