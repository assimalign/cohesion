using System;
using System.Collections.Generic;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Exposes resources and external models configured during a model build.
/// </summary>
public sealed class ResourceModelContext : IResourceModelContext
{
    private readonly List<IResource> _resources = [];
    private readonly Dictionary<ResourceId, IResource> _resourcesById = [];
    private readonly List<IResourceModel> _remoteModels = [];
    private readonly Dictionary<ApplicationId, IResourceModel> _remoteModelsById = [];
    private List<ResourceId>? _dependencies;

    internal ResourceModelContext(ApplicationId application)
    {
        Application = application;
        Resources = _resources.AsReadOnly();
        RemoteModels = _remoteModels.AsReadOnly();
    }

    /// <inheritdoc />
    public TenantId Tenant => Application.Tenant;

    /// <inheritdoc />
    public ApplicationId Application { get; }

    /// <inheritdoc />
    public IReadOnlyList<IResource> Resources { get; }

    /// <inheritdoc />
    public IReadOnlyList<IResourceModel> RemoteModels { get; }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="resourceId"/> has no value.</exception>
    /// <exception cref="KeyNotFoundException">The resource has not been configured in this model.</exception>
    public IResource Require(ResourceId resourceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId.Value, nameof(resourceId));
        if (!_resourcesById.TryGetValue(resourceId, out var resource))
        {
            throw new KeyNotFoundException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourceNotConfigured, resourceId));
        }
        _dependencies?.Add(resourceId);
        return resource;
    }

    internal bool AddResource(IResource resource)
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

    internal void AddExternalModel(IResourceModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var key = model.Application;
        if (_remoteModelsById.TryAdd(key, model))
        {
            _remoteModels.Add(model);
        }
        else if (!ReferenceEquals(_remoteModelsById[key], model))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RemoteModelDuplicate, key));
        }
    }

    internal T Configure<T>(Func<T> configure, List<ResourceId> dependencies)
    {
        _dependencies = dependencies;
        try
        {
            return configure();
        }
        finally
        {
            _dependencies = null;
        }
    }
}
