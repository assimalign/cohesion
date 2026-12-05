namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Describes a named port provided by a program.
/// </summary>
/// <param name="Name">The name of the port.</param>
/// <param name="Number">The port number.</param>
/// <param name="Protocol">The transport protocol.</param>
/// <param name="Exposure">When the port can be exposed.</param>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
// Deviates from the repo interface-first rule per design decision: the authoring contract uses a concrete record for this value.
public sealed record ProgramPortDescriptor(
    string Name,
    int Number,
    PortProtocol Protocol = PortProtocol.Tcp,
    ProgramPortExposure Exposure = ProgramPortExposure.ByDefault)
{
    /// <summary>
    /// Creates a descriptor for an AppHost port that can be exposed when named.
    /// </summary>
    /// <param name="port">The port declared by the AppHost.</param>
    /// <returns>The port descriptor.</returns>
    public static ProgramPortDescriptor Create(ProgramPort port)
        => new(port.Name, port.Number, port.Protocol, ProgramPortExposure.WhenNamed);
}
