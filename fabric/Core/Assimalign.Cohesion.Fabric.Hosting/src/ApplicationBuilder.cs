using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Fabric.Hosting.Internal;

namespace Assimalign.Cohesion.Fabric.Hosting;

/// <summary>
/// Configures a resource model and builds the application that runs it.
/// </summary>
public sealed class ApplicationBuilder : IApplicationBuilder
{
    private readonly Lock _buildLock = new();
    private readonly List<Action<IApplicationContext, IResourceModelBuilder>> _configurations = [];
    private readonly IApplicationRunner _runner;
    private bool _isBuilding;

    private ApplicationBuilder(TenantName tenant, ApplicationName application, IApplicationRunner runner)
    {
        _runner = runner;
        Model = new ResourceModelBuilder(new TenantInfo(tenant), new ApplicationInfo(application));
    }

    /// <summary>
    /// Creates a builder for an application and selects its startup runner.
    /// </summary>
    public static ApplicationBuilder Create(TenantName tenantName, ApplicationName applicationName, IApplicationRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        return new ApplicationBuilder(tenantName, applicationName, runner);
    }

    /// <summary>
    /// Gets the model builder used to declare the application's resources directly.
    /// </summary>
    public ResourceModelBuilder Model { get; }

    /// <inheritdoc />
    public IApplicationBuilder ConfigureModel(Action<IApplicationContext, IResourceModelBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        lock (_buildLock)
        {
            ThrowIfBuilding();
            _configurations.Add(configure);
        }
        return this;
    }

    /// <inheritdoc />
    public IApplication Build()
    {
        lock (_buildLock)
        {
            ThrowIfBuilding();
            _isBuilding = true;
        }
        try
        {
            var context = new ApplicationContext(_runner);
            var model = Model.Build(builder =>
            {
                foreach (var configure in _configurations)
                {
                    configure(context, builder);
                }
            });
            return new Application(context, model);
        }
        finally
        {
            lock (_buildLock)
            {
                _isBuilding = false;
            }
        }
    }

    private void ThrowIfBuilding()
    {
        if (_isBuilding)
        {
            throw new InvalidOperationException(ApplicationErrorMessages.ApplicationBuildInProgress);
        }
    }
}
