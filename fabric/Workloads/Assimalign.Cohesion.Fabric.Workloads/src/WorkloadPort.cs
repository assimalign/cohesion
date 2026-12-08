using System;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Describes a port a workload listens on.
/// </summary>
public sealed record WorkloadPort
{
    /// <summary>
    /// Initializes a workload port.
    /// </summary>
    /// <param name="name">The port name.</param>
    /// <param name="number">The port number.</param>
    /// <param name="protocol">The transport protocol.</param>
    /// <exception cref="ArgumentException">The name or port number is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="protocol"/> is not a defined protocol.</exception>
    public WorkloadPort(string name, int number, WorkloadPortProtocol protocol = WorkloadPortProtocol.Tcp)
    {
        if (number is < 1 or > 65535)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WorkloadPortNumberInvalid, number));
        }

        if (name is null || name.Length is < 1 or > 63 || !char.IsAsciiLetterLower(name[0]) ||
            !name.All(static character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-'))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WorkloadPortNameInvalid, name));
        }

        if (!Enum.IsDefined(protocol))
        {
            throw new ArgumentOutOfRangeException(nameof(protocol));
        }

        Name = name;
        Number = number;
        Protocol = protocol;
    }

    /// <summary>
    /// Gets the port name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the port number.
    /// </summary>
    public int Number { get; }

    /// <summary>
    /// Gets the transport protocol.
    /// </summary>
    public WorkloadPortProtocol Protocol { get; }
}
