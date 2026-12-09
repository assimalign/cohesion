using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess;

/// <summary>
/// Provides the parent host's environment and fixed lifetime service.
/// </summary>
public sealed class InProcessHostContext : HostContext
{
    internal InProcessHostContext(IHostEnvironment environment, IHostService lifetime)
    {
        Environment = environment;
        HostedServices = Array.AsReadOnly<IHostService>([lifetime]);
    }

    /// <inheritdoc />
    public override IHostEnvironment Environment { get; }

    /// <inheritdoc />
    public override IEnumerable<IHostService> HostedServices { get; }
}
