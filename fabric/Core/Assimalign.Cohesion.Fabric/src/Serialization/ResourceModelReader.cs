using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;

namespace Assimalign.Cohesion.Fabric.Serialization;

/// <summary>
/// Reads the tokens of a resource document in order, starting on the document's first token.
/// </summary>
/// <remarks>
/// The reader is strict. It records which properties of each object were read, and a model serializer refuses a
/// document in which a property was never read. Reading a value as the wrong kind, for example a string from an
/// object, throws <see cref="System.IO.InvalidDataException"/>.
/// </remarks>
public abstract class ResourceModelReader
{
    /// <summary>
    /// Initializes a reader.
    /// </summary>
    protected ResourceModelReader()
    {
    }

    /// <summary>
    /// Gets the current token.
    /// </summary>
    public abstract ResourceModelTokenType TokenType { get; }

    /// <summary>
    /// Advances to the next token and reports whether one is available.
    /// </summary>
    public abstract bool Read();

    /// <summary>
    /// Reads the name of the current property. Call <see cref="Read"/> to advance to its value.
    /// </summary>
    public abstract string ReadPropertyName();

    /// <summary>
    /// Requires the current token to be of the given kind.
    /// </summary>
    public abstract void RequireToken(ResourceModelTokenType tokenType);

    /// <summary>
    /// Skips a container through its closing token.
    /// </summary>
    public abstract void Skip();

    /// <summary>
    /// Creates an error for an unexpected property at the current object.
    /// </summary>
    public abstract InvalidDataException UnexpectedProperty(string name);

    /// <summary>
    /// Gets whether the value is null.
    /// </summary>
    public abstract bool IsNull { get; }

    /// <summary>
    /// Reads the value as a string.
    /// </summary>
    /// <returns>The string.</returns>
    /// <exception cref="System.IO.InvalidDataException">The value is not a string.</exception>
    public abstract string ReadString();

    /// <summary>
    /// Reads the value as a Boolean.
    /// </summary>
    /// <returns>The Boolean.</returns>
    /// <exception cref="System.IO.InvalidDataException">The value is not a Boolean.</exception>
    public abstract bool ReadBoolean();

    /// <summary>
    /// Reads the value as an integer.
    /// </summary>
    /// <returns>The integer.</returns>
    /// <exception cref="System.IO.InvalidDataException">The value is not an integer.</exception>
    public abstract long ReadInt64();

    /// <summary>
    /// Reads the value as a floating-point number.
    /// </summary>
    /// <returns>The number.</returns>
    /// <exception cref="System.IO.InvalidDataException">The value is not a number.</exception>
    public abstract double ReadDouble();

    /// <summary>
    /// Finds a property of the value, which is an object, and marks it as read.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">A reader on the property's value, when the property is present.</param>
    /// <returns><see langword="true"/> when the property is present.</returns>
    /// <exception cref="System.IO.InvalidDataException">The value is not an object.</exception>
    public abstract bool TryReadProperty(string name, [NotNullWhen(true)] out ResourceModelReader? value);

    /// <summary>
    /// Reads the items of the value, which is an array.
    /// </summary>
    /// <returns>A reader on each item, in order.</returns>
    /// <exception cref="System.IO.InvalidDataException">The value is not an array.</exception>
    public abstract IEnumerable<ResourceModelReader> ReadArray();

    /// <summary>
    /// Reads every property of the value, which is an object, and marks each as read.
    /// </summary>
    /// <returns>The name of each property and a reader on its value, in document order.</returns>
    /// <remarks>Use it for an object whose property names are data, such as a map keyed by name.</remarks>
    /// <exception cref="System.IO.InvalidDataException">The value is not an object.</exception>
    public abstract IEnumerable<KeyValuePair<string, ResourceModelReader>> ReadProperties();

    /// <summary>
    /// Reads the value as a reference to a resource output, when it is one.
    /// </summary>
    /// <param name="reference">The output reference, when the value is one.</param>
    /// <returns><see langword="true"/> when the value is an output reference.</returns>
    /// <exception cref="System.IO.InvalidDataException">The value is an output reference that is not valid.</exception>
    public abstract bool TryReadReference([NotNullWhen(true)] out ResourceOutputReference? reference);

    /// <summary>
    /// Checks that the value is an object and that every property of it, and of every object read through it, was read.
    /// </summary>
    /// <remarks>A model serializer calls this after a resource has read its properties, and after the envelope is read.</remarks>
    /// <exception cref="System.IO.InvalidDataException">
    /// The value is not an object, or a property was never read. The message names the property and its path.
    /// </exception>
    protected internal abstract void EnsureAllRead();

