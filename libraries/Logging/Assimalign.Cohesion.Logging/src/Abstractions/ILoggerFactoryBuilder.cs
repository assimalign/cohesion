using System;

namespace Assimalign.Cohesion.Logging;

/// <summary>
/// Fluent registration surface for <see cref="ILoggerFactory"/>.
/// </summary>
/// <remarks>
/// Build the factory in three phases: register providers, declare the minimum level and filter
/// rules, register enrichers, then call <see cref="Build"/>. Builders are not thread-safe; treat
/// them as scratch space scoped to a single setup routine.
/// </remarks>
public interface ILoggerFactoryBuilder
{
    /// <summary>
    /// Gets whether at least one forwarder has been registered with this builder, without creating it.
    /// </summary>
    /// <remarks>
    /// Hosting defaults use this probe to preserve application-selected forwarding. The default is
    /// <see langword="false"/> for compatibility with existing implementations; an implementation that
    /// records forwarder registrations should override it.
    /// </remarks>
    bool HasForwarders => false;

    /// <summary>
    /// Gets whether at least one provider has been registered with this builder.
    /// </summary>
    /// <remarks>
    /// Hosting defaults use this probe to preserve application-selected providers. The default is
    /// <see langword="false"/> for compatibility with existing implementations. An implementation that
    /// records provider registrations should override it.
    /// </remarks>
    bool HasProviders => false;

    /// <summary>
    /// Registers a provider. Providers with duplicate <see cref="ILoggerProvider.Name"/>s are
    /// rejected so the resulting factory does not fan out to the same sink twice.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">A provider with the same <see cref="ILoggerProvider.Name"/> is already registered.</exception>
    ILoggerFactoryBuilder AddProvider(ILoggerProvider provider);

    /// <summary>
    /// Sets the factory-wide minimum log level. Used as the fallback when no
    /// <see cref="LoggerFilterRule"/> matches a (provider, category) pair. Defaults to
    /// <see cref="LogLevel.Information"/>.
    /// </summary>
    ILoggerFactoryBuilder SetMinimumLevel(LogLevel level);

    /// <summary>
    /// Adds a filter rule. Rules are evaluated per (provider, category) pair via the algorithm
    /// documented on <see cref="LoggerFilterRule"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="rule"/> is <see langword="null"/>.</exception>
    ILoggerFactoryBuilder AddRule(LoggerFilterRule rule);

    /// <summary>
    /// Convenience: adds a rule that requires the given minimum level for entries whose
    /// category begins with <paramref name="categoryPrefix"/> (case-insensitive).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="categoryPrefix"/> is null or empty.</exception>
    ILoggerFactoryBuilder AddRule(string categoryPrefix, LogLevel minimumLevel);

    /// <summary>
    /// Registers an enricher. Enrichers run in registration order for every entry before fan-out.
    /// Enrichers with duplicate <see cref="ILoggerEnricher.Name"/>s are rejected.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="enricher"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">An enricher with the same <see cref="ILoggerEnricher.Name"/> is already registered.</exception>
    ILoggerFactoryBuilder AddEnricher(ILoggerEnricher enricher);

    /// <summary>
    /// Registers a forwarder: a component that writes entries into the factory from an outside
    /// source. The built factory invokes <paramref name="create"/> once, with itself, as the last
    /// step of its construction, and disposes the returned forwarder before its providers.
    /// Forwarder names must be unique; the factory checks them as it creates the forwarders.
    /// </summary>
    /// <param name="create">Creates the forwarder against the built factory. Must not return <see langword="null"/>.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="create"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The builder has already been used to build a factory.</exception>
    ILoggerFactoryBuilder AddForwarder(Func<ILoggerFactory, ILoggerForwarder> create);

    /// <summary>
    /// Finalizes the registration phase and returns a configured factory. After this returns the
    /// builder is no longer usable.
    /// </summary>
    /// <exception cref="InvalidOperationException">The builder has already been used to build a factory, a forwarder registration returned <see langword="null"/>, or two forwarders have the same <see cref="ILoggerForwarder.Name"/>.</exception>
    /// <remarks>
    /// Registered forwarders are created during this call. An exception thrown by a forwarder
    /// registration propagates after the forwarders already created and the registered providers
    /// have been disposed.
    /// </remarks>
    ILoggerFactory Build();
}
