using System;
using System.Globalization;

// Deviates from RootNamespace to share the Database name rule with clients, engines and build tasks.
namespace Assimalign.Cohesion.Database;

// Only the engines compile the other part, which maps validated names to storage.
internal static partial class DatabaseFileNames
{
    /// <summary>
    /// The longest database name, in characters: RavenDB's limit, and the name capacity of a storage
    /// header, in bytes, which an ASCII name fills one byte per character.
    /// </summary>
    internal const int MaximumLength = 128;

    /// <summary>
    /// The rule, as every refusal of a name starts, the same on every model and operating system.
    /// </summary>
    internal static string Rule => DatabaseNameMessages.DatabaseNameRule;

    /// <summary>
    /// Says why a name breaks the rule.
    /// </summary>
    /// <param name="name">The database name.</param>
    /// <returns>The reason, or null when the name follows the rule.</returns>
    internal static string? GetRefusal(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return DatabaseNameMessages.DatabaseNameEmpty;
        }

        if (name.Length > MaximumLength)
        {
            return string.Format(CultureInfo.CurrentCulture, DatabaseNameMessages.DatabaseNameTooLong, name.Length);
        }

        for (int index = 0; index < name.Length; index++)
        {
            char character = name[index];
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.'))
            {
                return string.Format(CultureInfo.CurrentCulture, DatabaseNameMessages.DatabaseNameCharacterInvalid, Describe(character), index);
            }
        }

        if (name[0] == '.')
        {
            return DatabaseNameMessages.DatabaseNameLeadingDot;
        }

        if (name[^1] == '.')
        {
            return DatabaseNameMessages.DatabaseNameTrailingDot;
        }

        if (name.Contains("..", StringComparison.Ordinal))
        {
            return DatabaseNameMessages.DatabaseNameConsecutiveDots;
        }

        int dot = name.IndexOf('.');
        var stem = dot < 0 ? name.AsSpan() : name.AsSpan(0, dot);
        if (IsDeviceName(stem))
        {
            return string.Format(CultureInfo.CurrentCulture, DatabaseNameMessages.DatabaseNameDeviceReserved, stem.ToString());
        }

        return null;
    }

    /// <summary>
    /// Refuses a database name that is null, blank, or breaks the rule.
    /// </summary>
    /// <param name="name">The database name.</param>
    /// <param name="paramName">The parameter the name was passed as.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is empty or white space, or breaks the rule; the message starts with
    /// <see cref="Rule"/> and ends with the reason.
    /// </exception>
    internal static void ThrowIfInvalid(string name, string paramName = "name")
    {
        ArgumentNullException.ThrowIfNull(name, paramName);
        if (GetRefusalMessage(name) is { } message)
        {
            throw new ArgumentException(message, paramName);
        }
    }

    // The same complete sentence travels through argument errors, SDK diagnostics and wire refusals.
    internal static string? GetRefusalMessage(string? name)
    {
        return GetRefusal(name) is { } reason
            ? string.Format(CultureInfo.CurrentCulture, DatabaseNameMessages.FileNamesThrowIfInvalidArgument, Rule, reason)
            : null;
    }

    // A Windows device name: CON, PRN, AUX, NUL, COM0 to COM9, LPT0 to LPT9, in any case. The
    // superscript COM¹ and LPT¹ forms are not ASCII, so the rule refuses them already.
    private static bool IsDeviceName(ReadOnlySpan<char> stem)
    {
        if (stem.Length == 3)
        {
            return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        }

        return stem.Length == 4
            && char.IsAsciiDigit(stem[3])
            && (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase));
    }

    // A refused character as a message shows it: itself when it is printable ASCII, else its code point.
    private static string Describe(char character)
        => character is >= '!' and <= '~' ? $"'{character}'" : $"U+{(int)character:X4}";
}
