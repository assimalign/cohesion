using System.Text.Json.Serialization;

using Assimalign.Cohesion.Ide.Internal;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Identifies the role of a query token independently of editor colors.
/// </summary>
[JsonConverter(typeof(ViewEnumConverter<LanguageTokenKind>))]
public enum LanguageTokenKind
{
    /// <summary>
    /// A language keyword or literal such as NULL.
    /// </summary>
    Keyword,

    /// <summary>
    /// A function name.
    /// </summary>
    Function,

    /// <summary>
    /// A table, view, collection, graph label or relationship type.
    /// </summary>
    Type,

    /// <summary>
    /// A column, field or property key.
    /// </summary>
    Property,

    /// <summary>
    /// An input parameter.
    /// </summary>
    Parameter,

    /// <summary>
    /// An alias, iteration variable or graph binding.
    /// </summary>
    Variable,

    /// <summary>
    /// A string literal.
    /// </summary>
    String,

    /// <summary>
    /// A numeric literal.
    /// </summary>
    Number,

    /// <summary>
    /// A line or block comment.
    /// </summary>
    Comment,

    /// <summary>
    /// An operator or graph arrow.
    /// </summary>
    Operator
}
