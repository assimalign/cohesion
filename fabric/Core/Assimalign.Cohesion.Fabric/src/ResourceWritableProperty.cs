using System;
using System.Globalization;
using System.IO;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Declares one property of a resource that a remote change may replace.
/// </summary>
public sealed class ResourceWritableProperty
{
    private readonly Action<ResourceProperties, object> _set;

    private ResourceWritableProperty(string name, Type valueType, Action<ResourceProperties, object> set,
        Func<ResourceModelReader, object>? read)
    {
        Name = name;
        ValueType = valueType;
        _set = set;
        Read = read;
    }

    /// <summary>
    /// Gets the name of the property, such as <c>cors</c>.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the type a replacement value must have.
    /// </summary>
    public Type ValueType { get; }

    /// <summary>
    /// Declares a writable property and how a replacement value is assigned.
    /// </summary>
    /// <typeparam name="TProperties">The type of the resource's properties.</typeparam>
    /// <typeparam name="TValue">The type of the property's value.</typeparam>
    /// <param name="name">The name of the property, such as <c>cors</c>.</param>
    /// <param name="set">
    /// Assigns the replacement value. It must replace the property's value and must not modify the current value in place.
    /// </param>
    /// <returns>The writable property.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="set"/> is <see langword="null"/>.</exception>
    public static ResourceWritableProperty Create<TProperties, TValue>(string name, Action<TProperties, TValue> set)
        where TProperties : ResourceProperties
        where TValue : notnull
        => Create(name, set, null);

    /// <summary>
    /// Declares a writable property with a reader for values supplied over a transport.
    /// </summary>
    /// <typeparam name="TProperties">The type of the resource's properties.</typeparam>
    /// <typeparam name="TValue">The type of the property's value.</typeparam>
    /// <param name="name">The name of the property.</param>
    /// <param name="set">Replaces the property's value.</param>
    /// <param name="read">Reads the value. A null reader uses the model reader's scalar operations.</param>
    /// <returns>The writable property.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="set"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public static ResourceWritableProperty Create<TProperties, TValue>(string name, Action<TProperties, TValue> set,
        Func<ResourceModelReader, TValue>? read)
        where TProperties : ResourceProperties
        where TValue : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(set);
        return new ResourceWritableProperty(name, typeof(TValue),
            (properties, value) => set((TProperties)properties, (TValue)value),
            read is null ? null : reader => read(reader));
    }

    /// <summary>
    /// Reads a replacement value with the property's declared reader or the scalar reader.
    /// </summary>
    /// <param name="reader">The reader positioned at the replacement value.</param>
    /// <returns>The replacement value, which can be <see langword="null"/> for a null scalar.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reader"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The value is malformed or the property's type requires a reader that was not declared.</exception>
    public object? ReadValue(ResourceModelReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (Read is { } read)
        {
            return read(reader);
        }

        return reader.TryReadScalar(ValueType, out var value) ? value
            : throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ModelPropertyReaderMissing, Name));
    }

    private Func<ResourceModelReader, object>? Read { get; }

    internal void Set(ResourceProperties properties, object value) => _set(properties, value);
}
