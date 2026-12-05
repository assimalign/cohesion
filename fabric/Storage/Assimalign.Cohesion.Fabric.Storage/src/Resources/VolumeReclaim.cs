namespace Assimalign.Cohesion.Fabric.Storage.ResourceModel;

/// <summary>
/// Specifies what happens to a volume when it is no longer needed.
/// </summary>
public enum VolumeReclaim
{
    /// <summary>
    /// Deletes the volume when it is released.
    /// </summary>
    Delete,
    /// <summary>
    /// Retains the volume when it is released.
    /// </summary>
    Retain,
}
