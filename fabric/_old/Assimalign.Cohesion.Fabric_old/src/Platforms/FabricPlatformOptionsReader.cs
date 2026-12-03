using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceModel;

/// <summary>
/// Reads every version of a platform options block into one options type.
/// </summary>
/// <typeparam name="TOptions">The options type every version converts to.</typeparam>
public abstract class FabricPlatformOptionsReader<TOptions> : IFabricPlatformOptionsReader where TOptions : class
{
    /// <inheritdoc />
    public abstract PlatformName Platform { get; }

    /// <inheritdoc />
    public abstract ResourceTypeName HostType { get; }

    /// <inheritdoc />
    public abstract IReadOnlyList<PlatformApiVersion> ApiVersions { get; }

    /// <inheritdoc />
    public Type HubType => typeof(TOptions);

    /// <summary>
    /// Reads one version of the block into the options type. Unknown members are refused.
    /// </summary>
    /// <param name="version">The block's version, one of <see cref="ApiVersions"/>.</param>
    /// <param name="block">The block, <c>spec.platforms.&lt;platform&gt;</c> without its <c>apiVersion</c>.</param>
    /// <returns>The platform options.</returns>
    /// <exception cref="JsonException">Thrown when the block is not a valid instance of <paramref name="version"/>.</exception>
    public abstract TOptions Read(PlatformApiVersion version, JsonElement block);
}
