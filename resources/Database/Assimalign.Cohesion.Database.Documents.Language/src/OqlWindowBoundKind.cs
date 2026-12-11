namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// The ordered categories of a window frame boundary.
/// </summary>
public enum OqlWindowBoundKind
{
    /// <summary>
    /// The beginning of the partition.
    /// </summary>
    UnboundedPreceding,
    /// <summary>
    /// A given offset before the current row.
    /// </summary>
    Preceding,
    /// <summary>
    /// The current row, including its peers for RANGE and GROUPS.
    /// </summary>
    CurrentRow,
    /// <summary>
    /// A given offset after the current row.
    /// </summary>
    Following,
    /// <summary>
    /// The end of the partition.
    /// </summary>
    UnboundedFollowing,
}
