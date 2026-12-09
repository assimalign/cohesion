using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Serialization;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting;

/// <summary>
/// The state shared by a running resource manager.
/// </summary>
public sealed class ResourceManagerContext : HostContext, IResourceManagerContext
{
    private IReadOnlyDictionary<ResourceCategory, IResourceManagerProvider> _providers =
        new Dictionary<ResourceCategory, IResourceManagerProvider>();

    internal ResourceManagerContext(TenantId tenant, IResourceManagerPlatform platform)
    {
        Tenant = tenant;
        Platform = platform;
    }

    /// <inheritdoc />
    public TenantId Tenant { get; }

    /// <inheritdoc />
    public IResourceManagerPlatform Platform { get; }

    /// <inheritdoc />
    public override IHostEnvironment Environment { get; } = new HostEnvironment(AppEnvironment.GetEnvironmentName());

    /// <inheritdoc />
    public override IEnumerable<IHostService> HostedServices => HttpService is { } service ? [service] : [];

    internal IHostService? HttpService { get; set; }

    internal IReadOnlyDictionary<ResourceCategory, IResourceManagerProvider> Providers => _providers;

    internal IResourceAccessProvider? AccessProvider { get; set; }

    internal ResourceModelSerializerContext SerializerContext { get; set; } = new();

    internal void SetProviders(IReadOnlyDictionary<ResourceCategory, IResourceManagerProvider> providers) => _providers = providers;
}
