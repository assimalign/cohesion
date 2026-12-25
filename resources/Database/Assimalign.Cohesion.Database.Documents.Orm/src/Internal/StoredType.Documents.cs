using System;
using System.Globalization;
using System.Linq;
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
    public bool IsText => !IsName && (Key is not null || Type.GetTypeCode(Element) is TypeCode.String or TypeCode.Char or TypeCode.DateTime
        || Element == typeof(Guid) || Element == typeof(DateTimeOffset) || Element == typeof(DateOnly) || Element == typeof(TimeOnly) || Element == typeof(byte[]));

    public partial StoredType Item => IsArray ? new StoredType(Element, Element) { Key = Key, IsName = IsName } : this;

    public static partial StoredType? Find(Type type)
    {
        Type element = GetElement(type);
        return Type.GetTypeCode(element) != TypeCode.Object || element == typeof(Guid) || element == typeof(DateTimeOffset) || element == typeof(DateOnly)
            || element == typeof(TimeOnly) || element == typeof(TimeSpan) || element == typeof(byte[]) ? new StoredType(type, element) : null;
    }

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

    public partial object? ToSent(object? value) => value switch
    {
        null => null,
        Array items when IsArray => items.Cast<object?>().Select(item => item is null ? null : ToItem(item)).ToArray(),
        _ => ToItem(value)
    };

    /// <summary>
    /// Writes a value as a text, as an id needs it.
    /// </summary>
    /// <param name="value">The stored value.</param>
    /// <returns>The text.</returns>
    public string ToText(object value) => (Key is null && value is double or float ? value : ToItem(value)) switch
    {
        string text => text,
        bool isTrue => isTrue ? "true" : "false",
        // It would keep the zeros at the end.
        decimal number => number.ToString("G29", CultureInfo.InvariantCulture),
        var number => ((IFormattable)number).ToString(null, CultureInfo.InvariantCulture)
    };

    /// <summary>
    /// Reads a value from the text that <see cref="ToText"/> has for it.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="value">The stored value.</param>
    /// <returns>Whether the text is one for this type.</returns>
    public bool TryReadText(string text, out object? value)
        => TryConvert(() => Key is not null || IsText ? ReadText(text) : Element == typeof(bool) ? bool.Parse(text)
            : Element == typeof(double) ? double.Parse(text, CultureInfo.InvariantCulture)
            : Element == typeof(float) ? float.Parse(text, CultureInfo.InvariantCulture)
            : ReadNumber(decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)), out value);

    /// <summary>
    /// Reads what a document has for a value.
    /// </summary>
    /// <param name="cell">The JSON value.</param>
    /// <param name="value">The stored value.</param>
    /// <returns>Whether the stored type can hold the value without loss.</returns>
    public bool TryRead(JsonElement cell, out object? value) => TryConvert(() => cell.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Array when IsArray => ReadItems(cell),
        _ => IsArray ? throw new InvalidCastException() : ReadItem(cell)
    }, out value);

    private static Type GetElement(Type type)
    {
        Type element = type.IsArray && type != typeof(byte[]) ? type.GetElementType()! : type;
        return Nullable.GetUnderlyingType(element) ?? element;
    }

    private static bool TryConvert(Func<object?> read, out object? value)
    {
        value = null;
        try
        {
            value = read();
            return true;
        }
        catch (Exception error) when (error is InvalidCastException or InvalidOperationException or OverflowException or ArgumentException or FormatException)
        {
            return false;
        }
    }

    private object ToItem(object value) => Key is { } key ? key.Write(value is EntityKey other && key.Parts.Count > 1 ? other : new EntityKey(value)) : value switch
    {
        Enum => Convert.ChangeType(value, Enum.GetUnderlyingType(Element), CultureInfo.InvariantCulture),
        char or Guid => value.ToString()!,
        // All texts have the same length and the same time zone, so that their order is the order of the dates.
        DateTime moment => DateTime.SpecifyKind(moment.Kind == DateTimeKind.Local ? moment.ToUniversalTime() : moment, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset moment => moment.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        DateOnly or TimeOnly => ((IFormattable)value).ToString("O", CultureInfo.InvariantCulture),
        TimeSpan span => span.Ticks,
        byte[] bytes => Convert.ToBase64String(bytes),
        double or float => ToDecimal((IFormattable)value),
        _ => value
    };

    // A document has only decimal numbers. The database would round this one, and the next load would return another number.
    private static decimal ToDecimal(IFormattable value)
    {
        string text = value.ToString(null, CultureInfo.InvariantCulture);
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
            && (value is double ? double.Parse(number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture).Equals(value)
                : float.Parse(number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture).Equals(value)) ? number
            : throw new OverflowException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NumberNotStored, text));
    }

    private Array ReadItems(JsonElement cell)
    {
        Array result = Array.CreateInstanceFromArrayType(Type, cell.GetArrayLength());
        bool canBeNull = !Element.IsValueType || Type.GetElementType() != Element;
        foreach ((int index, JsonElement item) in cell.EnumerateArray().Index())
        {
            result.SetValue(item.ValueKind != JsonValueKind.Null ? ReadItem(item) : canBeNull ? null : throw new InvalidCastException(), index);
        }

        return result;
    }

    private object ReadItem(JsonElement cell) => cell.ValueKind switch
    {
        JsonValueKind.String => ReadText(cell.GetString()!),
        JsonValueKind.Number when Key is null => Type.GetTypeCode(Element) switch
        {
            // A detour over a decimal could change the last digit.
            TypeCode.Double => cell.GetDouble(),
            TypeCode.Single => cell.GetSingle(),
            _ => ReadNumber(cell.GetDecimal())
        },
        JsonValueKind.True or JsonValueKind.False when Key is null && Element == typeof(bool) => cell.GetBoolean(),
        _ => throw new InvalidCastException()
    };

    private object ReadText(string text)
    {
        if (Key is not null)
        {
            return Key.Read(text) is not { } key ? throw new FormatException() : key.Parts is [var only] ? only : key;
        }

        return Type.GetTypeCode(Element) switch
        {
            _ when Element.IsEnum => throw new InvalidCastException(),
            TypeCode.String => text,
            TypeCode.Char => char.Parse(text),
            TypeCode.DateTime => ReadMoment(text).UtcDateTime,
            _ when Element == typeof(DateTimeOffset) => ReadMoment(text),
            _ when Element == typeof(Guid) => Guid.Parse(text),
            _ when Element == typeof(DateOnly) => DateOnly.Parse(text, CultureInfo.InvariantCulture),
            _ when Element == typeof(TimeOnly) => TimeOnly.Parse(text, CultureInfo.InvariantCulture),
            _ when Element == typeof(byte[]) => Convert.FromBase64String(text),
            _ => throw new InvalidCastException()
        };
    }

    private object ReadNumber(decimal number)
    {
        if (Element == typeof(decimal))
        {
            return number;
        }

        Type type = Element.IsEnum ? Enum.GetUnderlyingType(Element) : Element == typeof(TimeSpan) ? typeof(long) : Element;
        // ChangeType would round a fraction.
        object whole = IsIntegerType(type) && decimal.IsInteger(number) ? Convert.ChangeType(number, type, CultureInfo.InvariantCulture) : throw new InvalidCastException();
        return Element.IsEnum ? Enum.ToObject(Element, whole) : Element == typeof(TimeSpan) ? new TimeSpan((long)whole) : whole;
    }

    private static DateTimeOffset ReadMoment(string text)
        => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
