namespace Assimalign.Cohesion.Fabric;

/// <summary>Provides Identity declarations on application builders and resources.</summary>
public static class IdentityApplicationExtensions
{
    extension(IApplicationBuilder builder)
    {
        /// <summary>Gets the Identity section for the application.</summary>
        public IdentityManager Identity => new(builder);
    }

    extension(IResource resource)
    {
        /// <summary>Gets the role assignments scoped to the resource.</summary>
        public ResourceRoleAssignments RoleAssignments => new(resource);
    }
}
