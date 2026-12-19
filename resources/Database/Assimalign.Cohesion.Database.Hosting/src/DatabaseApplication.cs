using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Configuration;
using Assimalign.Cohesion.Database.Hosting.Internal;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Logging;

namespace Assimalign.Cohesion.Database.Hosting;

/// <summary>
/// A complete database composition with ordered hosting and explicit product ownership.
/// </summary>
/// <remarks>Services start before servers. Disposal stops the host, disposes owned services and engines, then infrastructure.</remarks>
[global::System.Diagnostics.DebuggerDisplay("DatabaseApplication")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Hosting.DatabaseApplication.DebugView))]
public sealed class DatabaseApplication : Host<DatabaseApplicationContext>, IDatabaseApplication
{
    private readonly DatabaseApplicationContext _context;
    private readonly DatabaseApplicationOwnership _ownership;
    private readonly DatabaseDevelopmentFilePublisher? _developmentFiles;
    private readonly object _disposeGate = new();
    private bool _startAttempted;
    private long _startingTimestamp;
    private long _stoppingTimestamp;

    internal DatabaseApplication(DatabaseApplicationComposition composition) : base(composition.Options)
    {
        _context = composition.Context;
        _ownership = composition.Ownership;
        _developmentFiles = composition.DevelopmentFiles;
        var services = new List<IHostService>(composition.Services);
        foreach (DatabaseServer server in composition.Context.Servers)
        {
            services.Add(new DatabaseServerHostService(server));
        }

        _context.SetHostedServices(services.AsReadOnly());
    }

    /// <summary>
    /// Gets the application context with the host infrastructure and the fixed engine and server registries.
    /// </summary>
    public override DatabaseApplicationContext Context => _context;

    /// <summary>
    /// Gets the application's host environment, the same instance as <see cref="DatabaseApplicationBuilder.Environment"/>.
    /// </summary>
    public IHostEnvironment Environment => _context.Environment;

    /// <summary>
    /// Gets the service provider created by <see cref="DatabaseApplicationBuilder.Build"/>.
    /// </summary>
    /// <remarks>The application owns the provider and disposes it when the application is disposed.</remarks>
    public IServiceProvider Services => _context.Services;

    /// <summary>
    /// Gets the logger factory created by <see cref="DatabaseApplicationBuilder.Build"/> and registered as
    /// <see cref="ILoggerFactory"/>.
    /// </summary>
    public ILoggerFactory Logging => Services.GetRequiredService<ILoggerFactory>();

    /// <summary>
    /// Gets the configuration manager from <see cref="DatabaseApplicationBuilder.Configuration"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="DatabaseApplicationBuilder.Build"/> closes provider registration before engine
    /// factories run. Configuration values remain readable.
    /// </remarks>
    public IConfiguration Configuration => _context.Configuration;

    /// <summary>
    /// Creates a builder with default settings, an empty configuration and no command-line
    /// arguments, as <c>WebApplication.CreateBuilder()</c> does.
    /// </summary>
    /// <returns>A new builder.</returns>
    public static DatabaseApplicationBuilder CreateBuilder() => new(new DatabaseApplicationOptions());

    /// <summary>
    /// Creates a builder whose configuration loads the default sources now: optional
    /// <c>appconfig.json</c> and <c>appconfig.{Environment}.json</c> under the content root,
    /// environment variables prefixed <c>COHESION_CONFIG__</c> and <paramref name="args"/>, later
    /// sources winning.
    /// </summary>
    /// <param name="args">The arguments, loaded before returning.</param>
    /// <returns>A new builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="args"/> is null.</exception>
    public static DatabaseApplicationBuilder CreateBuilder(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return new DatabaseApplicationBuilder(new DatabaseApplicationOptions(), args);
    }

    /// <inheritdoc />
    protected override Task OnStartingAsync(CancellationToken cancellationToken = default)
    {
        if (_context.DisposeTask is not null)
        {
            throw new ObjectDisposedException(nameof(DatabaseApplication));
        }

        if (_startAttempted)
        {
            throw new InvalidOperationException(ErrorMessages.ApplicationOnStartingAsyncFailure);
        }

        _startAttempted = true;
        _startingTimestamp = DatabaseHostingEventSource.Log.LifecycleTimestamp();
        DatabaseHostingEventSource.Log.ApplicationStarting(_context);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    protected override Task OnStartedAsync(CancellationToken cancellationToken = default)
    {
        _developmentFiles?.Publish(_context);
        DatabaseHostingEventSource.Log.ApplicationStarted(_context, _startingTimestamp);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    protected override Task OnStartFailedAsync(Exception exception, CancellationToken cancellationToken = default)
    {
        DatabaseHostingEventSource.Log.ApplicationStartFailed(_context, exception);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    protected override Task OnStoppingAsync(CancellationToken cancellationToken = default)
    {
        _stoppingTimestamp = DatabaseHostingEventSource.Log.LifecycleTimestamp();
        _developmentFiles?.Remove();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    protected override Task OnStoppedAsync(CancellationToken cancellationToken = default)
    {
        DatabaseHostingEventSource.Log.ApplicationStopped(_context, _stoppingTimestamp);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    protected override ValueTask DisposeAsync(bool disposing)
    {
        if (!disposing)
        {
            return ValueTask.CompletedTask;
        }

        lock (_disposeGate)
        {
            return new ValueTask(_context.DisposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        var failures = new List<Exception>();
        try
        {
            await base.DisposeAsync(true).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failures.Add(exception);
        }
        await _ownership.DisposeAsync(failures).ConfigureAwait(false);
        if (failures.Count > 0)
        {
            DatabaseHostingEventSource.Log.ApplicationDisposeFailed(_context, failures.Count, failures[0]);
            throw new AggregateException(ErrorMessages.ApplicationDisposeCoreAsyncAggregate, failures);
        }
    }

    IDatabaseApplicationContext IDatabaseApplication.Context => _context;
    Task IDatabaseApplication.StartAsync(CancellationToken cancellationToken) => ((IHost)this).StartAsync(cancellationToken);
    Task IDatabaseApplication.StopAsync(CancellationToken cancellationToken) => ((IHost)this).StopAsync(cancellationToken);

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Hosting.DatabaseApplication _target;

        public DebugView(global::Assimalign.Cohesion.Database.Hosting.DatabaseApplication value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Hosting.DatabaseApplicationContext Context => _target.Context;
        public global::Assimalign.Cohesion.Hosting.HostId Id => _target.Id;
    }
}
