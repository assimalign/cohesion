using System;
using System.Threading;

using Assimalign.Cohesion.Fabric.Hosting.Internal;

namespace Assimalign.Cohesion.Fabric.Hosting;

/// <summary>
/// Configures a resource model and builds the application that runs it.
/// </summary>
public sealed class ApplicationBuilder : IApplicationBuilder
{
    private readonly Lock _buildLock = new();
    private readonly ResourceModelBuilder _model;
    private readonly TenantInfo _tenant;
    private readonly ApplicationInfo _application;
    private readonly IApplicationRunner _runner;
    private ApplicationContext? _buildContext;

    private ApplicationBuilder(TenantName tenant, ApplicationName application, IApplicationRunner runner)
    {
        _tenant = new TenantInfo(tenant);
        _application = new ApplicationInfo(application);
        _runner = runner;
        _model = new ResourceModelBuilder(_tenant, _application);
        Model = new ApplicationModelBuilder(this);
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
    public IResourceModelBuilder Model { get; }

    /// <inheritdoc />
    public IApplicationBuilder ConfigureModel(Action<IApplicationContext, IResourceModelBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        lock (_buildLock)
        {
            ThrowIfBuilding();
            _model.Configure((_, builder) => configure(_buildContext!, builder));
        }
        return this;
    }

    /// <inheritdoc />
    public IApplication Build() => new Application(BuildModel());

    private ApplicationContext BuildModel()
    {
        ApplicationContext context;
        lock (_buildLock)
        {
            ThrowIfBuilding();
            context = new ApplicationContext(_tenant, _application, _runner);
            _buildContext = context;
        }

        try
        {
            context.SetModel(_model.Build());
            return context;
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

    private sealed class ApplicationModelBuilder : IResourceModelBuilder
    {
        private readonly ApplicationBuilder _owner;

        internal ApplicationModelBuilder(ApplicationBuilder owner)
        {
            _owner = owner;
        }

        public IResourceModelBuilder AddResource(IResource resource)
        {
            _owner._model.AddResource(resource);
            return this;
        }

        public IResourceModelBuilder AddResource(Func<IResourceModelContext, IResource> configure)
        {
            _owner._model.AddResource(configure);
            return this;
        }

        public IResourceModelBuilder Configure(Action<IResourceModelContext, IResourceModelBuilder> configure)
        {
            _owner._model.Configure(configure);
            return this;
        }

        public IResourceModelBuilder AddExternalModel(IResourceModel model)
        {
            _owner._model.AddExternalModel(model);
            return this;
        }

        public IResourceModelBuilder AddExternalModel(Func<IResourceModelContext, IResourceModel> configure)
        {
            _owner._model.AddExternalModel(configure);
            return this;
        }

        public IResourceModel Build() => _owner.BuildModel().Model;
    }
}
