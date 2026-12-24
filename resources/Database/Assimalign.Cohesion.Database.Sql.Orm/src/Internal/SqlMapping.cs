using System;
using System.Globalization;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Converts the values of a property or of an expression to values that the database stores, and back.
/// </summary>
/// <param name="Type">The type in the code, such as <c>UserId</c>, without the <see cref="Nullable{T}"/> wrapper.</param>
/// <param name="Stored">The type in the database, such as the <see cref="Guid"/> in a <c>UserId</c>.</param>
internal sealed record SqlMapping(Type Type, SqlStoredType Stored)
{
    public static SqlMapping Boolean { get; } = Find(typeof(bool))!;

    public static SqlMapping Integer { get; } = Find(typeof(int))!;

    public static SqlMapping Text { get; } = Find(typeof(string))!;

    /// <summary>
    /// Gets the path from the value to the stored value, such as <c>Value</c>, or <see langword="null"/> when the value is stored as it is.
    /// </summary>
    public string? StoredPath { get; init; }

    public Func<object, object?>? ToStored { get; init; }

    public Func<object?, object?>? FromStored { get; init; }

    /// <summary>
    /// Gets the mapping of the stored value itself.
    /// </summary>
    public SqlMapping Inner => new(Stored.Type, Stored);

    /// <summary>
    /// Finds the mapping of a type that is stored as it is.
    /// </summary>
    /// <param name="type">The type in the code.</param>
    /// <returns>The mapping, or <see langword="null"/> when SQL has no such type.</returns>
    public static SqlMapping? Find(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return SqlStoredType.Find(type) is { } stored ? new SqlMapping(type, stored) : null;
    }

    /// <summary>
    /// Treats a stored enum or character as a number, because C# compares them that way.
    /// </summary>
    /// <param name="number">The type of the number.</param>
    /// <returns>A mapping that converts numbers to the stored type.</returns>
    public SqlMapping AsNumber(Type number) => Stored.IsInteger ? Find(number)! : new SqlMapping(number, Stored)
    {
        ToStored = value => Stored.Type.IsEnum ? Enum.ToObject(Stored.Type, value) : Convert.ChangeType(value, Stored.Type, CultureInfo.InvariantCulture),
        FromStored = value => value is null ? null : Convert.ChangeType(value, number, CultureInfo.InvariantCulture)
    };

    public object? ToSent(object? value) => value is null ? null : Stored.ToSent(ToStored is null ? value : ToStored(value));
}
