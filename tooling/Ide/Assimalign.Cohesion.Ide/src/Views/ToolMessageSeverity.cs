using System.Text.Json.Serialization;

using Assimalign.Cohesion.Ide.Internal;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Classifies a tool status or diagnostic for display.
/// </summary>
[JsonConverter(typeof(ViewEnumConverter<ToolMessageSeverity>))]
public enum ToolMessageSeverity
{
    /// <summary>
    /// Reports status or a successful operation.
    /// </summary>
    Info,

    /// <summary>
    /// Calls attention to a condition that may need review.
    /// </summary>
    Warning,

    /// <summary>
    /// Indicates a failed operation or invalid input.
    /// </summary>
    Error
}
