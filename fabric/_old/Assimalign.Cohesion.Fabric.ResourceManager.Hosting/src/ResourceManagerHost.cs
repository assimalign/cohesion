using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.Platforms;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;
using Assimalign.Cohesion.Fabric.ResourceManager.Internal;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting;

/// <summary>
/// Deploys application resource models to one platform and holds each application's deployed state.
/// </summary>
public sealed class ResourceManagerHost : Host<ResourceManagerContext>, IResourceManager, IResourceManagerClient
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _startup = new(1, 1);
    private readonly Dictionary<ApplicationId, ResourceManagerApplication> _applications = [];
    private readonly IResourceManagerStateStore _store = new InMemoryResourceManagerStateStore();
    private readonly TimeSpan _readinessTimeout;
    private readonly TimeProvider _timeProvider;
    private ResourceManagerHttpService? _http;

    internal ResourceManagerHost(ResourceManagerContext context, TimeSpan readinessTimeout, TimeProvider timeProvider) : base(new Options())
    {
        Context = context;
        _readinessTimeout = readinessTimeout;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public override ResourceManagerContext Context { get; }

    /// <summary>
    /// Gets the bound HTTP endpoint while the host is started, or null when no listener is running.
    /// </summary>
    public IPEndPoint? HttpEndpoint => Context.State == HostState.Started && _http?.BoundEndpoint is { } bound
        ? (IPEndPoint)bound.Create(bound.Serialize())
        : null;

    internal void UseHttp(IPEndPoint endpoint)
    {
        _http = new ResourceManagerHttpService(this, endpoint);
        Context.HttpService = _http;
    }

    IResourceManagerContext IResourceManager.Context => Context;

    Task IResourceManager.StartAsync(CancellationToken cancellationToken) => ((IHost)this).StartAsync(cancellationToken);

    Task IResourceManager.StopAsync(CancellationToken cancellationToken) => ((IHost)this).StopAsync(cancellationToken);

    /// <summary>
    /// Gets a runner that starts this host as needed, deploys application models and reports their results to the console.
    /// </summary>
    /// <returns>
    /// A runner whose submission throws <see cref="InvalidOperationException"/> if the host is stopping,
    /// stopped or disposed, or if the deployment reports an error.
    /// </returns>
    /// <remarks>The caller retains ownership of the host and its lifetime.</remarks>
    public IApplicationRunner AsRunner() => new ResourceManagerApplicationRunner(this, Resources.Revision, Resources.Diagnostic, ResourceManagerErrorMessages.DeploymentFailed, EnsureStartedAsync);

    internal async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        await _startup.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = Context.State;
            if (state is HostState.Stopping or HostState.Stopped)
            {
                throw new InvalidOperationException(ResourceManagerErrorMessages.HostStopped);
            }
            if (state != HostState.Started)
            {
                // The host outlives an individual submission.
                await ((IHost)this).StartAsync().ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException exception) when (exception.ObjectName == typeof(ResourceManagerHost).FullName)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.HostStopped, exception);
        }
        finally
        {
            _startup.Release();
        }
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="model"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The selected model has a missing or duplicated resource, a missing prerequisite, or a cycle.</exception>
    public ValueTask<ResourceDeployResult> DeployAsync(ResourceModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        var tenant = model.Tenant;
        if (!tenant.Equals(Context.Tenant))
        {
            var diagnostic = new ResourceDiagnostic(ResourceDiagnosticSeverity.Error, nameof(ResourceManagerErrorMessages.TenantMismatch),
                string.Format(CultureInfo.CurrentCulture, ResourceManagerErrorMessages.TenantMismatch, tenant.Name));
            return ValueTask.FromResult(new ResourceDeployResult(0, [diagnostic]));
        }
        var selected = model.SelectPlatform(Context.Platform.Name);
        var manifest = ResourceManagerManifest.Create(selected);
        ResourceManagerApplication state;
        lock (_gate)
        {
            if (!_applications.TryGetValue(model.Application, out state!))
            {
                state = new ResourceManagerApplication(model.Application, Context.Providers, Context.Actions,
                    Context.PatchOptions, _store, _readinessTimeout, _timeProvider);
                _applications.Add(model.Application, state);
            }
        }
        return state.DeployAsync(manifest, cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="KeyNotFoundException">The application has no deployment, or the resource is not in it.</exception>
    public ValueTask<ResourceReadResult> GetResourceAsync(ResourceAddress resource, CancellationToken cancellationToken = default)
        => GetState(resource.Application).GetResourceAsync(resource.Resource, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ResourceApplicationSummary>> GetApplicationsAsync(CancellationToken cancellationToken = default)
        => _store.ListAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask<ResourceApplicationResult> GetApplicationAsync(ApplicationId application, CancellationToken cancellationToken = default)
        => GetState(application).GetApplicationAsync(cancellationToken);

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="KeyNotFoundException">The application has no deployment, or the resource is not in it.</exception>
    /// <exception cref="InvalidOperationException">
    /// The revision is no longer current, or a property is not writable or is named twice.
    /// </exception>
    /// <exception cref="ArgumentException">The change names no property, or a value is missing or has the wrong type.</exception>
    public ValueTask<ResourceChangeResult> ChangeAsync(ResourceChangeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return GetState(request.Resource.Application).ChangeAsync(request, cancellationToken);
    }

    /// <summary>
    /// Runs an action registered for the resource's category.
    /// </summary>
    /// <param name="request">The resource, the revision the caller read, the action name and its input.</param>
    /// <param name="cancellationToken">Cancels the action.</param>
    /// <returns>The action output or its reported error.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The action name is empty, or the input does not match the action's input type.</exception>
    /// <exception cref="KeyNotFoundException">The application has no deployment, or the resource is not in it.</exception>
    /// <exception cref="InvalidOperationException">The revision is no longer current, or the category has no action with that name.</exception>
    public ValueTask<ResourceManagerResult<ResourceActionResult>> InvokeActionAsync(ResourceActionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Action, nameof(request));
        if (!request.ApplicationId.Tenant.Equals(request.TenantId))
        {
            throw new ResourceNotDeployedException(string.Format(CultureInfo.CurrentCulture,
                ResourceManagerErrorMessages.DeploymentMissing, request.ApplicationId));
        }
        return GetState(request.ApplicationId).InvokeActionAsync(request, cancellationToken);
    }

    /// <summary>
    /// Gets a client that checks the caller's access before each deploy, read, change and action.
    /// </summary>
    /// <param name="credential">The caller's credential, passed to the access provider.</param>
    /// <returns>The client. A denied check throws <see cref="UnauthorizedAccessException"/> before the call runs.</returns>
    /// <exception cref="ArgumentException"><paramref name="credential"/> is <see langword="null"/>, empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">The resource manager was built without an access provider.</exception>
    public IResourceManagerClient AsCaller(string credential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credential);
        var access = Context.AccessProvider ?? throw new InvalidOperationException(ResourceManagerErrorMessages.AccessProviderMissing);
        return new CallerResourceManagerClient(this, access, credential);
    }

    internal ValueTask<ResourceChangeResult> ChangeAsync(ResourceAddress address, ResourceChangeDocument document, CancellationToken cancellationToken)
        => GetState(address.Application).ChangeAsync(address.Resource, document, cancellationToken);

    internal ValueTask<ResourceManagerResult<ResourceActionResult>> InvokeActionAsync(ResourceAddress address, string verb,
        ResourceActionDocument document, CancellationToken cancellationToken)
        => GetState(address.Application).InvokeActionAsync(address.Resource, verb, document, cancellationToken);

    private ResourceManagerApplication GetState(ApplicationId application)
    {
        lock (_gate)
        {
            return application.Tenant.Equals(Context.Tenant) && _applications.TryGetValue(application, out var state) ? state
                : throw new ResourceNotDeployedException(string.Format(CultureInfo.CurrentCulture,
                    ResourceManagerErrorMessages.DeploymentMissing, application));
        }
    }

    private sealed class Options : HostOptions<ResourceManagerContext>;
}
