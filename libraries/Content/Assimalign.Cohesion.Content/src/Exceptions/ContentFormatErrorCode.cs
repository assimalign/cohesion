namespace Assimalign.Cohesion.Content;

/// <summary>
/// Classifies content format failures independently of diagnostic messages.
/// </summary>
public enum ContentFormatErrorCode
{
    /// <summary>
    /// The input ended inside a structure.
    /// </summary>
    Truncated = 1,

    /// <summary>
    /// The format forbids the structure, nesting, range, or offset.
    /// </summary>
    InvalidStructure,

    /// <summary>
    /// A field value is forbidden by the format specification.
    /// </summary>
    InvalidValue,

    /// <summary>
    /// The operation exceeded a limit such as buffered size or nesting depth.
    /// </summary>
    LimitExceeded,

    /// <summary>
    /// The format feature or source capability is unsupported.
    /// </summary>
    Unsupported
}
