using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies a port and the resource type or instance that owns it.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the concrete port handle carries the selected program and port name.
public sealed class PortName
{
    /// <summary>Creates a typed handle to a declared or predefined port.</summary>
    /// <param name="name">The port name.</param>
    /// <param name="ownerType">The resource type that defines the port.</param>
    /// <param name="owner">The resource instance, if known.</param>
    internal PortName(string name, ResourceTypeName ownerType, ResourceIdentity? owner)
    {
        Name = name;
        OwnerType = ownerType;
        Owner = owner;
    }

    /// <summary>
    /// Gets the port name.
    /// </summary>
    public string Name { get; }
    /// <summary>
    /// Gets the type of resource that defines the port.
    /// </summary>
    public ResourceTypeName OwnerType { get; }
    /// <summary>
    /// Gets the resource identity when this handle refers to a specific instance.
    /// </summary>
    /// <remarks>For fabric packages checking which resource supplied the port.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ResourceIdentity? Owner { get; }
}
