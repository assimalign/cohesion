using System.Globalization;

using Assimalign.Cohesion.Database.Internal;

namespace Assimalign.Cohesion.Database;

/// <summary>
/// The name of a principal inside one database, compared ordinally ignoring case.
/// </summary>
/// <remarks>
/// It names the entry of the database, not the caller: a caller is recognized by the outside
/// identity the principal stands for. Names may contain spaces and punctuation.
/// </remarks>
public readonly partial struct DatabasePrincipalName
{
    private const int maximumLength = 128;

    /// <summary>
    /// Checks whether a text can name a principal.
    /// </summary>
    /// <param name="value">The candidate name.</param>
    /// <param name="message">The refusal reason, or null for a valid name.</param>
    /// <returns>
    /// Whether the text has at most 128 characters, contains one that is not white space, and is
    /// valid UTF-16.
    /// </returns>
    public static partial bool IsValid(string value, out string? message)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumLength || !Utf16Text.IsValid(value))
        {
            message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.PrincipalNameInvalid, maximumLength);
            return false;
        }

        message = null;
        return true;
    }
}
