namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Specifies whether a backup is required before an upgrade.
/// </summary>
public enum BackupPolicy
{
    /// <summary>
    /// Allows an upgrade without a required backup.
    /// </summary>
    None,
    /// <summary>
    /// Requires a backup before an upgrade.
    /// </summary>
    Required,
}
