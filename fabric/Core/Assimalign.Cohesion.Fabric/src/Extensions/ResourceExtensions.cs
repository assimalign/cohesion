using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides typed lookup operations for resources, bindings, and models.
/// </summary>
public static partial class ResourceExtensions
{
    extension(Resource resource)
    {


        /// <summary>
        /// Binds an authored resource and configures its target during the model build.
        /// </summary>
        public void Bind(Resource target, Action<ResourceModelContext, ResourceBinding> configure,
            ResourceBindingOrder order = ResourceBindingOrder.ReferenceFirst)
        {
            ArgumentNullException.ThrowIfNull(resource);
            ArgumentNullException.ThrowIfNull(configure);
            resource.Bind(new ResourceBinding(target, order, configure));
        }

        /// <summary>
        /// Gets the first binding target of the requested resource type.
        /// </summary>
        public bool TryGetBoundResource<TResource>([NotNullWhen(true)] out TResource? target) where TResource : Resource
        {
            ArgumentNullException.ThrowIfNull(resource);
            target = resource.Bindings.Select(binding => binding.Target).OfType<TResource>().FirstOrDefault();
            return target is not null;
        }
    }


    extension(ResourceModel model)
    {
        /// <summary>
        /// Gets the model's resources of the requested type in declaration order.
        /// </summary>
        /// <typeparam name="TResource">The resource type to find.</typeparam>
        /// <returns>The resources assignable to <typeparamref name="TResource"/>.</returns>
        /// <exception cref="ArgumentNullException">The model is <see langword="null"/>.</exception>
        public IEnumerable<TResource> GetResourceOfType<TResource>() where TResource : Resource
        {
            ArgumentNullException.ThrowIfNull(model);

            IReadOnlyList<ResourceDefinition> entries = model.Definitions;

            for (int i = 0; i < entries.Count; i++)
            {
                ResourceDefinition entry = entries[i];

                if (entry.Resource is TResource resource)
                {
                    yield return resource;
                }
            }
        }
    }


    extension(ResourceModelBuilder builder)
    {
        /// <summary>
        /// Registers an asynchronous model resolver to run during build, before every local resource
        /// declaration.
        /// </summary>
        /// <remarks>
        /// The build is synchronous, so it waits for the task the resolver returns.
        /// </remarks>
        /// <param name="configure">The resolver that returns the external model.</param>
        /// <returns>The builder.</returns>
        /// <exception cref="ArgumentNullException">The builder is <see langword="null"/>.</exception>
        public ResourceModelBuilder AddExternalModel(Func<ResourceModelContext, Task<ResourceModel>> configure)
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.AddRemoteModel((context) =>
            {
                // We can allow thread blocking here since build is synchronous
                ResourceModel model = configure.Invoke(context)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult();

                return model;
            });
        }
    }
}
