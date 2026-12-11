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
    /// Use peer groups at the current ordering key.
    /// </summary>
    Range,
}
