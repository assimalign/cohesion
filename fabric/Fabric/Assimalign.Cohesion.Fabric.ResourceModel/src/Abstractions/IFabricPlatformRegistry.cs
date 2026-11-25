namespace Assimalign.Cohesion.Fabric.ResourceModel;

/// <summary>
/// What a platform registers when it is configured.
/// </summary>
/// <remarks>
/// It does not yet register the fabric areas' drivers; that registration must keep the root independent of the areas.
/// The system driver that deploys the ResourceManager belongs to later platform-driver work.
/// </remarks>
public interface IFabricPlatformRegistry
{
    /// <summary>
    /// Registers a reader for a fabric resource type's platform options (escape-hatch tier T1).
    /// </summary>
    /// <typeparam name="TOptions">The options type every version of the extension converts to.</typeparam>
    /// <param name="extension">The options reader.</param>
    /// <returns>This registry.</returns>
    /// <exception cref="System.ArgumentNullException"><paramref name="extension"/> is null.</exception>
    /// <exception cref="System.InvalidOperationException">Configuration has ended, the extension belongs to another platform, or an extension already handles its resource type.</exception>
    IFabricPlatformRegistry AddOptionsReader<TOptions>(FabricPlatformOptionsReader<TOptions> extension) where TOptions : class;

    /// <summary>
    /// Registers a platform-native resource type and its provider (tiers T2 and T3), in the
    /// platform's own namespace.
    /// </summary>
    /// <param name="provider">The provider.</param>
    /// <returns>This registry.</returns>
    /// <exception cref="System.ArgumentNullException"><paramref name="provider"/> is null.</exception>
    /// <exception cref="System.InvalidOperationException">Configuration has ended or a resource type is already registered.</exception>
    IFabricPlatformRegistry AddResourceProvider(IFabricResourceProvider provider);

    /// <summary>
    /// Registers the classifier that maps the platform's reasons onto <see cref="FaultCode"/>.
    /// </summary>
    /// <param name="classifier">The classifier.</param>
    /// <returns>This registry.</returns>
    /// <exception cref="System.ArgumentNullException"><paramref name="classifier"/> is null.</exception>
    /// <exception cref="System.InvalidOperationException">Configuration has ended.</exception>
    IFabricPlatformRegistry AddFaultClassifier(IFabricFaultClassifier classifier);
}
