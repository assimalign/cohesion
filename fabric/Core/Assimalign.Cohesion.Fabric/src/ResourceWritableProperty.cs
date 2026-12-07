using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Declares one property of a resource that a remote change may replace.
/// </summary>
public sealed class ResourceWritableProperty
{
    private readonly Action<ResourceProperties, object> _set;

    private ResourceWritableProperty(string name, Type valueType, Action<ResourceProperties, object> set)
    {
        Name = name;
        ValueType = valueType;
        _set = set;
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
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(set);
        return new ResourceWritableProperty(name, typeof(TValue), (properties, value) => set((TProperties)properties, (TValue)value));
    }

    internal void Set(ResourceProperties properties, object value) => _set(properties, value);
}
