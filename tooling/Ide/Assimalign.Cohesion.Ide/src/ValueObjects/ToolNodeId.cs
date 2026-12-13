namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Identifies a tool node by its exact, case-sensitive wire spelling.
/// </summary>
public readonly partial struct ToolNodeId
{
    /// <summary>
    /// Checks that the identifier contains a non-whitespace character.
    /// </summary>
    /// <param name="value">The wire identifier.</param>
    /// <param name="message">The failure reason on rejection, otherwise null.</param>
    /// <returns>Whether the identifier can be used.</returns>
    public static partial bool IsValid(string value, out string? message)
    {
        message = string.IsNullOrWhiteSpace(value) ? ErrorMessages.NodeIdMissing : null;
        return message is null;
    }
}
