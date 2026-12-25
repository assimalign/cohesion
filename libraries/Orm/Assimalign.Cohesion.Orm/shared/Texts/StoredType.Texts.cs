using System;
using System.Globalization;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <remarks>
/// Is for a database that has no type for a date, a GUID or binary data. It gets a text or a number for them.
/// </remarks>
internal sealed partial class StoredType
{
    /// <summary>
    /// Writes a value as a text, a number or a bool.
    /// </summary>
    /// <param name="value">The stored value.</param>
    /// <returns>The value for the database.</returns>
    private static object ToBasic(object value) => value switch
    {
        Enum => Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), CultureInfo.InvariantCulture),
        char or Guid => value.ToString()!,
        // All texts have the same length and the same time zone, so that their order is the order of the dates.
        DateTime moment => DateTime.SpecifyKind(moment.Kind == DateTimeKind.Local ? moment.ToUniversalTime() : moment, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset moment => moment.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        DateOnly or TimeOnly => ((IFormattable)value).ToString("O", CultureInfo.InvariantCulture),
        TimeSpan span => span.Ticks,
        byte[] bytes => Convert.ToBase64String(bytes),
        _ => value
    };

    /// <summary>
    /// Reads what <see cref="ToBasic"/> writes.
    /// </summary>
    /// <param name="cell">The value from the database.</param>
    /// <returns>The stored value.</returns>
    /// <exception cref="InvalidCastException">The stored type does not become such a value.</exception>
    private object ReadBasic(object cell) => cell switch
    {
        string text => ReadText(text),
        _ when cell.GetType() == Element => cell,
        _ when Element.IsEnum => Enum.ToObject(Element, ReadNumber(cell, Enum.GetUnderlyingType(Element))),
        _ when Element == typeof(TimeSpan) => new TimeSpan((long)ReadNumber(cell, typeof(long))),
        _ => ReadNumber(cell, Element)
    };

    private object ReadText(string text) => Type.GetTypeCode(Element) switch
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

    private static DateTimeOffset ReadMoment(string text)
        => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
