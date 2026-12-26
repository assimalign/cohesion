using System;
using System.Globalization;
using System.Text.Json;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class StoredType
{
    /// <summary>
    /// Writes a value as a text, as a key needs it.
    /// </summary>
    /// <param name="value">The stored value.</param>
    /// <returns>The text.</returns>
    public string ToText(object value) => WriteText(value);

    /// <summary>
    /// Reads a value from the text that <see cref="ToText"/> has for it.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="value">The stored value.</param>
    /// <returns>Whether the text is one for this type.</returns>
    public bool TryReadText(string text, out object? value) => TryConvert(() => ParseText(text), out value);

    private partial object ToItem(object value) => value is double or float && !double.IsFinite(Convert.ToDouble(value, CultureInfo.InvariantCulture))
        ? throw new OverflowException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NumberNotStored,
            ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture)))
        : ToBasic(value);

    private partial object ReadItem(JsonElement cell) => ReadScalar(cell);
}