    /// <summary>
    /// Reads a scalar of the supplied CLR type.
    /// </summary>
    /// <param name="type">The requested scalar type.</param>
    /// <param name="value">The scalar, or <see langword="null"/> if the document value is null or the type is unsupported.</param>
    /// <returns><see langword="true"/> when the type is supported, including when the document value is null.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="type"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The value has the wrong kind or is outside the range of the requested type.</exception>
    public bool TryReadScalar(Type type, out object? value)
    {
        ArgumentNullException.ThrowIfNull(type);
        var code = Type.GetTypeCode(type);
        if (type.IsEnum || code is not (TypeCode.String or TypeCode.Boolean or TypeCode.SByte or TypeCode.Byte
            or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64
            or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double))
        {
            value = null;
            return false;
        }

        try
        {
            value = IsNull ? null : code switch
            {
                TypeCode.String => ReadString(),
                TypeCode.Boolean => ReadBoolean(),
                TypeCode.SByte => checked((sbyte)ReadInt64()),
                TypeCode.Byte => checked((byte)ReadInt64()),
                TypeCode.Int16 => checked((short)ReadInt64()),
                TypeCode.UInt16 => checked((ushort)ReadInt64()),
                TypeCode.Int32 => checked((int)ReadInt64()),
                TypeCode.UInt32 => checked((uint)ReadInt64()),
                TypeCode.Int64 => ReadInt64(),
                TypeCode.UInt64 => checked((ulong)ReadInt64()),
                TypeCode.Single => (float)ReadDouble(),
                TypeCode.Double => ReadDouble(),
                _ => null
            };
        }
        catch (OverflowException exception)
        {
            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelScalarOutOfRange, type.Name), exception);
        }
        return true;
    }

    /// <summary>
    /// Reads a string property of the value, which is an object.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <returns>The string, or <see langword="null"/> when the property is absent or null.</returns>
    /// <exception cref="System.IO.InvalidDataException">The value is not an object, or the property is not a string.</exception>
    public string? ReadString(string name)
        => TryReadProperty(name, out var value) && !value.IsNull ? value.ReadString() : null;

    /// <summary>
    /// Reads a Boolean property of the value, which is an object.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="defaultValue">The result when the property is absent.</param>
    /// <returns>The Boolean.</returns>
    /// <exception cref="System.IO.InvalidDataException">The value is not an object, or the property is not a Boolean.</exception>
    public bool ReadBoolean(string name, bool defaultValue)
        => TryReadProperty(name, out var value) ? value.ReadBoolean() : defaultValue;

    /// <summary>
    /// Reads an integer property of the value, which is an object.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="defaultValue">The result when the property is absent.</param>
    /// <returns>The integer.</returns>
    /// <exception cref="System.IO.InvalidDataException">The value is not an object, or the property is not an integer.</exception>
    public long ReadInt64(string name, long defaultValue)
        => TryReadProperty(name, out var value) ? value.ReadInt64() : defaultValue;

    /// <summary>
    /// Reads a floating-point property of the value, which is an object.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="defaultValue">The result when the property is absent.</param>
    /// <returns>The number.</returns>
    /// <exception cref="System.IO.InvalidDataException">The value is not an object, or the property is not a number.</exception>
    public double ReadDouble(string name, double defaultValue)
        => TryReadProperty(name, out var value) ? value.ReadDouble() : defaultValue;

    /// <summary>
    /// Reads a property that holds a literal or a resource output.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="name">The property name.</param>
    /// <param name="readLiteral">Reads a literal value.</param>
    /// <returns>The value, or <see langword="null"/> when the property is absent or null.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="readLiteral"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.IO.InvalidDataException">The value is not an object, or the property cannot be read.</exception>
    public ResourceValue<T>? ReadValue<T>(string name, Func<ResourceModelReader, T> readLiteral)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(readLiteral);
        if (!TryReadProperty(name, out var value) || value.IsNull)
        {
            return null;
        }
        return value.ReadValue(readLiteral);
    }

    /// <summary>
    /// Reads the current value as a literal or a resource output.
    /// </summary>
    public ResourceValue<T> ReadValue<T>(Func<ResourceModelReader, T> readLiteral) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(readLiteral);
        return TryReadReference(out var reference)
            ? new ResourceValue<T>.Output(reference)
            : new ResourceValue<T>.Literal(readLiteral(this));
    }
}
