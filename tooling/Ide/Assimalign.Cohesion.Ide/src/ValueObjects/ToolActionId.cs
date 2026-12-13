namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Identifies a tool action by its exact, case-sensitive wire spelling.
/// </summary>
public readonly partial struct ToolActionId
{
    /// <summary>
    /// Checks that the identifier contains a non-whitespace character.
    /// </summary>
    /// <param name="value">The wire identifier.</param>
    /// <param name="message">The failure reason on rejection, otherwise null.</param>
    /// <returns>Whether the identifier can be used.</returns>
    public static partial bool IsValid(string value, out string? message)
    {
        message = string.IsNullOrWhiteSpace(value) ? ErrorMessages.ActionIdMissing : null;
        return message is null;
    }
}
