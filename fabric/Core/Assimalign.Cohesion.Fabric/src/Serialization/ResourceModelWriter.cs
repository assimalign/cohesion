using System;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric.Serialization;

/// <summary>
/// Writes a resource model in one format. A resource writes its properties through it, and a model serializer
/// writes the envelope around them through it, so the same code serves every format.
/// </summary>
/// <remarks>
/// The writer is a forward-only sequence of values. A value inside an object follows
/// <see cref="WritePropertyName(string)"/>; a value inside an array follows the previous item.
/// </remarks>
public abstract class ResourceModelWriter
{
    /// <summary>
    /// Initializes a writer.
    /// </summary>
    protected ResourceModelWriter()
    {
    }

    /// <summary>
    /// Writes the name of the next property of the current object.
    /// </summary>
    /// <param name="name">The property name.</param>
    public abstract void WritePropertyName(string name);

    /// <summary>
    /// Writes a string value.
    /// </summary>
    /// <param name="value">The value.</param>
    public abstract void WriteString(string value);

    /// <summary>
    /// Writes a Boolean value.
    /// </summary>
    /// <param name="value">The value.</param>
    public abstract void WriteBoolean(bool value);

    /// <summary>
    /// Writes an integer value.
    /// </summary>
    /// <param name="value">The value.</param>
    public abstract void WriteNumber(long value);

    /// <summary>
    /// Writes a floating-point value.
    /// </summary>
    /// <param name="value">The value.</param>
    public abstract void WriteNumber(double value);

    /// <summary>
    /// Writes a null value.
    /// </summary>
    public abstract void WriteNull();

    /// <summary>
    /// Starts an object value.
    /// </summary>
    public abstract void WriteStartObject();

    /// <summary>
    /// Ends the current object.
    /// </summary>
    public abstract void WriteEndObject();

    /// <summary>
    /// Starts an array value.
    /// </summary>
    public abstract void WriteStartArray();

    /// <summary>
    /// Ends the current array.
    /// </summary>
    public abstract void WriteEndArray();

    /// <summary>
    /// Writes a reference to a resource output as a value.
    /// </summary>
    /// <param name="reference">The output reference.</param>
    public abstract void WriteReference(ResourceOutputReference reference);

    /// <summary>
    /// Writes a string property. A null value writes nothing.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The value, or <see langword="null"/> to omit the property.</param>
    public void WriteString(string name, string? value)
    {
        if (value is null)
        {
            return;
        }
        WritePropertyName(name);
        WriteString(value);
    }

    /// <summary>
    /// Writes a Boolean property.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The value.</param>
    public void WriteBoolean(string name, bool value)
    {
        WritePropertyName(name);
        WriteBoolean(value);
    }

    /// <summary>
    /// Writes an integer property.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The value.</param>
    public void WriteNumber(string name, long value)
    {
        WritePropertyName(name);
        WriteNumber(value);
    }

    /// <summary>
    /// Writes a floating-point property.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The value.</param>
    public void WriteNumber(string name, double value)
    {
        WritePropertyName(name);
        WriteNumber(value);
    }

    /// <summary>
    /// Starts an object property.
    /// </summary>
    /// <param name="name">The property name.</param>
    public void WriteStartObject(string name)
    {
        WritePropertyName(name);
        WriteStartObject();
    }

    /// <summary>
    /// Starts an array property.
    /// </summary>
    /// <param name="name">The property name.</param>
    public void WriteStartArray(string name)
    {
        WritePropertyName(name);
        WriteStartArray();
    }

    /// <summary>
    /// Writes a property that holds a literal or a resource output. A null value writes nothing.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="name">The property name.</param>
    /// <param name="value">The value, or <see langword="null"/> to omit the property.</param>
    /// <param name="writeLiteral">Writes a literal value.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writeLiteral"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> is neither a literal nor an output.</exception>
    public void WriteValue<T>(string name, ResourceValue<T>? value, Action<ResourceModelWriter, T> writeLiteral)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(writeLiteral);
        if (value is not null)
        {
            WritePropertyName(name);
            WriteValue(value, writeLiteral);
        }
    }

    /// <summary>
    /// Writes a literal or resource output as the next value.
    /// </summary>
    public void WriteValue<T>(ResourceValue<T> value, Action<ResourceModelWriter, T> writeLiteral) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writeLiteral);
        switch (value)
        {
            case ResourceValue<T>.Literal literal:
                writeLiteral(this, literal.Value);
                return;
            case ResourceValue<T>.Output output:
                WriteReference(output.Reference);
                return;
            default:
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ModelValueUnknown, value.GetType().Name, nameof(value)), nameof(value));
        }
    }
}
