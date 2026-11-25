using System;
using System.Globalization;
using System.Text.Json.Serialization;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Workloads.ResourceModel;

/// <summary>
/// Describes a port a workload listens on.
/// </summary>
public sealed record WorkloadPortSpec
{
    /// <summary>Initializes a workload port.</summary>
    /// <param name="name">The port name.</param>
    /// <param name="number">The port number.</param>
    /// <param name="protocol">The transport protocol.</param>
    /// <exception cref="ArgumentException">The name or port number is invalid.</exception>
    public WorkloadPortSpec(string name, int number, WorkloadPortProtocol protocol = WorkloadPortProtocol.Tcp)
    {
        if (number is < 1 or > 65535)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WorkloadPortNumberInvalid, number));
        }

        if (!ResourceName.IsValid(name, out _) || name.Contains('.'))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WorkloadPortNameInvalid, name));
        }

        Name = name;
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
    public WorkloadPortProtocol Protocol { get; }
}