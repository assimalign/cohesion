# Assimalign.Cohesion.Fabric.Identity design

Identity owns the application identity, role definition, and role assignment resources, and the
declarations that attach them to other resources. Other areas reference no Identity type:
`WithIdentity`, which this package adds to every `IBindableResource`, is the supported way to give a
resource an identity.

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
  a different role or scope throws. Both are safe in a deferred step or factory that runs on every
  build.
- `AddRoleAssignment` binds the assignment to its identity with `OwnerFirst` and requires the role
  definition, so the assignment follows both. The scope is stored as a resource ID and adds no
  prerequisite, which keeps a grant on the owner from forming a cycle with the identity. The
  assignment's properties object is created with the resource, and each build writes the grant's
  values onto it.
- `AddIdentity` declares a standalone identity on a model builder.
- `AddRoleDefinition` declares a role on a model builder and returns a
  `ResourceReference<IdentityRoleDefinitionResource>`, not the role: the role is created again on
  each build, so the reference carries only its ID. A later declaration's callback resolves it with
  `context.Require(reader)`, which returns the configured role and records it as a prerequisite.
- `AddRoleAssignment(role, scopeId)` takes that reference or the role resource itself. Without an
  assignment name it names the assignment `{identity}-{role}` and grants through the named
  overload, so the same repeat and conflict rules apply. A derived name is the same on every scope:
  granting one role to one identity on a second scope needs an explicit name, and a derived name
  that breaks the name rule (longer than 63 characters) throws and asks for one.

## Principal IDs

A principal ID is the deterministic GUID of the identity's `ResourceAddress`,
`tenants/{tenant}/applications/{application}/providers/{namespace}/{type}/resources/{name}`
(`IdentityId.FromResource`). Tenant and application names are unique, so the address is too. It
is assigned during model build, from the build's application, so the same identity name in
another tenant or application gets another principal.
The ID is stored on the identity object and written again on each build, so one resource object
must not be registered in two applications.
The build assigns it only to an identity declared through `AddIdentity`, `WithIdentity` or a role
assignment. An identity added with the base `AddResource` and no grant builds without a principal,
and reading `IdentityResourceProperties.IdentityId` throws, before or after a build, with a message
that names the three declarations. Closing that gap needs a hook in base Fabric, which is left to
a separate decision.

## Absent pieces

- Role definition IDs are still derived from the role's category and name only, so the same role
  name in two applications has the same `RoleId`. Scoping them is a separate decision.
- `WithIdentity()` with no name uses the resource's name, so two resources with one name in
  different categories collide on one identity name.
- Role assignment names must be unique across a model, not only per identity.
- An identity added with the base `AddResource` and no grant has no principal.
- `ResourceLock` is declared but nothing applies it yet.
- Validation of identity resources waits for the planned per-package validator.
