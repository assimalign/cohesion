using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

/// <summary>
/// Checks one caller's access before each call, then forwards it to the resource manager.
/// </summary>
internal sealed class CallerResourceManagerClient : IResourceManagerClient
{
    private readonly IResourceManagerClient _manager;
    private readonly IResourceAccessProvider _access;
    private readonly string _credential;

    internal CallerResourceManagerClient(IResourceManagerClient manager, IResourceAccessProvider access, string credential)
    {
        _manager = manager;
        _access = access;
        _credential = credential;
    }

    public async ValueTask<ResourceDeployResult> DeployAsync(ResourceModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        var permission = ResourceManagerPermissions.Deploy;
        Demand(await _access.CheckAccessAsync(_credential, permission, model.Application, cancellationToken).ConfigureAwait(false),
            permission, model.Application.ToString());
        return await _manager.DeployAsync(model, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IResource> GetResourceAsync(ResourceAddress resource, CancellationToken cancellationToken = default)
    {
        var permission = ResourceManagerPermissions.Read(resource.Resource.Category);
        Demand(await _access.CheckAccessAsync(_credential, permission, resource, cancellationToken).ConfigureAwait(false),
            permission, resource.ToString());
        return await _manager.GetResourceAsync(resource, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<ResourceValidationContext> ChangeAsync(ResourceChangeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var permission = ResourceManagerPermissions.Write(request.Resource.Resource.Category);
        Demand(await _access.CheckAccessAsync(_credential, permission, request.Resource, cancellationToken).ConfigureAwait(false),
            permission, request.Resource.ToString());
        return await _manager.ChangeAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Action, nameof(request));
        var permission = ResourceManagerPermissions.Action(request.Resource.Category, request.Action);
        var scope = new ResourceAddress(request.ApplicationId, request.Resource);
        Demand(await _access.CheckAccessAsync(_credential, permission, scope, cancellationToken).ConfigureAwait(false),
            permission, scope.ToString());
        return await _manager.InvokeActionAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static void Demand(bool granted, string permission, string scope)
    {
        if (!granted)
        {
            throw new UnauthorizedAccessException(string.Format(CultureInfo.CurrentCulture,
                ResourceManagerErrorMessages.AccessDenied, permission, scope));
        }
    }
}
