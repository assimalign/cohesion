using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting;

/// <summary>
/// The state shared by a running resource manager.
/// </summary>
public sealed class ResourceManagerContext : HostContext, IResourceManagerContext
{
    private IReadOnlyDictionary<ResourceCategory, IResourceProvider> _providers =
        new Dictionary<ResourceCategory, IResourceProvider>();

    internal ResourceManagerContext(TenantId tenant, IResourcePlatform platform, ResourcePatchOptions patchOptions)
    {
        Tenant = tenant;
        Platform = platform;
        PatchOptions = patchOptions;
    }

    /// <inheritdoc />
    public TenantId Tenant { get; }

    /// <inheritdoc />
    public IResourcePlatform Platform { get; }

    /// <inheritdoc />
    public override IHostEnvironment Environment { get; } = new HostEnvironment(AppEnvironment.GetEnvironmentName());

    /// <inheritdoc />
    public override IEnumerable<IHostService> HostedServices => HttpService is { } service ? [service] : [];

    internal IHostService? HttpService { get; set; }

    internal IReadOnlyDictionary<ResourceCategory, IResourceProvider> Providers => _providers;

    internal ResourceManagerPipeline Actions { get; } = new();

    internal IResourceAccessProvider? AccessProvider { get; set; }

    internal ResourcePatchOptions PatchOptions { get; }

    internal void SetProviders(IReadOnlyDictionary<ResourceCategory, IResourceProvider> providers) => _providers = providers;
}
