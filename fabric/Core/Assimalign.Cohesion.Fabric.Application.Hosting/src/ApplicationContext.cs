using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Application.Hosting.Internal;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.Application.Hosting;

/// <summary>
/// The state of a Fabric application: its runner and, once the application is built, its resource model.
/// </summary>
public sealed class ApplicationContext : HostContext, IApplicationContext
{
    private ResourceModel? _model;

    internal ApplicationContext(IApplicationRunner runner)
    {
        Runner = runner;
    }

    /// <summary>
    /// Gets the runner that receives the resource model when the application starts.
    /// </summary>
    public IApplicationRunner Runner { get; }

    /// <summary>
    /// Gets the application's resource model.
    /// </summary>
    /// <exception cref="InvalidOperationException">The application has not been built yet.</exception>
    public ResourceModel Model => _model ?? throw new InvalidOperationException(ApplicationErrorMessages.ApplicationModelUnavailable);

    IResourceModel IApplicationContext.Model => Model;

    /// <inheritdoc />
    public override IHostEnvironment Environment { get; } = new HostEnvironment(AppEnvironment.GetEnvironmentName());

    /// <inheritdoc />
    public override IEnumerable<IHostService> HostedServices => [];

    internal void SetModel(ResourceModel model) => _model = model;
}
