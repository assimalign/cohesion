using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

using ErrorMessages = Assimalign.Cohesion.Fabric.Programs.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides the base for a single program with named ports.
/// </summary>
public abstract class ProgramResource : PhysicalResource
{
    /// <summary>
    /// Initializes a single-program resource and selects its declared or predefined ports.
    /// </summary>
    /// <param name="identity">The identity of the resource.</param>
    /// <param name="predefined">The defaults provided by the resource type, when available.</param>
    protected ProgramResource(ResourceIdentity identity, Predefined predefined) : base(identity)
    {
        Ports = ProgramDeclarationContext.Find(identity)?.Ports ?? predefined.Ports;
    }

    /// <summary>
    /// Gets the effective port definitions of the program.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public IReadOnlyList<ResourcePort> Ports { get; }

    /// <summary>
    /// Gets a typed handle to a port of this resource.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <returns>The typed port handle.</returns>
    /// <exception cref="ArgumentException">The resource has no port with the supplied name.</exception>
    public PortName Port(string name)
    {
        if (!Ports.Any(port => port.Name == name))
        {
            var message = Ports.Count == 0
                ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.NoProgramPorts, Name, name)
                : string.Format(CultureInfo.CurrentCulture, ErrorMessages.UnknownProgramPort,
                    Name, name, string.Join(", ", Ports.Select(port => port.Name)));
            throw new ArgumentException(message);
        }
        return new(name, Identity.Type, Identity);
    }
}
