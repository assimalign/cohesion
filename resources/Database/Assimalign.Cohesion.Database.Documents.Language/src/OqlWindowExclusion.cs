namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// The members removed from an explicit window frame after its bounds are applied.
/// </summary>
public enum OqlWindowExclusion
{
    /// <summary>
    /// Retain every member of the frame.
    /// </summary>
    NoOthers,
    /// <summary>
    /// Remove the current row if the frame contains it.
    /// </summary>
    CurrentRow,
    /// <summary>
    /// Remove all members with the current row's ordering keys.
    /// </summary>
    Group,
    /// <summary>
    /// Remove peers of the current row while retaining the current row if present.
    /// </summary>
    Ties,
}
