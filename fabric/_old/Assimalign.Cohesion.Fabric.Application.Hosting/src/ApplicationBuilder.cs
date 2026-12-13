using System;
using System.Threading;

using Assimalign.Cohesion.Fabric.Application.Hosting.Internal;

namespace Assimalign.Cohesion.Fabric.Application.Hosting;

/// <summary>
/// Configures a resource model and builds the application that runs it.
/// </summary>
/// <remarks>
/// The builder is the application's <see cref="ResourceModelBuilder"/>: an area's section is written on it
/// directly, and it has no separate model member. <see cref="IApplicationBuilder.ConfigureModel"/> registers a
/// deferred step. Calling <see cref="ResourceModelBuilder.Build"/> on the builder throws when such a step
/// exists, because a step runs only inside <see cref="Build"/>.
/// </remarks>
public sealed class ApplicationBuilder : ResourceModelBuilder, IApplicationBuilder
{
    private readonly Lock _buildLock = new();
    private readonly IApplicationRunner _runner;
    private ApplicationContext? _buildContext;

    private ApplicationBuilder(TenantName tenant, ApplicationName application, IApplicationRunner runner)
        : base(new ApplicationId(new TenantId(tenant), application))
    {
        _runner = runner;
    }

    /// <summary>
    /// Creates a builder for an application and selects its startup runner.
    /// </summary>
    /// <param name="tenantName">The owning tenant's name.</param>
    /// <param name="applicationName">The application's name.</param>
    /// <param name="runner">The runner that receives the model at startup.</param>
    /// <returns>The application builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="runner"/> is <see langword="null"/>.</exception>
    public static ApplicationBuilder Create(TenantName tenantName, ApplicationName applicationName, IApplicationRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        return new ApplicationBuilder(tenantName, applicationName, runner);
    }

    /// <summary>
    /// Builds the resource model and creates an application ready to start.
    /// </summary>
    /// <returns>The built application.</returns>
    /// <exception cref="InvalidOperationException">A build of this builder is already in progress.</exception>
    public new Application Build()
    {
        ApplicationContext context;
        lock (_buildLock)
        {
            ThrowIfBuilding();
            context = new ApplicationContext(_runner);
            _buildContext = context;
        }

        try
        {
            context.SetModel(base.Build());
            return new Application(context);
        }
        finally
        {
            lock (_buildLock)
            {
                _buildContext = null;
            }
        }
    }


    private void ThrowIfBuilding()
    {
        if (_buildContext is not null)
        {
            throw new InvalidOperationException(ApplicationErrorMessages.ApplicationBuildInProgress);
        }
    }

    IApplication IApplicationBuilder.Build()
    {
        return Build();
    }

    /// <inheritdoc />
    IApplicationBuilder IApplicationBuilder.ConfigureModel(Action<IApplicationContext, ResourceModelBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        lock (_buildLock)
        {
            ThrowIfBuilding();
            Configure(builder => configure(
                _buildContext ?? throw new InvalidOperationException(ApplicationErrorMessages.ConfigureModelOutsideBuild),
                builder));
        }
        return this;
    }
}
