namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Specifies the deployment order between a binding's owner and its referenced resource.
/// </summary>
public enum ResourceBindingOrder
{
    /// <summary>
    /// The referenced resource must be applied before the owner.
    /// </summary>
    ReferenceFirst,

    /// <summary>
    /// The owner must be applied before the referenced resource.
    /// </summary>
    OwnerFirst,
}
