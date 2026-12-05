using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Hosting.Internal;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.Hosting;

internal sealed class ApplicationContext : HostContext, IApplicationContext
{
    private IResourceModel? _model;

    internal ApplicationContext(TenantInfo tenant, ApplicationInfo application, IApplicationRunner runner)
    {
        Tenant = tenant;
        Application = application;
        Runner = runner;
    }

    public TenantInfo Tenant { get; }
    public ApplicationInfo Application { get; }
    public IApplicationRunner Runner { get; }
    public IResourceModel Model => _model ?? throw new InvalidOperationException(ApplicationErrorMessages.ApplicationModelUnavailable);

    public override IHostEnvironment Environment { get; } = new HostEnvironment(AppEnvironment.GetEnvironmentName());
    public override IEnumerable<IHostService> HostedServices => [];

    internal void SetModel(IResourceModel model) => _model = model;
}
