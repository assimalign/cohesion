using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting;

/// <summary>
/// Composes a resource manager from one platform and the providers added beside it.
/// </summary>
public sealed class ResourceManagerApplicationBuilder : IResourceManagerApplicationBuilder
{
    private readonly List<(Func<IResourceManagerApplicationContext, IResourceManagerPlatform> Create, bool Owned)> _platforms = [];
    private readonly List<(Func<IResourceManagerApplicationContext, IResourceManagerProvider> Create, bool Owned)> _providers = [];
    private readonly List<Action<IResourceManagerPipelineBuilder>> _configureActions = [];
    private readonly HashSet<object> _borrowed = new(ReferenceEqualityComparer.Instance);
    private readonly ResourcePatchOptions _patchOptions = new();
    private readonly TimeProvider _timeProvider;
    private IResourceManagerStore _store = new InMemoryResourceManagerStore();
    private string? _directory;
    private TenantId? _tenant;
    private IResourceManagerAccessProvider? _accessProvider;
    private IPEndPoint? _httpEndpoint;
    private TimeSpan _readinessTimeout = TimeSpan.FromMinutes(2);
    private bool _built;

    /// <summary>
    /// Initializes an empty builder with the clock used for readiness waits.
    /// </summary>
    internal ResourceManagerApplicationBuilder(TimeProvider timeProvider) => _timeProvider = timeProvider;

    /// <summary>
    /// Sets the readiness timeout for each resource that reports a pending reconcile.
    /// </summary>
    /// <param name="timeout">The readiness timeout. The default is two minutes.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is zero or negative.</exception>
    public ResourceManagerApplicationBuilder UseReadinessTimeout(TimeSpan timeout)
    {
        EnsureMutable();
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
    public ResourceManagerApplicationBuilder UseHttp(IPEndPoint endpoint)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(endpoint);
        _httpEndpoint = (IPEndPoint)endpoint.Create(endpoint.Serialize());
        return this;
    }

