using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager;

namespace Assimalign.Cohesion.Fabric.Actions.ResourceManager;

/// <summary>
/// Tracks one application's effective desired state and dispatches its exposed actions.
/// </summary>
public sealed class ResourceManagerApplication
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ResourceCategory, IResourceActionProvider> _providers = [];
    private readonly Func<ResourceActionRequest, bool> _authorize;
    private Dictionary<ResourceId, ResourceState> _resources = [];
    private ResourceModel? _manifest;
    private long _revision;

    private ResourceManagerApplication(IEnumerable<IResourceActionProvider> providers,
        Func<ResourceActionRequest, bool> authorize)
    {
        _authorize = authorize;
        foreach (var provider in providers)
        {
            ArgumentNullException.ThrowIfNull(provider, nameof(providers));
            _providers.Add(provider.Category, provider);
        }
    }

    /// <summary>
    /// Creates an in-memory ResourceManager application for action dispatch.
    /// </summary>
    /// <param name="providers">The providers registered for this deployment target.</param>
    /// <param name="authorize">Checks the caller's permission for the targeted action.</param>
    /// <returns>The application's management state.</returns>
    public static ResourceManagerApplication Create(IEnumerable<IResourceActionProvider> providers,
        Func<ResourceActionRequest, bool> authorize)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(authorize);
        return new ResourceManagerApplication(providers, authorize);
    }

    /// <summary>
    /// Replaces effective desired state with the application manifest for a new revision.
    /// </summary>
    /// <param name="publication">The selected desired state and exposed actions published by the AppHost.</param>
    /// <returns>The deployment revision.</returns>
    public long Deploy(ApplicationActionManifest publication)
    {
        ArgumentNullException.ThrowIfNull(publication);
        var manifest = publication.Manifest;
        var plan = ResourceManagerManifest.Create(manifest);
        var resources = new Dictionary<ResourceId, ResourceState>(plan.ApplyEntries.Count);
        foreach (var entry in plan.ApplyEntries)
        {
            var actions = new Dictionary<string, ResourceActionDefinition>(StringComparer.Ordinal);
            if (publication.Actions.TryGetValue(entry.Resource.Id, out var exposedActions))
            {
                foreach (var action in exposedActions)
                {
                    if (!_providers.TryGetValue(entry.Resource.Category, out var provider) ||
                        !provider.Actions.Any(candidate => candidate is not null && Matches(candidate, action)) ||
                        !actions.TryAdd(action.Name, action))
                    {
                        throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                            ErrorMessages.ActionDefinitionInvalid, action.Name, entry.Resource.Id), nameof(publication));
                    }
                }
            }
            resources.Add(entry.Resource.Id, new ResourceState(entry.Resource, actions));
        }

        lock (_gate)
        {
            if (_manifest is { } current &&
                (!current.Tenant.Id.Equals(manifest.Tenant.Id) || !current.Application.Id.Equals(manifest.Application.Id)))
            {
                throw new ArgumentException(ErrorMessages.DeploymentScopeMismatch, nameof(publication));
            }

            var revision = checked(_revision + 1);
            _manifest = manifest;
            _resources = resources;
            _revision = revision;
            return revision;
        }
    }

    /// <summary>
    /// Gets the effective desired state of a resource in the current deployment.
    /// </summary>
    /// <param name="resource">The resource ID.</param>
    /// <returns>The resource's effective desired state.</returns>
    public IResource GetResource(ResourceId resource)
    {
        lock (_gate)
        {
            return GetResourceState(resource).Resource;
        }
    }

    /// <summary>
    /// Dispatches an authorized action and commits any validated spec changes.
    /// </summary>
    /// <param name="request">The transport-neutral action request.</param>
    /// <param name="cancellationToken">Cancels the action.</param>
    /// <returns>The provider result after any spec changes are accepted.</returns>
    public async ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Action);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_authorize(request))
        {
            throw new UnauthorizedAccessException(ErrorMessages.ActionUnauthorized);
        }

        ResourceState state;
        ResourceActionDefinition action;
        lock (_gate)
        {
            CheckRevision(request);
            state = GetResourceState(request.Resource);
            if (!state.Actions.TryGetValue(request.Action, out action!))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ActionNotExposed, request.Action, request.Resource));
            }
            if (!action.InputType.IsInstanceOfType(request.Input))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ActionInputMismatch, request.Action, action.InputType.Name), nameof(request));
            }
        }

        var provider = _providers[state.Resource.Category];
        var result = await provider.InvokeActionAsync(new ResourceActionContext(state.Resource, request), cancellationToken)
            .ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(result);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.SpecChanges.Count == 0)
        {
            return result;
        }

        var changedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in result.SpecChanges)
        {
            if (!action.WritableSpecPaths.Contains(change.Path, StringComparer.Ordinal) || !changedPaths.Add(change.Path))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ActionSpecChangeInvalid, request.Action, change.Path));
            }
        }

        var updated = provider.ApplySpecChanges(state.Resource, result.SpecChanges);
        if (updated is null || ReferenceEquals(updated, state.Resource) || !updated.Id.Equals(state.Resource.Id) ||
            !updated.Name.Equals(state.Resource.Name) || !updated.Category.Equals(state.Resource.Category) ||
            updated.GetType() != state.Resource.GetType())
        {
            throw new InvalidOperationException(ErrorMessages.ActionResourceReplacementInvalid);
        }

        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckRevision(request);
            if (!ReferenceEquals(GetResourceState(request.Resource), state))
            {
                throw new InvalidOperationException(ErrorMessages.ActionResourceChanged);
            }
            _resources[request.Resource] = state with { Resource = updated };
        }
        return result;
    }

    private void CheckRevision(ResourceActionRequest request)
    {
        if (_manifest is not { } manifest ||
            !manifest.Tenant.Id.Equals(request.TenantId) || !manifest.Application.Id.Equals(request.ApplicationId))
        {
            throw new KeyNotFoundException(ErrorMessages.ActionDeploymentMissing);
        }
        if (request.Revision != _revision)
        {
            throw new InvalidOperationException(ErrorMessages.ActionRevisionChanged);
        }
    }

    private ResourceState GetResourceState(ResourceId resource)
        => _resources.TryGetValue(resource, out var state) ? state
            : throw new KeyNotFoundException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ActionResourceMissing, resource));

    private static bool Matches(ResourceActionDefinition registered, ResourceActionDefinition exposed)
        => string.Equals(registered.Name, exposed.Name, StringComparison.Ordinal) &&
            registered.InputType == exposed.InputType &&
            registered.WritableSpecPaths.SequenceEqual(exposed.WritableSpecPaths, StringComparer.Ordinal);

    private sealed record ResourceState(IResource Resource, IReadOnlyDictionary<string, ResourceActionDefinition> Actions);
}
