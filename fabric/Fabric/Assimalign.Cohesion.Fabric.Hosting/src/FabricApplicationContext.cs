using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Configuration;
using Assimalign.Cohesion.Fabric.Authoring;
using Assimalign.Cohesion.FileSystem;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Logging;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides the services and declarations of a built fabric application.
/// </summary>
public sealed class FabricApplicationContext : HostContext
{
    private readonly FabricApplicationBuilder _builder;
    private readonly IReadOnlyList<(ResourceIdentity Identity, string Description)> _resources;
    private readonly ILoggerFactory _loggerFactory;
    private readonly PhysicalFileSystem _contentRoot;
    private int _isCompositionDisposed;

    internal FabricApplicationContext(FabricApplicationBuilder builder, IServiceProvider serviceProvider,
        IHostEnvironment environment, ILoggerFactory loggerFactory, PhysicalFileSystem contentRoot)
    {
        _builder = builder;
        _resources = builder.DescribeResources();
        _loggerFactory = loggerFactory;
        _contentRoot = contentRoot;
        Environment = environment;
        ServiceProvider = serviceProvider;
    }

    /// <inheritdoc />
    public override IHostEnvironment Environment { get; }

    /// <inheritdoc />
    public override IEnumerable<IHostService> HostedServices => [];

    /// <summary>Gets the built application's service provider.</summary>
    public IServiceProvider ServiceProvider { get; }

    internal string Name => _builder.Name;
    internal IReadOnlyList<Platform> TargetPlatforms => _builder.TargetPlatforms;

    internal FabricApplicationDefinition Definition(string command, string? optionValue)
        => new(Name, TargetPlatforms, command, optionValue, _resources, _builder.Authorization, _builder.Environment);

    internal ValueTask DisposeCompositionAsync()
        => Interlocked.Exchange(ref _isCompositionDisposed, 1) == 0
            ? DisposeCompositionAsync(ServiceProvider, _loggerFactory, _builder.Configuration, _contentRoot)
            : ValueTask.CompletedTask;

    internal static async ValueTask DisposeCompositionAsync(IServiceProvider? serviceProvider,
        ILoggerFactory? loggerFactory, ConfigurationManager configuration, PhysicalFileSystem contentRoot)
    {
        using var ownedContentRoot = contentRoot;
        try
        {
            using var ownedLoggerFactory = loggerFactory;
            if (serviceProvider is IAsyncDisposable provider)
            {
                await provider.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await configuration.DisposeAsync().ConfigureAwait(false);
        }
    }
}
