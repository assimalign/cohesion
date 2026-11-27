namespace Assimalign.Cohesion.Fabric.ResourceModel;

/// <summary>
/// What a platform registers when it is configured.
/// </summary>
/// <remarks>
/// The system driver that deploys the ResourceManager belongs to later platform-driver work.
/// </remarks>
public interface IFabricPlatformRegistry
{
    /// <summary>
    /// Registers the platform's driver for a portable fabric resource type.
    /// </summary>
    /// <typeparam name="TDriver">The area driver contract implemented by the driver.</typeparam>
    /// <param name="driver">The driver instance.</param>
    /// <returns>This registry.</returns>
    /// <exception cref="System.ArgumentNullException"><paramref name="driver"/> is null.</exception>
    /// <exception cref="System.InvalidOperationException">Configuration has ended, the driver has no resource type, or the contract or resource type already has a driver.</exception>
    IFabricPlatformRegistry AddDriver<TDriver>(TDriver driver) where TDriver : class, IFabricDriver;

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
