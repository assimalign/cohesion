using System.Collections.Generic;

using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.Hosting;

internal sealed class ApplicationContext(IApplicationRunner runner) : HostContext, IApplicationContext
{
    public IApplicationRunner Runner { get; } = runner;
    public override IHostEnvironment Environment { get; } = new HostEnvironment(AppEnvironment.GetEnvironmentName());
    public override IEnumerable<IHostService> HostedServices => [];
}
