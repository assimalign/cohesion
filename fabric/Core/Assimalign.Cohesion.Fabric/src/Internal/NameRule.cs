namespace Assimalign.Cohesion.Fabric.Internal;

/// <summary>
/// The spelling rule that tenant, application, and resource names share.
/// </summary>
/// <remarks>
/// A name is 1 to 63 characters of lowercase ASCII letters, digits, and hyphens. It starts with a
/// letter and does not end with a hyphen.
/// </remarks>
internal static class NameRule
{
    /// <summary>
    /// The longest name the rule accepts.
    /// </summary>
    public const int MaxLength = 63;

    /// <summary>
    /// Determines whether a value follows the name rule.
    /// </summary>
    /// <param name="value">The value to check.</param>
    /// <returns>True when the value is a valid name; otherwise false.</returns>
    public static bool IsValid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return false;
        }
        if (!IsLetter(value[0]) || value[^1] == '-')
        {
            return false;
        }
        foreach (char character in value)
        {
            if (!IsLetter(character) && !char.IsAsciiDigit(character) && character != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLetter(char character) => character is >= 'a' and <= 'z';
}
