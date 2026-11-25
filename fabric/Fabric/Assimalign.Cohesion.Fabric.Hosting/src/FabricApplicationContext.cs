using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Authoring;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides the services and declarations of a built fabric application.
/// </summary>
public sealed class FabricApplicationContext : HostContext
{
    private readonly FabricApplicationBuilder _builder;
    private int _isServiceProviderDisposed;

    internal FabricApplicationContext(FabricApplicationBuilder builder, IServiceProvider serviceProvider)
    {
        _builder = builder;
        ServiceProvider = serviceProvider;
    }

    /// <inheritdoc />
    public override IHostEnvironment Environment { get; } = new HostEnvironment("production");

    /// <inheritdoc />
    public override IEnumerable<IHostService> HostedServices => [];

    /// <summary>Gets the built application's service provider.</summary>
    public IServiceProvider ServiceProvider { get; }

    internal string Name => _builder.Name;
    internal IReadOnlyList<Platform> TargetPlatforms => _builder.TargetPlatforms;

    internal FabricApplicationDefinition Definition(string command, string? optionValue)
        => new(Name, TargetPlatforms, command, optionValue, _builder.Resources, _builder.Authorization, _builder.Environment);

    internal ValueTask DisposeServiceProviderAsync()
    {
        if (Interlocked.Exchange(ref _isServiceProviderDisposed, 1) == 0 && ServiceProvider is IAsyncDisposable provider)
        {
            return provider.DisposeAsync();
        }

        return ValueTask.CompletedTask;
    }
}
