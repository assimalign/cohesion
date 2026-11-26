using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Validates declaration inputs for provider and platform packages.
/// </summary>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
// Deviates from the repo interface-first rule per design decision: declaration setters use static helpers to validate and return typed values.
public static class Declared
{
    private const char fence = '';

    /// <summary>
    /// Formats a reference marker for diagnostic display.
    /// </summary>
    /// <param name="what">A phrase naming the input.</param>
    /// <returns>The text marked as a reference.</returns>
    public static string Mark(string what)
        => $"{fence}{what} (a reference: it has no text while the AppHost runs){fence}";

    /// <summary>
    /// Checks that a literal does not contain a rendered reference.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="literal">The literal value.</param>
    /// <returns>The validated literal.</returns>
    /// <exception cref="ArgumentException">The literal contains the marked text of a reference.</exception>
    public static T Literal<T>(T literal)
    {
        if (literal is string text && text.IndexOf(fence) is >= 0 and var start)
        {
            var end = text.IndexOf(fence, start + 1);
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ReferenceTextUsedAsLiteral, text[(start + 1)..(end < 0 ? text.Length : end)]));
        }
        return literal;
    }

    /// <summary>
    /// Requires a non-null declaration value.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="value">The value to check or record.</param>
    /// <param name="member">The name of the declaration member.</param>
    /// <returns>The validated value.</returns>
    /// <exception cref="ArgumentException">The value is null.</exception>
    public static T NotNull<T>(T? value, string member) where T : class
        => value ?? throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NullDeclarationMember, member));

    /// <summary>
    /// Requires a declaration list whose items are all non-null.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="list">The declaration list to check.</param>
    /// <param name="member">The name of the declaration member.</param>
    /// <returns>The validated items.</returns>
    /// <exception cref="ArgumentException">The list or one of its items is null.</exception>
    public static T[] List<T>(DeclarationList<T>? list, string member)
    {
        var items = NotNull(list, member).Items;
        return !items.Any(item => item is null) ? items : throw new ArgumentException(
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.NullDeclarationListItem, member));
    }
}