    /// <summary>
    /// Configures platform selection and the actions exposed by each scope kind.
    /// </summary>
    /// <param name="configure">The configuration to run at build time.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException">The configuration callback is null.</exception>
    /// <exception cref="InvalidOperationException">A build was already attempted.</exception>
    public ResourceManagerApplicationBuilder UsePipeline(Action<IResourceManagerPipelineBuilder> configure)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(configure);
        _configureActions.Add(configure);
        return this;
    }

    /// <summary>
    /// Sets the single tenant whose scopes this manager serves.
    /// </summary>
    /// <param name="tenant">The tenant name.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException">The tenant name has no value.</exception>
    /// <exception cref="InvalidOperationException">A tenant was already set or a build was attempted.</exception>
    public ResourceManagerApplicationBuilder UseTenant(TenantName tenant)
    {
        EnsureMutable();
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant.Value, nameof(tenant));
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
    public ResourceManagerApplicationBuilder AddProvider(IResourceManagerProvider provider)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(provider);
        _borrowed.Add(provider);
        _providers.Add((_ => provider, false));
        return this;
    }

    /// <summary>
    /// Adds a provider created from the resource manager's context when it is built.
    /// </summary>
    /// <param name="configure">Creates the provider.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public ResourceManagerApplicationBuilder AddProvider(Func<IResourceManagerApplicationContext, IResourceManagerProvider> configure)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(configure);
        _providers.Add((configure, true));
        return this;
    }

    /// <summary>
    /// Registers a platform the resource manager can deploy to.
    /// </summary>
    /// <param name="platform">The platform.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="platform"/> is <see langword="null"/>.</exception>
    public ResourceManagerApplicationBuilder AddPlatform(IResourceManagerPlatform platform)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(platform);
        _borrowed.Add(platform);
        _platforms.Add((_ => platform, false));
        return this;
    }

    /// <summary>
    /// Sets the provider that checks a caller's access. A resource manager has at most one.
    /// </summary>
    /// <param name="provider">The access provider.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">An access provider was already added.</exception>
    public ResourceManagerApplicationBuilder AddAccessProvider(IResourceManagerAccessProvider provider)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(provider);
        if (_accessProvider is not null)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.AccessProviderDuplicate);
        }
        _accessProvider = provider;
        return this;
    }

    /// <summary>
    /// Registers the declared properties that can be patched for a resource category.
    /// </summary>
    /// <typeparam name="TProperties">The declared properties type for the category.</typeparam>
    /// <param name="category">The resource category.</param>
    /// <param name="configure">Configures codecs for properties that need custom value encodings.</param>
    /// <returns>The builder.</returns>
    public ResourceManagerApplicationBuilder AddPatchContract<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TProperties>(ResourceCategory category,
        Action<ResourcePatchContract<TProperties>>? configure = null) where TProperties : ResourceProperties
    {
        EnsureMutable();
        ArgumentException.ThrowIfNullOrWhiteSpace(category?.Value, nameof(category));
        _patchOptions.Add(category, configure);
        return this;
    }

    /// <summary>
    /// Builds the resource manager.
    /// </summary>
    /// <returns>The resource manager.</returns>
    /// <exception cref="InvalidOperationException">
    /// A build was already attempted, no tenant was set, no platform was added, a factory returned null, platform selection is ambiguous or invalid,
    /// two providers operate the same category, or HTTP is configured on a non-loopback address without an access provider.
    /// </exception>
    public ResourceManagerApplication Build()
    {
        EnsureMutable();
        _built = true;
        if (_tenant is not { } tenant)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.TenantMissing);
        }
        if (_platforms.Count == 0)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.PlatformMissing);
        }
        if (_httpEndpoint is not null && _accessProvider is null && !IPAddress.IsLoopback(_httpEndpoint.Address))
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.NonLoopbackAccessProviderRequired);
        }

        var pipeline = new ResourceManagerPipeline();
        foreach (var configure in _configureActions)
        {
            configure(pipeline);
        }
        var store = _directory is null ? _store : new FileResourceManagerStore(_directory);
        var context = new ResourceManagerApplicationContext(tenant, store, pipeline, _patchOptions, _accessProvider);
        // A factory can return the same object the caller supplied in another role.
        _borrowed.Add(store);
        var created = new List<object>();
        try
        {
            var platforms = new List<IResourceManagerPlatform>();
            foreach (var (create, owned) in _platforms)
            {
                var platform = create(context) ?? throw new InvalidOperationException(ResourceManagerErrorMessages.PlatformFactoryNull);
                if (owned && !_borrowed.Contains(platform))
                {
                    created.Add(platform);
                }
                platforms.Add(platform);
            }
            context.Platforms = platforms.AsReadOnly();
            context.Platform = pipeline.Select(context.Platforms);
            var providers = new Dictionary<ResourceCategory, IResourceManagerProvider>();
            foreach (var provider in context.Platform.Providers)
            {
                Add(providers, provider);
            }
            foreach (var (create, owned) in _providers)
            {
                var provider = create(context) ?? throw new InvalidOperationException(ResourceManagerErrorMessages.ProviderFactoryNull);
                if (owned && !_borrowed.Contains(provider))
                {
                    created.Add(provider);
                }
                Add(providers, provider);
            }
            context.Providers = Array.AsReadOnly(providers.Values.ToArray());
            var host = new ResourceManagerApplication(context, _readinessTimeout, _timeProvider, created);
            if (_httpEndpoint is not null)
            {
                host.UseHttp(_httpEndpoint);
            }
            return host;
        }
        catch
        {
            // Build is synchronous. Dispose outside the caller's synchronization context and preserve the build failure.
            Task.Run(async () => await ResourceManagerApplication.DisposeCreatedAsync(created, null).ConfigureAwait(false))
                .GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>
    /// Registers a factory for a supported platform.
    /// </summary>
    /// <param name="configure">The factory to run during composition.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException">The platform factory is null.</exception>
    /// <exception cref="InvalidOperationException">A build was already attempted.</exception>
    public ResourceManagerApplicationBuilder AddPlatform(Func<IResourceManagerApplicationContext, IResourceManagerPlatform> configure)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(configure);
        _platforms.Add((configure, true));
        return this;
    }

    /// <summary>
    /// Selects a deployment store shared by all operations of this manager.
    /// </summary>
    /// <param name="store">The snapshot store.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException">The store is null.</exception>
    /// <exception cref="InvalidOperationException">A build was already attempted.</exception>
    public ResourceManagerApplicationBuilder UseStore(IResourceManagerStore store)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(store);
        _directory = null;
        _store = store;
        return this;
    }

    /// <summary>
    /// Persists committed snapshots as JSON in the supplied directory.
    /// </summary>
    /// <param name="directory">The directory for the scope files.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentNullException">The directory is null.</exception>
    /// <exception cref="ArgumentException">The directory is empty or contains only whitespace.</exception>
    /// <exception cref="InvalidOperationException">A build was already attempted.</exception>
    public ResourceManagerApplicationBuilder UseFileStore(string directory)
    {
        EnsureMutable();
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
        return this;
    }

    IResourceManagerApplicationBuilder IResourceManagerApplicationBuilder.AddPlatform(
        Func<IResourceManagerApplicationContext, IResourceManagerPlatform> configure) => AddPlatform(configure);

    private void EnsureMutable()
    {
        if (_built)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.BuilderAlreadyBuilt);
        }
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

    IResourceManagerApplicationBuilder IResourceManagerApplicationBuilder.AddProvider(IResourceManagerProvider provider) => AddProvider(provider);

    IResourceManagerApplicationBuilder IResourceManagerApplicationBuilder.AddProvider(Func<IResourceManagerApplicationContext, IResourceManagerProvider> configure)
        => AddProvider(configure);

    IResourceManagerApplicationBuilder IResourceManagerApplicationBuilder.AddPlatform(IResourceManagerPlatform platform) => AddPlatform(platform);

    IResourceManagerApplicationBuilder IResourceManagerApplicationBuilder.AddAccessProvider(IResourceManagerAccessProvider provider) => AddAccessProvider(provider);

    IResourceManagerApplicationBuilder IResourceManagerApplicationBuilder.AddPatchContract<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TProperties>(
        ResourceCategory category, Action<ResourcePatchContract<TProperties>>? configure) => AddPatchContract(category, configure);

    IResourceManagerApplication IResourceManagerApplicationBuilder.Build() => Build();
}
