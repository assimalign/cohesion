using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Platforms;
using Assimalign.Cohesion.Fabric.ResourceManager.Actions;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceManagerPipeline : IResourceManagerPipeline, IResourceManagerPipelineBuilder
{
    private readonly Dictionary<(bool Tenant, ResourceCategory Category, ResourceName Name), ResourceActionCallback> _actions = [];
    private PlatformName? _selected;
    private bool _sealed;

    public IResourceManagerPipelineBuilder UsePlatform(PlatformName name)
    {
        EnsureOpen();
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        _selected = name;
        return this;
    }

    public IResourceManagerPipelineBuilder UseTenantAction(ResourceCategory category, ResourceName name, ResourceActionCallback callback)
        => Register(true, category, name, callback);

    public IResourceManagerPipelineBuilder UseApplicationAction(ResourceCategory category, ResourceName name, ResourceActionCallback callback)
        => Register(false, category, name, callback);

    public async Task InvokeAsync<TContext>(TContext context, CancellationToken cancellationToken = default)
    {
        if (context is not ResourceActionContext action)
        {
            throw new NotSupportedException(string.Format(CultureInfo.CurrentCulture,
                ResourceManagerErrorMessages.ContextUnsupported, typeof(TContext).FullName));
        }
        cancellationToken.ThrowIfCancellationRequested();
        var key = (action.Address.Scope.IsTenant(out _), action.Address.Resource.Category, action.Action);
        if (!_actions.TryGetValue(key, out var callback))
        {
            action.Result = new ResourceActionError(ResourceManagerErrorCodes.Refused, string.Format(CultureInfo.CurrentCulture,
                ResourceManagerErrorMessages.ActionNotExposed, action.Action, action.Address.Resource));
            return;
        }
        action.Result = await callback(action, cancellationToken).ConfigureAwait(false);
    }

    internal IResourceManagerPlatform Select(IReadOnlyList<IResourceManagerPlatform> platforms)
    {
        _sealed = true;
        if (platforms.Select(platform => platform.Name).Distinct().Count() != platforms.Count)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.PlatformDuplicate);
        }
        if (_selected is { } name)
        {
            return platforms.FirstOrDefault(platform => platform.Name.Equals(name))
                ?? throw new InvalidOperationException(ResourceManagerErrorMessages.PlatformUnknown);
        }
        return platforms.Count == 1 ? platforms[0] : throw new InvalidOperationException(ResourceManagerErrorMessages.PlatformSelection);
    }

    private ResourceManagerPipeline Register(bool tenant, ResourceCategory category, ResourceName name, ResourceActionCallback callback)
    {
        EnsureOpen();
        ArgumentException.ThrowIfNullOrWhiteSpace(category?.Value, nameof(category));
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        ArgumentNullException.ThrowIfNull(callback);
        if (!_actions.TryAdd((tenant, category, name), callback))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ResourceManagerErrorMessages.ActionDuplicate, name, category));
        }
        return this;
    }

    private void EnsureOpen()
    {
        if (_sealed)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.ActionRegistrationClosed);
        }
    }
}
