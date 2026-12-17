using System;

using Assimalign.Cohesion.Fabric.ResourceManager.Identity.Internal;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity;

/// <summary>
/// Adds an identity provider to a resource manager.
/// </summary>
public static partial class IdentityResourceManagerBuilderExtensions
{
    extension(IResourceManagerApplicationBuilder builder)
    {
        /// <summary>
        /// Registers providers and patch contracts for identities, role definitions, and role assignments.
        /// Sets <paramref name="provider"/> as the resource manager's access provider.
        /// </summary>
        /// <param name="provider">The identity provider.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="provider"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">The builder already has an access provider.</exception>
        public IResourceManagerApplicationBuilder AddIdentityProvider(IdentityProvider provider)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(provider);
            return builder
                .AddProvider(new IdentityResourceAdapter(provider))
                .AddProvider(new IdentityRoleDefinitionAdapter(provider))
                .AddProvider(new IdentityRoleAssignmentAdapter(provider))
                .AddPatchContract<IdentityResourceProperties>(ResourceCategory.Identity)
                .AddPatchContract<IdentityRoleDefinitionResourceProperties>(ResourceCategory.IdentityRoleDefinition)
                .AddPatchContract<IdentityRoleAssignmentResourceProperties>(ResourceCategory.IdentityRoleAssignment)
                .AddAccessProvider(provider);
        }
    }
}
