using System.Text.Json.Serialization;

using Assimalign.Cohesion.Ide.Internal;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Identifies the input control that collects a form field's value.
/// </summary>
[JsonConverter(typeof(ViewEnumConverter<FormFieldKind>))]
public enum FormFieldKind
{
    /// <summary>
    /// Accept a single line of text.
    /// </summary>
    Text,

    /// <summary>
    /// Accept text spanning multiple lines.
    /// </summary>
    Multiline,

    /// <summary>
    /// Mask the entered text.
    /// </summary>
    Password,

    /// <summary>
    /// Accept a numeric value.
    /// </summary>
    Number,

    /// <summary>
    /// Toggle a true or false value.
    /// </summary>
    Boolean,

    /// <summary>
    /// Select one of the supplied choices.
    /// </summary>
    Choice,

    /// <summary>
    /// Choose a local file path.
    /// </summary>
    FilePath
}
