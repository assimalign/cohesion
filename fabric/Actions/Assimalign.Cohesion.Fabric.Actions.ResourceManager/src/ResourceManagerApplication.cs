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
    private readonly Func<ResourceChangeRequest, bool> _authorizeChange;
    private Dictionary<ResourceId, ResourceState> _resources = [];
    private ResourceModel? _manifest;
    private long _revision;

    private ResourceManagerApplication(IEnumerable<IResourceActionProvider> providers,
        Func<ResourceActionRequest, bool> authorize, Func<ResourceChangeRequest, bool> authorizeChange)
    {
        _authorize = authorize;
        _authorizeChange = authorizeChange;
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
    /// <remarks>Property changes are refused, because no change authorizer is supplied.</remarks>
    public static ResourceManagerApplication Create(IEnumerable<IResourceActionProvider> providers,
        Func<ResourceActionRequest, bool> authorize)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(authorize);
        return new ResourceManagerApplication(providers, authorize, static _ => false);
    }

    /// <summary>
    /// Creates an in-memory ResourceManager application for action dispatch and property changes.
    /// </summary>
    /// <param name="providers">The providers registered for this deployment target.</param>
    /// <param name="authorize">Checks the caller's permission for the targeted action.</param>
    /// <param name="authorizeChange">Checks the caller's permission for the targeted property change.</param>
    /// <returns>The application's management state.</returns>
    public static ResourceManagerApplication Create(IEnumerable<IResourceActionProvider> providers,
        Func<ResourceActionRequest, bool> authorize, Func<ResourceChangeRequest, bool> authorizeChange)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(authorize);
        ArgumentNullException.ThrowIfNull(authorizeChange);
        return new ResourceManagerApplication(providers, authorize, authorizeChange);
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
            resources.Add(entry.Resource.Id, new ResourceState(entry, actions));
        }

        lock (_gate)
        {
            if (_manifest is { } current &&
                (!current.Tenant.Equals(manifest.Tenant) || !current.Application.Equals(manifest.Application)))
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
    /// Dispatches an authorized action to the provider for the resource category.
    /// </summary>
    /// <param name="request">The transport-neutral action request.</param>
    /// <param name="cancellationToken">Cancels the action.</param>
    /// <returns>The provider result.</returns>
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
        return result;
    }

    /// <summary>
    /// Replaces properties of one deployed resource. The merged resource is validated by its definition before it is stored.
    /// </summary>
    /// <param name="request">The resource, the revision the caller read, and the properties to replace.</param>
    /// <param name="cancellationToken">Cancels the change.</param>
    /// <returns>The validation outcome. When it has an error, nothing was changed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller is not authorized to change the resource.</exception>
    /// <exception cref="KeyNotFoundException">The application has no deployment, or the resource is not in it.</exception>
    /// <exception cref="InvalidOperationException">
    /// The revision is no longer current, the resource changed meanwhile, the resource does not allow state change,
    /// or a property is not writable or is named twice.
    /// </exception>
    /// <exception cref="ArgumentException">The change names no property, or a value is missing or has the wrong type.</exception>
    public async ValueTask<ResourceValidationContext> ChangeAsync(ResourceChangeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_authorizeChange(request))
        {
            throw new UnauthorizedAccessException(ErrorMessages.ChangeUnauthorized);
        }

        ResourceState state;
        lock (_gate)
        {
            CheckDeployment(request.Resource.Application, request.Revision);
            state = GetResourceState(request.Resource.Resource);
        }

        var changed = state.Definition.WithChanges(request.Changes);
        var validation = new ResourceValidationContext();
        await changed.ValidateAsync(validation, cancellationToken).ConfigureAwait(false);
        if (validation.HasError)
        {
            return validation;
        }

        // The category's provider applies the changed resource here, as it does for a deploy, once
        // ResourceOperationContext carries the resource.
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckDeployment(request.Resource.Application, request.Revision);
            if (!ReferenceEquals(GetResourceState(request.Resource.Resource), state))
            {
                throw new InvalidOperationException(ErrorMessages.ActionResourceChanged);
            }
            _resources[request.Resource.Resource] = state with { Definition = changed };
        }
        return validation;
    }

    private void CheckRevision(ResourceActionRequest request)
    {
        if (_manifest is not { } manifest ||
            !manifest.Tenant.Equals(request.TenantId) || !manifest.Application.Equals(request.ApplicationId))
        {
            throw new KeyNotFoundException(ErrorMessages.ActionDeploymentMissing);
        }
        if (request.Revision != _revision)
        {
            throw new InvalidOperationException(ErrorMessages.ActionRevisionChanged);
        }
    }

    private void CheckDeployment(ApplicationId application, long revision)
    {
        if (_manifest is not { } manifest || !manifest.Application.Equals(application))
        {
            throw new KeyNotFoundException(ErrorMessages.ActionDeploymentMissing);
        }
        if (revision != _revision)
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
            registered.InputType == exposed.InputType;

    private sealed record ResourceState(ResourceDefinition Definition, IReadOnlyDictionary<string, ResourceActionDefinition> Actions)
    {
        public IResource Resource => Definition.Resource;
    }
}
