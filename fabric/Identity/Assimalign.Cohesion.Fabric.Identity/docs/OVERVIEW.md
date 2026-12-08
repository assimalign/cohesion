# Assimalign.Cohesion.Fabric.Identity

The identity area of the application model: the identity a resource runs as, the roles an application defines, and
the grants of a role to an identity. The project references `Assimalign.Cohesion.Fabric` only.

| Type | Role |
| --- | --- |
| `IdentityResource` | An identity. Category `cohesion.identity/identity` |
| `IdentityRoleDefinitionResource` | A role: a value, a description and a list of permissions. Category `cohesion.identity/roleDefinition` |
| `IdentityRoleAssignmentResource` | Grants one role to one identity on one scope. Category `cohesion.identity/roleAssignment` |
| `IdentityResourceBuilder` | The area's section of a model builder, `builder.Identity`: `AddIdentity`, `AddRoleDefinition`, `AddRoleAssignment` |
| `WithIdentity`, `TryGetIdentity` | Attach an identity to any `IBindableResource`, and read the attached one |
| `IdentityRoleDefinitionResourceDefinition` | The role's definition, which checks each permission value when the model is validated |
| `RoleDefinitionPermission` | One permission of a role: a name, a description and a value |
| `IdentityId`, `RoleId`, `RoleValue` | The principal ID of an identity, the ID of a role, and the role's value such as `Orders.Read` |
| `ResourceLock` | Declared for a later change. Nothing applies it yet |

Every type is in the `Assimalign.Cohesion.Fabric` namespace, so the members appear wherever the model is imported.
`ResourceCategory.Identity`, `ResourceCategory.IdentityRoleDefinition`, `ResourceCategory.IdentityRoleAssignment`
and the matching `ResourceId.GetIdentityId`, `GetIdentityRoleDefinitionId` and `GetIdentityRoleAssignmentId` name
the three categories and their resource IDs.

## Usage

Declare a role once, attach an identity to the resource that runs as it, and grant the role on a scope:

```csharp
var builder = new ResourceModelBuilder(new ApplicationId(new TenantId("contoso"), "storefront"));

var reader = builder.Identity.AddRoleDefinition("orders-reader", (context, role) =>
{
    role.Properties.RoleValue = "Orders.Read";
    role.Properties.Permissions.Add(new RoleDefinitionPermission
    {
        Name = "Read orders",
        Value = "cohesion.web/app/read",
    });
});

builder.Web.AddProject<Projects.Orders>("orders", (context, web) => { });
builder.Web.AddProject<Projects.Storefront>("storefront", (context, web) =>
{
    web.WithIdentity().AddRoleAssignment(reader, ResourceId.GetWebAppId("orders"));
});

ResourceModel model = builder.Build();
```

`builder.Web` comes from `Assimalign.Cohesion.Fabric.Web`; any resource can take an identity the same way. The model
holds five resources: the two Web applications, the role, the identity `storefront` and the assignment
`storefront-orders-reader`. The identity is applied before the Web application that runs as it, and the assignment
after the identity and the role.

`AddRoleDefinition` returns a `ResourceReference<IdentityRoleDefinitionResource>`, not the role, because the role
is created again on each build. A permission value has the form `namespace/type/operation`, where the operation is
`read`, `write`, `deploy` or `actions/{verb}`; a value in another form is reported as the error
`IdentityPermissionInvalid` when the model is validated.

A resource manager operates these resources through `Assimalign.Cohesion.Fabric.ResourceManager.Identity`.

The design is in [DESIGN.md](DESIGN.md).
