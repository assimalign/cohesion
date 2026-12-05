namespace Assimalign.Cohesion.Fabric;

using Internal;

/// <summary>
/// Represents an application identity with a stable principal ID.
/// </summary>
public sealed class IdentityResource : BindableResource<IdentityResourceProperties>
{
    /// <summary>
    /// Creates an identity resource with a supplied principal ID.
    /// </summary>
    public IdentityResource(ResourceName name)
    {
        Name = name;
        Category = ResourceCategory.Identity;
        Properties = new IdentityResourceProperties(this);
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; } 

    /// <summary>
    /// 
    /// </summary>
    /// <param name="assignmentName"></param>
    /// <param name="roleId"></param>
    public void AddRoleAssignment(ResourceName assignmentName, ResourceId roleId)
    {
        Bind(new IdentityResourceBinding<IdentityRoleAssignmentResource>(
            new IdentityRoleAssignmentResource(assignmentName),
            (context, reference) =>
            {

                var definition = context.Require<IdentityRoleDefinitionResource>(roleId);

                reference.Properties.IdentityId = this.Properties.IdentityId;
            }));
    }
}
