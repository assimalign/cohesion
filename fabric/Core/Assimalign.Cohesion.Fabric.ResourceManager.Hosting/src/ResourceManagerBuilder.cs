using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting;

/// <summary>
/// Composes a resource manager from one platform and the providers added beside it.
/// </summary>
public sealed class ResourceManagerBuilder : IResourceManagerBuilder
{
    private readonly List<IResourceManagerPlatform> _platforms = [];
    private readonly List<Func<IResourceManagerContext, IResourceManagerProvider>> _providers = [];
    private readonly ResourceModelSerializerContext _serializerContext = new();
    private readonly TimeProvider _timeProvider;
    private TenantId? _tenant;
    private IResourceAccessProvider? _accessProvider;
    private IPEndPoint? _httpEndpoint;
    private TimeSpan _readinessTimeout = TimeSpan.FromMinutes(2);
    private bool _built;

    /// <summary>
    /// Initializes an empty builder with the clock used for readiness waits.
    /// </summary>
    private ResourceManagerBuilder(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Creates an empty builder.
    /// </summary>
    /// <returns>The builder.</returns>
    public static ResourceManagerBuilder Create() => Create(TimeProvider.System);

    internal static ResourceManagerBuilder Create(TimeProvider timeProvider) => new(timeProvider);

    /// <summary>
    /// Sets the readiness timeout for each resource that reports a pending reconcile.
    /// </summary>
    /// <param name="timeout">The readiness timeout. The default is two minutes.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is zero or negative.</exception>
    public ResourceManagerBuilder UseReadinessTimeout(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        _readinessTimeout = timeout;
        return this;
    }

    /// <summary>
    /// Serves the resource manager on an HTTP endpoint. Port zero lets the operating system choose the port.
    /// </summary>
    /// <param name="endpoint">The local address and port to bind.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoint"/> is null.</exception>
    public ResourceManagerBuilder UseHttp(IPEndPoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        _httpEndpoint = (IPEndPoint)endpoint.Create(endpoint.Serialize());
        return this;
    }

    /// <inheritdoc />
    public ResourceManagerBuilder UseTenant(TenantName tenant)
    {
        if (_tenant is not null)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.TenantDuplicate);
        }
        _tenant = new TenantId(tenant);
        return this;
    }

    /// <summary>
    /// Adds a provider beside the platform's own.
    /// </summary>
    /// <param name="provider">The provider.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> is <see langword="null"/>.</exception>
    public ResourceManagerBuilder AddProvider(IResourceManagerProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _providers.Add(_ => provider);
        return this;
    }

    /// <summary>
    /// Adds a provider created from the resource manager's context when it is built.
    /// </summary>
    /// <param name="configure">Creates the provider.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public ResourceManagerBuilder AddProvider(Func<IResourceManagerContext, IResourceManagerProvider> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _providers.Add(configure);
        return this;
    }

    /// <summary>
    /// Sets the platform the resource manager deploys to.
    /// </summary>
    /// <param name="platform">The platform.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="platform"/> is <see langword="null"/>.</exception>
    public ResourceManagerBuilder AddPlatform(IResourceManagerPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        _platforms.Add(platform);
        return this;
    }

    /// <summary>
    /// Sets the provider that checks a caller's access. A resource manager has at most one.
    /// </summary>
    /// <param name="provider">The access provider.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">An access provider was already added.</exception>
    public ResourceManagerBuilder AddAccessProvider(IResourceAccessProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (_accessProvider is not null)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.AccessProviderDuplicate);
        }
        _accessProvider = provider;
        return this;
    }

    /// <summary>
    /// Adds a resource type the resource manager can read from a serialized model.
    /// </summary>
    /// <typeparam name="TResource">The resource type.</typeparam>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">A type for the same category was already added.</exception>
    public ResourceManagerBuilder AddResourceType<TResource>() where TResource : Resource, IResourceReadable<TResource>
    {
        _serializerContext.Add<TResource>();
        return this;
    }

    /// <summary>
    /// Builds the resource manager.
    /// </summary>
    /// <returns>The resource manager.</returns>
    /// <exception cref="InvalidOperationException">
    /// The builder has already built, no tenant was set, no platform was added, more than one platform was added,
    /// two providers operate the same category, or HTTP is configured on a non-loopback address without an access provider.
    /// </exception>
    public ResourceManagerHost Build()
    {
        if (_built)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.BuilderAlreadyBuilt);
        }
        if (_tenant is not { } tenant)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.TenantMissing);
        }
        if (_platforms.Count == 0)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.PlatformMissing);
        }
        if (_platforms.Count > 1)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.PlatformDuplicate);
        }
        if (_httpEndpoint is not null && _accessProvider is null && !IPAddress.IsLoopback(_httpEndpoint.Address))
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.NonLoopbackAccessProviderRequired);
        }

        var context = new ResourceManagerContext(tenant, _platforms[0]);
        var providers = new Dictionary<ResourceCategory, IResourceManagerProvider>();
        foreach (var provider in context.Platform.Providers ?? [])
        {
            Add(providers, provider);
        }
        foreach (var factory in _providers)
        {
            Add(providers, factory(context));
        }

        context.SetProviders(providers);
        context.AccessProvider = _accessProvider;
        context.SerializerContext = _serializerContext;
        var host = new ResourceManagerHost(context, _readinessTimeout, _timeProvider);
        if (_httpEndpoint is not null)
        {
            host.UseHttp(_httpEndpoint);
        }
        _built = true;
        return host;
    }

    private static void Add(Dictionary<ResourceCategory, IResourceManagerProvider> providers, IResourceManagerProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!providers.TryAdd(provider.Category, provider))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ResourceManagerErrorMessages.ProviderDuplicate, provider.Category));
        }
    }

    IResourceManagerBuilder IResourceManagerBuilder.UseTenant(TenantName tenant) => UseTenant(tenant);

    IResourceManagerBuilder IResourceManagerBuilder.AddProvider(IResourceManagerProvider provider) => AddProvider(provider);

    IResourceManagerBuilder IResourceManagerBuilder.AddProvider(Func<IResourceManagerContext, IResourceManagerProvider> configure)
        => AddProvider(configure);

    IResourceManagerBuilder IResourceManagerBuilder.AddPlatform(IResourceManagerPlatform platform) => AddPlatform(platform);

    IResourceManagerBuilder IResourceManagerBuilder.AddAccessProvider(IResourceAccessProvider provider) => AddAccessProvider(provider);

    IResourceManagerBuilder IResourceManagerBuilder.AddResourceType<TResource>() => AddResourceType<TResource>();

    IResourceManager IResourceManagerBuilder.Build() => Build();
}
