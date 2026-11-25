using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authoring.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides the defaults and requirements published by a resource type.
/// </summary>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
// Deviates from the repo interface-first rule per design decision: the authoring contract uses a concrete record for this value.
public sealed record Predefined
{
    /// <summary>
    /// Gets or initializes the resource placement class.
    /// </summary>
    public required WorkloadClass Class { get; init; }
    /// <summary>
    /// Gets or initializes the ports the type provides.
    /// </summary>
    public IReadOnlyList<ResourcePort> Ports { get; init; } = [];
    /// <summary>
    /// Gets or initializes whether the type keeps state.
    /// </summary>
    public bool Stateful { get; init; }
    /// <summary>
    /// Gets or initializes the path of the type’s owned volume.
    /// </summary>
    public string? MountPath { get; init; }
    /// <summary>
    /// Gets or initializes whether the declaration supports scale.
    /// </summary>
    public bool HasScale { get; init; }
    /// <summary>
    /// Gets or initializes the default workload size.
    /// </summary>
    public Size Size { get; init; } = Size.Small;
    /// <summary>
    /// Gets or initializes the default storage size.
    /// </summary>
    public ByteSize? Storage { get; init; }
    /// <summary>
    /// Gets or initializes the platform privileges the type requires.
    /// </summary>
    public PlatformNeeds? Needs { get; init; }

    /// <summary>
    /// Gets a typed handle to a port defined by the type.
    /// </summary>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="name">The name to use.</param>
    /// <returns>The typed port handle.</returns>
    /// <exception cref="ArgumentException">The type has no port with the supplied name.</exception>
    /// <remarks>For use by provider, fabric or platform packages.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public PortName Port(ResourceTypeName type, string name)
        => Ports.Any(port => port.Name == name)
            ? new(name, type, null)
            : throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.UnknownPredefinedPort, type, name));
}
