namespace Assimalign.Cohesion.Fabric.ResourceModel;

/// <summary>
/// The base of every platform: one per deployment target, compiled in, never loaded as a plug-in.
/// </summary>
public abstract class FabricPlatform : IFabricPlatform
{
    /// <inheritdoc />
    public abstract PlatformName Name { get; }

    /// <inheritdoc />
    public abstract PlatformApiVersion Version { get; }

    /// <inheritdoc />
    public abstract void Configure(IFabricPlatformRegistry platform);
}
