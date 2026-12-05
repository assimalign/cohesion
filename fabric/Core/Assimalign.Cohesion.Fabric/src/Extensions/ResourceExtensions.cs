using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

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
        /// 
        /// </summary>
        /// <typeparam name="TResource"></typeparam>
        /// <returns></returns>
        public IEnumerable<TResource> GetResourceOfType<TResource>() where TResource : IResource
        {
            ArgumentNullException.ThrowIfNull(model);

            IReadOnlyList<IResourceModelEntry> entries = model.Entries;

            for (int i = 0; i < entries.Count; i++)
            {
                IResourceModelEntry entry = entries[i];

                if (entry is TResource resource)
                {
                    yield return resource;
                }
            }
        }
    }



    extension(IResourceModelBuilder builder)
    {
        public IResourceModelBuilder AddResource<TResource>(ResourceName name,
            Action<IResourceModelContext, TResource> configure) where TResource : Resource, new()
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
            ArgumentNullException.ThrowIfNull(configure);
            return builder.AddResource(context =>
            {
                var resource = new TResource { Name = name };
                configure(context, resource);
                return resource;
            });
        }
    }
}
