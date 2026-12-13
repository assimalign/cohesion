using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Logging;

/// <summary>
/// Default <see cref="ILoggerFactoryBuilder"/> implementation. Populates a fresh
/// <see cref="LoggerFactoryOptions"/> through the fluent API and materializes the factory in
/// <see cref="Build"/>.
/// </summary>
/// <remarks>
/// Builders are not thread-safe; treat them as scratch space scoped to a single setup routine.
/// The resulting <see cref="ILoggerFactory"/> IS thread-safe.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("LoggerFactoryBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class LoggerFactoryBuilder : ILoggerFactoryBuilder
{
    private readonly LoggerFactoryOptions _options = new();
    private readonly HashSet<string> _providerNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _enricherNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _built;

    /// <summary>
    /// Gets whether this builder has at least one forwarder registration.
    /// </summary>
    /// <remarks>
    /// Hosting can read this property before the factory creates its forwarders to preserve
    /// application-selected forwarding.
    /// </remarks>
    public bool HasForwarders => _options.Forwarders.Count != 0;

    /// <summary>
    /// Gets whether this builder has at least one registered provider.
    /// </summary>
    /// <remarks>
    /// Hosting uses this property to preserve application-selected providers when choosing defaults.
    /// </remarks>
    public bool HasProviders => _options.Providers.Count != 0;

    /// <inheritdoc />
    public ILoggerFactoryBuilder AddProvider(ILoggerProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ThrowIfBuilt();

        if (!_providerNames.Add(provider.Name ?? string.Empty))
        {
            throw new InvalidOperationException(
                $"A provider named '{provider.Name}' is already registered.");
        }

        _options.Providers.Add(provider);
        return this;
    }

    /// <inheritdoc />
    public ILoggerFactoryBuilder SetMinimumLevel(LogLevel level)
    {
        ThrowIfBuilt();
        _options.MinimumLevel = level;
        return this;
    }

    /// <inheritdoc />
    public ILoggerFactoryBuilder AddRule(LoggerFilterRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ThrowIfBuilt();
        _options.FilterRules.Add(rule);
        return this;
    }

    /// <inheritdoc />
    public ILoggerFactoryBuilder AddRule(string categoryPrefix, LogLevel minimumLevel)
    {
        ArgumentException.ThrowIfNullOrEmpty(categoryPrefix);
        ThrowIfBuilt();
        _options.FilterRules.Add(new LoggerFilterRule(category: categoryPrefix, level: minimumLevel));
        return this;
    }

    /// <inheritdoc />
    public ILoggerFactoryBuilder AddEnricher(ILoggerEnricher enricher)
    {
        ArgumentNullException.ThrowIfNull(enricher);
        ThrowIfBuilt();

        if (!_enricherNames.Add(enricher.Name ?? string.Empty))
        {
            throw new InvalidOperationException(
                $"An enricher named '{enricher.Name}' is already registered.");
        }

        _options.Enrichers.Add(enricher);
        return this;
    }

    /// <inheritdoc />
    public ILoggerFactoryBuilder AddForwarder(Func<ILoggerFactory, ILoggerForwarder> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        ThrowIfBuilt();
        _options.Forwarders.Add(create);
        return this;
    }

    /// <inheritdoc />
    public ILoggerFactory Build()
    {
        ThrowIfBuilt();
        _built = true;
        return new LoggerFactory(_options);
    }

    private void ThrowIfBuilt()
    {
        if (_built)
        {
            throw new InvalidOperationException(
                "LoggerFactoryBuilder has already been used to build a factory; create a new builder.");
        }
    }

    private sealed class DebugView
    {
        private readonly LoggerFactoryBuilder _target;

        public DebugView(LoggerFactoryBuilder value)
        {
            _target = value;
        }

        public bool HasForwarders => _target.HasForwarders;
        public bool HasProviders => _target.HasProviders;
    }
}
