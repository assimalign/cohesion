namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Specifies the changes a resource lock prevents.
/// </summary>
public enum ResourceLock
{
    /// <summary>
    /// Prevents deletion of the resource.
    /// </summary>
    CannotDelete = 1,
    /// <summary>
    /// Prevents changes to the resource.
    /// </summary>
    ReadOnly = 2,
}
