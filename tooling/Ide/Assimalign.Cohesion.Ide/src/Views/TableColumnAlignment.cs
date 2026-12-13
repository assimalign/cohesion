using System.Text.Json.Serialization;

using Assimalign.Cohesion.Ide.Internal;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Specifies horizontal alignment for a column of display strings.
/// </summary>
[JsonConverter(typeof(ViewEnumConverter<TableColumnAlignment>))]
public enum TableColumnAlignment
{
    /// <summary>
    /// Align values to the left edge.
    /// </summary>
    Left,

    /// <summary>
    /// Center values in the column.
    /// </summary>
    Center,

    /// <summary>
    /// Align values to the right edge.
    /// </summary>
    Right
}
