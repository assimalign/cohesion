# Assimalign.Cohesion.Fabric.Identity design

## Design intent

Identity owns the application identity, role definition, and role assignment resources, and the
declarations that attach them to other resources. Other area models reference no Identity type:
`WithIdentity`, which this package adds to every `IBindableResource`, is the supported way to give a
resource an identity. The project references `Assimalign.Cohesion.Fabric` only.
`Fabric.ResourceManager.Identity` references it to operate the three resource types, and
`Fabric.ResourceManager.Web` references it to read the identity attached to a Web resource.

## Resources and apply order

The diagram shows what each resource is applied after. An arrow means "depends on".

```mermaid
flowchart LR
    Owner["Owner resource"] --> Identity["IdentityResource"]
    Assignment["IdentityRoleAssignmentResource"] --> Identity
    Assignment --> Role["IdentityRoleDefinitionResource"]
```

- `WithIdentity` binds one identity to a resource with `ReferenceFirst`, so the identity is
  applied before the resource that runs as it. A repeated `WithIdentity` with the same name returns
  the attached identity; another name throws. `WithIdentity` returns the identity, so a grant
  chains on it: `web.WithIdentity("ops").AddRoleAssignment(...)`. A repeated
  `AddRoleAssignment` with the same name, role and scope keeps the existing grant; the same name with
  a different role or scope throws. Both are safe in a deferred step or factory that runs on every
  build.
- `AddRoleAssignment` on an identity binds the assignment to its identity with `OwnerFirst` and
  requires the role definition, so the assignment follows both. The scope is stored as a resource ID
  and adds no prerequisite, which keeps a grant on the owner from forming a cycle with the identity.
  The assignment's properties object is created with the resource, and each build writes the grant's
  values onto it.
- `builder.Identity.AddIdentity` declares a standalone identity and returns a
  `ResourceReference<IdentityResource>`.
- `builder.Identity.AddRoleDefinition` declares a role and returns a
  `ResourceReference<IdentityRoleDefinitionResource>`, not the role: the role is created again on
  each build, so the reference carries only its ID. A later declaration's callback resolves it with
  `context.Require(reader)`, which returns the configured role and records it as a prerequisite.
- `AddRoleAssignment(role, scopeId)` on an identity takes that reference or the role resource
  itself. Without an assignment name it names the assignment `{identity}-{role}` and grants through
  the named overload, so the same repeat and conflict rules apply. A derived name is the same on
  every scope: granting one role to one identity on a second scope needs an explicit name, and a
  derived name that breaks the name rule (longer than 63 characters) throws and asks for one.
- `builder.Identity.AddRoleAssignment(name, identityId, roleId, scopeId)` declares a standalone
  assignment from three resource IDs. It requires the identity and the role, so both are its
  prerequisites.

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

## Role IDs

A role's `RoleId` is the deterministic GUID of the role definition's `ResourceAddress`, the same
derivation as a principal ID. The same role name in another tenant or application therefore has
another `RoleId`. The build assigns it to a role declared through `AddRoleDefinition` and to a role
an assignment requires. A role added with the base `AddResource` that no assignment requires keeps
an empty `RoleId`.

`RoleValue` is the role's value in dot notation, such as `Orders.Read`. Its form is not checked.

## The document

The Fabric source generator registers the three Identity JSON converters by category.
Each converter reads and writes the resource's desired properties. Unknown fields are refused.

| Resource | Properties in the document |
| --- | --- |
| Identity | `description` |
| Role definition | `roleValue`, `description`, `permissions` (each with `name`, `description`, `value`) |
| Role assignment | `identityResourceId`, `roleId`, `scopeId`, all three required |

Identity resources derive the principal ID and a role definition's `RoleId` from resource addresses.
An assignment's `roleId` identifies the role definition resource. A Resource Manager patch can replace
the declared properties with setters. A full document can also populate the get-only `permissions` collection.
Changing `identityResourceId` recomputes the assignment's principal in its application.

## Error model

| Condition | Result |
| --- | --- |
| A permission value is missing or not `namespace/type/operation` with the operation `read`, `write`, `deploy` or `actions/{verb}` | Error diagnostic `IdentityPermissionInvalid` at `permissions[{index}].value`, from the role's definition when the model is validated |
| A second identity with another name on one resource | `InvalidOperationException` |
| The same assignment name with a different role or scope on one identity | `InvalidOperationException` |
| A derived assignment name that breaks the name rule | `FormatException` that asks for an explicit name |
| Reading the principal ID of an identity no build assigned one to | `InvalidOperationException` |
| A role assignment in a document without one of its three properties | `InvalidDataException` |
| An empty name or resource ID passed to a declaration | `ArgumentException` |

Only the role definition has rules of its own, so it is the only resource here with its own
definition type. An identity and a role assignment use the base definition, which reports nothing.

## AOT posture

The permission pattern is a source-generated regular expression. The typed converters use the
Fabric reader and writer to handle the wire format.

## Known gaps

- `WithIdentity()` with no name uses the resource's name, so two resources with one name in
  different categories collide on one identity name.
- Role assignment names must be unique across a model, not only per identity.
- An identity added with the base `AddResource` and no grant has no principal.
- A role assignment's scope is not checked against the model: it may name a resource the model does
  not declare.
- `ResourceLock` is declared but nothing applies it yet.

## Non-goals

- No call to an identity system. Applying an identity, a role or a grant is the work of an
  `IdentityProvider` in `Fabric.ResourceManager.Identity`.
- No built-in roles. An application defines the roles it grants.
