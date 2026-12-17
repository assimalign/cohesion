namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>An unquoted GQL function identifier, compared ordinally ignoring case.</summary>
/// <remarks>Default is refused at every function registration boundary.</remarks>
public partial struct GraphFunctionName
{
    /// <summary>Checks an identifier or a qualified built-in function name.</summary>
    /// <param name="value">The candidate name.</param><param name="message">The refusal reason, or null.</param>
    /// <returns>Whether the name is valid.</returns>
    public static partial bool IsValid(string value, out string? message)
    {
        if (string.Equals(value, "point.distance", System.StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "point.withinBBox", System.StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "vector.similarity.cosine", System.StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "vector.similarity.euclidean", System.StringComparison.OrdinalIgnoreCase))
        { message = null; return true; }
        if (string.IsNullOrEmpty(value) || !(char.IsLetter(value[0]) || value[0] == '_'))
        { message = ErrorMessages.FunctionNameInvalid; return false; }
        foreach (char character in value)
        {
            if (!(char.IsLetterOrDigit(character) || character == '_'))
            { message = ErrorMessages.FunctionNameInvalid; return false; }
        }
        message = null; return true;
    }
}
