using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Internal;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

/// <summary>
/// Checks one caller's access before each call, then forwards it to the resource manager.
/// </summary>
internal sealed class CallerResourceManagerClient : IResourceManagerClient
{
    private readonly ResourceManagerHost _manager;
    private readonly IResourceAccessProvider _access;
    private readonly string _credential;

    internal CallerResourceManagerClient(ResourceManagerHost manager, IResourceAccessProvider access, string credential)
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

    public async ValueTask<IReadOnlyList<ResourceApplicationSummary>> GetApplicationsAsync(CancellationToken cancellationToken = default)
    {
        var applications = await _manager.GetApplicationsAsync(cancellationToken).ConfigureAwait(false);
        var visible = new List<ResourceApplicationSummary>(applications.Count);
        foreach (var application in applications)
        {
            if (await _access.CheckAccessAsync(_credential, ResourceManagerPermissions.ReadApplication, application.Application,
                cancellationToken).ConfigureAwait(false))
            {
                visible.Add(application);
            }
        }
        return visible;
    }

    public async ValueTask<ResourceApplicationResult> GetApplicationAsync(ApplicationId application, CancellationToken cancellationToken = default)
    {
        var permission = ResourceManagerPermissions.ReadApplication;
        Demand(await _access.CheckAccessAsync(_credential, permission, application, cancellationToken).ConfigureAwait(false),
            permission, application.ToString());
        return await _manager.GetApplicationAsync(application, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<ResourceReadResult> GetResourceAsync(ResourceAddress resource, CancellationToken cancellationToken = default)
    {
        var permission = ResourceManagerPermissions.Read(resource.Resource.Category);
        Demand(await _access.CheckAccessAsync(_credential, permission, resource, cancellationToken).ConfigureAwait(false),
            permission, resource.ToString());
        return await _manager.GetResourceAsync(resource, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<ResourceChangeResult> ChangeAsync(ResourceChangeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await DemandAsync(ResourceManagerPermissions.Write(request.Resource.Resource.Category), request.Resource, cancellationToken).ConfigureAwait(false);
        return await _manager.ChangeAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<ResourceManagerResult<ResourceActionResult>> InvokeActionAsync(ResourceActionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Action, nameof(request));
        var permission = ResourceManagerPermissions.Action(request.Resource.Category, request.Action);
        var scope = new ResourceAddress(request.ApplicationId, request.Resource);
        await DemandAsync(permission, scope, cancellationToken).ConfigureAwait(false);
        return await _manager.InvokeActionAsync(request, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<ResourceChangeResult> ChangeAsync(ResourceAddress address, ResourceChangeDocument document,
        CancellationToken cancellationToken)
    {
        await DemandAsync(ResourceManagerPermissions.Write(address.Resource.Category), address, cancellationToken).ConfigureAwait(false);
        return await _manager.ChangeAsync(address, document, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<ResourceManagerResult<ResourceActionResult>> InvokeActionAsync(ResourceAddress address, string verb, ResourceActionDocument document,
        CancellationToken cancellationToken)
    {
        await DemandAsync(ResourceManagerPermissions.Action(address.Resource.Category, verb), address, cancellationToken).ConfigureAwait(false);
        return await _manager.InvokeActionAsync(address, verb, document, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask DemandAsync(string permission, ResourceAddress address, CancellationToken cancellationToken)
        => Demand(await _access.CheckAccessAsync(_credential, permission, address, cancellationToken).ConfigureAwait(false),
            permission, address.ToString());

    private static void Demand(bool granted, string permission, string scope)
    {
        if (!granted)
        {
            throw new ResourceAccessDeniedException(string.Format(CultureInfo.CurrentCulture,
                ResourceManagerErrorMessages.AccessDenied, permission, scope));
        }
    }
}
