namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// The unit used to locate window frame members.
/// </summary>
public enum OqlWindowFrameUnit
{
    /// <summary>
    /// Count positions in window order.
    /// </summary>
    Rows,
    /// <summary>
    /// Measure distances between ordering keys, including peers at each boundary.
    /// </summary>
    Range,
    /// <summary>
    /// Count peer groups in window order.
    /// </summary>
    Groups,
}
