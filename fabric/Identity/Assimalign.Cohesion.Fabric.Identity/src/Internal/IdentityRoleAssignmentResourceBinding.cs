namespace Assimalign.Cohesion.Fabric.Internal;

/// <summary>
/// Adds a role assignment that is applied after its identity and its role definition.
/// </summary>
internal sealed class IdentityRoleAssignmentResourceBinding : ResourceBinding<IdentityRoleAssignmentResource>
{
    private readonly IdentityResource _identity;
    private readonly ResourceId _roleId;
    private readonly ResourceId _scopeId;

    internal IdentityRoleAssignmentResourceBinding(IdentityResource identity, IdentityRoleAssignmentResource reference,
        ResourceId roleId, ResourceId scopeId) : base(reference)
    {
        _identity = identity;
        _roleId = roleId;
        _scopeId = scopeId;
    }

    internal ResourceName AssignmentName => Reference.Name;

    internal bool Grants(ResourceId roleId, ResourceId scopeId) => _roleId == roleId && _scopeId == scopeId;

    public override ResourceBindingOrder Order => ResourceBindingOrder.OwnerFirst;

    protected override void Configure(IResourceModelContext context)
    {
        context.Require<IdentityRoleDefinitionResource>(_roleId).Properties.AssignRoleId(context);
        _identity.AssignPrincipal(context);
        var properties = Reference.Properties;
        properties.IdentityId = _identity.Properties.IdentityId;
        properties.IdentityResourceId = _identity.Id;
        properties.RoleId = _roleId;
        properties.ScopeId = _scopeId;
    }
}
