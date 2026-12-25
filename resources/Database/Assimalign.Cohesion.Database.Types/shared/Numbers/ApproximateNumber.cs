using System;
using System.Globalization;

// Deviates from the repo RootNamespace rule per shared-source design. The SQL, Documents and Graph
// engines and the Documents client turn a double into a decimal by one rule.
namespace Assimalign.Cohesion.Database.Types.Internal;

/// <summary>
/// Converts a float or double to a decimal by the digits it prints.
/// </summary>
/// <remarks>
/// Since .NET 11 the runtime's own conversion returns the exact binary value: 0.1 becomes
/// 0.1000000000000000055511151231. The printed digits are the shortest text that reads back as the
/// same number. A developer wrote them, a JSON writer writes them, and a CAST reads them.
/// </remarks>
internal static class ApproximateNumber
{
    // The longest text of a double has 24 characters, for example -2.3405990230107037E-142.
    private const int maximumLength = 32;

    // Below 2^53 a whole double prints its exact digits, below 2^24 a whole float does.
    private const double wholeDoubleLimit = 9007199254740992;
    private const float wholeFloatLimit = 16777216;

    /// <summary>
    /// Converts a double by the digits it prints.
    /// </summary>
    /// <param name="value">The number to convert.</param>
    /// <returns>The printed digits as a decimal, rounded where they go past the 28th decimal place.</returns>
    /// <exception cref="OverflowException">The number is not finite, or a decimal cannot hold it.</exception>
    internal static decimal ToDecimal(double value)
    {
        if (Math.Truncate(value) == value && Math.Abs(value) < wholeDoubleLimit)
        {
            return (long)value;
        }

        if (!double.IsFinite(value))
        {
            // The runtime refuses NaN and the infinities with its own OverflowException.
            return Convert.ToDecimal(value);
        }

        Span<char> text = stackalloc char[maximumLength];
        value.TryFormat(text, out int length, "R", CultureInfo.InvariantCulture);
        return Parse(text[..length]);
    }

    /// <summary>
    /// Converts a float by the digits it prints.
    /// </summary>
    /// <param name="value">The number to convert.</param>
    /// <returns>The printed digits as a decimal, rounded where they go past the 28th decimal place.</returns>
    /// <exception cref="OverflowException">The number is not finite, or a decimal cannot hold it.</exception>
    internal static decimal ToDecimal(float value)
    {
        if (MathF.Truncate(value) == value && MathF.Abs(value) < wholeFloatLimit)
        {
            return (long)value;
        }

        if (!float.IsFinite(value))
        {
            return Convert.ToDecimal(value);
        }

        Span<char> text = stackalloc char[maximumLength];
        value.TryFormat(text, out int length, "R", CultureInfo.InvariantCulture);
        return Parse(text[..length]);
    }

    private static decimal Parse(ReadOnlySpan<char> text)
    {
        decimal number = decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

        // Digits that all go past the 28th decimal place parse as a zero with 28 decimals.
        return number == 0m ? 0m : number;
    }
}
