namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// Specifies the transport protocol for a workload port.
/// </summary>
public enum WorkloadPortProtocol
{
    /// <summary>
    /// Uses Transmission Control Protocol.
    /// </summary>
    Tcp,

    /// <summary>
    /// Uses User Datagram Protocol.
    /// </summary>
    Udp,
}
