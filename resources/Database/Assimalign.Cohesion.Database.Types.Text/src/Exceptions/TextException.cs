using System;
using System.Globalization;

namespace Assimalign.Cohesion.Database.Types.Text;

/// <summary>
/// A structured failure owned by the independent Text child root.
/// </summary>
public sealed class TextException : Exception
{
    internal TextException(TextErrorCode code, string message) : base(message)
    {
        Code = code;
    }

    /// <summary>
    /// Gets the code a model can translate to its own diagnostic vocabulary.
    /// </summary>
    public TextErrorCode Code { get; }

    /// <summary>
    /// Gets the zero-based UTF-16 offset for a query diagnostic with an input location.
    /// </summary>
    public int? Position { get; }

    private TextException(TextErrorCode code, string message, int position)
        : base(position < 0 ? message : string.Format(CultureInfo.InvariantCulture, ErrorMessages.QueryErrorPosition, message, position))
    {
        Code = code;
        Position = position < 0 ? null : position;
    }

    internal static TextException Syntax(int position) => new(TextErrorCode.QuerySyntax, ErrorMessages.QuerySyntax, position);
    internal static TextException TooLarge(int position) => new(TextErrorCode.QueryTooLarge, ErrorMessages.QueryTooLarge, position);
    internal static TextException TooDeep(int position) => new(TextErrorCode.QueryTooDeep, ErrorMessages.QueryTooDeep, position);
    internal static TextException InvalidDistance(int position) => new(TextErrorCode.InvalidQueryDistance, ErrorMessages.InvalidQueryDistance, position);
    internal static TextException InvalidWeights() => new(TextErrorCode.InvalidRankWeights, ErrorMessages.InvalidRankWeights);

    internal static TextException Unsupported(string construct, int position)
        => new(TextErrorCode.UnsupportedQueryConstruct,
            string.Format(CultureInfo.InvariantCulture, ErrorMessages.UnsupportedQueryConstruct, construct), position);
}
