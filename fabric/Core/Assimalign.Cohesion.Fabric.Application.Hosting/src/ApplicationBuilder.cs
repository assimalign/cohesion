using System;
using System.Threading;

using Assimalign.Cohesion.Fabric.Application.Hosting.Internal;

namespace Assimalign.Cohesion.Fabric.Application.Hosting;

/// <summary>
/// Configures a resource model and builds the application that runs it.
/// </summary>
public sealed class ApplicationBuilder : IApplicationBuilder, IResourceModelBuilder
{
    private readonly Lock _buildLock = new();
    private readonly IApplicationRunner _runner;
    private readonly ResourceModelBuilder _model;
    private ApplicationContext? _buildContext;

    private ApplicationBuilder(TenantName tenant, ApplicationName application, IApplicationRunner runner)
    {
        _runner = runner;
        _model = new ResourceModelBuilder(new ApplicationId(new TenantId(tenant), application));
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
    /// Gets the model builder used to declare the application's resources directly.
    /// </summary>
    /// <remarks>
    /// <see cref="ConfigureModel"/> registers deferred steps on this builder. Calling <c>Model.Build()</c>
    /// directly throws when such steps exist, because they run only inside <see cref="Build"/>.
    /// </remarks>
    

    

    /// <inheritdoc />
    public Application Build()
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
            context.SetModel(_model.Build());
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
    IApplicationBuilder IApplicationBuilder.ConfigureModel(Action<IApplicationContext, IResourceModelBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        lock (_buildLock)
        {
            ThrowIfBuilding();
            _model.Configure(builder => configure(
                _buildContext ?? throw new InvalidOperationException(ApplicationErrorMessages.ConfigureModelOutsideBuild),
                builder));
        }
        return this;
    }

    IResourceModelBuilder IResourceModelBuilder.AddResource(IResource resource)
    {
        return ((IResourceModelBuilder)_model).AddResource(resource);
    }

    IResourceModelBuilder IResourceModelBuilder.AddResource(Func<IResourceModelContext, IResource> configure)
    {
        return ((IResourceModelBuilder)_model).AddResource(configure);
    }

    IResourceModelBuilder IResourceModelBuilder.AddRemoteModel(IResourceModel model)
    {
        return ((IResourceModelBuilder)_model).AddRemoteModel(model);
    }

    IResourceModelBuilder IResourceModelBuilder.AddRemoteModel(Func<IResourceModelContext, IResourceModel> configure)
    {
        return ((IResourceModelBuilder)_model).AddRemoteModel(configure);
    }

    IResourceModel IResourceModelBuilder.Build()
    {
        return ((IResourceModelBuilder)_model).Build();
    }
}
