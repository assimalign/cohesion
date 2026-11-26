using System;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies a port a workload listens on.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost constructs a workload port with target-typed new(...).
public sealed class ProgramPort
{
    /// <summary>Initializes a workload port.</summary>
    /// <param name="name">The port name.</param>
    /// <param name="number">The port number.</param>
    /// <param name="protocol">The transport protocol.</param>
    /// <exception cref="ArgumentException">The port number is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The port name is invalid.</exception>
    public ProgramPort(string name, int number, PortProtocol protocol = PortProtocol.Tcp)
    {
        if (number is < 1 or > 65535)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WorkloadPortNumberInvalid, number));
        }
        Name = FabricDeclarationException.ThrowIfInvalidName(name, "a port name");
        Number = number;
        Protocol = protocol;
    }

    /// <summary>Gets the port name.</summary>
    public string Name { get; }

    /// <summary>Gets the port number.</summary>
    [JsonPropertyName("port")]
    public int Number { get; }

    /// <summary>Gets the transport protocol.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public PortProtocol Protocol { get; }

    /// <summary>Converts this declaration to an additional program port.</summary>
    /// <returns>The equivalent port with explicit exposure.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ProgramPortDescriptor AsExtra() => new(Name, Number, Protocol, ProgramPortExposure.WhenNamed);
}
