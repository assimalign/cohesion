using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides typed lookup operations for resources, bindings, and models.
/// </summary>
public static class ResourceExtensions
{
    extension(IBindableResource resource)
    {
        public bool TryGetBinding<TBinding>([NotNullWhen(true)] out TBinding? binding) where TBinding : class, IResourceBinding
        {
            ArgumentNullException.ThrowIfNull(resource);
            binding = resource.Bindings.OfType<TBinding>().FirstOrDefault();
            return binding is not null;
        }
    }

    extension(IResourceModelContext context)
    {
        public ResourceId CreateResourceId(ResourceName name, ResourceCategory category) => new(name, category);

        public TResource Require<TResource>(ResourceId resourceId) where TResource : IResource
        {
            var resource = context.Require(resourceId);
            return resource is TResource typed ? typed
                : throw new InvalidOperationException($"Resource '{resourceId}' is not a {typeof(TResource).Name}.");
        }
    }


    extension(IResourceModel model)
    {
        /// <summary>
        /// Gets the model's resources of the requested type in declaration order.
        /// </summary>
        /// <typeparam name="TResource">The resource type to find.</typeparam>
        /// <returns>The resources assignable to <typeparamref name="TResource"/>.</returns>
        /// <exception cref="ArgumentNullException">The model is <see langword="null"/>.</exception>
        public IEnumerable<TResource> GetResourceOfType<TResource>() where TResource : IResource
        {
            ArgumentNullException.ThrowIfNull(model);

            IReadOnlyList<IResourceModelEntry> entries = model.Entries;

            for (int i = 0; i < entries.Count; i++)
            {
                IResourceModelEntry entry = entries[i];

                if (entry.Resource is TResource resource)
                {
                    yield return resource;
                }
            }
        }
    }
}
