using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Application.Hosting.Internal;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.Application.Hosting;

public sealed class ApplicationContext : HostContext, IApplicationContext
{
    private ResourceModel? _model;

    internal ApplicationContext(IApplicationRunner runner)
    {
        Runner = runner;
    }

    public IApplicationRunner Runner { get; }

    public ResourceModel Model => _model ?? throw new InvalidOperationException(ApplicationErrorMessages.ApplicationModelUnavailable);

    IResourceModel IApplicationContext.Model => Model;

    public override IHostEnvironment Environment { get; } = new HostEnvironment(AppEnvironment.GetEnvironmentName());
    public override IEnumerable<IHostService> HostedServices => [];

    internal void SetModel(ResourceModel model) => _model = model;
}
