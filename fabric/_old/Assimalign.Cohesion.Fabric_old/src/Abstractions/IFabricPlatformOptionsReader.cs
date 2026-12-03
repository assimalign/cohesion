using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceModel;

/// <summary>
/// A reader for typed platform options (escape-hatch tier T1). The options belong to one platform
/// and are attached to a fabric resource at <c>spec.platforms.&lt;platform&gt;</c>, identified by
/// <c>(platform, host type, apiVersion)</c>.
/// </summary>
/// <remarks>Derive from <see cref="FabricPlatformOptionsReader{TOptions}"/> to implement typed reading.</remarks>
public interface IFabricPlatformOptionsReader
{
    /// <summary>
    /// Gets the platform the extension belongs to. A driver sees only its own platform's blocks.
    /// </summary>
    PlatformName Platform { get; }

    /// <summary>
    /// Gets the fabric resource type the extension attaches to.
    /// </summary>
    ResourceTypeName HostType { get; }

    /// <summary>
    /// Gets the extension's versions. They version independently of the host type.
    /// </summary>
    IReadOnlyList<PlatformApiVersion> ApiVersions { get; }

    /// <summary>
    /// Gets the options type every version converts to.
    /// </summary>
    Type HubType { get; }
}
