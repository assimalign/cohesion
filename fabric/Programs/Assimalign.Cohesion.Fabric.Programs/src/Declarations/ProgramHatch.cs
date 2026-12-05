using System;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides extra ports and platform blocks for a predefined workload.
/// </summary>
public abstract class ProgramHatch : PlatformOptionsCollection
{
    private ProgramPort[] _ports = [];

    /// <summary>
    /// Sets the extra ports the hatch adds to the workload.
    /// </summary>
    /// <exception cref="FabricDeclarationException">The list or one of its ports is null.</exception>
    public DeclarationList<ProgramPort> Ports
    {
        init => _ports = FabricDeclarationException.ThrowIfInvalidList(value, "Ports");
    }

    internal virtual int? DeclaredInstances => null;

    internal void Declare(IFabricResourceDeclarationContext context)
    {
        context.AddPorts(_ports.Select(ProgramPortDescriptor.Create), "The hatch");
        if (_ports.Length > 0)
        {
            context.Fact($"hatch ports {string.Join(", ", _ports.Select(port => port.Name))}");
        }
        context.ApplyPlatformOptions(this, "hatch ");
    }
}
