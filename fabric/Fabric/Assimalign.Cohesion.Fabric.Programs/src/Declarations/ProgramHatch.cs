using System;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides extra ports and platform blocks for a predefined workload.
/// </summary>
public abstract class ProgramHatch : PlatformOptionsCollection
{
    private ProgramPort[] _ports = [];

    /// <summary>Sets the extra ports the hatch adds to the workload.</summary>
    /// <exception cref="FabricDeclarationException">The list or one of its ports is null.</exception>
    /// <exception cref="NotSupportedException">The getter is called.</exception>
    public DeclarationList<ProgramPort> Ports
    {
        [Obsolete(DeclarationObsoleteMessages.List, true)]
        get => throw DeclarationObsoleteMessages.Never();
        init => _ports = FabricDeclarationException.ThrowIfInvalidList(value, "Ports");
    }

    internal virtual int? DeclaredInstances => null;

    internal void Declare(IResourceDeclarationContext context)
    {
        context.AddPorts(_ports.Select(port => port.AsExtra()), "The hatch");
        if (_ports.Length > 0)
        {
            context.Fact($"hatch ports {string.Join(", ", _ports.Select(port => port.Name))}");
        }
        context.ApplyPlatformOptions(this, "hatch ");
    }
}
