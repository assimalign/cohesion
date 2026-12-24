using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class StoredType
{
    // The client takes an array only with one of these element types.
    private static readonly Dictionary<Type, Func<int, Array>> _arrays = new()
    {
        [typeof(bool)] = static count => new bool?[count],
        [typeof(sbyte)] = static count => new sbyte?[count],
        [typeof(short)] = static count => new short?[count],
        [typeof(int)] = static count => new int?[count],
        [typeof(long)] = static count => new long?[count],
        [typeof(float)] = static count => new float?[count],
        [typeof(double)] = static count => new double?[count],
        [typeof(decimal)] = static count => new decimal?[count],
        [typeof(string)] = static count => new string?[count],
        [typeof(byte[])] = static count => new byte[]?[count],
        [typeof(Guid)] = static count => new Guid?[count],
        [typeof(DateOnly)] = static count => new DateOnly?[count],
        [typeof(TimeOnly)] = static count => new TimeOnly?[count],
        [typeof(TimeSpan)] = static count => new TimeSpan?[count],
        [typeof(DateTime)] = static count => new DateTime?[count],
        [typeof(DateTimeOffset)] = static count => new DateTimeOffset?[count]
    };

    private static readonly string[] _numbers =
    [
        "TINYINT", "SMALLINT", "INT", "INTEGER", "BIGINT", "DEC", "DECIMAL", "NUMERIC", "REAL", "FLOAT", "DOUBLE"
    ];

    /// <summary>
    /// Gets the type that the client sends for one item.
    /// </summary>
    public required Type Sent { get; init; }

    /// <summary>
    /// Gets the SQL type that the model declares for the column.
    /// </summary>
    public string? ColumnType { get; private init; }

    /// <summary>
    /// Gets the conversion of one item.
    /// </summary>
    public StoredType Item => IsArray ? Find(Element, ColumnType)! : this;

    public static partial StoredType? Find(Type type) => Find(type, columnType: null);

    /// <summary>
    /// Finds how a type is sent.
    /// </summary>
    /// <param name="type">The stored type.</param>
    /// <param name="columnType">The declared SQL type. An enum is stored as a number unless this is the type of a text or of an SQL enum.</param>
    /// <returns>The conversion, or <see langword="null"/> when SQL has no such type.</returns>
    public static StoredType? Find(Type type, string? columnType)
    {
        Type element = type.IsArray && type != typeof(byte[]) ? type.GetElementType()! : type;
        element = Nullable.GetUnderlyingType(element) ?? element;
        bool isName = element.IsEnum && columnType is not null
            && !_numbers.Contains(string.Concat(columnType.TrimStart().TakeWhile(char.IsAsciiLetterOrDigit)), StringComparer.OrdinalIgnoreCase);
        return FindSent(isName ? typeof(string) : element) is { } sent
            ? new StoredType(type, element) { Sent = sent, ColumnType = columnType, IsName = isName } : null;
    }

    public partial object? ToSent(object? value) => value switch
    {
        null => null,
        Array items when IsArray => CreateArray([.. items.Cast<object?>().Select(item => item is null ? null : ToItem(item))]),
        _ => ToItem(value)
    };

    /// <summary>
    /// Puts several values in one parameter.
    /// </summary>
    /// <param name="values">The values as the client sends them.</param>
    /// <returns>An array that the client can send.</returns>
    public Array CreateArray(IReadOnlyList<object?> values)
    {
        Array array = _arrays[Sent](values.Count);
        for (int i = 0; i < values.Count; i++)
        {
            array.SetValue(values[i], i);
        }

        return array;
    }

    /// <summary>
    /// Converts what the client returned for a column.
    /// </summary>
    /// <param name="cell">The value of the column.</param>
    /// <param name="value">The stored value.</param>
    /// <returns>Whether the stored type can hold the value without loss.</returns>
    public bool TryRead(object? cell, out object? value)
    {
        value = null;
        try
        {
            value = cell is null ? null : IsArray ? ReadItems(cell) : ReadItem(cell);
            return true;
        }
        catch (Exception error) when (error is InvalidCastException or OverflowException or ArgumentException or FormatException)
        {
            return false;
        }
    }

    private static Type? FindSent(Type type) => Type.GetTypeCode(type) switch
    {
        TypeCode.Byte => typeof(short),
        TypeCode.UInt16 => typeof(int),
        TypeCode.UInt32 => typeof(long),
        TypeCode.UInt64 => typeof(decimal),
        TypeCode.Char => typeof(string),
        _ when type.IsEnum => Enum.GetUnderlyingType(type),
        _ => _arrays.ContainsKey(type) ? type : null
    };

    private object ToItem(object value)
        => IsName ? value.ToString()! : value.GetType() == Sent ? value : Convert.ChangeType(value, Sent, CultureInfo.InvariantCulture);

    private Array ReadItems(object cell)
    {
        Array items = (Array)cell;
        Array result = Array.CreateInstanceFromArrayType(Type, items.Length);
        bool canBeNull = !Element.IsValueType || Type.GetElementType() != Element;
        for (int i = 0; i < items.Length; i++)
        {
            object? item = items.GetValue(i);
            if (item is null && !canBeNull)
            {
                throw new InvalidCastException();
            }

            result.SetValue(item is null ? null : ReadItem(item), i);
        }

        return result;
    }

    private object ReadItem(object cell)
    {
        if (cell.GetType() == Element)
        {
            return cell;
        }

        if (Element.IsEnum)
        {
            return cell is string name ? Enum.Parse(Element, name) : Enum.ToObject(Element, ReadNumber(cell, Enum.GetUnderlyingType(Element)));
        }

        return cell switch
        {
            DateTimeOffset moment when Element == typeof(DateTime) => moment.UtcDateTime,
            // A CHAR column fills the rest of its length with spaces.
            string text when Element == typeof(char) && text.Length > 0 && text.AsSpan(1).Trim(' ').IsEmpty => text[0],
            _ => ReadNumber(cell, Element)
        };
    }

    private static object ReadNumber(object cell, Type type)
    {
        // ChangeType would also read a number from a text, and round a fraction.
        if (Type.GetTypeCode(cell.GetType()) is < TypeCode.SByte or > TypeCode.Decimal
            || Type.GetTypeCode(type) is < TypeCode.SByte or > TypeCode.Decimal)
        {
            throw new InvalidCastException();
        }

        object number = Convert.ChangeType(cell, type, CultureInfo.InvariantCulture);
        return !IsIntegerType(type) || Convert.ToDecimal(cell, CultureInfo.InvariantCulture) == Convert.ToDecimal(number, CultureInfo.InvariantCulture)
            ? number : throw new InvalidCastException();
    }
}
