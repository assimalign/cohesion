using System;

namespace Assimalign.Cohesion.DependencyInjection;

/// <summary>
/// Registers services and builds providers from their descriptors.
/// </summary>
public interface IServiceProviderBuilder
{
    /// <summary>
    /// Gets the registered service descriptors, which remain readable after <see cref="Build"/>.
    /// </summary>
    IServiceContainer Container { get; }

    /// <summary>
    /// Adds a service to <see cref="IServiceProviderBuilder.Container"/>.
    /// </summary>
    /// <param name="serviceDescriptor">The service descriptor to register.</param>
    /// <returns>This builder.</returns>
    IServiceProviderBuilder Add(ServiceDescriptor serviceDescriptor);

    /// <summary>
    /// Closes registration and builds a new service provider from the registered descriptors.
    /// Subsequent calls to <see cref="Add"/> and attempts to modify <see cref="Container"/>
    /// throw <see cref="InvalidOperationException"/>.
    /// </summary>
    /// <returns>A new <see cref="IServiceProvider"/> on each call.</returns>
    IServiceProvider Build();
}
