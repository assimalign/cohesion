namespace Assimalign.Cohesion.Fabric.ResourceManager.Provider;

/// <summary>
/// The state a provider observed after reconciling a resource.
/// </summary>
public enum ProviderResourceReconcileState
{
    /// <summary>
    /// The resource matches its desired state.
    /// </summary>
    Ready,

    /// <summary>
    /// The resource is converging and has not failed.
    /// </summary>
    Pending,

    /// <summary>
    /// The resource cannot reach its desired state.
    /// </summary>
    Failed,
}
