using System;

namespace Assimalign.Cohesion.DependencyInjection;

/// <summary>
/// Builds service providers from registered descriptors. The first call to
/// <see cref="IServiceProviderBuilder.Build"/> closes registration.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("ServiceProviderBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class ServiceProviderBuilder : IServiceProviderBuilder
{
    private readonly ServiceContainer _services = new();
    private readonly ServiceProviderOptions _options = ServiceProviderOptions.Default;

    /// <summary>
    /// Initializes a new <see cref="ServiceProviderBuilder"/> using <see cref="ServiceProviderOptions.Default"/>.
    /// </summary>
    public ServiceProviderBuilder()
    {
    }

    /// <summary>
    /// Initializes a new <see cref="ServiceProviderBuilder"/> using the provided options.
    /// </summary>
    /// <param name="options">The options applied to the <see cref="IServiceProvider"/> this builder creates.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public ServiceProviderBuilder(ServiceProviderOptions options)
    {
        _options = ArgumentNullException.ThrowIfNull<ServiceProviderOptions>(options);
    }

    /// <inheritdoc />
    public IServiceContainer Container => _services;

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="serviceDescriptor"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The builder has already built a provider.</exception>
    public IServiceProviderBuilder Add(ServiceDescriptor serviceDescriptor)
    {
        ArgumentNullException.ThrowIfNull(serviceDescriptor);

        Container.Register(serviceDescriptor);

        return this;
    }

    /// <inheritdoc />
    IServiceProvider IServiceProviderBuilder.Build()
    {
        _services.MakeReadOnly();
        return new ServiceProvider(_services, _options);
    }

    private sealed class DebugView
    {
        public DebugView(ServiceProviderBuilder value)
        {
        }
    }
}
