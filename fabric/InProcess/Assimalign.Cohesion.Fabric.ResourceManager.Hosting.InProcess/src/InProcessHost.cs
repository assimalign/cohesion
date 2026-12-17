using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess.Internal;
using Assimalign.Cohesion.Fabric.ResourceManager.InProcess;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess;

/// <summary>
/// Owns a tenant's resource manager and the programs its in-process platform runs.
/// </summary>
public sealed class InProcessHost : Host<InProcessHostContext>
{
    private readonly UrlTrackingInProcessPlatform _platform;
    private readonly InProcessLifetime _lifetime;
    private readonly SemaphoreSlim _startup = new(1, 1);
    private bool _disposing;

    private InProcessHost(ResourceManagerApplication resourceManager, InProcessPlatform platform,
        UrlTrackingInProcessPlatform deploymentPlatform) : base(new Options())
    {
        ResourceManager = resourceManager;
        _lifetime = new InProcessLifetime(resourceManager, platform);
        Context = new InProcessHostContext(resourceManager.Context.Environment, _lifetime);
        _platform = deploymentPlatform;
    }

    /// <inheritdoc />
    public override InProcessHostContext Context { get; }

    /// <summary>
    /// Gets the resource manager that the parent owns.
    /// </summary>
    public ResourceManagerApplication ResourceManager { get; }

    /// <summary>
    /// Starts the host on first use and reports the deployment, diagnostics and ready workload URLs.
    /// </summary>
    /// <param name="model">The complete declaration for one scope.</param>
    /// <param name="expectedRevision">The revision to match, or null for an unconditional publish.</param>
    /// <param name="cancellationToken">Cancels startup waiting and deployment.</param>
    /// <returns>The committed revision or the manager error.</returns>
    public async Task<ResourceManagerResult<ResourceDeployResult>> DeployAsync(ResourceModel model,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Shutdown);
        var result = await ResourceManager.DeployAsync(model, expectedRevision, cancellation.Token).ConfigureAwait(false);
        var report = result switch
        {
            ResourceDeployResult success => success,
            ResourceManagerError error => new ResourceDeployResult(model.Scope, error.Revision, error.Diagnostics)
        };
        var culture = CultureInfo.CurrentCulture;
        Console.WriteLine(string.Format(culture, Resources.Revision, report.Revision));
        foreach (var diagnostic in report.Diagnostics)
        {
            var output = diagnostic.Severity == ResourceDiagnosticSeverity.Error ? Console.Error : Console.Out;
            output.WriteLine(string.Format(culture, Resources.Diagnostic,
                diagnostic.Severity, diagnostic.Resource, diagnostic.Path, diagnostic.Code, diagnostic.Message));
        }
        if (result is ResourceDeployResult)
        {
            foreach (var (address, url) in _platform.GetUrls(model.Scope))
            {
                Console.WriteLine(string.Format(culture, Resources.WorkloadUrl, address, url));
            }
        }
        return result;
    }

    /// <summary>
    /// Creates a parent host for one tenant and its available program entry points.
    /// </summary>
    /// <param name="tenant">The tenant the resource manager serves.</param>
    /// <param name="programs">The entry points indexed by their exact program project paths.</param>
    /// <param name="configure">Configures the resource manager, including overriding its 30-second readiness timeout.</param>
    /// <returns>The composed host. The first deployment starts it.</returns>
    public static InProcessHost Create(
        TenantName tenant,
        IReadOnlyDictionary<string, Func<string?, string[], Task<int>>> programs,
        Action<ResourceManagerApplicationBuilder>? configure = null)
    {
        var platform = new InProcessPlatform(programs, Path.Combine(AppContext.BaseDirectory, ".cohesion"));
        var deploymentPlatform = new UrlTrackingInProcessPlatform(platform);
        var builder = ResourceManagerApplication.CreateBuilder()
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
