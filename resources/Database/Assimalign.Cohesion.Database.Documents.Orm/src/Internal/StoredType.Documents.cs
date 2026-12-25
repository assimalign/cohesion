using System;
using System.Globalization;
using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class StoredType
{
    /// <summary>
    /// Gets the key that the value leads to when it is a reference. The document then has the id with that key.
    /// </summary>
    public DocumentKey? Key { get; private init; }

    /// <summary>
    /// Gets whether the document has a text for one item, whose order is the order of the values as well.
    /// </summary>
    public bool IsText => !IsName && (Key is not null || HasText);

    public partial StoredType Item => IsArray ? new StoredType(Element, Element) { Key = Key, IsName = IsName } : this;

    /// <summary>
    /// Describes a reference, or an array of them.
    /// </summary>
    /// <param name="key">The key that it leads to.</param>
    /// <param name="type">The stored type of the property for it, or <see langword="null"/> without a property.</param>
    /// <returns>The description.</returns>
    public static StoredType FindReference(DocumentKey key, Type? type = null)
    {
        type ??= key.Parts is [var only] ? only.Type : typeof(EntityKey);
        return new StoredType(type, GetElement(type)) { Key = key, IsName = key.Parts is not [{ IsText: true }] };
    }

    /// <summary>
    /// Writes a value as a text, as an id needs it.
    /// </summary>
    /// <param name="value">The stored value.</param>
    /// <returns>The text.</returns>
    public string ToText(object value) => Key is null ? WriteText(value) : (string)ToItem(value);

    /// <summary>
    /// Reads a value from the text that <see cref="ToText"/> has for it.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="value">The stored value.</param>
    /// <returns>Whether the text is one for this type.</returns>
    public bool TryReadText(string text, out object? value)
        => TryConvert(() => Key is null ? ParseText(text) : ReadKey(text), out value);

    private partial object ToItem(object value) => Key is { } key ? key.Write(value is EntityKey other && key.Parts.Count > 1 ? other : new EntityKey(value))
        : value is double or float ? ToDecimal((IFormattable)value) : ToBasic(value);

    // A document has only decimal numbers. The database would round this one, and the next load would return another number.
    private static decimal ToDecimal(IFormattable value)
    {
        string text = value.ToString(null, CultureInfo.InvariantCulture);
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
            && (value is double ? double.Parse(number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture).Equals(value)
                : float.Parse(number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture).Equals(value)) ? number
            : throw new OverflowException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NumberNotStored, text));
    }

    private partial object ReadItem(JsonElement cell) => Key is null ? ReadScalar(cell)
        : cell.ValueKind == JsonValueKind.String ? ReadKey(cell.GetString()!) : throw new InvalidCastException();

    private object ReadKey(string text) => Key!.Read(text) is not { } key ? throw new FormatException() : key.Parts is [var only] ? only : key;
}
