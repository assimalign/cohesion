using System;

using Assimalign.Cohesion.Fabric.Identity.ResourceManager.Internal;
using Assimalign.Cohesion.Fabric.ResourceManager;

namespace Assimalign.Cohesion.Fabric.Identity.ResourceManager;

/// <summary>
/// Adds an identity provider to a resource manager.
/// </summary>
public static class IdentityResourceManagerBuilderExtensions
{
    extension(IResourceManagerBuilder builder)
    {
        /// <summary>
        /// Adds the providers for the identity, role definition and role assignment categories, each operated by <paramref name="provider"/>,
        /// and sets <paramref name="provider"/> as the resource manager's access provider.
        /// </summary>
        /// <param name="provider">The identity provider.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="provider"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">The builder already has an access provider.</exception>
        public IResourceManagerBuilder AddIdentityProvider(IdentityProvider provider)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(provider);
            return builder
                .AddProvider(new IdentityResourceAdapter(provider))
                .AddProvider(new IdentityRoleDefinitionAdapter(provider))
                .AddProvider(new IdentityRoleAssignmentAdapter(provider))
                .AddResourceType<IdentityResource>()
                .AddResourceType<IdentityRoleDefinitionResource>()
                .AddResourceType<IdentityRoleAssignmentResource>()
                .AddAccessProvider(provider);
        }
    }
}
