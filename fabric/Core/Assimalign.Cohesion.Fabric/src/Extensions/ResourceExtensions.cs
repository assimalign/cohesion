using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;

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
            IResource resource = context.Require(resourceId);

            return resource is TResource typed ? typed
                : throw new InvalidOperationException($"Resource '{resourceId}' is not a {typeof(TResource).Name}.");
        }


        public TResource Require<TResource>(
            TenantName tenant, 
            ApplicationName application, 
            ResourceId resourceId) where TResource : IResource
        {
            if (context.Tenant.Name == tenant && context.Application.Name == application)
            {
                return context.Require<TResource>(resourceId);
            }

            IResourceModel? model = context.RemoteModels.FirstOrDefault(model =>
            {
                return model.Tenant.Name.Equals(tenant) && model.Application.Name.Equals(application);
            });

            if (model is null)
            {
                throw new InvalidOperationException("");
            }

            IResourceDefinition definition = model.Definitions.First(p => p.Resource.Id == resourceId);

            if (definition.Resource is not TResource resource)
            {
                throw new InvalidOperationException("");
            }

            return resource;
        }

        /// <summary>
        /// Gets the configured resource a typed reference names and records it as a prerequisite of the
        /// declaration being configured.
        /// </summary>
        /// <typeparam name="TResource">The type of the referenced resource.</typeparam>
        /// <param name="reference">The reference to resolve.</param>
        /// <returns>The resource configured earlier in this build.</returns>
        /// <exception cref="ArgumentException">The reference carries no ID.</exception>
        /// <exception cref="KeyNotFoundException">The resource has not been configured in this model.</exception>
        /// <exception cref="InvalidOperationException">The resource is not a <typeparamref name="TResource"/>.</exception>
        public TResource Require<TResource>(ResourceReference<TResource> reference) where TResource : IResource
        {
            return context.Require<TResource>(reference.Id);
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

            IReadOnlyList<IResourceDefinition> entries = model.Definitions;

            for (int i = 0; i < entries.Count; i++)
            {
                IResourceDefinition entry = entries[i];

                if (entry.Resource is TResource resource)
                {
                    yield return resource;
                }
            }
        }
    }


    extension(IResourceModelBuilder builder)
    {
        public IResourceModelBuilder AddExternalModel(Func<IResourceModelContext, Task<IResourceModel>> configure)
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.AddRemoteModel((context) =>
            {
                // We can allow thread blocking here since build is synchronous
                IResourceModel model = configure.Invoke(context)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult();

                return model;
            });
        }
    }
}
