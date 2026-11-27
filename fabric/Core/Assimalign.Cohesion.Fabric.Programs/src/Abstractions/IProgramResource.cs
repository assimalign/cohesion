using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Identifies a single program with named ports.</summary>
public interface IProgramResource : IResource, INetworkEndpointResource
{
    /// <summary>Gets the effective port definitions of the program.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    IReadOnlyList<ProgramPortDescriptor> Ports { get; }

    /// <summary>Gets a typed handle to a port of this resource.</summary>
    /// <param name="name">The name of the port.</param>
    /// <returns>The typed port handle.</returns>
    /// <exception cref="ArgumentException">The resource has no port with the supplied name.</exception>
    PortName Port(string name);
}
