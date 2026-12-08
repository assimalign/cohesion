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
    extension(IBindableResource resource)
    {
        /// <summary>
        /// Gets the first binding of the resource that has the requested type.
        /// </summary>
        /// <typeparam name="TBinding">The type of binding to look for.</typeparam>
        /// <param name="binding">The binding, when the resource has one of that type.</param>
        /// <returns><see langword="true"/> when the resource has a binding of that type.</returns>
        /// <exception cref="ArgumentNullException">The resource is <see langword="null"/>.</exception>
        public bool TryGetBinding<TBinding>([NotNullWhen(true)] out TBinding? binding) where TBinding : class, IResourceBinding
        {
            ArgumentNullException.ThrowIfNull(resource);
            binding = resource.Bindings.OfType<TBinding>().FirstOrDefault();
            return binding is not null;
        }
    }

    extension(IResourceModelContext context)
    {
        /// <summary>
        /// Gets a configured local resource as the requested type and records it as a prerequisite of the
        /// declaration being configured.
        /// </summary>
        /// <typeparam name="TResource">The type the resource must have.</typeparam>
        /// <param name="resourceId">The ID of the resource.</param>
        /// <returns>The resource configured earlier in this build.</returns>
        /// <exception cref="KeyNotFoundException">The resource has not been configured in this model.</exception>
        /// <exception cref="InvalidOperationException">The resource is not a <typeparamref name="TResource"/>.</exception>
        public TResource Require<TResource>(ResourceId resourceId) where TResource : IResource
        {
            IResource resource = context.Require(resourceId);

            return resource is TResource typed ? typed
                : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ResourceTypeMismatch, resourceId, typeof(TResource).Name));
        }

        /// <summary>
        /// Gets a resource of the named application as the requested type.
        /// </summary>
        /// <remarks>
        /// When <paramref name="tenant"/> and <paramref name="application"/> name the application being built, the
        /// resource is a local one and is recorded as a prerequisite of the declaration being configured. Otherwise
        /// it is read from the remote model of that application, and no prerequisite is recorded.
        /// </remarks>
        /// <typeparam name="TResource">The type the resource must have.</typeparam>
        /// <param name="tenant">The tenant that owns the application.</param>
        /// <param name="application">The application that declares the resource.</param>
        /// <param name="resourceId">The ID of the resource.</param>
        /// <returns>The resource of the named application.</returns>
        /// <exception cref="ArgumentNullException">The context is <see langword="null"/>.</exception>
        /// <exception cref="KeyNotFoundException">The application's model does not contain the resource.</exception>
        /// <exception cref="InvalidOperationException">
        /// No model of the application was added to this build, or the resource is not a
        /// <typeparamref name="TResource"/>.
        /// </exception>
        public TResource Require<TResource>(
            TenantName tenant,
            ApplicationName application,
            ResourceId resourceId) where TResource : IResource
        {
            ArgumentNullException.ThrowIfNull(context);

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
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.RemoteModelMissing, application, tenant));
            }

            IResourceDefinition? definition = model.Definitions.FirstOrDefault(p => p.Resource.Id == resourceId);

            if (definition is null)
            {
                throw new KeyNotFoundException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.RemoteResourceMissing, resourceId, model.Application));
            }

            if (definition.Resource is not TResource resource)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ResourceTypeMismatch, resourceId, typeof(TResource).Name));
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
