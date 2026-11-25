# Assimalign.Cohesion.Fabric.Authorization Design

## Design intent

The AppHost's access vocabulary in one assembly: `Role`, `PredefinedRole`, `CustomRole`, `Roles`,
`Permission`, `Permissions`, `Principal`, `RoleAssignment` and `ResourceLock`, plus `RoleChecks`,
the checks that decide whether an assignment grants anything on a resource or at application
scope. It holds the words an AppHost uses to say who may do what. It holds no declaration
machinery and knows no builder.

## Why it sits below Fabric.Authoring

Every declaration carries `Lock` and `RoleAssignments`, so the declaration base in Fabric.Authoring
names these types. The vocabulary therefore sits below Authoring, and Authoring references it.

The alternative was to put it above Authoring, as Fabric.Programs is, and add `Lock` and
`RoleAssignments` to declarations as extension properties. The compiler accepts extension
properties in an object initializer and in the callback overload, and keeps the refusal codes
(CS0154, CS0619, CS1912, CS0037). But the refusal messages then name the extension container
(`AuthorizationExtensions.extension(ResourceDeclaration).Lock`) where they named the declaration
(`ResourceDeclaration.Lock`). The approved surface keeps every refusal message, so the vocabulary
went below.

Two authorization types stay in Fabric.Authoring because they are built on its callback and
collection machinery: `AuthorizationSection` (`builder.Authorization`) and
`RoleDefinitionDeclaration`.

## Owner token

A custom role belongs to the builder that defined it, and assigning it from another builder is
refused. This assembly knows no builder type, so `CustomRole` carries an opaque per-builder token
and the defining application's name. Fabric.Authoring creates the token, one per builder, and
compares it.

## Family map

The vocabulary references only the fabric root. Fabric.Authoring references both.

| Assembly | Role |
| --- | --- |
| Assimalign.Cohesion.Fabric.ResourceModel | Wire and runtime contracts |
| Assimalign.Cohesion.Fabric.Authorization | Roles, permissions, principals, assignments, locks and role checks |
| Assimalign.Cohesion.Fabric.Authoring | Declarations, the authorization section and role definitions |

```mermaid
flowchart LR
    Authoring["Fabric.Authoring"] --> Authorization["Fabric.Authorization"]
    Authoring --> Root["Assimalign.Cohesion.Fabric.ResourceModel"]
    Authorization --> Root
```

## Public members for packages

`CustomRole`'s constructor and `Describe`, `Roles.CheckName` and the three `RoleChecks` members
are public and hidden from IntelliSense: Fabric.Authoring calls them across the project line. An
AppHost does not.

## AOT posture

No reflection. Permissions and roles are plain values compared by name.

## Non-goals

- No admission. Whether the sender of a deploy may hand out what a role holds is decided by the
  environment's ResourceManager, not here.
- No generated permission catalogs yet. `Permissions.<Area>` groups are written by hand in each area
  until the provider-catalog generator exists.
