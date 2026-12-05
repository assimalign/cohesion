using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Exposes resources and external models configured during a model build.
/// </summary>
public sealed class ResourceModelContext : IResourceModelContext
{
    private readonly List<IResource> _resources = [];
    private readonly Dictionary<ResourceId, IResource> _resourcesById = [];
    private readonly List<IResourceModel> _remoteModels = [];
    private readonly Dictionary<(TenantId Tenant, ApplicationId Application), IResourceModel> _remoteModelsById = [];
    private List<ResourceId>? _dependencies;

    internal ResourceModelContext(TenantInfo tenant, ApplicationInfo application)
    {
        Tenant = tenant;
        Application = application;
        Resources = _resources.AsReadOnly();
        RemoteModels = _remoteModels.AsReadOnly();
    }

    public TenantInfo Tenant { get; }
    public ApplicationInfo Application { get; }
    public IReadOnlyList<IResource> Resources { get; }
    public IReadOnlyList<IResourceModel> RemoteModels { get; }

    public IResource Require(ResourceId resourceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId.Value, nameof(resourceId));
        if (!_resourcesById.TryGetValue(resourceId, out var resource))
        {
            throw new KeyNotFoundException($"Resource '{resourceId}' has not been configured in this model.");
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
            throw new InvalidOperationException($"The model contains distinct resources with ID '{id}'.");
        }
        return false;
    }

    internal void AddExternalModel(IResourceModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var key = (model.Tenant.Id, model.Application.Id);
        if (_remoteModelsById.TryAdd(key, model))
        {
            _remoteModels.Add(model);
        }
        else if (!ReferenceEquals(_remoteModelsById[key], model))
        {
            throw new InvalidOperationException($"More than one model was supplied for '{key.Item1}/{key.Item2}'.");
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
