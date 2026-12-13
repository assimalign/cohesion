using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Exposes resources and external models configured during a model build.
/// </summary>
public sealed class ResourceModelContext
{
    private readonly List<Resource> _resources = [];
    private readonly Dictionary<ResourceId, Resource> _resourcesById = [];
    private readonly List<ResourceModel> _remoteModels = [];
    private readonly Dictionary<string, ResourceModel> _remoteModelsByScope = new(StringComparer.Ordinal);
    private List<ResourceId>? _dependencies;

    internal ResourceModelContext(ResourceScope scope)
    {
        Scope = scope;
        Resources = _resources.AsReadOnly();
        RemoteModels = _remoteModels.AsReadOnly();
    }

    /// <summary>
    /// Gets the owner of the model being built.
    /// </summary>
    public ResourceScope Scope { get; }

    /// <inheritdoc />
    public IReadOnlyList<Resource> Resources { get; }

    /// <inheritdoc />
    public IReadOnlyList<ResourceModel> RemoteModels { get; }

    /// <summary>
    /// Gets the previously declared resource and records it as a prerequisite of the current declaration.
    /// </summary>
    /// <param name="resourceId">The ID to resolve.</param>
    /// <exception cref="ArgumentException"><paramref name="resourceId"/> has no value.</exception>
    /// <exception cref="KeyNotFoundException">The resource has not been configured in this model.</exception>
    public Resource Require(ResourceId resourceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId.Value, nameof(resourceId));
        if (!_resourcesById.TryGetValue(resourceId, out var resource))
        {
            throw new KeyNotFoundException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourceNotConfigured, resourceId));
        }
        _dependencies?.Add(resourceId);
        return resource;
    }

    /// <summary>
    /// Gets a configured local resource as the requested type and records it as a prerequisite of the
    /// declaration being configured.
    /// </summary>
    /// <typeparam name="TResource">The type the resource must have.</typeparam>
    /// <param name="resourceId">The ID of the resource.</param>
    /// <returns>The resource configured earlier in this build.</returns>
    /// <exception cref="KeyNotFoundException">The resource has not been configured in this model.</exception>
    /// <exception cref="InvalidOperationException">The resource is not a <typeparamref name="TResource"/>.</exception>
    public TResource Require<TResource>(ResourceId resourceId) where TResource : Resource
    {
        Resource resource = Require(resourceId);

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
        ResourceId resourceId) where TResource : Resource
        => Require<TResource>(new ApplicationId(new TenantId(tenant), application), resourceId);

    /// <summary>
    /// Resolves a resource in the named scope and records a prerequisite when the resource is local.
    /// </summary>
    public TResource Require<TResource>(ResourceScope scope, ResourceId resourceId) where TResource : Resource
    {
        var path = scope.GetPath();
        ArgumentException.ThrowIfNullOrWhiteSpace(path, nameof(scope));
        if (Scope.GetPath() == path)
        {
            return Require<TResource>(resourceId);
        }

        if (!_remoteModelsByScope.TryGetValue(path, out var model))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.RemoteModelMissing, path));
        }

        ResourceDefinition? definition = model.Definitions.FirstOrDefault(p => p.Resource.Id == resourceId);

        if (definition is null)
        {
            throw new KeyNotFoundException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.RemoteResourceMissing, resourceId, path));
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
    public TResource Require<TResource>(ResourceReference<TResource> reference) where TResource : Resource
    {
        return Require<TResource>(reference.Id);
    }


    /// <summary>
    /// Includes a resource contributed by a declaration or binding in the current build.
    /// </summary>
    internal bool AddResource(Resource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var id = resource.Id;
        ArgumentException.ThrowIfNullOrWhiteSpace(id.Value, nameof(resource));
        if (_resourcesById.TryAdd(id, resource))
        {
            _resources.Add(resource);
            return true;
        }
        if (!ReferenceEquals(_resourcesById[id], resource))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourceIdDuplicate, id));
        }
        return false;
    }

    internal void AddExternalModel(ResourceModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var key = model.Scope.GetPath();
        if (_remoteModelsByScope.TryAdd(key, model))
        {
            _remoteModels.Add(model);
        }
        else if (!ReferenceEquals(_remoteModelsByScope[key], model))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RemoteModelDuplicate, key));
        }
    }

    internal void Configure(Action configure, List<ResourceId> dependencies)
    {
        _dependencies = dependencies;
        try
        {
            configure();
        }
        finally
        {
            _dependencies = null;
        }
    }
}
