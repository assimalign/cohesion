using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides Identity categories and declarations on model builders and bindable resources.
/// </summary>
public static partial class IdentityModelExtensions
{
    extension(ResourceId)
    {
        /// <summary>
        /// Gets the resource ID of the identity with the supplied name.
        /// </summary>
        /// <param name="name">The name of the identity.</param>
        /// <returns>The resource ID in the <c>cohesion.identity/identity</c> category.</returns>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
        public static ResourceId GetIdentityId(ResourceName name)
        {
            return new ResourceId(name, ResourceCategory.Identity);
        }

        /// <summary>
        /// Gets the resource ID of the role assignment with the supplied name.
        /// </summary>
        /// <param name="name">The name of the role assignment.</param>
        /// <returns>The resource ID in the <c>cohesion.identity/roleAssignment</c> category.</returns>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
        public static ResourceId GetIdentityRoleAssignmentId(ResourceName name)
        {
            return new ResourceId(name, ResourceCategory.IdentityRoleAssignment);
        }

        /// <summary>
        /// Gets the resource ID of the role definition with the supplied name.
        /// </summary>
        /// <param name="name">The name of the role definition.</param>
        /// <returns>The resource ID in the <c>cohesion.identity/roleDefinition</c> category.</returns>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
        public static ResourceId GetIdentityRoleDefinitionId(ResourceName name)
        {
            return new ResourceId(name, ResourceCategory.IdentityRoleDefinition);
        }
    }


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
        /// Gets the section that declares identities, role definitions and role assignments on the model.
        /// </summary>
        public IdentityResourceBuilder Identity
        {
            get
            {
                return new IdentityResourceBuilder(builder);
            }
        }
    }

    extension(IBindableResource resource)
    {
        /// <summary>
        /// Attaches an identity, named after the resource, that the resource runs as.
        /// </summary>
        /// <returns>The attached identity, not the resource.</returns>
        /// <exception cref="ArgumentNullException">The resource is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">The resource already has an identity with another name.</exception>
        public IdentityResource WithIdentity()
        {
            ArgumentNullException.ThrowIfNull(resource);
            return resource.WithIdentity(resource.Name);
        }

        /// <summary>
        /// Attaches a named identity that the resource runs as.
        /// </summary>
        /// <param name="name">The identity name.</param>
        /// <returns>The attached identity, not the resource.</returns>
        /// <exception cref="ArgumentNullException">The resource is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
        /// <exception cref="InvalidOperationException">The resource already has an identity with another name.</exception>
        /// <remarks>
        /// A resource has at most one identity. The identity is applied before the resource, and its
        /// principal ID is assigned when the model is built. Repeating the call with the same name returns the
        /// identity already attached, so a callback that runs on every build can attach it. Identity names and
        /// assignment names must be unique in a model, and <c>WithIdentity()</c> with no name uses the resource's
        /// name. Because it returns the identity, a one-line factory such as
        /// <c>context => new WebResource(name).WithIdentity()</c> would add the identity and not the resource.
        /// </remarks>
        public IdentityResource WithIdentity(ResourceName name)
        {
            ArgumentNullException.ThrowIfNull(resource);
            ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
            if (resource.TryGetIdentity(out var existing))
            {
                return existing.Name == name ? existing
                    : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                        IdentityErrorMessages.IdentityAlreadyAttached, resource.Id, existing.Name));
            }

            var identity = new IdentityResource(name);
            resource.Bind(new IdentityResourceBinding(identity));
            return identity;
        }

        /// <summary>
        /// Gets the identity attached to the resource by <c>WithIdentity</c>, if it has one.
        /// </summary>
        /// <param name="identity">The attached identity.</param>
        /// <returns><see langword="true"/> when the resource has an attached identity.</returns>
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
