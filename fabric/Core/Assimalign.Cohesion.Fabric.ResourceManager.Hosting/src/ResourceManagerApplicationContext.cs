using System.Collections.Generic;

using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting;

/// <summary>
/// Shares one tenant, selected platform, pipeline and store across the running manager.
/// </summary>
public sealed class ResourceManagerApplicationContext : HostContext, IResourceManagerApplicationContext
{
    internal ResourceManagerApplicationContext(TenantId tenant, IResourceManagerStore store, IResourceManagerPipeline pipeline,
        ResourcePatchOptions patchOptions, IResourceManagerAccessProvider? access)
    {
        Tenant = tenant;
        Store = store;
        Pipeline = pipeline;
        AccessProvider = access;
        PatchOptions = patchOptions;
    }

    /// <summary>
    /// Gets the tenant served by this host.
    /// </summary>
    public TenantId Tenant { get; }

    /// <summary>
    /// Gets the selected platform after the platform factories have run.
    /// </summary>
    public IResourceManagerPlatform Platform { get; internal set; } = null!;

    /// <inheritdoc />
    public IReadOnlyList<IResourceManagerPlatform> Platforms { get; internal set; } = [];

    /// <inheritdoc />
    public IReadOnlyList<IResourceManagerProvider> Providers { get; internal set; } = [];

    /// <inheritdoc />
    public IResourceManagerPipeline Pipeline { get; }

    /// <inheritdoc />
    public IResourceManagerStore Store { get; }

    /// <inheritdoc />
    public override IHostEnvironment Environment { get; } = new HostEnvironment(AppEnvironment.GetEnvironmentName());

    /// <inheritdoc />
    public override IEnumerable<IHostService> HostedServices => HttpService is { } service ? [service] : [];

    internal IHostService? HttpService { get; set; }
    internal IResourceManagerAccessProvider? AccessProvider { get; }
    internal ResourcePatchOptions PatchOptions { get; }
}
