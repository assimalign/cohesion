using System;
using System.Collections;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Describes the type of a stored value. Each database adds how its client sends and returns such a value.
/// </summary>
internal sealed partial class StoredType
{
    private StoredType(Type type, Type element)
    {
        Type = type;
        Element = element;
    }

    /// <summary>
    /// Gets the stored type. A collection is an array.
    /// </summary>
    public Type Type { get; }

    /// <summary>
    /// Gets the type of one item without the <see cref="Nullable{T}"/> wrapper. Without a collection it is the stored type.
    /// </summary>
    public Type Element { get; }

    /// <summary>
    /// Gets whether a text is stored for a value that C# orders in another way, such as the name of an enum or a number in a key.
    /// </summary>
    public bool IsName { get; private init; }

    /// <summary>
    /// Gets whether this is a collection, and not only a value that can be null.
    /// </summary>
    public bool IsArray => Type.IsArray && Type != Element;

    /// <summary>
    /// Gets whether this is a collection with items that can be null.
    /// </summary>
    public bool HasOptionalItems => IsArray && (!Element.IsValueType || Type.GetElementType() != Element);

    /// <summary>
    /// Gets the description of one item. Without a collection it is this one.
    /// </summary>
    public partial StoredType Item { get; }

    public bool IsInteger => IsIntegerType(Element) && !IsName;

    public bool IsNumber => !IsName && (IsInteger || Element == typeof(decimal) || Element == typeof(double) || Element == typeof(float));

    /// <summary>
    /// Finds how the database stores a type.
    /// </summary>
    /// <param name="type">The stored type.</param>
    /// <returns>The description, or <see langword="null"/> when the database has no such type.</returns>
    public static partial StoredType? Find(Type type);

    /// <summary>
    /// Converts a stored value to the one that the client sends.
    /// </summary>
    /// <param name="value">The stored value.</param>
    /// <returns>The value for the client.</returns>
    public partial object? ToSent(object? value);

    /// <summary>
    /// Compares two stored values, and the items of two arrays.
    /// </summary>
    /// <param name="left">A stored value.</param>
    /// <param name="right">Another stored value of the same type.</param>
    /// <returns>Whether they are the same value.</returns>
    public static bool AreEqual(object? left, object? right) => left is byte[] bytes && right is byte[] others
        ? bytes.AsSpan().SequenceEqual(others) : StructuralComparisons.StructuralEqualityComparer.Equals(left, right);

    private static bool IsIntegerType(Type type) => Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.UInt64;
}
