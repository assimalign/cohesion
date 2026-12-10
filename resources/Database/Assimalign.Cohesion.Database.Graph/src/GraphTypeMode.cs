namespace Assimalign.Cohesion.Database.Graph;

/// <summary>
/// Determines which elements a database's current graph type admits on writes.
/// </summary>
public enum GraphTypeMode : byte
{
    /// <summary>
    /// Declared elements must conform. Additional labels, relationship types and properties are permitted.
    /// </summary>
    Open = 0,

    /// <summary>
    /// Every node and relationship must conform to a declared type, including its labels, endpoints and properties.
    /// </summary>
    Closed = 1,
}
