using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <remarks>
/// Is for a database that stores JSON, which has a type for a text, a number and a bool, and for arrays of them.
/// </remarks>
internal sealed partial class StoredType
{
    /// <summary>
    /// Gets whether one item is stored as a text, and not as a number or a bool.
    /// </summary>
    private bool HasText => Type.GetTypeCode(Element) is TypeCode.String or TypeCode.Char or TypeCode.DateTime || Element == typeof(Guid)
        || Element == typeof(DateTimeOffset) || Element == typeof(DateOnly) || Element == typeof(TimeOnly) || Element == typeof(byte[]);

    public static partial StoredType? Find(Type type)
    {
        Type element = GetElement(type);
        return Type.GetTypeCode(element) != TypeCode.Object || element == typeof(Guid) || element == typeof(DateTimeOffset) || element == typeof(DateOnly)
            || element == typeof(TimeOnly) || element == typeof(TimeSpan) || element == typeof(byte[]) ? new StoredType(type, element) : null;
    }

    public partial object? ToSent(object? value) => value switch
    {
        null => null,
        Array items when IsArray => items.Cast<object?>().Select(item => item is null ? null : ToItem(item)).ToArray(),
        _ => ToItem(value)
    };

    /// <summary>
    /// Reads a value from JSON.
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

    /// <summary>
    /// Writes a value as a text, as a key needs it.
    /// </summary>
    /// <param name="value">The stored value.</param>
    /// <returns>The text.</returns>
    private static string WriteText(object value) => (value is double or float ? value : ToBasic(value)) switch
    {
        string text => text,
        bool isTrue => isTrue ? "true" : "false",
        // It would keep the zeros at the end.
        decimal number => number.ToString("G29", CultureInfo.InvariantCulture),
        var number => ((IFormattable)number).ToString(null, CultureInfo.InvariantCulture)
    };

    /// <summary>
    /// Reads what <see cref="WriteText"/> writes.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The stored value.</returns>
    /// <exception cref="InvalidCastException">The text is not one for this type. It can also be a format or overflow exception.</exception>
    private object ParseText(string text) => HasText ? ReadText(text) : Element == typeof(bool) ? bool.Parse(text)
        : Element == typeof(double) ? double.Parse(text, CultureInfo.InvariantCulture)
        : Element == typeof(float) ? float.Parse(text, CultureInfo.InvariantCulture)
        : ReadBasic(decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture));

    /// <summary>
    /// Reads one item that is a text, a number or a bool.
    /// </summary>
    /// <param name="cell">The JSON value.</param>
    /// <returns>The stored value.</returns>
    /// <exception cref="InvalidCastException">The item is not one for this type. It can also be a format or overflow exception.</exception>
    private object ReadScalar(JsonElement cell) => cell.ValueKind switch
    {
        JsonValueKind.String => ReadText(cell.GetString()!),
        JsonValueKind.Number => Type.GetTypeCode(Element) switch
        {
            // A detour over a decimal could change the last digit.
            TypeCode.Double => cell.GetDouble(),
            TypeCode.Single => cell.GetSingle(),
            _ => ReadBasic(cell.GetDecimal())
        },
        JsonValueKind.True or JsonValueKind.False when Element == typeof(bool) => cell.GetBoolean(),
        _ => throw new InvalidCastException()
    };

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

    private static Type GetElement(Type type)
    {
        Type element = type.IsArray && type != typeof(byte[]) ? type.GetElementType()! : type;
        return Nullable.GetUnderlyingType(element) ?? element;
    }

    private Array ReadItems(JsonElement cell)
    {
        Array result = Array.CreateInstanceFromArrayType(Type, cell.GetArrayLength());
        foreach ((int index, JsonElement item) in cell.EnumerateArray().Index())
        {
            result.SetValue(item.ValueKind != JsonValueKind.Null ? ReadItem(item) : HasOptionalItems ? null : throw new InvalidCastException(), index);
        }

        return result;
    }

    /// <summary>
    /// Converts one item to a text, a number or a bool.
    /// </summary>
    /// <param name="value">The stored value.</param>
    /// <returns>The value for the database.</returns>
    /// <exception cref="OverflowException">The database has no such number.</exception>
    private partial object ToItem(object value);

    /// <summary>
    /// Reads one item.
    /// </summary>
    /// <param name="cell">The JSON value.</param>
    /// <returns>The stored value.</returns>
    private partial object ReadItem(JsonElement cell);
}
