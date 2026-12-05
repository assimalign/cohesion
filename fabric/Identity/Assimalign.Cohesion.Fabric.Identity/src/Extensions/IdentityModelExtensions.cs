using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides Identity categories and declarations on model builders and bindable resources.
/// </summary>
public static class IdentityModelExtensions
{
    extension(ResourceCategory)
    {
        /// <summary>
        /// Gets the category of application identities.
        /// </summary>
        public static ResourceCategory Identity => new("cohesion.identity", "identity");

        /// <summary>
        /// Gets the category of role assignments.
        /// </summary>
        public static ResourceCategory IdentityRoleAssignment => new("cohesion.identity", "roleAssignment");

        /// <summary>
        /// Gets the category of role definitions.
        /// </summary>
        public static ResourceCategory IdentityRoleDefinition => new("cohesion.identity", "roleDefinition");
    }

    extension(IResourceModelBuilder builder)
    {
        /// <summary>
        /// Declares a standalone identity whose principal ID is assigned during build.
        /// </summary>
        /// <param name="name">The identity name.</param>
        /// <param name="configure">An optional callback that configures the identity during build.</param>
        /// <returns>The model builder.</returns>
        /// <exception cref="ArgumentNullException">The builder is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
        public IResourceModelBuilder AddIdentity(ResourceName name, Action<IResourceModelContext, IdentityResource>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
            return builder.AddResource(context =>
            {
                var identity = new IdentityResource(name);
                identity.AssignPrincipal(context);
                configure?.Invoke(context, identity);
                return identity;
            });
        }
    }

    extension<TResource>(TResource resource) where TResource : IBindableResource
    {
        /// <summary>
        /// Attaches an identity, named after the resource, that the resource runs as.
        /// </summary>
        /// <param name="configure">An optional callback that configures the identity.</param>
        /// <returns>The resource.</returns>
        /// <exception cref="ArgumentNullException">The resource is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">The resource already has an identity with another name.</exception>
        public TResource WithIdentity(Action<IdentityResource>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(resource);
            return resource.WithIdentity(resource.Name, configure);
        }

        /// <summary>
        /// Attaches a named identity that the resource runs as.
        /// </summary>
        /// <param name="name">The identity name.</param>
        /// <param name="configure">An optional callback that configures the identity.</param>
        /// <returns>The resource.</returns>
        /// <exception cref="ArgumentNullException">The resource is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
        /// <exception cref="InvalidOperationException">The resource already has an identity with another name.</exception>
        /// <remarks>
        /// A resource has at most one identity. The identity is applied before the resource, and its
        /// principal ID is assigned when the model is built. Repeating the call with the same name runs
        /// <paramref name="configure"/> on the existing identity, so a callback that runs on every build can attach it.
        /// </remarks>
        public TResource WithIdentity(ResourceName name, Action<IdentityResource>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(resource);
            ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
            if (resource.TryGetIdentity(out var existing))
            {
                if (existing.Name != name)
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                        IdentityErrorMessages.IdentityAlreadyAttached, resource.Id, existing.Name));
                }

                configure?.Invoke(existing);
                return resource;
            }

            var identity = new IdentityResource(name);
            configure?.Invoke(identity);
            resource.Bind(new IdentityResourceBinding(identity));
            return resource;
        }
    }

    extension(IBindableResource resource)
    {
        /// <summary>
        /// Gets the identity attached to the resource, if it has one.
        /// </summary>
        /// <param name="identity">The attached identity.</param>
        /// <returns><see langword="true"/> when the resource has an identity.</returns>
        /// <exception cref="ArgumentNullException">The resource is <see langword="null"/>.</exception>
        public bool TryGetIdentity([NotNullWhen(true)] out IdentityResource? identity)
        {
            ArgumentNullException.ThrowIfNull(resource);
            foreach (var binding in resource.Bindings)
            {
                if (binding.Reference is IdentityResource attached)
                {
                    identity = attached;
                    return true;
                }
            }

            identity = null;
            return false;
        }
    }
}
