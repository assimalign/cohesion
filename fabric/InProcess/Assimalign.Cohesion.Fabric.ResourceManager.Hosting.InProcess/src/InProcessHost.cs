using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess.Internal;
using Assimalign.Cohesion.Fabric.ResourceManager.InProcess;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess;

/// <summary>
/// Owns a tenant's resource manager and the programs its in-process platform runs.
/// </summary>
public sealed class InProcessHost : Host<InProcessHostContext>
{
    private readonly InProcessLifetime _lifetime;
    private readonly SemaphoreSlim _startup = new(1, 1);
    private bool _disposing;

    private InProcessHost(ResourceManagerHost resourceManager, InProcessPlatform platform,
        UrlTrackingInProcessPlatform deploymentPlatform) : base(new Options())
    {
        ResourceManager = resourceManager;
        _lifetime = new InProcessLifetime(resourceManager, platform);
        Context = new InProcessHostContext(resourceManager.Context.Environment, _lifetime);
        Runner = new InProcessApplicationRunner(this, deploymentPlatform);
    }

    /// <inheritdoc />
    public override InProcessHostContext Context { get; }

    /// <summary>
    /// Gets the resource manager that the parent owns.
    /// </summary>
    public ResourceManagerHost ResourceManager { get; }

    /// <summary>
    /// Gets the runner that deploys models through the resource manager and fails on an error diagnostic.
    /// </summary>
    public IApplicationRunner Runner { get; }

    /// <summary>
    /// Creates a parent host for one tenant and its available program entry points.
    /// </summary>
    /// <param name="tenant">The tenant the resource manager serves.</param>
    /// <param name="programs">The entry points indexed by their exact program project paths.</param>
    /// <param name="configure">Configures the resource manager, including overriding its 30-second readiness timeout.</param>
    /// <returns>The composed host. The runner starts it on the first submission.</returns>
    public static InProcessHost Create(
        TenantName tenant,
        IReadOnlyDictionary<string, Func<string?, string[], Task<int>>> programs,
        Action<ResourceManagerBuilder>? configure = null)
    {
        var platform = new InProcessPlatform(programs, Path.Combine(AppContext.BaseDirectory, ".cohesion"));
        var deploymentPlatform = new UrlTrackingInProcessPlatform(platform);
        var builder = ResourceManagerBuilder.Create()
            .UseTenant(tenant)
            .AddPlatform(deploymentPlatform)
            .UseReadinessTimeout(TimeSpan.FromSeconds(30));
        configure?.Invoke(builder);
        return new InProcessHost(builder.Build(), platform, deploymentPlatform);
    }

    internal CancellationToken Shutdown => _lifetime.Shutdown;

    internal async Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        await _startup.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposing || Shutdown.IsCancellationRequested || Context.State is HostState.Stopping or HostState.Stopped)
            {
                throw new InvalidOperationException(InProcessHostErrorMessages.HostStopped);
            }
            if (Context.State != HostState.Started)
            {
                // Submissions share this startup. A submission's cancellation must not stop the parent.
                await ((IHost)this).StartAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _startup.Release();
        }
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsync(bool disposing)
    {
        if (disposing)
        {
            await _startup.WaitAsync().ConfigureAwait(false);
            _disposing = true;
            _startup.Release();
        }

        try
        {
            await base.DisposeAsync(disposing).ConfigureAwait(false);
        }
        finally
        {
            if (disposing)
            {
                await _lifetime.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class Options : HostOptions<InProcessHostContext>;
}
