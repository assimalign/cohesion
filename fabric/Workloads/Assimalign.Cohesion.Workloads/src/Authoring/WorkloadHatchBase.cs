using System;
using System.Linq;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides extra ports and platform blocks for a predefined workload.
/// </summary>
public abstract class WorkloadHatchBase : PlatformBlockHolder
{
    private WorkloadPort[] _ports = [];

    /// <summary>Sets the extra ports the hatch adds to the workload.</summary>
    /// <exception cref="ArgumentException">The list or one of its ports is null.</exception>
    /// <exception cref="NotSupportedException">The getter is called.</exception>
    public DeclarationList<WorkloadPort> Ports
    {
        [Obsolete(Written.List, true)]
        get => throw Written.Never();
        init => _ports = Declared.List(value, "Ports");
    }

    internal virtual int? DeclaredInstances => null;

    internal void Declare(DeclarationContext context)
    {
        context.AddPorts(_ports.Select(port => port.AsExtra()), "The hatch");
        if (_ports.Length > 0)
        {
            context.Fact($"hatch ports {string.Join(", ", _ports.Select(port => port.Name))}");
        }
        context.Blocks(this, "hatch ");
    }
}
