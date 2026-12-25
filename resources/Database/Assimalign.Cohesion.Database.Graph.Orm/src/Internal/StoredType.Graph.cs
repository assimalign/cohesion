using System;
using System.Globalization;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class StoredType
{
    // A property cannot be a list.
    public partial StoredType Item => this;

    public static partial StoredType? Find(Type type)
    {
        Type element = Nullable.GetUnderlyingType(type) ?? type;
        return Type.GetTypeCode(element) != TypeCode.Object || element == typeof(Guid) || element == typeof(DateTimeOffset) || element == typeof(DateOnly)
            || element == typeof(TimeOnly) || element == typeof(TimeSpan) || element == typeof(byte[]) ? new StoredType(type, element) : null;
    }

    public partial object? ToSent(object? value) => value is null ? null : ToBasic(value) switch
    {
        double number when !double.IsFinite(number) => throw NotStored(number),
        float number when !float.IsFinite(number) => throw NotStored(number),
        // All number types that a graph can declare have a sign, and MERGE takes no key from a row with another one.
        byte number => (short)number,
        ushort number => (int)number,
        uint number => (long)number,
        ulong number => (decimal)number,
        var sent => sent
    };

    /// <summary>
    /// Converts what the client returned for a value.
    /// </summary>
    /// <param name="cell">The value from the client.</param>
    /// <param name="value">The stored value.</param>
    /// <returns>Whether the stored type can hold the value without loss.</returns>
    public bool TryRead(object? cell, out object? value)
    {
        value = null;
        try
        {
            value = cell is null ? null : ReadBasic(cell);
            return true;
        }
        catch (Exception error) when (error is InvalidCastException or OverflowException or ArgumentException or FormatException)
        {
            return false;
        }
    }

    private static OverflowException NotStored(IFormattable number) => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NumberNotStored,
        number.ToString(null, CultureInfo.InvariantCulture)));
}
