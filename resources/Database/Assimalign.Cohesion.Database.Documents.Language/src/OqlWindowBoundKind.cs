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
    /// A given number of rows before the current row.
    /// </summary>
    Preceding,
    /// <summary>
    /// The current row, including its peers for RANGE.
    /// </summary>
    CurrentRow,
    /// <summary>
    /// A given number of rows after the current row.
    /// </summary>
    Following,
    /// <summary>
    /// The end of the partition.
    /// </summary>
    UnboundedFollowing,
}
